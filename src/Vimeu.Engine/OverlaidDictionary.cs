using System.Text;
using Vimeu.Dict;
using Vimeu.UserDict;

namespace Vimeu.Engine;

/// <summary>
/// Immutable effective dictionary layering user edits on top of the memory-mapped system dictionary.
/// </summary>
public sealed class OverlaidDictionary : IDictionarySource
{
    private readonly DicReader _system;
    private readonly Dictionary<WordKey, WordEdit> _words;
    private readonly HashSet<string> _editedSurfaces;
    private readonly Dictionary<int, Dictionary<string, List<(string Surface, int Cost)>>> _addedByLength;
    private readonly int _addedPosId;

    private readonly HashSet<CollocationKey> _collocations;
    private readonly HashSet<CollocationKey> _negativeCollocations;
    private readonly Dictionary<CollocationKey, CollocationEdit> _collocationEdits;

    private readonly Dictionary<int, int> _connections;
    private readonly bool[] _editedRids;
    private readonly Dictionary<ConnectionKey, ConnectionEdit> _connectionEdits;

    public IReadOnlySet<CollocationKey> Collocations => _collocations;
    public IReadOnlySet<CollocationKey> NegativeCollocations => _negativeCollocations;

    public OverlaidDictionary(DicReader system, UserDictionaryStore.Snapshot edits)
    {
        _system = system;
        _words = new Dictionary<WordKey, WordEdit>(edits.Words);
        _collocationEdits = new Dictionary<CollocationKey, CollocationEdit>(edits.Collocations);
        _connectionEdits = new Dictionary<ConnectionKey, ConnectionEdit>(edits.Connections);

        _collocations = [];
        _negativeCollocations = [];
        foreach (CollocationEdit e in edits.Collocations.Values)
        {
            if (e.Polarity == CollocationPolarity.Positive)
                _collocations.Add(e.Key);
            else
                _negativeCollocations.Add(CollocationKey.Unordered(e.Left, e.Right));
        }

        _editedSurfaces = new HashSet<string>(edits.Words.Count, StringComparer.Ordinal);
        foreach (WordKey key in edits.Words.Keys)
            _editedSurfaces.Add(key.Surface);

        _addedPosId = system.UnknownPosId;

        _connections = [];
        if (edits.Connections.Count > 0)
        {
            var idOf = new Dictionary<string, int>(system.PosCount, StringComparer.Ordinal);
            for (int id = 0; id < system.PosCount; id++)
                idOf[system.PosName(id)] = id;

            _editedRids = new bool[system.PosCount];
            foreach ((ConnectionKey key, ConnectionEdit edit) in edits.Connections)
            {
                if (edit.EffectiveCost is not int cost) continue;
                if (!idOf.TryGetValue(key.Left, out int rid) || !idOf.TryGetValue(key.Right, out int lid))
                    continue;
                _connections[rid * system.PosCount + lid] = cost;
                _editedRids[rid] = true;
            }
        }
        else
        {
            _editedRids = [];
        }

        _addedByLength = [];
        foreach ((WordKey key, WordEdit edit) in edits.Words)
        {
            if (edit.Cost is not int cost || edit.Disabled) continue;
            if (system.Tokens(key.Reading, key.Surface).Count > 0) continue;

            int length = 0;
            foreach (Rune _ in key.Reading.EnumerateRunes()) length++;
            if (length <= 0 || length > DicFormat.MaxReadingLength) continue;

            if (!_addedByLength.TryGetValue(length, out Dictionary<string, List<(string Surface, int Cost)>>? byReading))
            {
                byReading = new Dictionary<string, List<(string Surface, int Cost)>>(StringComparer.Ordinal);
                _addedByLength[length] = byReading;
            }
            if (!byReading.TryGetValue(key.Reading, out List<(string Surface, int Cost)>? list))
            {
                list = [];
                byReading[key.Reading] = list;
            }
            list.Add((key.Surface, cost));
        }

        foreach (Dictionary<string, List<(string Surface, int Cost)>> byReading in _addedByLength.Values)
        {
            foreach (List<(string Surface, int Cost)> list in byReading.Values)
            {
                list.Sort(static (a, b) =>
                    a.Cost != b.Cost
                        ? a.Cost.CompareTo(b.Cost)
                        : Utf8Order.Compare(a.Surface, b.Surface));
            }
        }
    }

    // ── IDictionarySource ───────────────────────────────────────────────────

    public byte[] Encode(string reading) => _system.Encode(reading);

    public void ForEachToken(ReadOnlySpan<byte> codes, int from, LatticeTokenAction body)
    {
        Dictionary<int, string>? decoded = null;
        byte[]? codesCopy = null;

        string DecodeReading(int length, ReadOnlySpan<byte> span)
        {
            decoded ??= [];
            if (decoded.TryGetValue(length, out string? cached)) return cached;
            string text = _system.Decode(span.Slice(from, length));
            decoded[length] = text;
            return text;
        }

        if (_editedSurfaces.Count > 0 || _addedByLength.Count > 0)
            codesCopy = codes.ToArray();

        _system.CommonPrefixSearch(codes, from, (length, readingId) =>
        {
            _system.ForEachTokenField(readingId, (surface, cost, lid, rid) =>
            {
                if (!_editedSurfaces.Contains(surface))
                {
                    body(length, surface, cost, lid, rid);
                    return;
                }
                string readingText = DecodeReading(length, codesCopy!);
                if (!_words.TryGetValue(new WordKey(readingText, surface), out WordEdit? edit))
                {
                    body(length, surface, cost, lid, rid);
                    return;
                }
                if (edit.Disabled) return;
                body(length, surface, edit.Cost ?? cost, lid, rid);
            });
        });

        if (_addedByLength.Count == 0) return;
        int remaining = codes.Length - from;
        foreach ((int length, Dictionary<string, List<(string Surface, int Cost)>> byReading) in _addedByLength)
        {
            if (length > remaining) continue;
            string readingText = DecodeReading(length, codesCopy!);
            if (!byReading.TryGetValue(readingText, out List<(string Surface, int Cost)>? entries)) continue;
            foreach ((string surface, int cost) in entries)
                body(length, surface, cost, _addedPosId, _addedPosId);
        }
    }

    public int TransitionCost(int rid, int lid)
    {
        if ((uint)rid < (uint)_editedRids.Length && _editedRids[rid] &&
            _connections.TryGetValue(rid * _system.PosCount + lid, out int edited))
        {
            return edited;
        }
        return _system.TransitionCost(rid, lid);
    }

    public int PrefixPenalty(int lid) => _system.PrefixPenalty(lid);
    public int SuffixPenalty(int rid) => _system.SuffixPenalty(rid);
    public int PosCount => _system.PosCount;
    public int UnknownPosId => _system.UnknownPosId;
    public string PosName(int id) => _system.PosName(id);

    public DictionaryStatistics Statistics => new(
        Readings: _system.ReadingCount,
        Tokens: _system.TokenCount,
        PosCount: _system.PosCount,
        UserWordEdits: _words.Count,
        UserConnectionEdits: _connections.Count);

    // ── Provenance & effective values for tuning UI ─────────────────────────

    public int? SystemCost(string reading, string surface)
    {
        List<DicToken> tokens = _system.Tokens(reading, surface);
        if (tokens.Count == 0) return null;
        int min = tokens[0].Cost;
        for (int i = 1; i < tokens.Count; i++)
            if (tokens[i].Cost < min) min = tokens[i].Cost;
        return min;
    }

    public List<int> SystemPosIds(string reading, string surface)
    {
        List<DicToken> tokens = _system.Tokens(reading, surface);
        tokens.Sort(static (a, b) => a.Cost.CompareTo(b.Cost));
        var ids = new List<int>(tokens.Count);
        foreach (DicToken t in tokens) ids.Add(t.Lid);
        return ids;
    }

    public WordEdit? GetWordEdit(string reading, string surface) =>
        _words.TryGetValue(new WordKey(reading, surface), out WordEdit? e) ? e : null;

    public int? EffectiveCost(string reading, string surface)
    {
        if (GetWordEdit(reading, surface) is WordEdit edit)
        {
            if (edit.Disabled) return null;
            if (edit.Cost is int c) return c;
        }
        return SystemCost(reading, surface);
    }

    public IReadOnlyCollection<WordEdit> AllWordEdits => _words.Values;

    public int SystemTransitionCost(int rid, int lid) => _system.TransitionCost(rid, lid);

    public ConnectionKey GetConnectionKey(int rid, int lid) => new(_system.PosName(rid), _system.PosName(lid));

    public ConnectionEdit? GetConnectionEdit(int rid, int lid) =>
        _connectionEdits.TryGetValue(GetConnectionKey(rid, lid), out ConnectionEdit? e) ? e : null;

    public List<ConnectionEdit> AllConnectionEdits
    {
        get
        {
            var list = _connectionEdits.Values.ToList();
            list.Sort(static (a, b) =>
            {
                int cmp = b.UpdatedAt.CompareTo(a.UpdatedAt);
                if (cmp != 0) return cmp;
                cmp = Utf8Order.Compare(a.Left, b.Left);
                return cmp != 0 ? cmp : Utf8Order.Compare(a.Right, b.Right);
            });
            return list;
        }
    }

    public List<CollocationEdit> AllCollocations
    {
        get
        {
            var list = _collocationEdits.Values.ToList();
            list.Sort(static (a, b) =>
            {
                int cmp = b.UpdatedAt.CompareTo(a.UpdatedAt);
                if (cmp != 0) return cmp;
                cmp = Utf8Order.Compare(a.Left, b.Left);
                return cmp != 0 ? cmp : Utf8Order.Compare(a.Right, b.Right);
            });
            return list;
        }
    }
}
