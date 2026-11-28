using System.Text;
using Vimeu.Dict;
using Vimeu.UserDict;

namespace Vimeu.Engine;

public sealed record WordKnob(
    string Reading,
    string Surface,
    int Cost,
    int? BaseCost,
    IReadOnlyList<string> PosNames,
    bool UserOverride,
    bool Deleted)
{
    public string Id => $"{Reading}\t{Surface}";
}

public sealed record ConnectionKnob(
    int Index,
    string? Left,
    string? Right,
    int Rid,
    int Lid,
    string LeftPos,
    string RightPos,
    int Cost,
    int BaseCost,
    bool UserOverride,
    bool Disabled)
{
    public int Id => Index;
}

/// <summary>
/// Owns the user's dictionary edits: applies changes, persists immediately to TSV,
/// and atomically publishes new immutable <see cref="OverlaidDictionary"/> snapshots.
/// </summary>
public sealed class DictionaryEditor
{
    private readonly DicReader _system;
    private readonly UserDictionaryStore _store;
    private readonly Lock _lock = new();

    private readonly UserDictionaryStore.Snapshot _snapshot;
    private OverlaidDictionary _overlay;
    private readonly bool _loadFailed;
    private string? _lastError;

    public string? LastError
    {
        get { lock (_lock) return _lastError; }
    }

    public OverlaidDictionary Dictionary
    {
        get { lock (_lock) return _overlay; }
    }

    public DictionaryEditor(DicReader system, UserDictionaryStore store)
    {
        _system = system;
        _store = store;
        try
        {
            _snapshot = store.Load();
            _overlay = new OverlaidDictionary(system, _snapshot);
        }
        catch (Exception ex)
        {
            _snapshot = new UserDictionaryStore.Snapshot();
            _overlay = new OverlaidDictionary(system, _snapshot);
            _loadFailed = true;
            _lastError = $"ユーザー辞書の読み込みに失敗しました（保護のため保存を停止しています）: {ex.Message}";
        }
    }

    // ── Word edits ──────────────────────────────────────────────────────────

    public void SetWordCost(string reading, string surface, int cost)
    {
        if (!IsValidField(reading) || !IsValidField(surface))
        {
            SetError("タブや改行、または空の読み・表記は保存できません");
            return;
        }
        var key = new WordKey(reading, surface);
        MutateWords((words, _) =>
        {
            bool disabled = words.TryGetValue(key, out WordEdit? existing) && existing.Disabled;
            words[key] = new WordEdit(reading, surface, cost, disabled);
        });
    }

    public void BoostWord(string reading, string surface, int steps)
    {
        if (!IsValidField(reading) || !IsValidField(surface))
        {
            SetError("タブや改行、または空の読み・表記は保存できません");
            return;
        }
        var key = new WordKey(reading, surface);
        MutateWords((words, overlay) =>
        {
            int current = overlay.EffectiveCost(reading, surface)
                ?? (words.TryGetValue(key, out WordEdit? ex) ? ex.Cost : null)
                ?? Lattice.UnknownCost;
            int next = UserDictConstants.ClampCost(current - steps * UserDictConstants.CostStep);
            bool disabled = words.TryGetValue(key, out WordEdit? existing) && existing.Disabled;
            words[key] = new WordEdit(reading, surface, next, disabled);
        });
    }

    public void DeleteWord(string reading, string surface)
    {
        var key = new WordKey(reading, surface);
        bool inSystem = _system.Tokens(reading, surface).Count > 0;
        MutateWords((words, _) =>
        {
            if (!inSystem)
            {
                words.Remove(key);
                return;
            }
            int? cost = words.TryGetValue(key, out WordEdit? existing) ? existing.Cost : null;
            words[key] = new WordEdit(reading, surface, cost, disabled: true);
        });
    }

    public void ReviveWord(string reading, string surface)
    {
        var key = new WordKey(reading, surface);
        MutateWords((words, _) =>
        {
            if (!words.TryGetValue(key, out WordEdit? existing)) return;
            if (existing.Cost is not int cost)
            {
                words.Remove(key);
                return;
            }
            words[key] = new WordEdit(reading, surface, cost, disabled: false);
        });
    }

    public void ResetWord(string reading, string surface)
    {
        MutateWords((words, _) => words.Remove(new WordKey(reading, surface)));
    }

    // ── Collocation edits ───────────────────────────────────────────────────

    public void AddCollocation(string left, string right, CollocationPolarity polarity = CollocationPolarity.Positive)
    {
        left = left.Trim();
        right = right.Trim();
        if (!IsValidField(left) || !IsValidField(right)) return;

        MutateCollocations(pairs =>
        {
            CollocationKey storedKey = polarity == CollocationPolarity.Negative
                ? CollocationKey.Unordered(left, right)
                : new CollocationKey(left, right);

            var toRemove = new List<CollocationKey>();
            foreach ((CollocationKey key, CollocationEdit existing) in pairs)
            {
                if (existing.Polarity != polarity &&
                    (key.IsUnorderedMatch(storedKey) || storedKey.IsUnorderedMatch(key)))
                {
                    toRemove.Add(key);
                }
            }
            foreach (CollocationKey key in toRemove)
                pairs.Remove(key);

            var edit = new CollocationEdit(storedKey.Left, storedKey.Right, polarity);
            pairs[edit.Key] = edit;
        });
    }

    public void AddPositiveCollocation(string left, string right) =>
        AddCollocation(left, right, CollocationPolarity.Positive);

    public void AddNegativeCollocation(string left, string right) =>
        AddCollocation(left, right, CollocationPolarity.Negative);

    public void RemoveCollocation(string left, string right)
    {
        var key = new CollocationKey(left, right);
        MutateCollocations(pairs =>
        {
            pairs.Remove(key);
            var toRemove = new List<CollocationKey>();
            foreach ((CollocationKey storedKey, CollocationEdit edit) in pairs)
            {
                if (edit.Polarity == CollocationPolarity.Negative && storedKey.IsUnorderedMatch(key))
                    toRemove.Add(storedKey);
            }
            foreach (CollocationKey k in toRemove)
                pairs.Remove(k);
        });
    }

    public List<CollocationEdit> Collocations => Dictionary.AllCollocations;

    public List<CollocationEdit> PositiveCollocations =>
        Collocations.Where(static c => c.Polarity == CollocationPolarity.Positive).ToList();

    public List<CollocationEdit> NegativeCollocations =>
        Collocations.Where(static c => c.Polarity == CollocationPolarity.Negative).ToList();

    public bool CanIndexReading(string reading)
    {
        int count = 0;
        foreach (Rune _ in reading.EnumerateRunes()) count++;
        if (count <= 0 || count > DicFormat.MaxReadingLength) return false;
        byte[] codes = Dictionary.Encode(reading);
        return codes.Length == count && !codes.Contains((byte)0);
    }

    public List<string> CollocationChoices(IReadOnlyList<Candidate> candidates)
    {
        OverlaidDictionary overlay = Dictionary;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var choices = new List<string>();
        foreach (Candidate candidate in candidates)
        {
            foreach (int index in Collocation.ContentWordIndices(candidate.Segments, overlay))
            {
                string surface = candidate.Segments[index].Surface;
                if (seen.Add(surface))
                    choices.Add(surface);
            }
        }
        return choices;
    }

    // ── Connection edits ────────────────────────────────────────────────────

    public void SetConnectionCost(int rid, int lid, int cost)
    {
        MutateConnections((connections, overlay) =>
        {
            ConnectionKey key = overlay.GetConnectionKey(rid, lid);
            connections[key] = new ConnectionEdit(key.Left, key.Right, cost, disabled: false);
        });
    }

    public void BoostConnection(int rid, int lid, int steps)
    {
        MutateConnections((connections, overlay) =>
        {
            int current = overlay.TransitionCost(rid, lid);
            int next = UserDictConstants.ClampCost(current - steps * UserDictConstants.CostStep);
            ConnectionKey key = overlay.GetConnectionKey(rid, lid);
            connections[key] = new ConnectionEdit(key.Left, key.Right, next, disabled: false);
        });
    }

    public void DisableConnection(int rid, int lid)
    {
        MutateConnections((connections, overlay) =>
        {
            ConnectionKey key = overlay.GetConnectionKey(rid, lid);
            int? cost = connections.TryGetValue(key, out ConnectionEdit? existing) ? existing.Cost : null;
            connections[key] = new ConnectionEdit(key.Left, key.Right, cost, disabled: true);
        });
    }

    public void ReviveConnection(int rid, int lid)
    {
        MutateConnections((connections, overlay) =>
        {
            ConnectionKey key = overlay.GetConnectionKey(rid, lid);
            if (!connections.TryGetValue(key, out ConnectionEdit? existing)) return;
            if (existing.Cost is not int cost)
            {
                connections.Remove(key);
                return;
            }
            connections[key] = new ConnectionEdit(key.Left, key.Right, cost, disabled: false);
        });
    }

    public void ResetConnection(int rid, int lid)
    {
        MutateConnections((connections, overlay) =>
            connections.Remove(overlay.GetConnectionKey(rid, lid)));
    }

    public List<ConnectionEdit> ConnectionEdits => Dictionary.AllConnectionEdits;

    public List<ConnectionKnob> ConnectionKnobs(Candidate candidate)
    {
        OverlaidDictionary overlay = Dictionary;
        var knobs = new List<ConnectionKnob>(candidate.Boundaries.Count);
        foreach (Boundary b in candidate.Boundaries)
        {
            ConnectionEdit? edit = overlay.GetConnectionEdit(b.Rid, b.Lid);
            knobs.Add(new ConnectionKnob(
                Index: b.Index,
                Left: b.Left?.Surface,
                Right: b.Right?.Surface,
                Rid: b.Rid,
                Lid: b.Lid,
                LeftPos: overlay.PosName(b.Rid),
                RightPos: overlay.PosName(b.Lid),
                Cost: b.Cost,
                BaseCost: overlay.SystemTransitionCost(b.Rid, b.Lid),
                UserOverride: edit?.Cost is not null,
                Disabled: edit?.Disabled ?? false));
        }
        return knobs;
    }

    public List<WordKnob> WordKnobs(IReadOnlyList<Candidate> candidates, string reading)
    {
        OverlaidDictionary overlay = Dictionary;
        var seen = new HashSet<WordKey>();
        var knobs = new List<WordKnob>();

        foreach (Candidate candidate in candidates)
        {
            foreach (Segment seg in candidate.Segments)
            {
                var key = new WordKey(seg.Reading, seg.Surface);
                if (seen.Add(key))
                    knobs.Add(BuildWordKnob(seg.Reading, seg.Surface, overlay));
            }
        }

        foreach (WordEdit edit in overlay.AllWordEdits)
        {
            if (!edit.Disabled) continue;
            WordKey key = edit.Key;
            if (!seen.Contains(key) && reading.Contains(edit.Reading, StringComparison.Ordinal))
            {
                seen.Add(key);
                knobs.Add(BuildWordKnob(edit.Reading, edit.Surface, overlay));
            }
        }

        knobs.Sort(static (a, b) =>
        {
            int cmp = a.Cost.CompareTo(b.Cost);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.Id, b.Id);
        });
        return knobs;
    }

    private static WordKnob BuildWordKnob(string reading, string surface, OverlaidDictionary overlay)
    {
        WordEdit? edit = overlay.GetWordEdit(reading, surface);
        int? baseCost = overlay.SystemCost(reading, surface);
        List<int> posIds = overlay.SystemPosIds(reading, surface);
        var posNames = new string[posIds.Count];
        for (int i = 0; i < posIds.Count; i++)
            posNames[i] = overlay.PosName(posIds[i]);

        return new WordKnob(
            Reading: reading,
            Surface: surface,
            Cost: edit?.Cost ?? baseCost ?? Lattice.UnknownCost,
            BaseCost: baseCost,
            PosNames: posNames,
            UserOverride: edit?.Cost is not null,
            Deleted: edit?.Disabled ?? false);
    }

    // ── Plumbing ────────────────────────────────────────────────────────────

    private static bool IsValidField(string value) =>
        value.Length > 0 && !value.Contains('\t') && !value.Contains('\n') && !value.Contains('\r');

    private void SetError(string message)
    {
        lock (_lock) _lastError = message;
    }

    private void MutateWords(Action<Dictionary<WordKey, WordEdit>, OverlaidDictionary> body)
    {
        lock (_lock)
        {
            if (_loadFailed) return;
            body(_snapshot.Words, _overlay);
            _overlay = new OverlaidDictionary(_system, _snapshot);
            RecordLocked(() => _store.SaveWords(_snapshot.Words));
        }
    }

    private void MutateCollocations(Action<Dictionary<CollocationKey, CollocationEdit>> body)
    {
        lock (_lock)
        {
            if (_loadFailed) return;
            body(_snapshot.Collocations);
            _overlay = new OverlaidDictionary(_system, _snapshot);
            RecordLocked(() => _store.SaveCollocations(_snapshot.Collocations));
        }
    }

    private void MutateConnections(Action<Dictionary<ConnectionKey, ConnectionEdit>, OverlaidDictionary> body)
    {
        lock (_lock)
        {
            if (_loadFailed) return;
            body(_snapshot.Connections, _overlay);
            _overlay = new OverlaidDictionary(_system, _snapshot);
            RecordLocked(() => _store.SaveConnections(_snapshot.Connections));
        }
    }

    private void RecordLocked(Action work)
    {
        try
        {
            work();
            _lastError = null;
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
        }
    }
}
