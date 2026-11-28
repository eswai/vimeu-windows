using System.Diagnostics;
using System.Globalization;
using System.Text;
using Vimeu.Dict;
using Vimeu.Engine;
using Vimeu.UserDict;

const string Usage = """
usage: vimeu-eval --dic <path> --testset <path> [options]

  --user <dir>          layer a user dictionary on top (the directory holding user_word.tsv)
  --convert <reading>   convert one reading, print the candidates with their cost breakdown, and exit
  --topn <n>            N for top-N accuracy (default 5)
  --limit <n>           evaluate at most n sentences (0 = all)
  --every <k>           take one sentence in every k (default 1)
  --dump-errors <path>  write mismatched cases (input/gold/got) to a TSV
""";

if (args.Length == 0 || args.Contains("-h") || args.Contains("--help"))
{
    Console.WriteLine(Usage);
    return args.Length == 0 ? 2 : 0;
}

var flags = new Dictionary<string, string>(StringComparer.Ordinal);
for (int i = 0; i < args.Length; i += 2)
{
    if (!args[i].StartsWith("--", StringComparison.Ordinal) || i + 1 >= args.Length)
    {
        Console.Error.WriteLine($"vimeu-eval: bad argument {args[i]}");
        return 1;
    }
    flags[args[i][2..]] = args[i + 1];
}

string dicPath = flags.GetValueOrDefault("dic", Path.Combine("dict", "vimeu.dic"));
string testsetPath = flags.GetValueOrDefault("testset", Path.Combine("corpus", "testset.tsv"));
int topN = int.TryParse(flags.GetValueOrDefault("topn"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int tn) ? tn : 5;
int limit = int.TryParse(flags.GetValueOrDefault("limit"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int lim) ? lim : 0;
int every = Math.Max(1, int.TryParse(flags.GetValueOrDefault("every"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int ev) ? ev : 1);

try
{
    using var system = new DicReader(dicPath);
    IDictionarySource source = flags.TryGetValue("user", out string? userDir)
        ? new DictionaryEditor(system, new UserDictionaryStore(userDir)).Dictionary
        : new DicReaderSource(system);

    var converter = new Converter(source);

    if (flags.TryGetValue("convert", out string? reading))
    {
        List<Candidate> results = converter.Convert(reading, limit: topN);
        for (int rank = 0; rank < results.Count; rank++)
        {
            Candidate c = results[rank];
            string split = string.Join(" | ", c.Segments.Select(static s => $"{s.Surface}({s.Reading})"));
            string coll = c.CollocationCost != 0
                ? $" + collocation {c.CollocationCost} [{string.Join(", ", c.Collocations.Select(static p => $"{p.Left}->{p.Right}"))}]"
                : "";
            Console.WriteLine($"{rank + 1}. {c.Text}");
            Console.WriteLine($"   {split}");
            Console.WriteLine($"   cost {c.Cost} = word {c.WordCost} + connection {c.ConnectionCost}{coll}");
            foreach (Boundary b in c.Boundaries)
            {
                string left = b.Left is Segment l ? $"{l.Surface} {source.PosName(l.Rid)}" : "BOS";
                string right = b.Right is Segment r ? $"{r.Surface} {source.PosName(r.Lid)}" : "EOS";
                Console.WriteLine($"     {left}  ->  {right}   {b.Cost}");
            }
        }
        return 0;
    }

    if (!File.Exists(testsetPath))
    {
        Console.Error.WriteLine($"vimeu-eval: cannot read {testsetPath}");
        return 1;
    }

    string[] lines = File.ReadAllLines(testsetPath, Encoding.UTF8);
    if (lines.Length == 0 || lines[0] != "input\tgold")
    {
        Console.Error.WriteLine($"vimeu-eval: {testsetPath}: expected header 'input\\tgold'");
        return 1;
    }

    bool dumpErrors = flags.TryGetValue("dump-errors", out string? dumpPath);
    var errorLines = dumpErrors ? new List<string> { "input\tgold\tgot" } : null;

    var metrics = new Metrics();
    int index = 0;
    var sw = Stopwatch.StartNew();

    for (int li = 1; li < lines.Length; li++)
    {
        string line = lines[li];
        if (line.Length == 0) continue;
        index++;
        if (index % every != 0) continue;
        if (limit > 0 && metrics.Sentences >= limit) break;

        string[] parts = line.Split('\t');
        if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0)
        {
            Console.Error.WriteLine($"vimeu-eval: {testsetPath}: bad line: {line}");
            return 1;
        }

        string input = parts[0];
        string gold = parts[1];
        List<Candidate> candidates = converter.Convert(input, limit: Math.Max(topN, 1));
        string[] texts = candidates.Select(static c => c.Text).ToArray();
        metrics.Add(gold, texts, topN);

        if (errorLines is not null && (texts.Length == 0 || texts[0] != gold))
            errorLines.Add($"{input}\t{gold}\t{(texts.Length > 0 ? texts[0] : "")}");
    }

    sw.Stop();
    double elapsed = sw.Elapsed.TotalSeconds;

    if (dumpErrors && errorLines is not null)
    {
        File.WriteAllText(dumpPath!, string.Join('\n', errorLines) + "\n", new UTF8Encoding(false));
        Console.WriteLine($"wrote {errorLines.Count - 1} mismatches -> {dumpPath}");
    }

    DictionaryStatistics info = converter.Statistics;
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"""
        dictionary   {dicPath} ({info.Readings} readings, {info.Tokens} tokens, {info.PosCount} POS ids)
        user dict    {(flags.TryGetValue("user", out string? ud) ? ud : "(none)")} ({info.UserWordEdits} word edits, {info.UserConnectionEdits} connection edits)
        testset      {testsetPath}

        sentences    {metrics.Sentences}
        char acc     {metrics.CharacterAccuracy * 100:F2}%
        sentence acc {metrics.SentenceAccuracy * 100:F2}%
        top-{topN} acc    {metrics.TopNAccuracy * 100:F2}%
        elapsed      {elapsed:F1}s ({metrics.Sentences / Math.Max(elapsed, 1e-9):F1} sentences/s)
        """));
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"vimeu-eval: {ex.Message}");
    return 1;
}

internal struct Metrics
{
    public int Sentences;
    public int SentenceCorrect;
    public int TopNCorrect;
    public int GoldCharacters;
    public int EditDistance;

    public void Add(string gold, string[] candidates, int topN)
    {
        Sentences++;
        Rune[] goldRunes = gold.EnumerateRunes().ToArray();
        GoldCharacters += goldRunes.Length;
        string top1 = candidates.Length > 0 ? candidates[0] : "";
        EditDistance += Levenshtein(top1.EnumerateRunes().ToArray(), goldRunes);
        if (top1 == gold) SentenceCorrect++;
        int checkCount = Math.Min(topN, candidates.Length);
        for (int i = 0; i < checkCount; i++)
        {
            if (candidates[i] == gold) { TopNCorrect++; break; }
        }
    }

    public readonly double SentenceAccuracy => Sentences == 0 ? 0 : (double)SentenceCorrect / Sentences;
    public readonly double CharacterAccuracy => GoldCharacters == 0 ? 1 : 1.0 - (double)EditDistance / GoldCharacters;
    public readonly double TopNAccuracy => Sentences == 0 ? 0 : (double)TopNCorrect / Sentences;

    private static int Levenshtein(Rune[] lhs, Rune[] rhs)
    {
        Rune[] a = lhs;
        Rune[] b = rhs;
        if (a.Length < b.Length) (a, b) = (b, a);
        int[] previous = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) previous[j] = j;
        int[] current = new int[b.Length + 1];

        for (int i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(previous[j] + 1, current[j - 1] + 1), previous[j - 1] + cost);
            }
            (previous, current) = (current, previous);
        }
        return previous[b.Length];
    }
}
