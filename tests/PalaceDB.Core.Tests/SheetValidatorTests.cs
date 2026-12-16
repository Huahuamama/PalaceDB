using PalaceDB.Core.Editing;
using PalaceDB.Core.Json;
using PalaceDB.Core.Model;
using Xunit;

namespace PalaceDB.Core.Tests;

public class SheetValidatorTests
{
    private static (Database Db, DatabaseIndex Index) Load(string json)
    {
        var db = CdbReader.ParseDatabase(json);
        return (db, new DatabaseIndex(db));
    }

    private static SheetIssue? First(Database db, DatabaseIndex index, string sheet) =>
        SheetValidator.FirstIssue(db.GetSheet(sheet)!, db, index);

    [Fact]
    public void ReportsTheFirstDuplicateIdentifier()
    {
        var db = Fixtures.Sample();
        var index = new DatabaseIndex(db);

        var issue = First(db, index, "Items");

        Assert.NotNull(issue);
        // Both rows carrying "sword" are flagged, so the first one is reported.
        Assert.Equal(0, issue!.Value.Row);
        Assert.Equal("id", issue.Value.Column);
        Assert.Contains("Duplicate", issue.Value.Detail);
    }

    [Fact]
    public void ReportsAMissingIdentifier()
    {
        var (db, index) = Load("""
{
	"sheets": [
		{
			"name": "Items",
			"columns": [
				{ "typeStr": "0", "name": "id" },
				{ "typeStr": "1", "name": "name" }
			],
			"lines": [
				{ "id": "sword", "name": "Sword" },
				{ "id": "", "name": "Nameless" }
			],
			"props": {}
		}
	],
	"customTypes": [],
	"compress": false
}
""");

        var issue = First(db, index, "Items");

        Assert.NotNull(issue);
        Assert.Equal(1, issue!.Value.Row);
        Assert.Equal("id", issue.Value.Column);
        Assert.Equal("Identifier is empty", issue.Value.Detail);
    }

    [Fact]
    public void ReportsAReferenceToARowThatDoesNotExist()
    {
        var (db, index) = Load("""
{
	"sheets": [
		{
			"name": "Items",
			"columns": [
				{ "typeStr": "0", "name": "id" },
				{ "typeStr": "6:Items", "name": "parent" }
			],
			"lines": [
				{ "id": "sword", "parent": "ghost" }
			],
			"props": {}
		}
	],
	"customTypes": [],
	"compress": false
}
""");

        var issue = First(db, index, "Items");

        Assert.NotNull(issue);
        Assert.Equal(0, issue!.Value.Row);
        Assert.Equal("parent", issue.Value.Column);
        Assert.Equal("Referenced row not found", issue.Value.Detail);
    }

    [Fact]
    public void ReportsAReferenceToAMissingTable()
    {
        var (db, index) = Load("""
{
	"sheets": [
		{
			"name": "Items",
			"columns": [
				{ "typeStr": "0", "name": "id" },
				{ "typeStr": "6:Nowhere", "name": "parent" }
			],
			"lines": [
				{ "id": "sword", "parent": "ghost" }
			],
			"props": {}
		}
	],
	"customTypes": [],
	"compress": false
}
""");

        var issue = First(db, index, "Items");

        Assert.NotNull(issue);
        Assert.Contains("Nowhere", issue!.Value.Detail);
    }

    [Fact]
    public void IgnoresAnEmptyOptionalReference()
    {
        var (db, index) = Load("""
{
	"sheets": [
		{
			"name": "Items",
			"columns": [
				{ "typeStr": "0", "name": "id" },
				{ "typeStr": "6:Items", "name": "parent", "opt": true }
			],
			"lines": [
				{ "id": "sword" }
			],
			"props": {}
		}
	],
	"customTypes": [],
	"compress": false
}
""");

        Assert.Null(First(db, index, "Items"));
    }

    [Fact]
    public void ACleanTableHasNoIssue()
    {
        var db = Fixtures.Sample();
        var index = new DatabaseIndex(db);

        Assert.Null(First(db, index, "Empty"));
    }

    private const string TwoBrokenTables = """
{
	"sheets": [
		{
			"name": "Clean",
			"columns": [ { "typeStr": "0", "name": "id" } ],
			"lines": [ { "id": "a" } ],
			"props": {}
		},
		{
			"name": "First",
			"columns": [ { "typeStr": "0", "name": "id" } ],
			"lines": [ { "id": "x" }, { "id": "x" } ],
			"props": {}
		},
		{
			"name": "Second",
			"columns": [
				{ "typeStr": "0", "name": "id" },
				{ "typeStr": "6:Clean", "name": "ref" }
			],
			"lines": [ { "id": "y", "ref": "ghost" } ],
			"props": {}
		},
		{
			"name": "Hidden",
			"columns": [ { "typeStr": "0", "name": "id" } ],
			"lines": [ { "id": "h" }, { "id": "h" } ],
			"props": { "hide": true }
		}
	],
	"customTypes": [],
	"compress": false
}
""";

    [Fact]
    public void TheDocumentWideIssueIsTheFirstBrokenTableInOrder()
    {
        var (db, index) = Load(TwoBrokenTables);

        var issue = SheetValidator.FirstIssue(db, index);

        Assert.NotNull(issue);
        Assert.Equal("First", issue!.Value.Sheet);
        Assert.Equal(0, issue.Value.Row);
        Assert.Contains("Duplicate", issue.Value.Detail);
    }

    [Fact]
    public void FixingTheFirstIssueRevealsTheNextOneInAnotherTable()
    {
        var (db, index) = Load(TwoBrokenTables);

        // Fix the duplicate in "First": the problem in "Second" has to surface next.
        db.GetSheet("First")!.Lines[1].Set("id", new CdbValue.Str("x2"));
        index.Invalidate("First");

        var next = SheetValidator.FirstIssue(db, index);
        Assert.NotNull(next);
        Assert.Equal("Second", next!.Value.Sheet);
        Assert.Equal(0, next.Value.Row);
        Assert.Equal("ref", next.Value.Column);
        Assert.Equal("Referenced row not found", next.Value.Detail);

        // Fix that one too: nothing left (the hidden sub-table is not a table to report on).
        db.GetSheet("Second")!.Lines[0].Set("ref", new CdbValue.Str("a"));
        index.Invalidate("Second");

        Assert.Null(SheetValidator.FirstIssue(db, index));
    }
}
