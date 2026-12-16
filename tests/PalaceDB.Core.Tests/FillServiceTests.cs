using PalaceDB.Core.Editing;
using PalaceDB.Core.Json;
using PalaceDB.Core.Model;
using Xunit;

namespace PalaceDB.Core.Tests;

public class FillServiceTests
{
    private const string Data = """
{
	"sheets": [
		{
			"name": "Events",
			"columns": [
				{ "typeStr": "0", "name": "Id" },
				{ "typeStr": "1", "name": "Text" }
			],
			"lines": [
				{ "Id": "university", "Text": "a" },
				{ "Id": "college", "Text": "b" },
				{ "Id": "vocational", "Text": "c" },
				{ "Id": "no_entry", "Text": "d" }
			],
			"props": {}
		},
		{
			"name": "Levels",
			"columns": [
				{ "typeStr": "0", "name": "Id" }
			],
			"lines": [
				{ "Id": "0" },
				{ "Id": "1" },
				{ "Id": "2" }
			],
			"props": {}
		}
	]
}
""";

    private static Database NewDatabase() => CdbReader.ParseDatabase(Data);

    private static string[] Ids(SheetData sheet) =>
        sheet.Lines.Select(row => row.GetString("Id") ?? string.Empty).ToArray();

    private static string[] Texts(SheetData sheet) =>
        sheet.Lines.Select(row => row.GetString("Text") ?? string.Empty).ToArray();

    [Fact]
    public void TheSourceRowKeepsItsIdAndTheOtherRowsGetNumberedSuffixes()
    {
        var sheet = NewDatabase().GetSheet("Events")!;

        var command = FillService.Build(sheet, new[] { 0, 1, 2 }, new[] { "Id" }, "university", 0);
        Assert.NotNull(command);
        command!.Execute();

        Assert.Equal(new[] { "university", "university_1", "university_2", "no_entry" }, Ids(sheet));
    }

    [Fact]
    public void ASuffixAlreadyTakenElsewhereIsSkipped()
    {
        var sheet = NewDatabase().GetSheet("Events")!;
        sheet.Lines[3].Set("Id", new CdbValue.Str("university_1"));

        var filled = FillService.IdFill(sheet, sheet.IdColumn!, new[] { 0, 1, 2 }, 0, "university");

        Assert.Equal(
            new[] { (0, "university"), (1, "university_2"), (2, "university_3") },
            filled);
    }

    [Fact]
    public void ANumericIdTakesDigitsBecauseAnUnderscoreWouldBeInvalid()
    {
        var sheet = NewDatabase().GetSheet("Levels")!;

        var command = FillService.Build(sheet, new[] { 0, 1, 2 }, new[] { "Id" }, "7", 0);
        Assert.NotNull(command);
        command!.Execute();

        Assert.Equal(new[] { "7", "71", "72" }, Ids(sheet));
    }

    [Fact]
    public void SuffixesRunInRowOrderWhateverOrderTheRowsComeIn()
    {
        var sheet = NewDatabase().GetSheet("Events")!;

        var command = FillService.Build(sheet, new[] { 2, 1, 0 }, new[] { "Id" }, "university", 1);
        command!.Execute();

        Assert.Equal(
            new[] { "university_1", "university", "university_2", "no_entry" },
            Ids(sheet));
    }

    [Fact]
    public void WithoutASourceRowInTheSelectionEveryRowIsNumbered()
    {
        var sheet = NewDatabase().GetSheet("Events")!;

        var filled = FillService.IdFill(sheet, sheet.IdColumn!, new[] { 0, 1 }, 9, "university");

        Assert.Equal(new[] { (0, "university_1"), (1, "university_2") }, filled);
    }

    [Fact]
    public void ASeedThatIsNotAnIdentifierLeavesTheIdColumnAlone()
    {
        var sheet = NewDatabase().GetSheet("Events")!;

        var command = FillService.Build(sheet, new[] { 0, 1 }, new[] { "Id", "Text" }, "hello world", 0);
        Assert.NotNull(command);
        command!.Execute();

        Assert.Equal(new[] { "university", "college", "vocational", "no_entry" }, Ids(sheet));
        Assert.Equal(new[] { "hello world", "hello world", "c", "d" }, Texts(sheet));
    }

    [Fact]
    public void ABlockThatIncludesTheIdColumnNumbersTheIdsAndFillsTheRestWithTheSameText()
    {
        var sheet = NewDatabase().GetSheet("Events")!;

        var command = FillService.Build(sheet, new[] { 0, 1, 2 }, new[] { "Id", "Text" }, "university", 0);
        command!.Execute();

        Assert.Equal(new[] { "university", "university_1", "university_2", "no_entry" }, Ids(sheet));
        Assert.Equal(new[] { "university", "university", "university", "d" }, Texts(sheet));
    }

    [Fact]
    public void FillingASingleIdCellChangesNothing()
    {
        var sheet = NewDatabase().GetSheet("Events")!;

        Assert.Null(FillService.Build(sheet, new[] { 0 }, new[] { "Id" }, "university", 0));
    }
}
