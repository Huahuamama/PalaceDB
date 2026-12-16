using PalaceDB.Core.Commands;
using PalaceDB.Core.Model;

namespace PalaceDB.Core.Editing;

/// <summary>
/// Builds the edit behind Ctrl+Enter (requirement R5): the selected rectangle is filled
/// with the cursor cell's text, as one undo step. Every column takes the text as it is,
/// except the Id column: identifiers have to stay unique, so the row the text came from
/// keeps it and the other rows get "_1", "_2", ... appended.
/// </summary>
public static class FillService
{
    public static MultiCellEditCommand? Build(
        SheetData sheet,
        IReadOnlyList<int> rows,
        IReadOnlyList<string> columns,
        string text,
        int sourceRow,
        string label = "Fill selection")
    {
        var builder = new MultiCellEditCommand.Builder(label);

        foreach (var columnName in columns)
        {
            var column = sheet.GetColumn(columnName);
            if (column is null)
                continue;

            if (column.Type is ColumnType.Id)
            {
                // A block that spans the Id column can be seeded from a text cell; that
                // text is not an identifier, so the Id column stays as it is (which is
                // what filling used to do for it in every case).
                if (!ValueCodec.IsValidId(text))
                    continue;

                foreach (var (row, id) in IdFill(sheet, column, rows, sourceRow, text))
                    builder.Add(sheet.Lines[row], columnName, new CdbValue.Str(id));
                continue;
            }

            var value = ValueCodec.ParseText(column, text);
            foreach (var row in rows)
                builder.Add(sheet.Lines[row], columnName, value);
        }

        return builder.Build();
    }

    /// <summary>
    /// The identifier each row gets when an Id column is filled from <paramref name="sourceRow"/>,
    /// in ascending row order. The source row keeps <paramref name="seed"/>; every other row
    /// takes the first free <c>seed_1</c>, <c>seed_2</c>, ... A suffix already used by a row
    /// outside the fill is skipped, so a fill can never create a duplicate identifier.
    /// A numeric id cannot take an underscore ("123_1" is not a valid id), so it gets
    /// digits appended instead ("1231"), the same shape <see cref="PasteService.MakeUnique"/>
    /// uses for pasted rows.
    /// </summary>
    public static List<(int Row, string Id)> IdFill(
        SheetData sheet,
        Column column,
        IReadOnlyList<int> rows,
        int sourceRow,
        string seed)
    {
        var targets = new HashSet<int>(rows);
        var taken = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < sheet.Lines.Count; index++)
        {
            if (targets.Contains(index))
                continue;
            if (sheet.Lines[index].GetString(column.Name) is { Length: > 0 } existing)
                taken.Add(existing);
        }

        var numeric = ValueCodec.IsNumericId(seed);
        var suffix = 1;
        var filled = new List<(int Row, string Id)>(rows.Count);
        foreach (var row in rows.OrderBy(r => r))
        {
            if (row == sourceRow)
            {
                taken.Add(seed);
                filled.Add((row, seed));
                continue;
            }

            for (var attempt = 0; ; attempt++)
            {
                if (attempt == 10000)
                    throw new InvalidOperationException("Could not generate a unique identifier.");

                var candidate = numeric ? $"{seed}{suffix}" : $"{seed}_{suffix}";
                suffix++;
                if (taken.Add(candidate))
                {
                    filled.Add((row, candidate));
                    break;
                }
            }
        }

        return filled;
    }
}
