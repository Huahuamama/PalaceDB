using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PalaceDB.Core.Document;

/// <summary>Who holds a database lock file. Written to <c>X.cdb.lock</c> as JSON.</summary>
public sealed record LockHolder
{
    public string Owner { get; init; } = string.Empty;

    /// <summary>Windows account (domain\user) that owns the lock; identifies "the same user".</summary>
    public string Account { get; init; } = string.Empty;

    public string User { get; init; } = string.Empty;
    public string Machine { get; init; } = string.Empty;

    [JsonPropertyName("pid")]
    public int ProcessId { get; init; }

    public DateTime AcquiredUtc { get; init; }

    /// <summary>Informational only: it is refreshed while the owner runs, but never unlocks.</summary>
    public DateTime HeartbeatUtc { get; init; }

    /// <summary>Short form shown to the other user, e.g. <c>alice (ALICE-PC)</c>.</summary>
    [JsonIgnore]
    public string Display
    {
        get
        {
            var user = string.IsNullOrEmpty(User) ? "another user" : User;
            return string.IsNullOrEmpty(Machine) ? user : $"{user} ({Machine})";
        }
    }
}

/// <summary>Overrides used by tests (and a host that wants a different identity).</summary>
public sealed class LockOptions
{
    public DateTime? NowUtc { get; init; }
    public string? Owner { get; init; }
    public string? Account { get; init; }
    public string? User { get; init; }
    public string? Machine { get; init; }
    public int? ProcessId { get; init; }
}

/// <summary>
/// Result of trying to take the lock: either a live <see cref="Lease"/>, or the
/// <see cref="Holder"/> that already owns it, or an <see cref="Error"/> saying why the
/// lock file could not be written at all (the caller then edits without a lock).
/// </summary>
public sealed record LockOutcome(DocumentLock? Lease, LockHolder? Holder, string? Error)
{
    public bool Acquired => Lease is not null;
}

/// <summary>
/// Advisory cross-machine lock for a database file. A small JSON file
/// <c>X.cdb.lock</c> sits next to the database, so a shared folder synced by OneDrive
/// (or SharePoint / Dropbox / a network share) tells other people that the file is in
/// use. No cloud API or network call is involved: the sync client moves the lock file
/// the same way it moves the database.
///
/// The lock never expires while its owner is running. On the owner's own machine the
/// process id in the lock is checked directly; from another machine the heartbeat
/// (refreshed every 5 min) is the liveness signal. The same Windows account may always
/// reopen its own lock (a crash leaves the lock behind so the owner can recover the
/// unsaved backup). Another account is blocked while the owner is alive, even with no
/// backup, and also while a crash backup (<c>X.cdb.autobackup</c>) exists; only a lock
/// whose owner is gone and that has no backup next to the file is judged takeable (a
/// crash with nothing unsaved must not keep everyone else out).
///
/// The lock is best-effort. A sync client is not a real mutex, so two people opening the
/// file at the same instant can both see no lock; the external-change check and the merge
/// machinery still protect the data in that rare case.
/// </summary>
public sealed class DocumentLock : IDisposable
{
    public const string Suffix = ".lock";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private bool _disposed;

    public string DocumentPath { get; }
    public string LockPath { get; }
    public LockHolder Holder { get; private set; }

    private DocumentLock(string documentPath, LockHolder holder)
    {
        DocumentPath = documentPath;
        LockPath = PathFor(documentPath);
        Holder = holder;
    }

    /// <summary>Identity used to recognise "the same user": Windows account (domain\user).</summary>
    public static string CurrentAccount => Environment.UserDomainName + "\\" + Environment.UserName;

    /// <summary>
    /// How long a heartbeat from another machine may go without an update before its
    /// owner is assumed to be gone. Only consulted for a lock with no crash backup: a
    /// live editor refreshes its heartbeat every 5 minutes, and a lock with a backup
    /// is never taken over by another account regardless of age.
    /// </summary>
    public static readonly TimeSpan RemoteHeartbeatTimeout = TimeSpan.FromMinutes(30);

    /// <summary>Path of the lock file belonging to <paramref name="documentPath"/>.</summary>
    public static string PathFor(string documentPath) => documentPath + Suffix;

    /// <summary>Path of the rolling crash backup that sits next to a database.</summary>
    public static string BackupPathFor(string documentPath) =>
        documentPath + DatabaseDocument.BackupSuffix;

    /// <summary>
    /// True when the document has a crash backup, i.e. the lock owner may hold unsaved
    /// changes. A lock with a backup is never auto-released, even after a crash.
    /// </summary>
    public static bool HasBackup(string documentPath) => File.Exists(BackupPathFor(documentPath));

    /// <summary>True when the machine recorded in the lock is this computer.</summary>
    public static bool IsSameMachine(LockHolder holder) =>
        !string.IsNullOrEmpty(holder.Machine)
        && string.Equals(holder.Machine.Trim(), Environment.MachineName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when the process that wrote the lock is still running. On this machine the
    /// process id is checked directly, so a crashed or closed PalaceDB is noticed at
    /// once even with no heartbeat. For a lock written on another machine the process
    /// table is not visible, so a heartbeat refreshed within
    /// <see cref="RemoteHeartbeatTimeout"/> counts as alive.
    /// </summary>
    public static bool IsHolderAlive(LockHolder holder, DateTime? nowUtc = null)
    {
        if (IsSameMachine(holder))
            return IsProcessAlive(holder.ProcessId, holder.AcquiredUtc);

        var now = nowUtc ?? DateTime.UtcNow;
        return now - holder.HeartbeatUtc < RemoteHeartbeatTimeout;
    }

    private static bool IsProcessAlive(int processId, DateTime acquiredUtc)
    {
        if (processId <= 0)
            return false;

        try
        {
            using var process = Process.GetProcessById(processId);
            try
            {
                // Guard against a recycled pid: a process started after the lock was
                // written cannot be its owner.
                if (process.StartTime.ToUniversalTime() > acquiredUtc.AddSeconds(5))
                    return false;
            }
            catch (Exception)
            {
                // Start time unreadable: existence is the best signal available.
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Takes the lock for <paramref name="documentPath"/>. Another account's lock is
    /// taken over only when the owner is gone AND there is no crash backup next to the
    /// file; a running owner (or any backup) keeps it blocked no matter how old the
    /// heartbeat is. A lock left by the same account (after a crash, or on another
    /// machine) is always taken over.
    /// </summary>
    public static LockOutcome Acquire(string documentPath, LockOptions? options = null)
    {
        options ??= new LockOptions();
        var now = options.NowUtc ?? DateTime.UtcNow;
        var account = options.Account ?? CurrentAccount;
        var lockPath = PathFor(documentPath);

        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(lockPath));
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                return new LockOutcome(null, null, $"the folder '{directory}' does not exist");
        }
        catch (Exception ex)
        {
            return new LockOutcome(null, null, ex.Message);
        }

        var mine = new LockHolder
        {
            Owner = options.Owner ?? Guid.NewGuid().ToString("N"),
            Account = account,
            User = options.User ?? Environment.UserName,
            Machine = options.Machine ?? Environment.MachineName,
            ProcessId = options.ProcessId ?? Environment.ProcessId,
            AcquiredUtc = now,
            HeartbeatUtc = now,
        };

        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (File.Exists(lockPath))
                {
                    // A damaged lock cannot be attributed to anybody; it counts as
                    // somebody's lock while a backup exists or its file is still fresh.
                    var holder = TryRead(lockPath, out var parsed, out _) && parsed is not null
                        ? parsed
                        : UnknownHolder(LastWriteUtc(lockPath));

                    // Take over when the lock is this account's earlier session, or when
                    // the owner is gone and nothing unsaved is protected by a backup.
                    var takeable = IsSameAccount(holder, account)
                        || (!HasBackup(documentPath) && !IsHolderAlive(holder, now));
                    if (!takeable)
                        return new LockOutcome(null, holder, null);

                    if (TryReplace(lockPath, mine))
                        return new LockOutcome(new DocumentLock(documentPath, mine), null, null);

                    // Lost a race with another writer; the loop re-reads the file.
                }
                else if (TryCreateNew(lockPath, mine))
                {
                    return new LockOutcome(new DocumentLock(documentPath, mine), null, null);
                }
            }
            catch (Exception ex)
            {
                return new LockOutcome(null, null, ex.Message);
            }
        }

        if (TryRead(lockPath, out var current, out _) && current is not null)
            return new LockOutcome(null, current, null);

        return new LockOutcome(null, null, "the lock file could not be created");
    }

    /// <summary>
    /// True when the lock file blocks other accounts: it belongs to another account (or
    /// cannot be read) and either a crash backup exists or the owner is still alive.
    /// Used before recovery prompts so another user never touches the owner's backup.
    /// </summary>
    public static bool IsLockedByOther(string documentPath, string? account = null)
    {
        var lockPath = PathFor(documentPath);
        if (!File.Exists(lockPath))
            return false;

        var holder = TryRead(lockPath, out var parsed, out _) && parsed is not null
            ? parsed
            : UnknownHolder(LastWriteUtc(lockPath));

        if (IsSameAccount(holder, account ?? CurrentAccount))
            return false;

        // Unsaved work protected by a backup always blocks: the owner may still come
        // back to recover it, so recovery prompts and merges must stay off-limits.
        if (HasBackup(documentPath))
            return true;

        // Without a backup only a running owner blocks; a crashed session with nothing
        // unsaved is takeable and opens through the normal path.
        return IsHolderAlive(holder);
    }

    /// <summary>True when the holder belongs to the given account (defaults to this user).</summary>
    public static bool IsSameAccount(LockHolder holder, string? account = null)
    {
        account ??= CurrentAccount;

        if (!string.IsNullOrEmpty(holder.Account) && !string.IsNullOrEmpty(account))
            return string.Equals(holder.Account, account, StringComparison.OrdinalIgnoreCase);

        // A lock written without an account field falls back to the bare user name.
        return !string.IsNullOrEmpty(holder.User)
            && string.Equals(holder.User, Environment.UserName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Refreshes the informational heartbeat. Returns false when the lock file is gone in
    /// a way that cannot be recreated or now belongs to another account; the caller should
    /// warn the user. A lock taken over by another instance of the same account is not a
    /// conflict.
    /// </summary>
    public bool Refresh()
    {
        if (_disposed)
            return false;

        var holder = Holder with { HeartbeatUtc = DateTime.UtcNow };
        try
        {
            if (!File.Exists(LockPath))
            {
                // The sync client (or another user) removed it while we still have the
                // document open; put it back if nobody else has claimed the path.
                return TryCreateNew(LockPath, holder) && SetHolder(holder);
            }

            if (!TryRead(LockPath, out var current, out _) || current is null)
                return false;

            if (!string.Equals(current.Owner, Holder.Owner, StringComparison.Ordinal))
                return IsSameAccount(current);

            return TryReplace(LockPath, holder) && SetHolder(holder);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Removes the lock file, but only if it still records this lease as owner.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        try
        {
            if (!File.Exists(LockPath))
                return;

            if (TryRead(LockPath, out var current, out _)
                && current is not null
                && string.Equals(current.Owner, Holder.Owner, StringComparison.Ordinal))
            {
                File.Delete(LockPath);
            }
        }
        catch (Exception)
        {
            // Best effort: a leftover lock is released by the owner's next normal close.
        }
    }

    /// <summary>Reads the holder recorded in a lock file, or null when it is missing or unreadable.</summary>
    public static LockHolder? ReadHolder(string documentPath) =>
        TryRead(PathFor(documentPath), out var holder, out _) ? holder : null;

    private bool SetHolder(LockHolder holder)
    {
        Holder = holder;
        return true;
    }

    private static bool TryRead(string lockPath, out LockHolder? holder, out DateTime modifiedUtc)
    {
        holder = null;
        modifiedUtc = DateTime.MinValue;

        if (!File.Exists(lockPath))
            return false;

        modifiedUtc = LastWriteUtc(lockPath);
        try
        {
            var text = File.ReadAllText(lockPath, Utf8NoBom);
            var parsed = JsonSerializer.Deserialize<LockHolder>(text, JsonOptions);
            if (parsed is null || string.IsNullOrEmpty(parsed.Owner))
                return false;

            holder = parsed;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static LockHolder UnknownHolder(DateTime modifiedUtc) => new()
    {
        Owner = string.Empty,
        Account = string.Empty,
        User = "another user",
        Machine = string.Empty,
        HeartbeatUtc = modifiedUtc,
    };

    private static DateTime LastWriteUtc(string path)
    {
        try
        {
            return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        }
        catch (Exception)
        {
            return DateTime.MinValue;
        }
    }

    /// <summary>Writes the lock via a complete temp file so a crash never leaves half JSON.</summary>
    private static bool TryCreateNew(string lockPath, LockHolder holder)
    {
        var temp = TempPath(lockPath);
        try
        {
            WriteTemp(temp, holder);
            File.Move(temp, lockPath);
            return true;
        }
        catch (IOException)
        {
            // The destination appeared first, or the move was refused; the caller re-reads.
            return false;
        }
        finally
        {
            TryDelete(temp);
        }
    }

    private static bool TryReplace(string lockPath, LockHolder holder)
    {
        var temp = TempPath(lockPath);
        try
        {
            WriteTemp(temp, holder);
            File.Replace(temp, lockPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
        finally
        {
            TryDelete(temp);
        }
    }

    private static void WriteTemp(string tempPath, LockHolder holder)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(holder, JsonOptions);
        using var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush(flushToDisk: true);
    }

    private static string TempPath(string lockPath) =>
        lockPath + "." + Guid.NewGuid().ToString("N") + ".tmp";

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception)
        {
            // Best effort: a stray temp file is harmless.
        }
    }
}
