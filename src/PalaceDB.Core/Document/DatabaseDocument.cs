using PalaceDB.Core.Commands;
using PalaceDB.Core.Json;
using PalaceDB.Core.Metadata;
using PalaceDB.Core.Model;
using PalaceDB.Core.Storage;

namespace PalaceDB.Core.Document;

/// <summary>Raised when a document cannot be opened.</summary>
public sealed class DocumentOpenException : Exception
{
    public DocumentOpenException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// One open database file: the data model, its metadata side-car, the undo history
/// and the dirty state. Each window owns exactly one document; several windows may
/// hold the same path (read-only sharing is handled by the window manager).
/// </summary>
public sealed class DatabaseDocument : IDisposable
{
    public const string BackupSuffix = ".autobackup";

    private readonly object _gate = new();
    private IEditorCommand? _savedCommand;

    /// <summary>
    /// Set when the loaded text came from a merge and has not been written yet (F16).
    /// The data is in memory only, so the document must look unsaved even though the
    /// undo history is still empty.
    /// </summary>
    private bool _pendingMerge;

    /// <summary>
    /// Set by <see cref="CreateUntitled"/>: the document holds a scratch path, so it must
    /// look unsaved and refuse a plain save until the user chose a real file.
    /// </summary>
    private bool _untitled;

    public const string UntitledName = "Untitled";

    /// <summary>True when the database was created in this session and has no file yet.</summary>
    public bool IsUntitled => _untitled;

    public string Path { get; private set; }

    public Database Database { get; }

    public MetaStore Meta { get; }

    public CommandStack Commands { get; }

    public DatabaseIndex Index { get; }

    /// <summary>True when the file on disk (or its metadata) must not be overwritten.</summary>
    public bool IsReadOnly { get; private set; }

    /// <summary>Why the document is read-only, or null when it is editable.</summary>
    public string? ReadOnlyReason { get; private set; }

    /// <summary>Set when this document owns the process-wide write slot for its path.</summary>
    private string? _heldPath;

    /// <summary>
    /// Set when the only reason this document is read-only is that another window holds
    /// the write slot. Such a document can become editable later (see
    /// <see cref="TryTakeOverWriteSlot"/>); one that is read-only because of the metadata
    /// or the file attributes cannot.
    /// </summary>
    private bool _blockedByOtherWindow;

    /// <summary>Lock file held while this document is editable (null when read-only or untitled).</summary>
    private DocumentLock? _fileLock;

    /// <summary>Set when another user's <c>X.cdb.lock</c> makes the document read-only.</summary>
    private bool _blockedByFileLock;

    /// <summary>Who owns the lock file that blocks this document, for messages.</summary>
    private LockHolder? _lockHolder;

    /// <summary>
    /// Set when the lock file could not be written at all (permissions, sync client
    /// trouble). The lock is advisory, so the document stays editable and the host logs it.
    /// </summary>
    public string? LockWarning { get; private set; }

    /// <summary>True while another user's lock file keeps this document read-only.</summary>
    public bool IsBlockedByFileLock => _blockedByFileLock;

    /// <summary>True while this document is waiting to become editable.</summary>
    public bool IsWaitingForWriteSlot => _blockedByOtherWindow || _blockedByFileLock;

    /// <summary>The holder of the lock file blocking this document, or null.</summary>
    public LockHolder? BlockingLockHolder => _lockHolder;

    /// <summary>Write time of the file as this window last read or wrote it.</summary>
    private DateTime _stamp;

    /// <summary>Human readable warning produced while loading the metadata file.</summary>
    public string? LoadWarning => Meta.LoadWarning;

    public event EventHandler? DirtyChanged;

    private DatabaseDocument(string path, Database database, MetaStore meta)
    {
        Path = path;
        Database = database;
        Meta = meta;
        Commands = new CommandStack();
        Index = new DatabaseIndex(database);
        Commands.Changed += OnCommandsChanged;
    }

    public static DatabaseDocument Open(string path)
    {
        if (!File.Exists(path))
            throw new DocumentOpenException($"The file '{path}' does not exist.");

        string text;
        try
        {
            text = AtomicFile.ReadText(path);
        }
        catch (Exception ex)
        {
            throw new DocumentOpenException($"The file '{path}' cannot be read: {ex.Message}", ex);
        }

        Database database;
        try
        {
            database = CdbReader.ParseDatabase(text);
        }
        catch (Exception ex)
        {
            throw new DocumentOpenException($"'{System.IO.Path.GetFileName(path)}' is not a valid PalaceDB file: {ex.Message}", ex);
        }

        var meta = MetaStore.Load(path, database);
        var document = new DatabaseDocument(path, database, meta);

        // A file may be visible in several windows, but only one of them may write.
        if (meta.IsReadOnly)
        {
            document.IsReadOnly = true;
            document.ReadOnlyReason = "the metadata file asks for read-only mode";
        }
        else if (IsFileReadOnly(path))
        {
            document.IsReadOnly = true;
            document.ReadOnlyReason = "the file is read-only on disk";
        }
        else
        {
            document.AcquireWriteAccess();
        }

        document._savedCommand = null;
        document.TouchStamp();
        return document;
    }

    /// <summary>
    /// Opens a database from text produced by a merge (F16). The result is flagged as
    /// unsaved so the user reviews it before the conflict files are removed; saving it
    /// through <see cref="Save"/> writes the merged content and clears the flag.
    /// </summary>
    public static DatabaseDocument OpenMerged(string path, string mergedText)
    {
        Database database;
        try
        {
            database = CdbReader.ParseDatabase(mergedText);
        }
        catch (Exception ex)
        {
            throw new DocumentOpenException(
                $"The merged content for '{System.IO.Path.GetFileName(path)}' is not a valid PalaceDB file: {ex.Message}", ex);
        }

        var meta = MetaStore.Load(path, database);
        var document = new DatabaseDocument(path, database, meta);

        if (meta.IsReadOnly)
        {
            document.IsReadOnly = true;
            document.ReadOnlyReason = "the metadata file asks for read-only mode";
        }
        else if (IsFileReadOnly(path))
        {
            document.IsReadOnly = true;
            document.ReadOnlyReason = "the file is read-only on disk";
        }
        else
        {
            document.AcquireWriteAccess();
        }

        document._savedCommand = null;
        document._pendingMerge = true;
        document.TouchStamp();
        document._lastDirty = document.IsDirty;
        return document;
    }

    public static DatabaseDocument CreateNew(string path)
    {
        var database = new Database();
        var meta = MetaStore.Load(path, database);
        var document = new DatabaseDocument(path, database, meta);
        document.AcquireWriteAccess();
        return document;
    }

    /// <summary>
    /// Creates a database that has no file yet (File ▸ New). The path is a scratch name
    /// inside the application data folder, used only so the metadata has somewhere to
    /// live; the first save must go through <see cref="SaveAs"/> to pick the real file.
    /// </summary>
    public static DatabaseDocument CreateUntitled(string scratchPath)
    {
        var database = new Database();
        var meta = MetaStore.Load(scratchPath, database);
        var document = new DatabaseDocument(scratchPath, database, meta)
        {
            _untitled = true,
            _lastDirty = true,
        };

        // No lock file or process slot for the scratch path: the database has no real
        // file yet, and the first Save As takes the lock on the chosen destination.
        return document;
    }

    /// <summary>
    /// Takes the process write slot and the shared lock file together. Either both are
    /// held (editable) or the document records why it is read-only. When the lock file
    /// belongs to another window of this same user on this machine, the familiar
    /// "another window" wording is used instead of "locked by yourself".
    /// </summary>
    private bool AcquireWriteAccess()
    {
        // Ask the shared lock file first. If it belongs to somebody else there is no
        // reason to touch the local slot at all — releasing a slot that was just taken
        // would announce it and could wake this very document's takeover check again.
        var outcome = DocumentLock.Acquire(Path);
        if (outcome.Holder is { } holder)
        {
            _heldPath = null;
            _fileLock = null;
            _blockedByFileLock = true;
            _blockedByOtherWindow = false;
            _lockHolder = holder;
            IsReadOnly = true;
            ReadOnlyReason = IsSameMachineAndUser(holder)
                ? "it is already open in another window"
                : "locked by " + holder.Display;
            return false;
        }

        if (!outcome.Acquired)
        {
            // The lock file could not be written at all. A lock is advisory: keep editing
            // with the local slot rather than making a writable file read-only for no reason.
            LockWarning = outcome.Error;
            _fileLock = null;
            _lockHolder = null;
            _blockedByFileLock = false;
        }
        else
        {
            LockWarning = null;
            _fileLock = outcome.Lease;
            _lockHolder = null;
            _blockedByFileLock = false;
        }

        if (!OpenFileRegistry.TryAcquire(Path))
        {
            // Another window in this process holds the file. That window normally holds
            // the lock file too, so the branch above catches it; if its lock could not be
            // written, drop the lease we just took rather than leaving a stray lock.
            _fileLock?.Dispose();
            _fileLock = null;
            _heldPath = null;
            _blockedByOtherWindow = true;
            _blockedByFileLock = false;
            _lockHolder = null;
            IsReadOnly = true;
            ReadOnlyReason = "it is already open in another window";
            return false;
        }

        _heldPath = Path;
        _blockedByOtherWindow = false;
        _blockedByFileLock = false;
        _lockHolder = null;
        IsReadOnly = false;
        ReadOnlyReason = null;
        return true;
    }

    private static bool IsSameMachineAndUser(LockHolder holder) =>
        string.Equals(holder.Machine, Environment.MachineName, StringComparison.OrdinalIgnoreCase)
        && string.Equals(holder.User, Environment.UserName, StringComparison.OrdinalIgnoreCase);

    private static bool IsFileReadOnly(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            return attributes.HasFlag(FileAttributes.ReadOnly);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// True when the data differs from the last saved state. Presentation state
    /// (column widths, background colours) is stored in the side-car file and is
    /// written immediately, so it never makes the database itself look unsaved.
    /// </summary>
    public bool IsDirty
    {
        get
        {
            if (_untitled || _pendingMerge)
                return true;

            var top = Commands.UndoHistory.Count > 0 ? Commands.UndoHistory[^1] : null;
            return !ReferenceEquals(top, _savedCommand);
        }
    }

    private bool _lastDirty;

    /// <summary>
    /// True while the loaded content came from a merge and has not been written back
    /// (F16). The host uses it to remove the conflict leftovers after a successful save.
    /// </summary>
    public bool HasPendingMerge => _pendingMerge;

    private void OnCommandsChanged(object? sender, EventArgs e)
    {
        // Structural edits can add, remove or rename rows and columns.
        Index.InvalidateAll();

        // A template definition is derived state: it always describes the columns its
        // tables declare right now. Refreshing here means an undo puts the snapshot back
        // as well, without the schema change having to live in the undo history.
        Meta.RefreshTemplates(Database);

        RaiseDirtyIfChanged();
    }

    private void RaiseDirtyIfChanged()
    {
        var dirty = IsDirty;
        if (dirty == _lastDirty)
            return;
        _lastDirty = dirty;
        DirtyChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Called by the editor after a metadata change so the dirty flag follows.</summary>
    public void NotifyMetaChanged()
    {
        Meta.MarkDirty();
        RaiseDirtyIfChanged();
    }

    /// <summary>
    /// Persists presentation state (widths, colours) immediately. The side-car file is
    /// independent from the database, so this never touches the .cdb file.
    /// </summary>
    public void SaveMeta()
    {
        lock (_gate)
        {
            if (IsReadOnly)
                return;
            Meta.Save();
            RaiseDirtyIfChanged();
        }
    }

    /// <summary>Writes the database and its metadata. Does nothing when read-only.</summary>
    public bool Save()
    {
        lock (_gate)
        {
            if (IsReadOnly)
                return false;

            if (_untitled)
                throw new DocumentOpenException(
                    "A new database has no file yet. Use Save As to choose where it is written.");

            var text = CdbWriter.Write(Database);
            AtomicFile.WriteText(Path, text);
            Meta.Save();

            _pendingMerge = false;
            _savedCommand = Commands.UndoHistory.Count > 0 ? Commands.UndoHistory[^1] : null;
            TouchStamp();
            RaiseDirtyIfChanged();
            return true;
        }
    }

    /// <summary>
    /// Writes the document to another location and switches this document to it.
    /// The metadata file follows the database file.
    /// </summary>
    public void SaveAs(string newPath)
    {
        lock (_gate)
        {
            var moving = !string.Equals(
                OpenFileRegistry.Normalize(newPath), OpenFileRegistry.Normalize(Path),
                StringComparison.OrdinalIgnoreCase);

            // Writing over a file another window is editing would lose its changes.
            if (moving && OpenFileRegistry.IsHeld(newPath))
            {
                throw new DocumentOpenException(
                    $"'{System.IO.Path.GetFileName(newPath)}' is already open in another window. " +
                    "Close that window first.");
            }

            // Take the destination's shared lock before writing anything there. A stale
            // lock is taken over here; a live one refuses the move before the old path is
            // released or the new file is touched.
            DocumentLock? newLock = null;
            string? newLockWarning = null;
            if (moving)
            {
                // The destination folder may not exist yet; AtomicFile would create it
                // later, but the lock file has to be written into it first.
                var targetFolder = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(newPath));
                if (!string.IsNullOrEmpty(targetFolder))
                    Directory.CreateDirectory(targetFolder);

                var outcome = DocumentLock.Acquire(newPath);
                if (outcome.Holder is { } holder)
                {
                    throw new DocumentOpenException(
                        $"'{System.IO.Path.GetFileName(newPath)}' is locked by {holder.Display}. " +
                        "Close that document first.");
                }

                newLock = outcome.Lease;
                newLockWarning = outcome.Error;
            }

            var text = CdbWriter.Write(Database);
            try
            {
                AtomicFile.WriteText(newPath, text);
            }
            catch
            {
                newLock?.Dispose();
                throw;
            }

            // The old path keeps no recovery point once the document has moved on.
            AtomicFile.TryDelete(BackupPath);

            var previous = _heldPath;
            var previousLock = _fileLock;
            Path = newPath;
            Meta.MoveTo(newPath);
            Meta.Save(force: true);

            if (previous is not null)
                OpenFileRegistry.Release(previous);

            _heldPath = OpenFileRegistry.TryAcquire(newPath) ? newPath : null;

            if (moving)
            {
                previousLock?.Dispose();
                _fileLock = newLock;
                LockWarning = newLockWarning;
            }

            _pendingMerge = false;
            _untitled = false;
            _savedCommand = Commands.UndoHistory.Count > 0 ? Commands.UndoHistory[^1] : null;
            IsReadOnly = false;
            ReadOnlyReason = null;
            _blockedByOtherWindow = false;
            _blockedByFileLock = false;
            _lockHolder = null;
            TouchStamp();
            RaiseDirtyIfChanged();
        }
    }

    /// <summary>
    /// Takes the write slot once the window that held it has closed (or the lock file of
    /// another user has gone away), so a document that was opened read-only for that
    /// reason becomes editable instead of staying read-only for the rest of the session.
    ///
    /// Returns false when this document is read-only for another reason (the metadata
    /// asks for it, or the file itself is read-only), or when another editor took the
    /// slot first.
    /// </summary>
    public bool TryTakeOverWriteSlot()
    {
        lock (_gate)
        {
            if (!IsReadOnly || !IsWaitingForWriteSlot)
                return false;

            return AcquireWriteAccess();
        }
    }

    /// <summary>
    /// Refreshes the heartbeat of the lock file held by this document. Returns true when
    /// there is nothing to refresh (read-only, untitled) or the refresh worked; false when
    /// the lock file now belongs to somebody else and this window should warn the user.
    /// </summary>
    public bool RefreshLock()
    {
        lock (_gate)
        {
            if (IsReadOnly || _fileLock is null)
                return true;

            return _fileLock.Refresh();
        }
    }

    /// <summary>Path of the single rolling backup file used for crash recovery.</summary>
    public string BackupPath => Path + BackupSuffix;

    /// <summary>
    /// Records the current write time of the file. Called after opening, saving and
    /// whenever an external change is deliberately ignored.
    /// </summary>
    public void TouchStamp()
    {
        try
        {
            _stamp = File.Exists(Path) ? File.GetLastWriteTimeUtc(Path) : DateTime.MinValue;
        }
        catch
        {
            _stamp = DateTime.MinValue;
        }
    }

    /// <summary>
    /// True when another program wrote the file since this window last read or saved it
    /// (requirement F15). The check is a timestamp comparison, so it is cheap enough to
    /// run on a timer.
    /// </summary>
    public bool HasChangedOnDisk
    {
        get
        {
            try
            {
                // An untitled document has no file, so there is nothing to compare against.
                if (_untitled)
                    return false;

                if (!File.Exists(Path))
                    return true;
                return File.GetLastWriteTimeUtc(Path) != _stamp;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Writes the backup file when the document is dirty. Only one backup file is kept,
    /// as decided in requirement Q1.
    /// </summary>
    public bool WriteBackup()
    {
        // An untitled document has no file to recover into: the backup would sit at a
        // scratch path nothing ever opens. Its first save asks for a real location.
        if (_untitled || !IsDirty || IsReadOnly)
            return false;

        lock (_gate)
        {
            var text = CdbWriter.Write(Database);
            AtomicFile.WriteText(BackupPath, text);
            return true;
        }
    }

    public bool HasBackup => File.Exists(BackupPath);

    public void DeleteBackup() => AtomicFile.TryDelete(BackupPath);

    /// <summary>File name shown in the title bar, or "Untitled" for a new database.</summary>
    public string FileLabel =>
        _untitled ? UntitledName : System.IO.Path.GetFileName(Path);

    /// <summary>Title shown in the window header and the tab.</summary>
    public string Title => FileLabel + (IsDirty ? " *" : string.Empty);

    /// <summary>Display name without the extension.</summary>
    public string DisplayName =>
        _untitled ? UntitledName : System.IO.Path.GetFileNameWithoutExtension(Path);

    public void Dispose()
    {
        Commands.Changed -= OnCommandsChanged;

        // Drop the shared lock file before the process slot, so a window waiting to take
        // over sees both free at once.
        _fileLock?.Dispose();
        _fileLock = null;

        if (_heldPath is { } held)
        {
            _heldPath = null;
            OpenFileRegistry.Release(held);
        }
    }
}
