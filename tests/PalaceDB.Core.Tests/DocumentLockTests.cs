using System.Text.Json;
using PalaceDB.Core.Document;
using Xunit;

namespace PalaceDB.Core.Tests;

/// <summary>
/// The lock file next to a database is what tells another person (typically through a
/// shared OneDrive folder) that the file is being edited. A running owner always keeps
/// the lock (its process is alive, or from another machine its heartbeat is fresh), even
/// with no backup. A lock is taken over by another account only when its owner is gone
/// AND no crash backup exists; a lock with a backup stays blocked forever until the same
/// account recovers and closes normally.
/// </summary>
public class DocumentLockTests : IDisposable
{
    private readonly TempDirectory _temp = TestPaths.NewTempDirectory();

    public void Dispose() => _temp.Dispose();

    private string NewDb(string name = "Game.cdb") => _temp.At(name);

    /// <summary>A crash backup next to the file marks unsaved work the lock must protect.</summary>
    private static void WriteBackup(string path) =>
        File.WriteAllText(DocumentLock.BackupPathFor(path), "unsaved");

    private static LockOptions As(string user, string machine, string? account = null, int pid = 4242) => new()
    {
        User = user,
        Machine = machine,
        Account = account ?? $"CORP\\{user}",
        ProcessId = pid,
    };

    [Fact]
    public void AcquiringCreatesTheLockFileNextToTheDatabase()
    {
        var path = NewDb();
        var outcome = DocumentLock.Acquire(path, As("alice", "ALICE-PC"));

        Assert.True(outcome.Acquired);
        using var lease = outcome.Lease!;
        Assert.Equal(path + ".lock", DocumentLock.PathFor(path));
        Assert.True(File.Exists(DocumentLock.PathFor(path)));

        var holder = DocumentLock.ReadHolder(path);
        Assert.NotNull(holder);
        Assert.Equal("alice", holder!.User);
        Assert.Equal("ALICE-PC", holder.Machine);
        Assert.Equal("CORP\\alice", holder.Account);
        Assert.Equal("alice (ALICE-PC)", holder.Display);
    }

    [Fact]
    public void DisposingRemovesTheLockFile()
    {
        var path = NewDb();
        var lease = DocumentLock.Acquire(path, As("alice", "ALICE-PC")).Lease!;
        Assert.True(File.Exists(DocumentLock.PathFor(path)));

        lease.Dispose();

        Assert.False(File.Exists(DocumentLock.PathFor(path)));
    }

    [Fact]
    public void ALockOfAnotherAccountIsNotTakenOverAndReportsItsHolder()
    {
        var path = NewDb();
        WriteBackup(path);
        using var first = DocumentLock.Acquire(path, As("alice", "ALICE-PC")).Lease!;

        var second = DocumentLock.Acquire(path, As("bob", "BOB-PC"));

        Assert.False(second.Acquired);
        Assert.Null(second.Error);
        Assert.NotNull(second.Holder);
        Assert.Equal("alice", second.Holder!.User);
        Assert.Equal("ALICE-PC", second.Holder.Machine);
        Assert.Equal("alice (ALICE-PC)", second.Holder.Display);
        Assert.Equal("alice", DocumentLock.ReadHolder(path)!.User);
    }

    [Fact]
    public void ALiveLockWithoutABackupStillBlocksAnotherAccount()
    {
        var path = NewDb();
        // A fresh heartbeat from another machine means the owner is still running.
        using var first = DocumentLock.Acquire(path, As("alice", "ALICE-PC")).Lease!;

        var second = DocumentLock.Acquire(path, As("bob", "BOB-PC"));

        Assert.False(second.Acquired);
        Assert.Equal("alice", second.Holder!.User);
        Assert.Equal("alice", DocumentLock.ReadHolder(path)!.User);
    }

    [Fact]
    public void AHeartbeatWithinThirtyMinutesStillCountsAsAlive()
    {
        var path = NewDb();
        using var old = DocumentLock.Acquire(path, new LockOptions
        {
            Account = "CORP\\alice",
            User = "alice",
            Machine = "ALICE-PC",
            ProcessId = 4242,
            NowUtc = DateTime.UtcNow - TimeSpan.FromMinutes(10),
        }).Lease!;

        var second = DocumentLock.Acquire(path, As("bob", "BOB-PC"));

        Assert.False(second.Acquired);
        Assert.Equal("alice", second.Holder!.User);
    }

    [Fact]
    public void OnThisMachineALiveProcessKeepsTheLockWithoutABackup()
    {
        var path = NewDb();
        // The test process itself is alive and started before the lock was written.
        using var first = DocumentLock.Acquire(
            path, As("alice", Environment.MachineName, pid: Environment.ProcessId)).Lease!;

        var second = DocumentLock.Acquire(path, As("bob", "BOB-PC"));

        Assert.False(second.Acquired);
        Assert.Equal("alice", second.Holder!.User);
        Assert.Equal("alice", DocumentLock.ReadHolder(path)!.User);
    }

    [Fact]
    public void ALockOfACrashedSessionWithoutABackupIsTakenOver()
    {
        var path = NewDb();
        // Old heartbeat from another machine: the owner is gone and nothing is unsaved.
        var first = DocumentLock.Acquire(path, new LockOptions
        {
            Account = "CORP\\alice",
            User = "alice",
            Machine = "ALICE-PC",
            ProcessId = 4242,
            NowUtc = DateTime.UtcNow - TimeSpan.FromMinutes(45),
        }).Lease!;
        var firstOwner = first.Holder.Owner;

        var second = DocumentLock.Acquire(path, As("bob", "BOB-PC"));

        Assert.True(second.Acquired);
        using var lease = second.Lease!;
        Assert.NotEqual(firstOwner, lease.Holder.Owner);
        Assert.Equal("bob", DocumentLock.ReadHolder(path)!.User);
        Assert.Equal(lease.Holder.Owner, DocumentLock.ReadHolder(path)!.Owner);

        // The old (crashed, clean) lease must not delete the new owner's lock.
        first.Dispose();
        Assert.Equal(lease.Holder.Owner, DocumentLock.ReadHolder(path)!.Owner);
    }

    [Fact]
    public void ACrashedProcessOnThisMachineFreesItsLockWithoutABackup()
    {
        var path = NewDb();
        // Same machine, no such process: liveness is known immediately, no heartbeat wait.
        using var first = DocumentLock.Acquire(
            path, As("alice", Environment.MachineName, pid: int.MaxValue)).Lease!;

        var second = DocumentLock.Acquire(path, As("bob", "BOB-PC"));

        Assert.True(second.Acquired);
        using var lease = second.Lease!;
        Assert.Equal("bob", DocumentLock.ReadHolder(path)!.User);
    }

    [Fact]
    public void AnOldHeartbeatNeverUnlocksTheFileForAnotherAccount()
    {
        var path = NewDb();
        WriteBackup(path);
        using var old = DocumentLock.Acquire(path, new LockOptions
        {
            User = "alice",
            Machine = "ALICE-PC",
            Account = "CORP\\alice",
            ProcessId = 4242,
            NowUtc = DateTime.UtcNow - TimeSpan.FromDays(1),
        }).Lease!;

        var outcome = DocumentLock.Acquire(path, As("bob", "BOB-PC"));

        Assert.False(outcome.Acquired);
        Assert.Equal("alice", outcome.Holder!.User);
        Assert.Equal("alice", DocumentLock.ReadHolder(path)!.User);
    }

    [Fact]
    public void TheSameAccountTakesItsOwnLockOverAfterACrash()
    {
        var path = NewDb();
        var crashed = DocumentLock.Acquire(path, As("alice", "OLD-PC")).Lease!;
        var crashedOwner = crashed.Holder.Owner;

        var reopened = DocumentLock.Acquire(path, As("alice", "NEW-PC"));

        Assert.True(reopened.Acquired);
        using var lease = reopened.Lease!;
        Assert.NotEqual(crashedOwner, lease.Holder.Owner);
        var holder = DocumentLock.ReadHolder(path)!;
        Assert.Equal("NEW-PC", holder.Machine);
        Assert.Equal(lease.Holder.Owner, holder.Owner);

        // Releasing the old (crashed) lease must not delete the new lock.
        crashed.Dispose();
        Assert.True(File.Exists(DocumentLock.PathFor(path)));
        Assert.Equal(lease.Holder.Owner, DocumentLock.ReadHolder(path)!.Owner);
    }

    [Fact]
    public void TheSameAccountCanReopenItsOwnLockWithAnOldHeartbeat()
    {
        var path = NewDb();
        using var old = DocumentLock.Acquire(path, new LockOptions
        {
            User = "alice",
            Machine = "OLD-PC",
            Account = "CORP\\alice",
            ProcessId = 4242,
            NowUtc = DateTime.UtcNow - TimeSpan.FromDays(1),
        }).Lease!;

        var outcome = DocumentLock.Acquire(path, As("alice", "NEW-PC"));

        Assert.True(outcome.Acquired);
        using var lease = outcome.Lease!;
        Assert.Equal("NEW-PC", DocumentLock.ReadHolder(path)!.Machine);
    }

    [Fact]
    public void AnUnreadableLockIsKeptWhileABackupExists()
    {
        var path = NewDb();
        WriteBackup(path);
        File.WriteAllText(DocumentLock.PathFor(path), "{ half synced");
        // Even an old unreadable lock is kept: it cannot be attributed to the same user.
        File.SetLastWriteTimeUtc(DocumentLock.PathFor(path), DateTime.UtcNow - TimeSpan.FromDays(1));

        var outcome = DocumentLock.Acquire(path, As("alice", "ALICE-PC"));

        Assert.False(outcome.Acquired);
        Assert.NotNull(outcome.Holder);
        Assert.Equal("another user", outcome.Holder!.User);
        Assert.Equal("{ half synced", File.ReadAllText(DocumentLock.PathFor(path)));
    }

    [Fact]
    public void AnUnreadableLockWithoutABackupIsTakenOverOnlyWhenItIsOld()
    {
        var path = NewDb();
        File.WriteAllText(DocumentLock.PathFor(path), "{ half synced");

        // Freshly written garbage could be a live owner mid-sync: still blocks.
        Assert.False(DocumentLock.Acquire(path, As("alice", "ALICE-PC")).Acquired);

        // Old and with no backup: nothing unsaved, take it over.
        File.SetLastWriteTimeUtc(DocumentLock.PathFor(path), DateTime.UtcNow - TimeSpan.FromMinutes(45));
        var outcome = DocumentLock.Acquire(path, As("alice", "ALICE-PC"));

        Assert.True(outcome.Acquired);
        using var lease = outcome.Lease!;
        Assert.Equal("alice", DocumentLock.ReadHolder(path)!.User);
    }

    [Fact]
    public void RefreshMovesTheHeartbeatForward()
    {
        var path = NewDb();
        var lease = DocumentLock.Acquire(path, As("alice", "ALICE-PC")).Lease!;
        var before = lease.Holder.HeartbeatUtc;

        Assert.True(lease.Refresh());

        Assert.True(lease.Holder.HeartbeatUtc > before);
        Assert.True(DocumentLock.ReadHolder(path)!.HeartbeatUtc > before);
        lease.Dispose();
    }

    [Fact]
    public void RefreshDoesNotOverwriteAnotherAccountsLock()
    {
        var path = NewDb();
        WriteBackup(path);
        var alice = DocumentLock.Acquire(path, As("alice", "ALICE-PC")).Lease!;
        Assert.False(DocumentLock.Acquire(path, As("bob", "BOB-PC")).Acquired);

        // Alice's file was removed and Bob took the lock.
        File.Delete(DocumentLock.PathFor(path));
        using var bobs = DocumentLock.Acquire(path, As("bob", "BOB-PC")).Lease!;

        Assert.False(alice.Refresh());
        Assert.Equal("bob", DocumentLock.ReadHolder(path)!.User);

        // And releasing the stale lease must not delete Bob's lock either.
        alice.Dispose();
        Assert.True(File.Exists(DocumentLock.PathFor(path)));
        Assert.Equal("bob", DocumentLock.ReadHolder(path)!.User);
    }

    [Fact]
    public void AMissingLockIsRecreatedOnRefresh()
    {
        var path = NewDb();
        var lease = DocumentLock.Acquire(path, As("alice", "ALICE-PC")).Lease!;
        File.Delete(DocumentLock.PathFor(path));

        Assert.True(lease.Refresh());

        Assert.True(File.Exists(DocumentLock.PathFor(path)));
        Assert.Equal("alice", DocumentLock.ReadHolder(path)!.User);
        lease.Dispose();
    }

    [Fact]
    public void AnUnwritableFolderReportsAnErrorInsteadOfBlocking()
    {
        var path = Path.Combine(_temp.Path, "missing", "Game.cdb");

        var outcome = DocumentLock.Acquire(path, As("alice", "ALICE-PC"));

        Assert.False(outcome.Acquired);
        Assert.Null(outcome.Holder);
        Assert.NotNull(outcome.Error);
    }

    [Fact]
    public void SerializedLockUsesTheDocumentedCamelCaseFields()
    {
        var path = NewDb();
        using var lease = DocumentLock.Acquire(path, new LockOptions
        {
            Owner = "owner-1",
            Account = "CORP\\alice",
            User = "alice",
            Machine = "ALICE-PC",
            ProcessId = 77,
        }).Lease!;

        using var parsed = JsonDocument.Parse(File.ReadAllText(DocumentLock.PathFor(path)));
        var root = parsed.RootElement;
        Assert.Equal("owner-1", root.GetProperty("owner").GetString());
        Assert.Equal("CORP\\alice", root.GetProperty("account").GetString());
        Assert.Equal("alice", root.GetProperty("user").GetString());
        Assert.Equal("ALICE-PC", root.GetProperty("machine").GetString());
        Assert.Equal(77, root.GetProperty("pid").GetInt32());
        Assert.True(root.TryGetProperty("acquiredUtc", out _));
        Assert.True(root.TryGetProperty("heartbeatUtc", out _));
        Assert.False(root.TryGetProperty("display", out _));
    }

    [Fact]
    public void IsLockedByOtherRecognisesOtherAccountsAndUnreadableLocks()
    {
        var path = NewDb();
        Assert.False(DocumentLock.IsLockedByOther(path));

        using (var lease = DocumentLock.Acquire(path, As("alice", "ALICE-PC", "CORP\\alice")).Lease!)
        {
            // A live owner blocks another account even with no backup.
            Assert.True(DocumentLock.IsLockedByOther(path, "CORP\\bob"));

            WriteBackup(path);
            Assert.False(DocumentLock.IsLockedByOther(path, "CORP\\alice"));
            Assert.True(DocumentLock.IsLockedByOther(path, "CORP\\bob"));
        }

        File.WriteAllText(DocumentLock.PathFor(path), "not json");
        Assert.True(DocumentLock.IsLockedByOther(path, "CORP\\alice"));
    }

    [Fact]
    public void IsLockedByOtherIgnoresACrashedLockWithoutABackup()
    {
        var path = NewDb();
        using var crashed = DocumentLock.Acquire(path, new LockOptions
        {
            Account = "CORP\\alice",
            User = "alice",
            Machine = "ALICE-PC",
            ProcessId = 4242,
            NowUtc = DateTime.UtcNow - TimeSpan.FromMinutes(45),
        }).Lease!;

        Assert.False(DocumentLock.IsLockedByOther(path, "CORP\\bob"));
    }

    [Fact]
    public void LockWritesLeaveNoTemporaryFilesBehind()
    {
        var path = NewDb();
        using var lease = DocumentLock.Acquire(path, As("alice", "ALICE-PC")).Lease!;
        lease.Refresh();

        var files = Directory.GetFiles(_temp.Path);
        Assert.Single(files);
        Assert.EndsWith(".lock", files[0]);
    }
}
