using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PalaceDB.Core.Document;

/// <summary>Who holds a database lock file. Written to <c>X.cdb.lock</c> as JSON.</summary>
public sealed record LockHolder
{
    public string Owner { get; init; } = string.Empty;
    public string User { get; init; } = string.Empty;
    public string Machine { get; init; } = string.Empty;

    [JsonPropertyName("pid")]
    public int ProcessId { get; init; }

    public DateTime AcquiredUtc { get; init; }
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

/// <summary>Overrides used by tests (and by a host that wants a different TTL).</summary>
public sealed class LockOptions
{
    public TimeSpan Ttl { get; init; } = DocumentLock.DefaultTtl;
    public DateTime? NowUtc { get; init; }
    public string? Owner { get; init; }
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
/// <c>X.cdb.lock</c> sits next to the database and is refreshed while the document is
/// open, so a shared folder synced by OneDrive (or SharePoint / Dropbox / a network
/// share) tells other people that the file is in use. No cloud API or network call is
/// involved: the sync client moves the lock file the same way it moves the database.
///
/// The lock is best-effort. A sync client is not a real mutex, so two people opening the
/// file at the same instant can both see no lock; the external-change check and the merge
/// machinery still protect the data in that rare case.
/// </summary>
public sealed class DocumentLock : IDisposable
{
    public const string Suffix = ".lock";

    /// <summary>A lock whose heartbeat is older than this is considered abandoned.</summary>
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(5);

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

    /// <summary>Path of the lock file belonging to <paramref name="documentPath"/>.</summary>
    public static string PathFor(string documentPath) => documentPath + Suffix;

    /// <summary>
    /// Takes the lock for <paramref name="documentPath"/>. An existing lock left by a
    /// crashed process (same machine, process gone) or one whose heartbeat is older than
    /// the TTL is replaced; a live lock is reported back instead of being overwritten.
    /// </summary>
    public static LockOutcome Acquire(string documentPath, LockOptions? options = null)
    {
        options ??= new LockOptions();
        var now = options.NowUtc ?? DateTime.UtcNow;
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

        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (File.Exists(lockPath))
            {
                if (TryRead(lockPath, out var holder, out _))
                {
                    if (!IsStale(holder!, now, options.Ttl))
                        return new LockOutcome(null, holder, null);
                }
                else
                {
                    // A half-written or mid-sync file cannot be parsed. While it is recent,
                    // treat it as somebody else's lock rather than stealing it.
                    var modified = LastWriteUtc(lockPath);
                    if (modified != DateTime.MinValue && now - modified <= options.Ttl)
                        return new LockOutcome(null, UnknownHolder(modified), null);
                }

                // Stale or damaged and old: remove it and race to create a fresh one.
                TryDelete(lockPath);
            }

            var mine = new LockHolder
            {
                Owner = options.Owner ?? Guid.NewGuid().ToString("N"),
                User = options.User ?? Environment.UserName,
                Machine = options.Machine ?? Environment.MachineName,
                ProcessId = options.ProcessId ?? Environment.ProcessId,
                AcquiredUtc = now,
                HeartbeatUtc = now,
            };

            try
            {
                using var stream = new FileStream(lockPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                WriteHolder(stream, mine);
                return new LockOutcome(new DocumentLock(documentPath, mine), null, null);
            }
            catch (IOException)
            {
                // Someone created it between the check and now; look again.
                continue;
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
    /// True when the lock no longer belongs to a live editor. The heartbeat age catches a
    /// crashed machine or a sync client that stopped; the process check catches a crash on
    /// this machine immediately, so reopening after a crash is not blocked by yourself.
    /// </summary>
    public static bool IsStale(LockHolder holder, DateTime nowUtc, TimeSpan ttl)
    {
        if (nowUtc - holder.HeartbeatUtc > ttl)
            return true;

        if (holder.ProcessId > 0
            && string.Equals(holder.Machine, Environment.MachineName, StringComparison.OrdinalIgnoreCase)
            && !IsProcessAlive(holder.ProcessId))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Rewrites the heartbeat. Returns false when the lock file is gone in a way that
    /// cannot be recreated or now belongs to somebody else; the caller should stop
    /// pretending it holds the lock and warn the user.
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
                try
                {
                    using var created = new FileStream(LockPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                    WriteHolder(created, holder);
                    Holder = holder;
                    return true;
                }
                catch (IOException)
                {
                    return false;
                }
            }

            if (!TryRead(LockPath, out var current, out _)
                || current is null
                || !string.Equals(current.Owner, Holder.Owner, StringComparison.Ordinal))
            {
                return false;
            }

            // Write in place instead of replacing the file, so the lock never disappears
            // even briefly for a sync client or another reader.
            using (var stream = new FileStream(LockPath, FileMode.Open, FileAccess.Write, FileShare.Read))
            {
                WriteHolder(stream, holder);
            }

            Holder = holder;
            return true;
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
            // Best effort: a leftover lock expires through its heartbeat.
        }
    }

    /// <summary>Reads the holder recorded in a lock file, or null when it is missing or unreadable.</summary>
    public static LockHolder? ReadHolder(string documentPath) =>
        TryRead(PathFor(documentPath), out var holder, out _) ? holder : null;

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

    private static void WriteHolder(FileStream stream, LockHolder holder)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(holder, JsonOptions);
        stream.Position = 0;
        stream.Write(bytes, 0, bytes.Length);
        stream.SetLength(bytes.Length);
        stream.Flush(flushToDisk: true);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception)
        {
            // The next attempt reports whoever still owns it.
        }
    }

    private static bool IsProcessAlive(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (Exception)
        {
            // Cannot tell (permissions, transient failure): assume it is still running.
            return true;
        }
    }
}
