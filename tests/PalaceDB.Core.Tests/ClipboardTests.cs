using PalaceDB.Core.Commands;
using PalaceDB.Core.Editing;
using PalaceDB.Core.Model;
using Xunit;

namespace PalaceDB.Core.Tests;

public class ClipboardTests
{
    private static (Database Db, SheetData Sheet) Setup()
    {
        var db = Fixtures.Sample();
        return (db, Fixtures.Items(db));
    }

    [Fact]
    public void SerializeThenDeserializeRoundTrips()
    {
        var (db, sheet) = Setup();
        var text = ClipboardService.Serialize(sheet, new[] { 0, 1 }, new[] { "id", "name", "cost" }, includeIdColumn: true);

        var payload = ClipboardService.Deserialize(text);
        Assert.NotNull(payload);
        Assert.Equal("Items", payload!.Sheet);
        Assert.Equal(new[] { "id", "name", "cost" }, payload.Columns);
        Assert.Equal(2, payload.Rows.Count);
        Assert.Equal("sword", ((CdbValue.Str)payload.Rows[0][0]).Value);
        Assert.Equal(10d, ((CdbValue.Number)payload.Rows[0][2]).Value);
    }

    [Fact]
    public void IdentifierColumnIsSkippedWhenRequested()
    {
        var (db, sheet) = Setup();
        var text = ClipboardService.Serialize(sheet, new[] { 0 }, new[] { "id", "name" }, includeIdColumn: false);

        var payload = ClipboardService.Deserialize(text)!;
        Assert.Equal(new[] { "name" }, payload.Columns);
    }

    [Fact]
    public void NestedValuesSurvive()
    {
        const string json = """
{
	"sheets": [
		{
			"name": "T",
			"columns": [
				{
					"typeStr": "16",
					"name": "data"
				}
			],
			"lines": [
				{
					"data": {
						"a": [
							1,
							2
						]
					}
				}
			]
		}
	],
	"customTypes": []
}
""";
        var db = PalaceDB.Core.Json.CdbReader.ParseDatabase(json);
        var sheet = db.GetSheet("T")!;

        var text = ClipboardService.Serialize(sheet, new[] { 0 }, new[] { "data" }, true);
        var payload = ClipboardService.Deserialize(text)!;

        var value = Assert.IsType<CdbValue.Obj>(payload.Rows[0][0]);
        var list = Assert.IsType<CdbValue.Arr>(value.Value.Get("a"));
        Assert.Equal(2, list.Items.Count);
    }

    [Fact]
    public void DeserializeRejectsForeignText()
    {
        Assert.Null(ClipboardService.Deserialize("hello"));
        Assert.Null(ClipboardService.Deserialize(""));
        Assert.Null(ClipboardService.Deserialize(null));
        Assert.Null(ClipboardService.Deserialize("""{"kind":"other"}"""));
    }

    [Fact]
    public void DeserializeRejectsBrokenJson()
    {
        Assert.Null(ClipboardService.Deserialize("{ not json"));
    }

    [Fact]
    public void OverwriteWritesTheIdentifierWhenTheBlockCarriesIt()
    {
        var (db, sheet) = Setup();
        var text = ClipboardService.Serialize(sheet, new[] { 0 }, new[] { "id", "name", "cost" }, true);
        var payload = ClipboardService.Deserialize(text)!;

        var stack = new CommandStack();
        var command = PasteService.BuildOverwrite(sheet, 1, 0, payload);
        Assert.NotNull(command);
        stack.Execute(command!);

        // Copying the identifier column and pasting it back replaces the keys, which is
        // how a column of ids is pasted in.
        Assert.Equal("sword", sheet.Lines[1].GetString("id"));
        Assert.Equal("Sword", sheet.Lines[1].GetString("name"));
        Assert.Equal(10d, ((CdbValue.Number)sheet.Lines[1].Get("cost")!).Value);
    }

    [Fact]
    public void OverwriteWithoutTheIdentifierLeavesItAlone()
    {
        var (db, sheet) = Setup();
        var text = ClipboardService.Serialize(sheet, new[] { 0 }, new[] { "name", "cost" }, true);
        var payload = ClipboardService.Deserialize(text)!;

        var stack = new CommandStack();
        stack.Execute(PasteService.BuildOverwrite(sheet, 1, 1, payload)!);

        // Row 1 is "shield"; a block without identifiers must not touch its key.
        Assert.Equal("shield", sheet.Lines[1].GetString("id"));
        Assert.Equal("Sword", sheet.Lines[1].GetString("name"));
    }

    [Fact]
    public void OverwriteIsUndoable()
    {
        var (db, sheet) = Setup();
        var text = ClipboardService.Serialize(sheet, new[] { 0 }, new[] { "name" }, true);
        var payload = ClipboardService.Deserialize(text)!;

        var stack = new CommandStack();
        stack.Execute(PasteService.BuildOverwrite(sheet, 1, 1, payload)!);
        Assert.Equal("Sword", sheet.Lines[1].GetString("name"));

        stack.Undo();
        Assert.Equal("Shield", sheet.Lines[1].GetString("name"));
    }

    [Fact]
    public void OverwriteClipsAtTheEndOfTheSheet()
    {
        var (db, sheet) = Setup();
        var text = ClipboardService.Serialize(sheet, new[] { 0, 1, 2 }, new[] { "name" }, true);
        var payload = ClipboardService.Deserialize(text)!;

        var stack = new CommandStack();
        var command = PasteService.BuildOverwrite(sheet, 2, 1, payload);
        stack.Execute(command!);

        Assert.Equal(3, sheet.Lines.Count);
        Assert.Equal("Sword", sheet.Lines[2].GetString("name"));
    }

    [Fact]
    public void PasteLandsInTheColumnUnderTheCursor()
    {
        var (db, sheet) = Setup();
        // A copied column belongs where the cursor is, not where it came from: matching
        // by column name would write the numbers back into "cost" and leave "name" empty.
        var text = ClipboardService.Serialize(sheet, new[] { 0 }, new[] { "cost" }, true);
        var payload = ClipboardService.Deserialize(text)!;

        var stack = new CommandStack();
        stack.Execute(PasteService.BuildOverwrite(sheet, 1, 1, payload)!);

        // The number is converted through the text its own column shows.
        Assert.Equal("10", sheet.Lines[1].GetString("name"));
        Assert.Equal(5d, ((CdbValue.Number)sheet.Lines[1].Get("cost")!).Value);
    }

    [Fact]
    public void InsertCreatesNewRowsAboveTheCursor()
    {
        var (db, sheet) = Setup();
        var text = ClipboardService.Serialize(sheet, new[] { 0 }, new[] { "id", "name" }, true);
        var payload = ClipboardService.Deserialize(text)!;

        var stack = new CommandStack();
        stack.Execute(PasteService.BuildInsert(sheet, 1, payload, db)!);

        Assert.Equal(4, sheet.Lines.Count);
        Assert.Equal("Sword", sheet.Lines[1].GetString("name"));
        // The copied identifier already existed, so a suffix was appended.
        Assert.Equal("sword_2", sheet.Lines[1].GetString("id"));
    }

    [Fact]
    public void InsertOmitsBlankOptionalFlagsAndKeepsExplicitMasks()
    {
        var (db, sheet) = Setup();
        sheet.GetColumn("tags")!.Optional = true;
        sheet.Lines[0].Remove("tags");
        var text = ClipboardService.Serialize(sheet, new[] { 0, 1, 2 }, new[] { "tags" }, true);
        var payload = ClipboardService.Deserialize(text)!;

        var command = PasteService.BuildInsert(sheet, 0, payload, db);
        Assert.NotNull(command);
        command!.Execute();

        Assert.False(sheet.Lines[0].ContainsKey("tags"));
        Assert.Equal(0, sheet.Lines[1].GetInt("tags"));
        Assert.Equal(2, sheet.Lines[2].GetInt("tags"));
    }

    [Fact]
    public void InsertIsUndoable()
    {
        var (db, sheet) = Setup();
        var text = ClipboardService.Serialize(sheet, new[] { 0 }, new[] { "id", "name" }, true);
        var payload = ClipboardService.Deserialize(text)!;

        var stack = new CommandStack();
        stack.Execute(PasteService.BuildInsert(sheet, 1, payload, db)!);
        Assert.Equal(4, sheet.Lines.Count);

        stack.Undo();
        Assert.Equal(3, sheet.Lines.Count);
        Assert.Equal("shield", sheet.Lines[1].GetString("id"));
    }

    [Fact]
    public void InsertGeneratesIdentifiersWhenThePayloadHasNone()
    {
        var (db, sheet) = Setup();
        var text = ClipboardService.Serialize(sheet, new[] { 1 }, new[] { "name" }, true);
        var payload = ClipboardService.Deserialize(text)!;

        var stack = new CommandStack();
        stack.Execute(PasteService.BuildInsert(sheet, 0, payload, db)!);

        Assert.Equal(4, sheet.Lines.Count);
        var id = sheet.Lines[0].GetString("id");
        Assert.Equal("row1", id);
        Assert.NotEqual("sword", id);
        Assert.NotEqual("shield", id);
    }

    [Fact]
    public void InsertFillsRequiredColumnsWithDefaults()
    {
        var (db, sheet) = Setup();
        var text = ClipboardService.Serialize(sheet, new[] { 1 }, new[] { "name" }, true);
        var payload = ClipboardService.Deserialize(text)!;

        var stack = new CommandStack();
        stack.Execute(PasteService.BuildInsert(sheet, 0, payload, db)!);

        var row = sheet.Lines[0];
        Assert.True(row.ContainsKey("cost"));
        Assert.True(row.ContainsKey("enabled"));
    }

    [Fact]
    public void MakeUniqueAppendsIncreasingSuffixes()
    {
        var existing = new HashSet<string> { "a", "a_2" };
        Assert.Equal("a_3", PasteService.MakeUnique("a", existing));
        Assert.Equal("b", PasteService.MakeUnique("b", existing));
    }

    [Fact]
    public void MakeUniqueKeepsNumericIdsNumeric()
    {
        // "123_2" would not be a valid id any more, so the suffix has to be digits too.
        var existing = new HashSet<string> { "123", "1232" };
        Assert.Equal("1233", PasteService.MakeUnique("123", existing));

        var leadingZeros = new HashSet<string> { "007" };
        Assert.Equal("0072", PasteService.MakeUnique("007", leadingZeros));
    }

    [Fact]
    public void AValueFromAnotherSheetIsConvertedByItsOwnText()
    {
        var (db, sheet) = Setup();
        var payload = new ClipboardPayload
        {
            Sheet = "Other",
            Columns = new List<string> { "cost" },
            Rows = new List<List<CdbValue>> { new() { CdbValue.Of(42) } },
        };

        var command = PasteService.BuildOverwrite(sheet, 0, 1, payload, out var skipped);
        command!.Execute();

        Assert.Equal(0, skipped);
        Assert.Equal("42", sheet.Lines[0].GetString("name"));
    }

    [Fact]
    public void AValueThatDoesNotFitTheTargetColumnIsSkipped()
    {
        var (db, sheet) = Setup();
        var text = ClipboardService.Serialize(sheet, new[] { 0 }, new[] { "name" }, true);
        var payload = ClipboardService.Deserialize(text)!;

        // "Sword" is not a number, so nothing is written into the integer column.
        var command = PasteService.BuildOverwrite(sheet, 0, 2, payload, out var skipped);

        Assert.Null(command);
        Assert.Equal(1, skipped);
    }
}
