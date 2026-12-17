using System.Text;
using System.Text.Json;
using PalaceDB.Core.Document;
using Xunit;

namespace PalaceDB.Core.Tests;

/// <summary>
/// The lock file next to a database is what tells another person (typically through a
/// shared OneDrive folder) that the file is being edited. These tests cover taking it,
/// refusing a live holder, replacing stale or damaged locks and refreshing the heartbeat.
/// </summary>
public class DocumentLockTests : IDisposable
{
    private readonly TempDirectory _temp = TestPaths.NewTempDirectory();

    public void Dispose() => _temp.Dispose();

    private string NewDb(string name = "Game.cdb") => _temp.At(name);

    private static LockOptions As(string user, string machine, int pid = 4242) => new()
    {
        User = user,
        Machine = machine,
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
        Assert.Equal("alice (ALICE-PC)", holder.Display);

        var json = File.ReadAllText(DocumentLock.PathFor(path), Encoding.UTF8);
        Assert.Contains("\"owner\"", json);
        Assert.Contains("\"heartbeatUtc\"", json);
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
    public void ALiveLockIsNotTakenOverAndReportsItsHolder()
    {
        var path = NewDb();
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
    public void AStaleHeartbeatCanBeTakenOver()
    {
        var path = NewDb();
        var old = DateTime.UtcNow - TimeSpan.FromMinutes(10);
        using var stale = DocumentLock.Acquire(path, new LockOptions
        {
            User = "alice",
            Machine = "ALICE-PC",
            ProcessId = 4242,
            NowUtc = old,
        }).Lease!;

        var outcome = DocumentLock.Acquire(path, As("bob", "BOB-PC"));

        Assert.True(outcome.Acquired);
        using var fresh = outcome.Lease!;
        Assert.Equal("bob", DocumentLock.ReadHolder(path)!.User);
    }

    [Fact]
    public void ALockFromADeadProcessOnThisMachineIsStaleImmediately()
    {
        var path = NewDb();
        var deadPid = int.MaxValue;
        using var stale = DocumentLock.Acquire(path, new LockOptions
        {
            User = Environment.UserName,
            Machine = Environment.MachineName,
            ProcessId = deadPid,
        }).Lease!;

        // Heartbeat is current, but the process that wrote it is gone (crash).
        var outcome = DocumentLock.Acquire(path, As("bob", "BOB-PC"));

        Assert.True(outcome.Acquired);
        using var fresh = outcome.Lease!;
        Assert.Equal("bob", DocumentLock.ReadHolder(path)!.User);
    }

    [Fact]
    public void AFreshUnreadableLockBlocksInsteadOfBeingStolen()
    {
        var path = NewDb();
        File.WriteAllText(DocumentLock.PathFor(path), "{ half synced");

        var outcome = DocumentLock.Acquire(path, As("bob", "BOB-PC"));

        Assert.False(outcome.Acquired);
        Assert.NotNull(outcome.Holder);
        Assert.Equal("another user", outcome.Holder!.User);
        Assert.Contains("half synced", File.ReadAllText(DocumentLock.PathFor(path)));
    }

    [Fact]
    public void AnOldUnreadableLockIsReplaced()
    {
        var path = NewDb();
        File.WriteAllText(DocumentLock.PathFor(path), "{ broken");
        File.SetLastWriteTimeUtc(DocumentLock.PathFor(path), DateTime.UtcNow - TimeSpan.FromMinutes(10));

        var outcome = DocumentLock.Acquire(path, As("bob", "BOB-PC"));

        Assert.True(outcome.Acquired);
        using var lease = outcome.Lease!;
        Assert.Equal("bob", DocumentLock.ReadHolder(path)!.User);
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
    public void RefreshDoesNotOverwriteAnotherOwnersLock()
    {
        var path = NewDb();
        var alice = DocumentLock.Acquire(path, As("alice", "ALICE-PC")).Lease!;
        var bob = DocumentLock.Acquire(path, As("bob", "BOB-PC"));
        Assert.False(bob.Acquired);

        // Alice's file was replaced by Bob's lock (for example after a long sync lag).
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
            User = "alice",
            Machine = "ALICE-PC",
            ProcessId = 77,
        }).Lease!;

        using var parsed = JsonDocument.Parse(File.ReadAllText(DocumentLock.PathFor(path)));
        var root = parsed.RootElement;
        Assert.Equal("owner-1", root.GetProperty("owner").GetString());
        Assert.Equal("alice", root.GetProperty("user").GetString());
        Assert.Equal("ALICE-PC", root.GetProperty("machine").GetString());
        Assert.Equal(77, root.GetProperty("pid").GetInt32());
        Assert.True(root.TryGetProperty("acquiredUtc", out _));
        Assert.True(root.TryGetProperty("heartbeatUtc", out _));
    }
}
