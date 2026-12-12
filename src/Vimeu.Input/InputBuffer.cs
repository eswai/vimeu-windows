using System.Globalization;
using System.Text;

namespace Vimeu.Input;

/// <summary>
/// Helpers matching Swift's Character (extended grapheme cluster) and Unicode.Scalar semantics.
/// </summary>
public static class TextUnits
{
    public static int GraphemeCount(string s)
    {
        if (string.IsNullOrEmpty(s)) return 0;
        int count = 0;
        int i = 0;
        while (i < s.Length)
        {
            i += StringInfo.GetNextTextElementLength(s, i);
            count++;
        }
        return count;
    }

    public static int ScalarCount(string s)
    {
        int count = 0;
        foreach (Rune _ in s.EnumerateRunes()) count++;
        return count;
    }

    public static string RemoveLastGrapheme(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        int prev = 0;
        int i = 0;
        while (i < s.Length)
        {
            prev = i;
            i += StringInfo.GetNextTextElementLength(s, i);
        }
        return s[..prev];
    }

    public static int Utf16IndexFromEndByGraphemes(string s, int graphemesFromEnd)
    {
        if (graphemesFromEnd <= 0) return s.Length;
        var starts = new List<int>();
        int i = 0;
        while (i < s.Length)
        {
            starts.Add(i);
            i += StringInfo.GetNextTextElementLength(s, i);
        }
        int target = starts.Count - graphemesFromEnd;
        return target <= 0 ? 0 : starts[target];
    }

    public static int Utf16IndexByScalars(string s, int scalarOffset)
    {
        if (scalarOffset <= 0) return 0;
        int utf16 = 0;
        int seen = 0;
        foreach (Rune rune in s.EnumerateRunes())
        {
            if (seen == scalarOffset) return utf16;
            utf16 += rune.Utf16SequenceLength;
            seen++;
        }
        return s.Length;
    }

    public static HashSet<int> GraphemeBoundaries(string s)
    {
        var set = new HashSet<int> { 0 };
        int i = 0;
        while (i < s.Length)
        {
            i += StringInfo.GetNextTextElementLength(s, i);
            set.Add(i);
        }
        return set;
    }
}

/// <summary>
/// Accumulated input buffer: kana / digits so far + pending roman characters.
/// </summary>
public sealed class InputBuffer
{
    public const string FullWidthSpace = "\u3000";

    public string Reading { get; set; } = "";
    public RomajiConverter Converter { get; } = new();

    public string DisplayString => Reading + Converter.Pending;
    public bool IsEmpty => Reading.Length == 0 && Converter.Pending.Length == 0;

    public void Reset()
    {
        Reading = "";
        Converter.Reset();
    }

    public void Accept(char ch)
    {
        if (IsAsciiDigit(ch))
            AcceptKana(ch.ToString());
        else
            Reading += Converter.Accept(ch);
    }

    public static bool IsAsciiDigit(char ch) => ch is >= '0' and <= '9';

    public static bool IsComposingCharacter(char ch) =>
        (ch is >= 'a' and <= 'z') || (ch is >= 'A' and <= 'Z') || IsAsciiDigit(ch);

    public void AcceptKana(string kana)
    {
        Reading += Converter.Drain();
        Reading += kana;
    }

    public void DeleteLast()
    {
        if (Converter.Pending.Length > 0)
            Converter.DeleteLast();
        else if (Reading.Length > 0)
            Reading = TextUnits.RemoveLastGrapheme(Reading);
    }

    public string FlushForConversion()
    {
        Reading += Converter.Drain();
        return Reading;
    }

    /// <summary>
    /// Returns the current kana reading without mutating the buffer.
    /// A trailing lone "n" is treated as "ん"; other incomplete romaji prefixes are omitted.
    /// </summary>
    public string PeekKanaReading() =>
        Converter.Pending == "n" ? Reading + "ん" : Reading;
}
