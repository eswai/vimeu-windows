using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Vimeu.Dict;

namespace Vimeu.DictBuild;

/// <summary>
/// Reads Mozc's <c>src/data</c> directory as-is (identical to macOS vimeu's MozcData.swift).
/// </summary>
internal static class MozcData
{
    public sealed class FailureException(string message) : Exception(message);

    public sealed class Paths
    {
        public string[] Dictionaries { get; }
        public string IdDef { get; }
        public string Connection { get; }
        public string Boundary { get; }

        public Paths(string root)
        {
            string oss = Path.Combine(root, "dictionary_oss");
            Dictionaries = Directory.Exists(oss)
                ? [.. Directory.GetFiles(oss, "dictionary*.txt").OrderBy(static p => p, StringComparer.Ordinal)]
                : [];
            IdDef = Path.Combine(oss, "id.def");
            Connection = Path.Combine(oss, "connection_single_column.txt");
            Boundary = Path.Combine(root, "rules", "boundary.def");

            var missing = new List<string>();
            if (Dictionaries.Length == 0)
                missing.Add(Path.Combine(oss, "dictionary00..09.txt"));
            foreach (string p in new[] { IdDef, Connection, Boundary })
            {
                if (!File.Exists(p)) missing.Add(p);
            }

            if (missing.Count > 0)
            {
                throw new FailureException(
                    $"{root} does not look like Mozc's src/data. Missing:\n  {string.Join("\n  ", missing)}\n" +
                    $"Copy mozc/src/data to {root} or pass --mozc-data <path>.");
            }
        }
    }

    public static string[] LoadPosNames(string path)
    {
        var byId = new Dictionary<int, string>();
        int maxId = -1;
        foreach (string line in File.ReadLines(path, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            int sp = line.IndexOf(' ');
            if (sp <= 0) continue;
            if (!int.TryParse(line.AsSpan(0, sp), NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
                continue;
            string feature = line[(sp + 1)..].TrimStart(' ');
            byId[id] = feature;
            if (id > maxId) maxId = id;
        }

        if (maxId < 0)
            throw new FailureException($"{path}: no POS ids found");

        var names = new string[maxId + 1];
        foreach ((int id, string feature) in byId)
            names[id] = feature;

        for (int i = 0; i < names.Length; i++)
        {
            if (string.IsNullOrEmpty(names[i]))
                throw new FailureException($"{path}: no entry for POS id {i}; ids must be dense");
        }

        return names;
    }

    public static int UnknownPosId(IReadOnlyList<string> names)
    {
        for (int i = 0; i < names.Count; i++)
        {
            if (names[i].StartsWith("名詞,サ変接続", StringComparison.Ordinal))
                return i;
        }
        throw new FailureException("id.def has no 名詞,サ変接続 — cannot resolve Mozc's unknown_id");
    }

    public static short[] LoadConnection(string path, int expectedSize)
    {
        byte[] raw = File.ReadAllBytes(path);
        short[]? values = null;
        int declaredSize = -1;
        int count = 0;

        int current = 0;
        bool negative = false;
        bool inNumber = false;

        void Flush()
        {
            if (!inNumber) return;
            inNumber = false;
            int value = negative ? -current : current;
            negative = false;
            current = 0;

            if (declaredSize < 0)
            {
                declaredSize = value;
                if (declaredSize != expectedSize)
                {
                    throw new FailureException(
                        $"{path} declares {declaredSize} POS ids but id.def has {expectedSize}. " +
                        "The two files come from different Mozc versions — copy src/data again.");
                }
                values = new short[declaredSize * declaredSize];
                return;
            }

            if (value < short.MinValue || value > short.MaxValue)
                throw new FailureException($"{path}: connection cost {value} does not fit in Int16");

            if (count >= values!.Length)
                throw DicException.ConnectionSizeMismatch(values.Length, count + 1);

            values[count++] = (short)value;
        }

        foreach (byte b in raw)
        {
            if (b is >= (byte)'0' and <= (byte)'9')
            {
                current = current * 10 + (b - (byte)'0');
                inNumber = true;
            }
            else if (b == (byte)'-')
            {
                negative = true;
                inNumber = true;
            }
            else
            {
                Flush();
            }
        }
        Flush();

        if (declaredSize < 0 || values is null)
            throw new FailureException($"{path}: empty");

        if (count != declaredSize * declaredSize)
            throw DicException.ConnectionSizeMismatch(declaredSize * declaredSize, count);

        return values;
    }

    public static (ushort[] Prefix, ushort[] Suffix) LoadBoundaryPenalties(string path, IReadOnlyList<string> posNames)
    {
        var prefixRules = new List<(Regex Regex, ushort Cost)>();
        var suffixRules = new List<(Regex Regex, ushort Cost)>();

        foreach (string line in File.ReadLines(path, Encoding.UTF8))
        {
            if (string.IsNullOrEmpty(line) || line[0] == '#') continue;
            string[] fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != 3) continue;
            if (!ushort.TryParse(fields[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out ushort cost))
                continue;

            var regex = new Regex(PatternToRegex(fields[1]), RegexOptions.Compiled);
            switch (fields[0])
            {
                case "PREFIX": prefixRules.Add((regex, cost)); break;
                case "SUFFIX": suffixRules.Add((regex, cost)); break;
                default: throw new FailureException($"{path}: unknown rule label '{fields[0]}'");
            }
        }

        static ushort MatchCost(List<(Regex Regex, ushort Cost)> rules, string feature)
        {
            foreach ((Regex regex, ushort value) in rules)
            {
                if (regex.IsMatch(feature))
                    return value;
            }
            return 0;
        }

        var prefix = new ushort[posNames.Count];
        var suffix = new ushort[posNames.Count];
        for (int i = 0; i < posNames.Count; i++)
        {
            prefix[i] = MatchCost(prefixRules, posNames[i]);
            suffix[i] = MatchCost(suffixRules, posNames[i]);
        }

        return (prefix, suffix);
    }

    private static string PatternToRegex(string pattern)
    {
        string regex = "^" + pattern.Replace("*", "[^,]+", StringComparison.Ordinal);
        if (!regex.EndsWith(','))
            regex += "(?:,|$)";
        return regex;
    }

    public struct EntryStats
    {
        public int Lines;
        public int Malformed;
        public int NonKana;
        public int Duplicates;
    }

    public readonly record struct Entry(string Reading, string Surface, int Lid, int Rid);

    public static (Dictionary<Entry, int> Entries, EntryStats Stats) LoadEntries(
        IEnumerable<string> paths,
        int? defaultPosId = null)
    {
        var best = new Dictionary<Entry, int>();
        var stats = new EntryStats();

        foreach (string path in paths)
        {
            using var reader = new StreamReader(path, Encoding.UTF8);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (line.Length == 0) continue;

                int t1 = line.IndexOf('\t');
                if (t1 <= 0) { stats.Malformed++; continue; }
                int t2 = line.IndexOf('\t', t1 + 1);
                if (t2 < 0) { stats.Malformed++; continue; }
                int t3 = line.IndexOf('\t', t2 + 1);
                if (t3 < 0) { stats.Malformed++; continue; }
                int t4 = line.IndexOf('\t', t3 + 1);
                if (t4 < 0 || line.IndexOf('\t', t4 + 1) >= 0) { stats.Malformed++; continue; }

                ReadOnlySpan<char> span = line.AsSpan();
                if (!int.TryParse(span[(t1 + 1)..t2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int lid) ||
                    !int.TryParse(span[(t2 + 1)..t3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int rid) ||
                    !int.TryParse(span[(t3 + 1)..t4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int cost))
                {
                    stats.Malformed++;
                    continue;
                }

                string reading = line[..t1];
                string surface = line[(t4 + 1)..];
                if (reading.Length == 0 || surface.Length == 0)
                {
                    stats.Malformed++;
                    continue;
                }

                stats.Lines++;

                if (!IsKanaReading(reading))
                {
                    stats.NonKana++;
                    continue;
                }

                if (defaultPosId is int defPos && lid == 0 && rid == 0)
                {
                    lid = defPos;
                    rid = defPos;
                }

                var key = new Entry(reading, surface, lid, rid);
                if (best.TryGetValue(key, out int existing))
                {
                    stats.Duplicates++;
                    if (existing <= cost) continue;
                }
                best[key] = cost;
            }
        }

        return (best, stats);
    }

    private static bool IsKanaReading(string reading)
    {
        if (reading.Length == 0) return false;
        foreach (Rune rune in reading.EnumerateRunes())
        {
            int v = rune.Value;
            if (v is (>= 0x3041 and <= 0x3096) or 0x30FC or 0x309D or 0x309E or 0x30FB)
                continue;
            return false;
        }
        return true;
    }
}
