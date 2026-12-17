using PalaceDB.Core.Commands;
using PalaceDB.Core.Document;
using PalaceDB.Core.Json;
using PalaceDB.Core.Metadata;
using PalaceDB.Core.Model;
using PalaceDB.Core.Storage;
using Xunit;

namespace PalaceDB.Core.Tests;

public class DatabaseDocumentTests : IDisposable
{
    private readonly TempDirectory _temp = TestPaths.NewTempDirectory();

    public void Dispose() => _temp.Dispose();

    private string WriteSample(string name = "Sample.cdb") =>
        _temp.WriteFile(name, Fixtures.SampleJson);

    private static CdbObject FirstRow(DatabaseDocument doc) => Fixtures.Items(doc.Database).Lines[0];

    [Fact]
    public void OpenLoadsTheDatabaseAndItsMetadata()
    {
        var path = WriteSample();
        using var doc = DatabaseDocument.Open(path);

        Assert.Equal("Sample.cdb", doc.Title);
        Assert.Equal("Sample", doc.DisplayName);
        Assert.Equal(2, doc.Database.Sheets.Count);
        Assert.NotNull(doc.Meta);
        Assert.False(doc.IsDirty);
        Assert.False(doc.IsReadOnly);
    }

    [Fact]
    public void OpenFailsWithAClearMessageForAMissingFile()
    {
        var ex = Assert.Throws<DocumentOpenException>(() => DatabaseDocument.Open(_temp.At("nope.cdb")));
        Assert.Contains("does not exist", ex.Message);
    }

    [Fact]
    public void OpenFailsWithAClearMessageForBrokenJson()
    {
        var path = _temp.WriteFile("broken.cdb", "{ not json");
        var ex = Assert.Throws<DocumentOpenException>(() => DatabaseDocument.Open(path));
        Assert.Contains("not a valid PalaceDB file", ex.Message);
    }

    [Fact]
    public void EditingMarksTheDocumentDirty()
    {
        var path = WriteSample();
        using var doc = DatabaseDocument.Open(path);

        doc.Commands.Execute(new CellEditCommand(FirstRow(doc), "name", CdbValue.Of("Changed")));

        Assert.True(doc.IsDirty);
        Assert.EndsWith("Sample.cdb *", doc.Title);
    }

    [Fact]
    public void SavingClearsTheDirtyFlag()
    {
        var path = WriteSample();
        using var doc = DatabaseDocument.Open(path);

        doc.Commands.Execute(new CellEditCommand(FirstRow(doc), "name", CdbValue.Of("Changed")));
        Assert.True(doc.Save());

        Assert.False(doc.IsDirty);
        Assert.Equal("Sample.cdb", doc.Title);
    }

    [Fact]
    public void UndoingBackToTheSavedPointMarksTheDocumentClean()
    {
        var path = WriteSample();
        using var doc = DatabaseDocument.Open(path);

        doc.Commands.Execute(new CellEditCommand(FirstRow(doc), "name", CdbValue.Of("Changed")));
        doc.Commands.Undo();

        Assert.False(doc.IsDirty);
    }

    [Fact]
    public void SaveWritesTheEditToDisk()
    {
        var path = WriteSample();
        using (var doc = DatabaseDocument.Open(path))
        {
            doc.Commands.Execute(new CellEditCommand(FirstRow(doc), "name", CdbValue.Of("Changed")));
            doc.Save();
        }

        var reloaded = CdbReader.ParseDatabase(AtomicFile.ReadText(path));
        Assert.Equal("Changed", Fixtures.Items(reloaded).Lines[0].GetString("name"));
    }

    [Fact]
    public void SaveKeepsTheFileFormatStable()
    {
        var path = WriteSample();
        using (var doc = DatabaseDocument.Open(path))
            doc.Save();

        Assert.Equal(Fixtures.SampleJson, AtomicFile.ReadText(path));
    }

    [Fact]
    public void MetadataChangesArePersistedWithoutMarkingTheDataDirty()
    {
        var path = WriteSample();
        using var doc = DatabaseDocument.Open(path);

        doc.Meta.SetColumnWidth("Items", "name", 200);
        doc.NotifyMetaChanged();
        doc.SaveMeta();

        // Presentation state lives in the side-car, so the database is still clean.
        Assert.False(doc.IsDirty);
        Assert.True(File.Exists(MetaStore.PathFor(path)));

        var reloaded = MetaStore.Load(path, CdbReader.ParseDatabase(AtomicFile.ReadText(path)));
        Assert.Equal(200, reloaded.GetColumnWidth("Items", "name"));

        // The .cdb itself was not rewritten.
        Assert.Equal(Fixtures.SampleJson, AtomicFile.ReadText(path));
    }

    [Fact]
    public void DirtyChangedFiresOnlyOnTransitions()
    {
        var path = WriteSample();
        using var doc = DatabaseDocument.Open(path);

        var events = 0;
        doc.DirtyChanged += (_, _) => events++;

        doc.Commands.Execute(new CellEditCommand(FirstRow(doc), "name", CdbValue.Of("a")));
        doc.Commands.Execute(new CellEditCommand(FirstRow(doc), "name", CdbValue.Of("b")));
        doc.Save();

        Assert.Equal(2, events);
    }

    [Fact]
    public void SaveAsMovesTheDocumentAndItsMetadata()
    {
        var path = WriteSample();
        using var doc = DatabaseDocument.Open(path);

        doc.Meta.SetColumnWidth("Items", "name", 210);
        doc.NotifyMetaChanged();

        var target = _temp.At("Copy.cdb");
        doc.SaveAs(target);

        Assert.Equal(target, doc.Path);
        Assert.True(File.Exists(target));
        Assert.True(File.Exists(MetaStore.PathFor(target)));
        Assert.Equal(210, MetaStore.Load(target, CdbReader.ParseDatabase(AtomicFile.ReadText(target)))
            .GetColumnWidth("Items", "name"));
    }

    [Fact]
    public void ReadOnlyFileIsNeverOverwritten()
    {
        var path = WriteSample();
        var attributes = File.GetAttributes(path);
        File.SetAttributes(path, attributes | FileAttributes.ReadOnly);

        try
        {
            using var doc = DatabaseDocument.Open(path);
            Assert.True(doc.IsReadOnly);

            doc.Commands.Execute(new CellEditCommand(FirstRow(doc), "name", CdbValue.Of("Changed")));
            Assert.False(doc.Save());
        }
        finally
        {
            File.SetAttributes(path, attributes);
        }
    }

    [Fact]
    public void BackupIsOnlyWrittenWhenDirty()
    {
        var path = WriteSample();
        using var doc = DatabaseDocument.Open(path);

        Assert.False(doc.WriteBackup());
        Assert.False(doc.HasBackup);

        doc.Commands.Execute(new CellEditCommand(FirstRow(doc), "name", CdbValue.Of("Changed")));
        Assert.True(doc.WriteBackup());
        Assert.True(doc.HasBackup);
    }

    [Fact]
    public void BackupContainsTheUnsavedState()
    {
        var path = WriteSample();
        using var doc = DatabaseDocument.Open(path);

        doc.Commands.Execute(new CellEditCommand(FirstRow(doc), "name", CdbValue.Of("Unsaved")));
        doc.WriteBackup();

        var backup = CdbReader.ParseDatabase(AtomicFile.ReadText(doc.BackupPath));
        Assert.Equal("Unsaved", Fixtures.Items(backup).Lines[0].GetString("name"));

        // The original file must still hold the saved state.
        var original = CdbReader.ParseDatabase(AtomicFile.ReadText(path));
        Assert.Equal("Sword", Fixtures.Items(original).Lines[0].GetString("name"));
    }

    [Fact]
    public void OnlyOneBackupFileExists()
    {
        var path = WriteSample();
        using var doc = DatabaseDocument.Open(path);

        doc.Commands.Execute(new CellEditCommand(FirstRow(doc), "name", CdbValue.Of("one")));
        doc.WriteBackup();
        doc.Commands.Execute(new CellEditCommand(FirstRow(doc), "name", CdbValue.Of("two")));
        doc.WriteBackup();

        var files = Directory.GetFiles(_temp.Path, "*" + DatabaseDocument.BackupSuffix);
        Assert.Single(files);

        var backup = CdbReader.ParseDatabase(AtomicFile.ReadText(files[0]));
        Assert.Equal("two", Fixtures.Items(backup).Lines[0].GetString("name"));
    }

    [Fact]
    public void DeleteBackupRemovesTheFile()
    {
        var path = WriteSample();
        using var doc = DatabaseDocument.Open(path);
        doc.Commands.Execute(new CellEditCommand(FirstRow(doc), "name", CdbValue.Of("x")));
        doc.WriteBackup();

        doc.DeleteBackup();
        Assert.False(doc.HasBackup);
    }

    [Fact]
    public void SavingDeletesNoBackupAutomatically()
    {
        // The backup is only removed after the user confirms a successful save.
        var path = WriteSample();
        using var doc = DatabaseDocument.Open(path);
        doc.Commands.Execute(new CellEditCommand(FirstRow(doc), "name", CdbValue.Of("x")));
        doc.WriteBackup();
        doc.Save();

        Assert.True(doc.HasBackup);
        doc.DeleteBackup();
        Assert.False(doc.HasBackup);
    }

    [Fact]
    public void NewDocumentStartsEmptyAndClean()
    {
        var path = _temp.At("New.cdb");
        using var doc = DatabaseDocument.CreateNew(path);

        Assert.Empty(doc.Database.Sheets);
        Assert.False(doc.IsDirty);
        Assert.Equal("New.cdb", doc.Title);
    }

    [Fact]
    public void CorruptedMetadataProducesAWarningButOpensTheDocument()
    {
        var path = WriteSample();
        File.WriteAllText(MetaStore.PathFor(path), "garbage");

        using var doc = DatabaseDocument.Open(path);
        Assert.NotNull(doc.LoadWarning);
        Assert.Equal(2, doc.Database.Sheets.Count);
    }

    // ------------------------------------------------------------ multi-window

    [Fact]
    public void TheSecondWindowOpensTheSameFileReadOnly()
    {
        var path = WriteSample();

        using var first = DatabaseDocument.Open(path);
        using var second = DatabaseDocument.Open(path);

        Assert.False(first.IsReadOnly);
        Assert.Null(first.ReadOnlyReason);

        Assert.True(second.IsReadOnly);
        Assert.Contains("already open", second.ReadOnlyReason);
        Assert.False(second.Save());
    }

    [Fact]
    public void ClosingTheFirstWindowLetsTheNextOneEdit()
    {
        var path = WriteSample();

        using (var first = DatabaseDocument.Open(path))
        {
            Assert.False(first.IsReadOnly);
        }

        using var second = DatabaseDocument.Open(path);
        Assert.False(second.IsReadOnly);
    }

    [Fact]
    public void AReadOnlyWindowTakesTheWriteSlotOverWhenTheOtherWindowCloses()
    {
        var path = WriteSample();

        var first = DatabaseDocument.Open(path);
        using var second = DatabaseDocument.Open(path);
        Assert.True(second.IsReadOnly);

        // The window that held the file goes away without the second one being reopened.
        first.Dispose();

        Assert.True(second.TryTakeOverWriteSlot());
        Assert.False(second.IsReadOnly);
        Assert.Null(second.ReadOnlyReason);
        Assert.True(second.Save());
    }

    [Fact]
    public void AWindowReadOnlyForAnotherReasonDoesNotTakeTheSlotOver()
    {
        var path = WriteSample();
        // Metadata written by a newer version is never overwritten, which makes the
        // document read-only for a reason that closing another window cannot cure.
        File.WriteAllText(MetaStore.PathFor(path), """{"metaVersion": 99}""");

        using var doc = DatabaseDocument.Open(path);
        Assert.True(doc.IsReadOnly);
        Assert.Contains("metadata", doc.ReadOnlyReason);

        Assert.False(doc.TryTakeOverWriteSlot());
        Assert.True(doc.IsReadOnly);
    }

    [Fact]
    public void TakingTheSlotOverFailsWhenAnotherWindowGotThereFirst()
    {
        var path = WriteSample();

        var first = DatabaseDocument.Open(path);
        using var second = DatabaseDocument.Open(path);
        first.Dispose();

        // A third window opens the file before the read-only one reacts.
        using var third = DatabaseDocument.Open(path);
        Assert.False(third.IsReadOnly);

        Assert.False(second.TryTakeOverWriteSlot());
        Assert.True(second.IsReadOnly);
    }

    [Fact]
    public void SaveAsMovesTheWriteSlotToTheNewPath()
    {
        var path = WriteSample();
        var target = _temp.At("Copy.cdb");

        using (var doc = DatabaseDocument.Open(path))
        {
            doc.SaveAs(target);
            Assert.False(doc.IsReadOnly);
            Assert.True(OpenFileRegistry.IsHeld(target));
            Assert.False(OpenFileRegistry.IsHeld(path));
        }

        // The original path is free again, the copy is free once the document closes.
        Assert.False(OpenFileRegistry.IsHeld(target));

        using var original = DatabaseDocument.Open(path);
        Assert.False(original.IsReadOnly);
    }

    [Fact]
    public void SaveAsRefusesAPathAnotherWindowIsEditing()
    {
        var path = WriteSample();
        var busy = _temp.WriteFile("Busy.cdb", Fixtures.SampleJson);

        using var other = DatabaseDocument.Open(busy);
        using var doc = DatabaseDocument.Open(path);

        var ex = Assert.Throws<DocumentOpenException>(() => doc.SaveAs(busy));
        Assert.Contains("already open", ex.Message);
    }

    // ---------------------------------------------------------------- merged content (F16)

    [Fact]
    public void AMergedDocumentStartsDirtyWithoutEdits()
    {
        var path = WriteSample();
        var merged = CdbWriter.Write(CdbReader.Parse(Fixtures.SampleJson));

        using var doc = DatabaseDocument.OpenMerged(path, merged);

        Assert.True(doc.IsDirty);
        Assert.True(doc.HasPendingMerge);
        Assert.EndsWith("Sample.cdb *", doc.Title);
        Assert.Empty(doc.Commands.UndoHistory);
    }

    [Fact]
    public void SavingAMergedDocumentClearsThePendingFlag()
    {
        var path = WriteSample();
        var merged = CdbWriter.Write(CdbReader.Parse(Fixtures.SampleJson));

        using var doc = DatabaseDocument.OpenMerged(path, merged);
        Assert.True(doc.Save());

        Assert.False(doc.IsDirty);
        Assert.False(doc.HasPendingMerge);
        Assert.Equal("Sample.cdb", doc.Title);
    }

    [Fact]
    public void AMergedDocumentRefusesBrokenContent()
    {
        var path = WriteSample();

        var ex = Assert.Throws<DocumentOpenException>(
            () => DatabaseDocument.OpenMerged(path, "{ not json"));

        Assert.Contains("not a valid PalaceDB file", ex.Message);
    }

    [Fact]
    public void AMergedDocumentKeepsTheMetadataOfTheOriginalFile()
    {
        var path = WriteSample();
        var merged = CdbWriter.Write(CdbReader.Parse(Fixtures.SampleJson));

        using var doc = DatabaseDocument.OpenMerged(path, merged);

        Assert.NotNull(doc.Meta);
        Assert.Equal(path, doc.Path);
    }

    // ------------------------------------------------------------ new database (F01)

    [Fact]
    public void AnUntitledDocumentIsEmptyAndLooksUnsaved()
    {
        using var doc = DatabaseDocument.CreateUntitled(_temp.At("scratch-1.cdb"));

        Assert.True(doc.IsUntitled);
        Assert.Empty(doc.Database.Sheets);
        Assert.True(doc.IsDirty);
        Assert.Equal("Untitled *", doc.Title);
        Assert.Equal("Untitled", doc.DisplayName);
    }

    [Fact]
    public void AnUntitledDocumentRefusesAPlainSave()
    {
        using var doc = DatabaseDocument.CreateUntitled(_temp.At("scratch-2.cdb"));

        var ex = Assert.Throws<DocumentOpenException>(() => doc.Save());
        Assert.Contains("Save As", ex.Message);
        Assert.False(File.Exists(doc.Path));
    }

    [Fact]
    public void SavingAnUntitledDocumentUnderANewNameMakesItAnOrdinaryFile()
    {
        var target = _temp.At("Real.cdb");
        using var doc = DatabaseDocument.CreateUntitled(_temp.At("scratch-3.cdb"));

        doc.SaveAs(target);

        Assert.False(doc.IsUntitled);
        Assert.Equal(target, doc.Path);
        Assert.Equal("Real.cdb", doc.Title);
        Assert.False(doc.IsDirty);
        Assert.True(File.Exists(target));
    }

    [Fact]
    public void AnUntitledDocumentWritesNoBackup()
    {
        using var doc = DatabaseDocument.CreateUntitled(_temp.At("scratch-4.cdb"));

        // Dirty, yet there is no file to recover into, so no scratch backup appears.
        Assert.False(doc.WriteBackup());
        Assert.False(doc.HasBackup);
    }

    [Fact]
    public void AnUntitledDocumentNeverReportsAnExternalChange()
    {
        using var doc = DatabaseDocument.CreateUntitled(_temp.At("scratch-5.cdb"));

        Assert.False(doc.HasChangedOnDisk);
    }

    // ------------------------------------------------------------ shared lock (OneDrive)

    [Fact]
    public void OpeningADocumentCreatesTheSharedLockAndClosingRemovesIt()
    {
        var path = WriteSample();

        using (var doc = DatabaseDocument.Open(path))
        {
            Assert.False(doc.IsReadOnly);
            Assert.True(File.Exists(DocumentLock.PathFor(path)));
            var holder = DocumentLock.ReadHolder(path);
            Assert.NotNull(holder);
            Assert.Equal(Environment.UserName, holder!.User);
            Assert.Equal(Environment.MachineName, holder.Machine);
        }

        Assert.False(File.Exists(DocumentLock.PathFor(path)));
    }

    private static LockOptions OtherUserOptions(string account = @"CORP\bob", DateTime? nowUtc = null) => new()
    {
        Account = account,
        User = "bob",
        Machine = "BOB-PC",
        ProcessId = 4242,
        NowUtc = nowUtc,
    };

    /// <summary>An unsaved backup next to the file is what makes another user's lock blocking.</summary>
    private static void WriteBackupFor(string path) =>
        File.WriteAllText(DocumentLock.BackupPathFor(path), "unsaved");

    [Fact]
    public void AFileLockedByAnotherUserOpensReadOnlyAndKeepsTheirLock()
    {
        var path = WriteSample();
        WriteBackupFor(path);
        using var other = DocumentLock.Acquire(path, OtherUserOptions()).Lease!;

        using (var doc = DatabaseDocument.Open(path))
        {
            Assert.True(doc.IsReadOnly);
            Assert.Contains("locked by bob (BOB-PC)", doc.ReadOnlyReason);
            Assert.True(doc.IsBlockedByFileLock);
            Assert.True(doc.IsWaitingForWriteSlot);
            Assert.Equal("bob", doc.BlockingLockHolder!.User);
            Assert.False(doc.Save());
            Assert.False(doc.TryTakeOverWriteSlot());
        }

        // Closing the read-only document must not delete the holder's lock file or backup.
        Assert.True(File.Exists(DocumentLock.PathFor(path)));
        Assert.Equal("bob", DocumentLock.ReadHolder(path)!.User);
        Assert.True(File.Exists(DocumentLock.BackupPathFor(path)));
    }

    [Fact]
    public void ALiveLockWithoutABackupStillBlocksAnotherUser()
    {
        var path = WriteSample();
        using var other = DocumentLock.Acquire(path, OtherUserOptions()).Lease!;

        using (var doc = DatabaseDocument.Open(path))
        {
            Assert.True(doc.IsReadOnly);
            Assert.Contains("locked by bob (BOB-PC)", doc.ReadOnlyReason);
            Assert.True(doc.IsBlockedByFileLock);
            Assert.Equal("bob", doc.BlockingLockHolder!.User);
        }

        Assert.Equal("bob", DocumentLock.ReadHolder(path)!.User);
    }

    [Fact]
    public void ACrashedLockWithoutABackupIsTakenOver()
    {
        var path = WriteSample();
        var other = DocumentLock.Acquire(
            path, OtherUserOptions(nowUtc: DateTime.UtcNow - TimeSpan.FromMinutes(45))).Lease!;

        using (var doc = DatabaseDocument.Open(path))
        {
            Assert.False(doc.IsReadOnly);
            Assert.Null(doc.ReadOnlyReason);
            Assert.False(doc.IsBlockedByFileLock);
            Assert.Equal(Environment.UserName, DocumentLock.ReadHolder(path)!.User);
            Assert.NotEqual(other.Holder.Owner, DocumentLock.ReadHolder(path)!.Owner);

            // The crashed owner's old lease cannot delete the new lock.
            other.Dispose();
            Assert.True(File.Exists(DocumentLock.PathFor(path)));
            Assert.Equal(Environment.UserName, DocumentLock.ReadHolder(path)!.User);
        }
    }

    [Fact]
    public void ALockedDocumentTakesOverWhenTheOtherUsersLockIsReleased()
    {
        var path = WriteSample();
        WriteBackupFor(path);
        var other = DocumentLock.Acquire(path, OtherUserOptions()).Lease!;

        using var doc = DatabaseDocument.Open(path);
        Assert.True(doc.IsReadOnly);

        other.Dispose();

        Assert.True(doc.TryTakeOverWriteSlot());
        Assert.False(doc.IsReadOnly);
        Assert.Null(doc.ReadOnlyReason);
        Assert.False(doc.IsBlockedByFileLock);
        Assert.Equal(Environment.UserName, DocumentLock.ReadHolder(path)!.User);
        Assert.True(doc.Save());
    }

    [Fact]
    public void AnOldHeartbeatStillBlocksAnotherUser()
    {
        var path = WriteSample();
        WriteBackupFor(path);
        using var other = DocumentLock.Acquire(path, new LockOptions
        {
            Account = @"CORP\bob",
            User = "bob",
            Machine = "BOB-PC",
            ProcessId = 4242,
            NowUtc = DateTime.UtcNow - TimeSpan.FromDays(30),
        }).Lease!;

        using var doc = DatabaseDocument.Open(path);

        // The lock never expires on a timer: another account stays read-only.
        Assert.True(doc.IsReadOnly);
        Assert.Contains("locked by bob (BOB-PC)", doc.ReadOnlyReason);
        Assert.Equal("bob", DocumentLock.ReadHolder(path)!.User);
    }

    [Fact]
    public void TheSameAccountTakesItsOwnLockOverAfterACrash()
    {
        var path = WriteSample();
        WriteBackupFor(path);
        var crashed = DocumentLock.Acquire(path, new LockOptions
        {
            User = "bob",
            Machine = "BOB-PC",
            ProcessId = 4242,
            NowUtc = DateTime.UtcNow - TimeSpan.FromDays(30),
        }).Lease!;

        using (var doc = DatabaseDocument.Open(path))
        {
            Assert.False(doc.IsReadOnly);
            Assert.Null(doc.ReadOnlyReason);
            Assert.False(doc.IsBlockedByFileLock);
            Assert.NotEqual(crashed.Holder.Owner, DocumentLock.ReadHolder(path)!.Owner);

            // Disposing the dead lease afterwards must not remove the new owner's lock.
            crashed.Dispose();
            Assert.True(File.Exists(DocumentLock.PathFor(path)));
            Assert.Equal(Environment.UserName, DocumentLock.ReadHolder(path)!.User);
        }
    }

    [Fact]
    public void AnUnreadableLockBlocksAnotherUserToo()
    {
        var path = WriteSample();
        WriteBackupFor(path);
        File.WriteAllText(DocumentLock.PathFor(path), "{ not json");

        using var doc = DatabaseDocument.Open(path);

        Assert.True(doc.IsReadOnly);
        Assert.Contains("locked by another user", doc.ReadOnlyReason);
        Assert.Equal("{ not json", File.ReadAllText(DocumentLock.PathFor(path)));
    }

    [Fact]
    public void AnOldUnreadableLockWithoutABackupIsTakenOver()
    {
        var path = WriteSample();
        File.WriteAllText(DocumentLock.PathFor(path), "{ not json");
        File.SetLastWriteTimeUtc(DocumentLock.PathFor(path), DateTime.UtcNow - TimeSpan.FromMinutes(45));

        using var doc = DatabaseDocument.Open(path);

        Assert.False(doc.IsReadOnly);
        Assert.Equal(Environment.UserName, DocumentLock.ReadHolder(path)!.User);
    }

    [Fact]
    public void SaveAsMovesTheSharedLockToTheNewPath()
    {
        var path = WriteSample();
        var target = _temp.At("Copy.cdb");

        using (var doc = DatabaseDocument.Open(path))
        {
            Assert.True(File.Exists(DocumentLock.PathFor(path)));

            doc.SaveAs(target);

            Assert.False(File.Exists(DocumentLock.PathFor(path)));
            Assert.True(File.Exists(DocumentLock.PathFor(target)));
            Assert.Equal(Environment.UserName, DocumentLock.ReadHolder(target)!.User);
        }

        Assert.False(File.Exists(DocumentLock.PathFor(target)));
    }

    [Fact]
    public void SaveAsRefusesADestinationLockedByAnotherUser()
    {
        var path = WriteSample();
        var busy = WriteSample("Busy.cdb");
        WriteBackupFor(busy);
        using var other = DocumentLock.Acquire(busy, OtherUserOptions()).Lease!;

        using var doc = DatabaseDocument.Open(path);
        var ex = Assert.Throws<DocumentOpenException>(() => doc.SaveAs(busy));

        Assert.Contains("locked by bob (BOB-PC)", ex.Message);
        Assert.Equal(path, doc.Path);
        Assert.False(doc.IsReadOnly);
        Assert.Equal("bob", DocumentLock.ReadHolder(busy)!.User);
        Assert.True(File.Exists(DocumentLock.PathFor(path)));
    }

    [Fact]
    public void AnUntitledDocumentDoesNotCreateAScratchLock()
    {
        var scratch = _temp.At("scratch-lock.cdb");

        using var doc = DatabaseDocument.CreateUntitled(scratch);

        Assert.False(File.Exists(DocumentLock.PathFor(scratch)));
    }
}
