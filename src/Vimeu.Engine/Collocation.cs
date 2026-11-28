using Vimeu.UserDict;

namespace Vimeu.Engine;

/// <summary>
/// Word-to-word co-occurrence layered on top of Mozc's cost model.
/// Positive pairs give a bounded -3453 bonus within the 3453 cost window;
/// negative pairs act as an unordered hard exclusion filter.
/// </summary>
public static class Collocation
{
    public static bool IsContentWord(string posName)
    {
        string[] parts = posName.Split(',');
        if (parts.Length == 0) return false;
        switch (parts[0])
        {
            case "助詞":
            case "助動詞":
            case "記号":
            case "接頭詞":
            case "BOS/EOS":
            case "フィラー":
            case "その他":
                return false;
        }
        if (parts.Length <= 1) return true;
        return parts[1] is not ("非自立" or "接尾" or "動詞非自立的");
    }

    internal static bool IsHostlessCandidate(string posName)
    {
        string[] parts = posName.Split(',');
        return parts.Length > 1 && parts[1] == "接尾";
    }

    public static List<int> ContentWordIndices(IReadOnlyList<Segment> segments, IDictionarySource dictionary)
    {
        var posNames = new string[segments.Count];
        for (int i = 0; i < segments.Count; i++)
            posNames[i] = dictionary.PosName(segments[i].Lid);

        var indices = new List<int>();
        for (int i = 0; i < segments.Count; i++)
        {
            if (IsContentWord(posNames[i]))
            {
                indices.Add(i);
            }
            else if (IsHostlessCandidate(posNames[i]) && (i == 0 || !IsContentWord(posNames[i - 1])))
            {
                indices.Add(i);
            }
        }
        return indices;
    }

    public static List<CollocationKey> Pairs(IReadOnlyList<Segment> segments, IDictionarySource dictionary)
    {
        List<int> content = ContentWordIndices(segments, dictionary);
        if (content.Count <= 1) return [];
        var result = new List<CollocationKey>(content.Count - 1);
        for (int i = 0; i < content.Count - 1; i++)
            result.Add(new CollocationKey(segments[content[i]].Surface, segments[content[i + 1]].Surface));
        return result;
    }

    public static bool ContainsNegativePair(
        IReadOnlyList<Segment> segments,
        IReadOnlySet<CollocationKey> table,
        IDictionarySource dictionary)
    {
        _ = dictionary;
        var surfaces = new string[segments.Count];
        for (int i = 0; i < segments.Count; i++)
            surfaces[i] = segments[i].Surface;
        return ContainsNegativePair(surfaces, table);
    }

    public static bool ContainsNegativePair(IReadOnlyList<string> surfaces, IReadOnlySet<CollocationKey> table)
    {
        if (table.Count == 0) return false;
        return new NegativePairFilter(table).Matches(surfaces);
    }

    internal sealed class NegativePairFilter
    {
        private readonly HashSet<CollocationKey> _normalizedPairs;
        private readonly HashSet<string> _surfaces;

        public NegativePairFilter(IReadOnlySet<CollocationKey> table)
        {
            _normalizedPairs = new HashSet<CollocationKey>(table.Count);
            _surfaces = new HashSet<string>(table.Count * 2, StringComparer.Ordinal);
            foreach (CollocationKey key in table)
            {
                _normalizedPairs.Add(CollocationKey.Unordered(key.Left, key.Right));
                _surfaces.Add(key.Left);
                _surfaces.Add(key.Right);
            }
        }

        public bool Matches(IReadOnlyList<string> candidateSurfaces)
        {
            if (_normalizedPairs.Count == 0) return false;
            List<string>? hit = null;
            for (int i = 0; i < candidateSurfaces.Count; i++)
            {
                string surface = candidateSurfaces[i];
                if (!_surfaces.Contains(surface)) continue;
                if (hit is not null)
                {
                    for (int j = 0; j < hit.Count; j++)
                    {
                        if (_normalizedPairs.Contains(CollocationKey.Unordered(hit[j], surface)))
                            return true;
                    }
                }
                else
                {
                    hit = [];
                }
                hit.Add(surface);
            }
            return false;
        }
    }

    internal static List<Candidate> Rerank(
        IReadOnlyList<Candidate> candidates,
        IReadOnlySet<CollocationKey> pairs,
        IReadOnlySet<CollocationKey> negativePairs,
        IDictionarySource dictionary)
    {
        List<Candidate> allowed;
        if (negativePairs.Count == 0)
        {
            allowed = candidates is List<Candidate> l ? [.. l] : [.. candidates];
        }
        else
        {
            var filter = new NegativePairFilter(negativePairs);
            allowed = new List<Candidate>(candidates.Count);
            for (int i = 0; i < candidates.Count; i++)
            {
                Candidate c = candidates[i];
                var surfaces = new string[c.Segments.Count];
                for (int j = 0; j < c.Segments.Count; j++)
                    surfaces[j] = c.Segments[j].Surface;
                if (!filter.Matches(surfaces))
                    allowed.Add(c);
            }
        }

        if (pairs.Count == 0 || allowed.Count == 0)
            return allowed;

        long ceilingLong = (long)allowed[0].Cost + UserDictConstants.CollocationWindow;
        int ceiling = ceilingLong > int.MaxValue ? int.MaxValue : (int)ceilingLong;

        var scored = new (Candidate Candidate, int OriginalIndex)[allowed.Count];
        for (int i = 0; i < allowed.Count; i++)
        {
            Candidate c = allowed[i];
            if (c.Cost <= ceiling)
            {
                List<CollocationKey> candidatePairs = Pairs(c.Segments, dictionary);
                List<CollocationKey>? matched = null;
                foreach (CollocationKey p in candidatePairs)
                {
                    if (pairs.Contains(p))
                    {
                        matched ??= [];
                        matched.Add(p);
                    }
                }
                if (matched is not null)
                {
                    c = c.CreditingCollocations(matched, -UserDictConstants.CollocationBonus * matched.Count);
                }
            }
            scored[i] = (c, i);
        }

        Array.Sort(scored, static (a, b) =>
        {
            int cmp = a.Candidate.Cost.CompareTo(b.Candidate.Cost);
            return cmp != 0 ? cmp : a.OriginalIndex.CompareTo(b.OriginalIndex);
        });

        var result = new List<Candidate>(scored.Length);
        for (int i = 0; i < scored.Length; i++)
            result.Add(scored[i].Candidate);
        return result;
    }
}
