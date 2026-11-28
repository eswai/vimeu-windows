using System.Globalization;
using System.Text;
using Vimeu.Dict;
using Vimeu.DictBuild;

const string Usage = """
usage: vimeu-dictbuild <command> [options]

  pack     Mozc's src/data -> vimeu.dic
             --mozc-data <dir>  a copy of mozc/src/data (default: dict/mozc)
             --out <path>       output .dic
             --extra <glob>     extra Mozc-format dictionary files (e.g. Mozc UT)
             --extra-pos <id>   POS id for extra entries whose lid/rid is 0000

  inspect  print the contents of a .dic
             <path>             the dictionary to inspect
             --sample <n>       also print n sample readings (default 0)

  verify   check a .dic against the Mozc data it was built from
             --dic <path>       the dictionary to check
             --mozc-data <dir>  the same src/data copy
             --sample <n>       connection-matrix cells to spot-check (default 100000)
""";

if (args.Length == 0)
{
    Console.WriteLine(Usage);
    return 2;
}

string command = args[0];
if (command is "-h" or "--help" or "help")
{
    Console.WriteLine(Usage);
    return 0;
}

try
{
    var parsed = new CliArgs(args[1..]);
    switch (command)
    {
        case "pack":
            CommandPack(parsed);
            break;
        case "inspect":
            CommandInspect(parsed);
            break;
        case "verify":
            CommandVerify(parsed);
            break;
        default:
            return Fail($"unknown command '{command}'\n\n{Usage}");
    }
    return 0;
}
catch (Exception ex)
{
    return Fail(ex.Message);
}

static int Fail(string message)
{
    Console.Error.WriteLine($"vimeu-dictbuild: {message}");
    return 1;
}

static string[] ExpandGlob(string pattern)
{
    string? dir = Path.GetDirectoryName(pattern);
    string filePattern = Path.GetFileName(pattern);
    if (string.IsNullOrEmpty(dir)) dir = ".";
    if (!Directory.Exists(dir) || string.IsNullOrEmpty(filePattern)) return [];
    return [.. Directory.GetFiles(dir, filePattern).OrderBy(static p => p, StringComparer.Ordinal)];
}

static string HumanBytes(long n)
{
    string[] units = ["B", "KB", "MB", "GB"];
    double value = n;
    int unit = 0;
    while (value >= 1024 && unit < units.Length - 1)
    {
        value /= 1024;
        unit++;
    }
    return unit == 0
        ? $"{n} B"
        : string.Create(CultureInfo.InvariantCulture, $"{value:F1} {units[unit]}");
}

static void CommandPack(CliArgs parsed)
{
    string root = parsed.Optional("mozc-data") ?? Path.Combine("dict", "mozc");
    string outPath = parsed.Required("out");
    var paths = new MozcData.Paths(root);

    string[] posNames = MozcData.LoadPosNames(paths.IdDef);
    int unknownPosId = MozcData.UnknownPosId(posNames);
    Console.WriteLine($"id.def: {posNames.Length} POS ids, unknown_id = {unknownPosId} ({posNames[unknownPosId]})");

    short[] connection = MozcData.LoadConnection(paths.Connection, posNames.Length);
    Console.WriteLine($"connection: {posNames.Length}^2 = {connection.Length} costs");

    (ushort[] prefixPenalty, ushort[] suffixPenalty) = MozcData.LoadBoundaryPenalties(paths.Boundary, posNames);
    Console.WriteLine($"boundary.def: {prefixPenalty.Count(static x => x > 0)} prefix, {suffixPenalty.Count(static x => x > 0)} suffix penalties");

    var files = new List<string>(paths.Dictionaries);
    foreach (string f in files)
        Console.WriteLine($"  read {Path.GetFileName(f)}");

    (Dictionary<MozcData.Entry, int> entries, MozcData.EntryStats stats) = MozcData.LoadEntries(files);

    if (parsed.Optional("extra") is string extra)
    {
        string[] extraFiles = ExpandGlob(extra);
        if (extraFiles.Length == 0)
            throw new MozcData.FailureException("--extra matched no files");

        int extraPos = int.TryParse(parsed.Optional("extra-pos"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int ep)
            ? ep
            : unknownPosId;
        Console.WriteLine($"extra: {extraFiles.Length} files, POS {extraPos} for lid/rid 0000 (accuracy will suffer)");
        (Dictionary<MozcData.Entry, int> extraEntries, MozcData.EntryStats extraStats) = MozcData.LoadEntries(extraFiles, extraPos);
        foreach ((MozcData.Entry key, int cost) in extraEntries)
        {
            entries.TryAdd(key, cost);
        }
        stats.Lines += extraStats.Lines;
        stats.Malformed += extraStats.Malformed;
        stats.NonKana += extraStats.NonKana;
        files.AddRange(extraFiles);
    }

    var writer = new DicWriter();
    writer.SetPosTable(posNames, connection, prefixPenalty, suffixPenalty, unknownPosId);
    foreach ((MozcData.Entry entry, int cost) in entries)
    {
        writer.Add(entry.Reading, entry.Surface, cost, entry.Lid, entry.Rid);
    }

    DicWriter.Stats written = writer.Write(outPath);
    Console.WriteLine($"""
        read {stats.Lines} lines from {files.Count} files (malformed {stats.Malformed}, non-kana {stats.NonKana})
        wrote {outPath} ({HumanBytes(written.FileSize)})
          readings          {written.ReadingCount}
          tokens            {written.TokenCount}
          unique surfaces   {written.SurfaceCount}
          POS ids           {written.PosCount}
          dropped (reading > {DicFormat.MaxReadingLength} kana)  {written.DroppedLongReadings}
        """);
}

static void CommandInspect(CliArgs parsed)
{
    if (parsed.Positional.Count == 0)
        throw new MozcData.FailureException("inspect needs a .dic path");

    string path = parsed.Positional[0];
    using var dic = new DicReader(path, verifyContentHash: true);

    Console.WriteLine($"""
        {path}
          size              {HumanBytes(dic.FileSize)}
          readings          {dic.ReadingCount}
          tokens            {dic.TokenCount}
          POS ids           {dic.PosCount}
          unknown_id        {dic.UnknownPosId} ({dic.PosName(dic.UnknownPosId)})
          content hash      ok
        """);

    int sample = int.TryParse(parsed.Optional("sample"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int s) ? s : 0;
    if (sample <= 0 || dic.ReadingCount <= 0) return;

    Console.WriteLine("  sample:");
    int stride = Math.Max(1, dic.ReadingCount / sample);
    int printed = 0;
    for (int id = 0; id < dic.ReadingCount && printed < sample; id += stride, printed++)
    {
        IEnumerable<string> rendered = dic.Tokens(id).Take(3).Select(static t => $"{t.Surface} {t.Cost} [{t.Lid}/{t.Rid}]");
        Console.WriteLine($"    {dic.Reading(id)}\t{string.Join(", ", rendered)}");
    }
}

static void CommandVerify(CliArgs parsed)
{
    using var dic = new DicReader(parsed.Required("dic"), verifyContentHash: true);
    string root = parsed.Optional("mozc-data") ?? Path.Combine("dict", "mozc");
    var paths = new MozcData.Paths(root);
    int failures = 0;

    void Check(bool condition, Func<string> message)
    {
        if (condition) return;
        failures++;
        if (failures <= 10) Console.WriteLine($"  {message()}");
    }

    string[] posNames = MozcData.LoadPosNames(paths.IdDef);
    Check(dic.PosCount == posNames.Length, () => $"posCount {dic.PosCount} vs {posNames.Length}");
    for (int id = 0; id < posNames.Length; id++)
    {
        int captured = id;
        Check(dic.PosName(captured) == posNames[captured], () => $"posName({captured}) = {dic.PosName(captured)}, expected {posNames[captured]}");
    }
    Console.WriteLine($"checked {posNames.Length} POS names");

    short[] connection = MozcData.LoadConnection(paths.Connection, posNames.Length);
    int sampleSize = int.TryParse(parsed.Optional("sample"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int ss) ? ss : 100_000;
    int n = posNames.Length;
    int step = Math.Max(1, (n * n) / Math.Max(sampleSize, 1));
    int checkedCells = 0;
    for (int flat = 0; flat < n * n; flat += step)
    {
        int rid = flat / n;
        int lid = flat % n;
        short expected = connection[flat];
        Check(dic.TransitionCost(rid, lid) == expected, () => $"trans({rid}, {lid}) = {dic.TransitionCost(rid, lid)}, expected {expected}");
        checkedCells++;
    }
    Console.WriteLine($"checked {checkedCells} connection cells");

    (ushort[] prefixPenalty, ushort[] suffixPenalty) = MozcData.LoadBoundaryPenalties(paths.Boundary, posNames);
    int minPos = Math.Min(dic.PosCount, posNames.Length);
    for (int id = 0; id < minPos; id++)
    {
        int captured = id;
        Check(dic.PrefixPenalty(captured) == prefixPenalty[captured], () => $"prefixPenalty({captured})");
        Check(dic.SuffixPenalty(captured) == suffixPenalty[captured], () => $"suffixPenalty({captured})");
    }
    Console.WriteLine($"checked {posNames.Length} boundary penalties");

    (Dictionary<MozcData.Entry, int> entries, _) = MozcData.LoadEntries(paths.Dictionaries);
    int checkedTokens = 0;
    int tokenStep = Math.Max(1, entries.Count / Math.Max(sampleSize, 1));
    int idx = 0;
    foreach ((MozcData.Entry entry, int cost) in entries)
    {
        if (idx++ % tokenStep != 0) continue;
        int scalarCount = 0;
        foreach (Rune _ in entry.Reading.EnumerateRunes()) scalarCount++;
        if (scalarCount > DicFormat.MaxReadingLength) continue;

        List<DicToken> tokens = dic.Tokens(entry.Reading, entry.Surface);
        Check(
            tokens.Any(t => t.Cost == cost && t.Lid == entry.Lid && t.Rid == entry.Rid),
            () => $"missing {entry.Reading} -> {entry.Surface} {cost} [{entry.Lid}/{entry.Rid}]");
        checkedTokens++;
    }
    Console.WriteLine($"checked {checkedTokens} word tokens");

    if (failures > 0)
        throw new MozcData.FailureException($"{failures} mismatches");

    Console.WriteLine("all checks passed");
}

internal sealed class CliArgs
{
    private readonly Dictionary<string, string> _flags = new(StringComparer.Ordinal);
    public List<string> Positional { get; } = [];

    public CliArgs(string[] argv)
    {
        int i = 0;
        while (i < argv.Length)
        {
            string arg = argv[i];
            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                if (i + 1 >= argv.Length)
                    throw new MozcData.FailureException($"missing value for {arg}");
                _flags[arg[2..]] = argv[i + 1];
                i += 2;
            }
            else
            {
                Positional.Add(arg);
                i++;
            }
        }
    }

    public string? Optional(string name) => _flags.TryGetValue(name, out string? v) ? v : null;

    public string Required(string name) =>
        Optional(name) ?? throw new MozcData.FailureException($"missing required option --{name}");
}
