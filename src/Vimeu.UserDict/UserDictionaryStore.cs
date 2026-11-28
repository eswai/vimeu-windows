using System.Globalization;
using System.Text;

namespace Vimeu.UserDict;

public sealed class UserDictionaryStoreException(string message) : Exception(message);

/// <summary>
/// Reads and writes user dictionary edits as sorted UTF-8 TSV files in one directory
/// (format-compatible with macOS vimeu).
/// </summary>
public sealed class UserDictionaryStore
{
    public sealed class Snapshot
    {
        public Dictionary<WordKey, WordEdit> Words { get; }
        public Dictionary<CollocationKey, CollocationEdit> Collocations { get; }
        public Dictionary<ConnectionKey, ConnectionEdit> Connections { get; }

        public Snapshot(
            Dictionary<WordKey, WordEdit>? words = null,
            Dictionary<CollocationKey, CollocationEdit>? collocations = null,
            Dictionary<ConnectionKey, ConnectionEdit>? connections = null)
        {
            Words = words ?? [];
            Collocations = collocations ?? [];
            Connections = connections ?? [];
        }

        public bool IsEmpty => Words.Count == 0 && Collocations.Count == 0 && Connections.Count == 0;
    }

    private const string WordHeader = "reading\tsurface\tcost\tdisabled\tupdated_at";
    private const string CollocationHeader = "left\tright\tpolarity\tupdated_at";
    private const string ConnectionHeader = "left_pos\tright_pos\tcost\tdisabled\tupdated_at";
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public string DirectoryPath { get; }

    private string WordPath => Path.Combine(DirectoryPath, "user_word.tsv");
    private string CollocationPath => Path.Combine(DirectoryPath, "user_collocation.tsv");
    private string ConnectionPath => Path.Combine(DirectoryPath, "user_connection.tsv");

    public UserDictionaryStore(string directoryPath)
    {
        DirectoryPath = directoryPath;
    }

    public static string DefaultDirectory()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(appData, "Vimeu");
    }

    public Snapshot Load()
    {
        var snapshot = new Snapshot();

        foreach (string[] fields in ReadRows(WordPath))
        {
            if (fields.Length < 4) continue;
            long updatedAt = fields.Length > 4 && long.TryParse(fields[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out long ts) ? ts : 0;
            var edit = new WordEdit(
                reading: fields[0],
                surface: fields[1],
                cost: ParseOptionalCost(fields[2]),
                disabled: fields[3] == "1",
                updatedAt: updatedAt);
            if (edit.Reading.Length == 0 || edit.Surface.Length == 0) continue;
            snapshot.Words[edit.Key] = edit;
        }

        foreach (string[] fields in ReadRows(CollocationPath))
        {
            if (fields.Length < 2) continue;
            CollocationPolarity polarity;
            long updatedAt;
            if (fields.Length >= 4)
            {
                if (!CollocationPolarityExtensions.TryParse(fields[2], out polarity))
                    continue;
                updatedAt = long.TryParse(fields[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out long ts) ? ts : 0;
            }
            else
            {
                polarity = CollocationPolarity.Positive;
                updatedAt = fields.Length > 2 && long.TryParse(fields[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out long ts) ? ts : 0;
            }
            var edit = new CollocationEdit(fields[0], fields[1], polarity, updatedAt);
            if (edit.Left.Length == 0 || edit.Right.Length == 0) continue;
            snapshot.Collocations[edit.Key] = edit;
        }

        foreach (string[] fields in ReadRows(ConnectionPath))
        {
            if (fields.Length < 4) continue;
            long updatedAt = fields.Length > 4 && long.TryParse(fields[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out long ts) ? ts : 0;
            var edit = new ConnectionEdit(
                left: fields[0],
                right: fields[1],
                cost: ParseOptionalCost(fields[2]),
                disabled: fields[3] == "1",
                updatedAt: updatedAt);
            if (edit.Left.Length == 0 || edit.Right.Length == 0 || edit.EffectiveCost is null) continue;
            snapshot.Connections[edit.Key] = edit;
        }

        return snapshot;
    }

    public void SaveWords(IReadOnlyDictionary<WordKey, WordEdit> words)
    {
        var sorted = words.Values.ToList();
        sorted.Sort(static (a, b) =>
            a.Reading != b.Reading
                ? UserDictConstants.CompareUtf8(a.Reading, b.Reading)
                : UserDictConstants.CompareUtf8(a.Surface, b.Surface));

        var sb = new StringBuilder();
        sb.Append(WordHeader).Append('\n');
        foreach (WordEdit e in sorted)
        {
            ValidateField(e.Reading);
            ValidateField(e.Surface);
            string cost = e.Cost is int c ? c.ToString(CultureInfo.InvariantCulture) : "";
            sb.Append(e.Reading).Append('\t')
              .Append(e.Surface).Append('\t')
              .Append(cost).Append('\t')
              .Append(e.Disabled ? '1' : '0').Append('\t')
              .Append(e.UpdatedAt.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }
        WriteAtomically(sb.ToString(), WordPath);
    }

    public void SaveCollocations(IReadOnlyDictionary<CollocationKey, CollocationEdit> pairs)
    {
        var sorted = pairs.Values.ToList();
        sorted.Sort(static (a, b) =>
            a.Left != b.Left
                ? UserDictConstants.CompareUtf8(a.Left, b.Left)
                : UserDictConstants.CompareUtf8(a.Right, b.Right));

        var sb = new StringBuilder();
        sb.Append(CollocationHeader).Append('\n');
        foreach (CollocationEdit e in sorted)
        {
            ValidateField(e.Left);
            ValidateField(e.Right);
            sb.Append(e.Left).Append('\t')
              .Append(e.Right).Append('\t')
              .Append(e.Polarity.ToRawValue()).Append('\t')
              .Append(e.UpdatedAt.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }
        WriteAtomically(sb.ToString(), CollocationPath);
    }

    public void SaveConnections(IReadOnlyDictionary<ConnectionKey, ConnectionEdit> connections)
    {
        var sorted = connections.Values.ToList();
        sorted.Sort(static (a, b) =>
            a.Left != b.Left
                ? UserDictConstants.CompareUtf8(a.Left, b.Left)
                : UserDictConstants.CompareUtf8(a.Right, b.Right));

        var sb = new StringBuilder();
        sb.Append(ConnectionHeader).Append('\n');
        foreach (ConnectionEdit e in sorted)
        {
            ValidateField(e.Left);
            ValidateField(e.Right);
            string cost = e.Cost is int c ? c.ToString(CultureInfo.InvariantCulture) : "";
            sb.Append(e.Left).Append('\t')
              .Append(e.Right).Append('\t')
              .Append(cost).Append('\t')
              .Append(e.Disabled ? '1' : '0').Append('\t')
              .Append(e.UpdatedAt.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }
        WriteAtomically(sb.ToString(), ConnectionPath);
    }

    private static List<string[]> ReadRows(string path)
    {
        if (!File.Exists(path)) return [];
        string text = File.ReadAllText(path, Encoding.UTF8);
        var rows = new List<string[]>();
        bool skippedHeader = false;
        int start = 0;
        while (start < text.Length)
        {
            int nl = text.IndexOfAny(['\r', '\n'], start);
            int end = nl < 0 ? text.Length : nl;
            if (end > start)
            {
                if (!skippedHeader)
                {
                    skippedHeader = true;
                }
                else
                {
                    rows.Add(text[start..end].Split('\t'));
                }
            }
            if (nl < 0) break;
            start = nl + 1;
            if (text[nl] == '\r' && start < text.Length && text[start] == '\n')
                start++;
        }
        return rows;
    }

    private static int? ParseOptionalCost(string s) =>
        s.Length == 0
            ? null
            : int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : null;

    private static void ValidateField(string value)
    {
        if (value.Contains('\t') || value.Contains('\n') || value.Contains('\r'))
            throw new UserDictionaryStoreException($"タブや改行を含む文字列は保存できません: {value}");
    }

    private void WriteAtomically(string contents, string targetPath)
    {
        Directory.CreateDirectory(DirectoryPath);
        string tmpPath = $"{targetPath}.tmp.{Guid.NewGuid():N}";
        try
        {
            File.WriteAllText(tmpPath, contents, Utf8NoBom);
            File.Move(tmpPath, targetPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            throw;
        }
    }
}
