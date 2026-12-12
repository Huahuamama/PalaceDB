using System.Text.Json.Nodes;
using System.Windows.Markup;
using System.Windows.Media;

namespace PalaceDB.App;

/// <summary>
/// The fonts the Settings window offers for the table.
///
/// The page cannot enumerate what is installed, so the host does it and sends the list
/// with the rest of the start-up information. Every family a person could reasonably type
/// in is listed; the ones marked <c>symbol</c> by the font API are not, because picking
/// Wingdings for a cell would turn the text into pictograms.
///
/// Each entry also says whether the family can draw a Han character, so the window can put
/// the Chinese faces in their own group instead of mixing 宋体 into 235 alphabetical rows.
/// </summary>
public sealed partial class EditorHost
{
    // Enumerating the installed fonts and opening every typeface is far too slow to repeat
    // for each window, and the set cannot change while the application runs. The list is
    // cached, not the JSON: a node can only ever have one parent, so the same JsonArray
    // handed to a second payload throws.
    private static List<(string Family, string Label, bool Han)>? _fontCache;

    private static JsonArray InstalledFonts()
    {
        _fontCache ??= FindInstalledFonts();

        var array = new JsonArray();
        foreach (var (family, label, han) in _fontCache)
            array.Add(new JsonObject { ["family"] = family, ["label"] = label, ["han"] = han });

        return array;
    }

    private static List<(string Family, string Label, bool Han)> FindInstalledFonts()
    {
        var found = new List<(string Family, string Label, bool Han)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var family in Fonts.SystemFontFamilies)
        {
            var source = family.Source;
            // Names starting with `@` are the vertical-writing aliases of a family that is
            // already listed under its normal name.
            if (string.IsNullOrWhiteSpace(source) || source.StartsWith('@'))
                continue;
            if (!seen.Add(source) || !IsTextFamily(family, out var han))
                continue;
            found.Add((source, Label(family, source), han));
        }

        return found
            .OrderBy(item => item.Label, StringComparer.CurrentCulture)
            .ToList();
    }

    /// <summary>
    /// Whether a family is meant for running text: it needs at least one face the font API
    /// does not mark as a symbol font, and it has to have real glyphs (the four "Global ..."
    /// pseudo families report none at all).
    /// </summary>
    private static bool IsTextFamily(FontFamily family, out bool drawsHan)
    {
        drawsHan = false;

        try
        {
            var text = false;
            foreach (var typeface in family.GetTypefaces())
            {
                if (!typeface.TryGetGlyphTypeface(out var glyphs))
                    continue;
                if (!glyphs.Symbol)
                    text = true;
                if (glyphs.CharacterToGlyphMap.ContainsKey(0x4E2D))
                    drawsHan = true;
            }

            return text;
        }
        catch (Exception)
        {
            // A damaged font file must not take the whole list down with it.
            return false;
        }
    }

    /// <summary>
    /// The name to show. A Chinese user recognises 微软雅黑, but the name CSS has to be given
    /// is "Microsoft YaHei", so the localised name leads and the family follows in brackets
    /// whenever the two differ.
    /// </summary>
    private static string Label(FontFamily family, string source)
    {
        foreach (var tag in new[] { "zh-cn", "zh-hans", "zh-tw" })
        {
            if (!family.FamilyNames.TryGetValue(XmlLanguage.GetLanguage(tag), out var localised))
                continue;
            if (string.IsNullOrWhiteSpace(localised))
                continue;
            return string.Equals(localised, source, StringComparison.OrdinalIgnoreCase)
                ? source
                : $"{localised} ({source})";
        }

        return source;
    }
}
