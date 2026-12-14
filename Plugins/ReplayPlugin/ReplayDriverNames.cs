using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ReplayPlugin;

/// <summary>The driver names in the Kunos header of a replay, and the names of the replay files.</summary>
public static partial class ReplayDriverNames
{
    /// <summary>What an empty slot is called. Plain ASCII: the replay's string writer counts characters, not bytes.</summary>
    public const string EmptySlot = "-";

    public const int MaxLength = 32;

    /// <summary>"Markus Wernersbach" becomes "Markus W.": the last word is cut to its initial and a dot, as ACPitwall shortens
    /// names. One word stays.</summary>
    public static string Shorten(string? name)
    {
        var words = (name ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return words.Length switch
        {
            0 => "",
            1 => words[0],
            _ => $"{string.Join(' ', words[..^1])} {FirstLetter(words[^1])}."
        };
    }

    private static string FirstLetter(string word) => new StringInfo(word).SubstringByTextElements(0, 1);

    /// <summary>The name as it is written into the header: letters with accents lose them, what is not printable ASCII becomes "?", at most <see cref="MaxLength"/> characters.</summary>
    public static string ToHeaderName(string? name)
    {
        var decomposed = (name ?? "").Normalize(NormalizationForm.FormD);
        var result = new StringBuilder();
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
                continue;
            switch (c)
            {
                case 'ß': result.Append("ss"); break;
                case 'æ': result.Append("ae"); break;
                case 'Æ': result.Append("AE"); break;
                case 'ø': result.Append('o'); break;
                case 'Ø': result.Append('O'); break;
                case 'đ': result.Append('d'); break;
                case 'ł': result.Append('l'); break;
                case 'Ł': result.Append('L'); break;
                case >= ' ' and <= '~': result.Append(c); break;
                default: result.Append('?'); break;
            }
        }

        var text = result.ToString().Trim();
        return text.Length > MaxLength ? text[..MaxLength] : text;
    }

    /// <summary>The header name of a slot: the name ACPitwall gave, else the shortened name of its driver, else <see cref="EmptySlot"/>.</summary>
    public static string ForSlot(string? given, string? driverName)
    {
        var name = ToHeaderName(!string.IsNullOrWhiteSpace(given) ? given : Shorten(driverName));
        return name.Length > 0 ? name : EmptySlot;
    }

    [GeneratedRegex("_[0-9a-f]{32}\\.acreplay\\.zip$", RegexOptions.CultureInvariant)]
    private static partial Regex ReplayIdSuffix();

    /// <summary>A replay with a replayId in its name (a save_replay of ACPitwall): ACPitwall manages these files, not MaxSavedReplays.</summary>
    public static bool IsManagedByAcpitwall(string fileName) => ReplayIdSuffix().IsMatch(fileName);
}
