namespace Vimeu.Input;

/// <summary>
/// Stateful romaji-to-hiragana converter using a greedy longest-match automaton
/// (identical table and rules to macOS vimeu's RomajiConverter.swift).
/// </summary>
public sealed class RomajiConverter
{
    public string Pending { get; private set; } = "";

    public void Reset() => Pending = "";

    public string Accept(char ch)
    {
        // っ rule: same consonant repeated (except "n") -> っ, restart with ch
        if (Pending.Length == 1 &&
            Pending[0] == ch &&
            ch != 'n' &&
            Consonants.Contains(ch))
        {
            Pending = ch.ToString();
            return "っ";
        }

        Pending += ch;
        return DrainInternal(partial: true);
    }

    public string DeleteLast()
    {
        if (Pending.Length > 0)
            Pending = Pending[..^1];
        return Pending;
    }

    /// <summary>
    /// Flush any pending state before conversion or insertion.
    /// "n" alone -> "ん"; other incomplete sequences returned as-is.
    /// </summary>
    public string Drain()
    {
        if (Pending == "n")
        {
            Pending = "";
            return "ん";
        }
        string result = Pending;
        Pending = "";
        return result;
    }

    private string DrainInternal(bool partial)
    {
        for (int len = Math.Min(Pending.Length, 4); len >= 1; len--)
        {
            string sub = Pending[..len];
            if (Table.TryGetValue(sub, out string? kana))
            {
                Pending = Pending[len..];
                return Pending.Length == 0 ? kana : kana + DrainInternal(partial);
            }
        }

        if (partial && Prefixes.Contains(Pending))
            return "";

        // "n" before consonant (other than 'n') -> ん
        if (Pending.Length > 1 && Pending[0] == 'n')
        {
            char next = Pending[1];
            if (Consonants.Contains(next) && next != 'n')
            {
                Pending = Pending[1..];
                return "ん" + DrainInternal(partial);
            }
        }

        if (Pending.Length > 1)
        {
            char first = Pending[0];
            Pending = Pending[1..];
            return first + DrainInternal(partial);
        }

        return "";
    }

    private static readonly HashSet<char> Consonants = [.. "bcdfghjklmnpqrstvwxyz"];

    public static readonly IReadOnlyDictionary<string, string> Table = BuildTable();
    private static readonly HashSet<string> Prefixes = BuildPrefixes(Table);

    private static Dictionary<string, string> BuildTable()
    {
        (string Key, string Kana)[] entries =
        [
            // Vowels
            ("a", "あ"), ("i", "い"), ("u", "う"), ("e", "え"), ("o", "お"),
            // N
            ("nn", "ん"), ("n'", "ん"),
            // K
            ("ka", "か"), ("ki", "き"), ("ku", "く"), ("ke", "け"), ("ko", "こ"),
            ("kya", "きゃ"), ("kyi", "きぃ"), ("kyu", "きゅ"), ("kye", "きぇ"), ("kyo", "きょ"),
            // S
            ("sa", "さ"), ("si", "し"), ("su", "す"), ("se", "せ"), ("so", "そ"),
            ("shi", "し"), ("sha", "しゃ"), ("shu", "しゅ"), ("she", "しぇ"), ("sho", "しょ"),
            ("sya", "しゃ"), ("syi", "しぃ"), ("syu", "しゅ"), ("sye", "しぇ"), ("syo", "しょ"),
            // T
            ("ta", "た"), ("ti", "ち"), ("tu", "つ"), ("te", "て"), ("to", "と"),
            ("chi", "ち"), ("cha", "ちゃ"), ("chu", "ちゅ"), ("che", "ちぇ"), ("cho", "ちょ"),
            ("tsu", "つ"),
            ("tya", "ちゃ"), ("tyi", "ちぃ"), ("tyu", "ちゅ"), ("tye", "ちぇ"), ("tyo", "ちょ"),
            ("tha", "てゃ"), ("thi", "てぃ"), ("thu", "てゅ"), ("the", "てぇ"), ("tho", "てょ"),
            // N
            ("na", "な"), ("ni", "に"), ("nu", "ぬ"), ("ne", "ね"), ("no", "の"),
            ("nya", "にゃ"), ("nyi", "にぃ"), ("nyu", "にゅ"), ("nye", "にぇ"), ("nyo", "にょ"),
            // H / F
            ("ha", "は"), ("hi", "ひ"), ("hu", "ふ"), ("he", "へ"), ("ho", "ほ"),
            ("fu", "ふ"),
            ("hya", "ひゃ"), ("hyi", "ひぃ"), ("hyu", "ひゅ"), ("hye", "ひぇ"), ("hyo", "ひょ"),
            ("fa", "ふぁ"), ("fi", "ふぃ"), ("fe", "ふぇ"), ("fo", "ふぉ"),
            // M
            ("ma", "ま"), ("mi", "み"), ("mu", "む"), ("me", "め"), ("mo", "も"),
            ("mya", "みゃ"), ("myi", "みぃ"), ("myu", "みゅ"), ("mye", "みぇ"), ("myo", "みょ"),
            // Y
            ("ya", "や"), ("yu", "ゆ"), ("yo", "よ"),
            // R
            ("ra", "ら"), ("ri", "り"), ("ru", "る"), ("re", "れ"), ("ro", "ろ"),
            ("rya", "りゃ"), ("ryi", "りぃ"), ("ryu", "りゅ"), ("rye", "りぇ"), ("ryo", "りょ"),
            // W
            ("wa", "わ"), ("wi", "うぃ"), ("we", "うぇ"), ("wo", "を"),
            // G
            ("ga", "が"), ("gi", "ぎ"), ("gu", "ぐ"), ("ge", "げ"), ("go", "ご"),
            ("gya", "ぎゃ"), ("gyi", "ぎぃ"), ("gyu", "ぎゅ"), ("gye", "ぎぇ"), ("gyo", "ぎょ"),
            // Z / J
            ("za", "ざ"), ("zi", "じ"), ("zu", "ず"), ("ze", "ぜ"), ("zo", "ぞ"),
            ("ja", "じゃ"), ("ji", "じ"), ("ju", "じゅ"), ("je", "じぇ"), ("jo", "じょ"),
            ("jya", "じゃ"), ("jyi", "じぃ"), ("jyu", "じゅ"), ("jye", "じぇ"), ("jyo", "じょ"),
            ("zya", "じゃ"), ("zyu", "じゅ"), ("zyo", "じょ"), ("zyi", "じぃ"), ("zye", "じぇ"),
            // D
            ("da", "だ"), ("di", "ぢ"), ("du", "づ"), ("de", "で"), ("do", "ど"),
            ("dya", "ぢゃ"), ("dyu", "ぢゅ"), ("dyo", "ぢょ"),
            ("dha", "でゃ"), ("dhi", "でぃ"), ("dhu", "でゅ"), ("dhe", "でぇ"), ("dho", "でょ"),
            // B
            ("ba", "ば"), ("bi", "び"), ("bu", "ぶ"), ("be", "べ"), ("bo", "ぼ"),
            ("bya", "びゃ"), ("byu", "びゅ"), ("byo", "びょ"),
            // P
            ("pa", "ぱ"), ("pi", "ぴ"), ("pu", "ぷ"), ("pe", "ぺ"), ("po", "ぽ"),
            ("pya", "ぴゃ"), ("pyu", "ぴゅ"), ("pyo", "ぴょ"),
            // V
            ("va", "ゔぁ"), ("vi", "ゔぃ"), ("vu", "ゔ"), ("ve", "ゔぇ"), ("vo", "ゔぉ"),
            // Small kana (x prefix)
            ("xa", "ぁ"), ("xi", "ぃ"), ("xu", "ぅ"), ("xe", "ぇ"), ("xo", "ぉ"),
            ("xya", "ゃ"), ("xyu", "ゅ"), ("xyo", "ょ"),
            ("xtu", "っ"), ("xtsu", "っ"), ("xwa", "ゎ"),
            // Small kana (l prefix)
            ("la", "ぁ"), ("li", "ぃ"), ("lu", "ぅ"), ("le", "ぇ"), ("lo", "ぉ"),
            ("lya", "ゃ"), ("lyu", "ゅ"), ("lyo", "ょ"),
            ("ltu", "っ"), ("ltsu", "っ"), ("lwa", "ゎ"),
        ];

        var t = new Dictionary<string, string>(entries.Length, StringComparer.Ordinal);
        foreach ((string k, string v) in entries)
            t[k] = v;
        return t;
    }

    private static HashSet<string> BuildPrefixes(IReadOnlyDictionary<string, string> table)
    {
        var s = new HashSet<string>(StringComparer.Ordinal);
        foreach (string key in table.Keys)
        {
            for (int len = 1; len <= key.Length; len++)
                s.Add(key[..len]);
        }
        return s;
    }
}
