using System.Text;
using Vimeu.Dict;
using Vimeu.UserDict;

namespace Vimeu.Engine;

public readonly record struct Segment(
    string Reading,
    string Surface,
    int WCost,
    int Lid,
    int Rid);

public readonly record struct Boundary(
    int Index,
    Segment? Left,
    Segment? Right,
    int Rid,
    int Lid,
    int Cost);

public sealed record Candidate(
    string Text,
    int Cost,
    int WordCost,
    int ConnectionCost,
    int CollocationCost,
    IReadOnlyList<CollocationKey> Collocations,
    IReadOnlyList<Segment> Segments,
    IReadOnlyList<Boundary> Boundaries)
{
    public IReadOnlyList<string> Words => Segments.Select(static s => s.Surface).ToArray();

    internal Candidate CreditingCollocations(IReadOnlyList<CollocationKey> matched, int bonus) =>
        new(
            Text: Text,
            Cost: WordCost + ConnectionCost + bonus,
            WordCost: WordCost,
            ConnectionCost: ConnectionCost,
            CollocationCost: bonus,
            Collocations: matched,
            Segments: Segments,
            Boundaries: Boundaries);
}

/// <summary>
/// Whole-sentence hiragana-to-kanji converter using Mozc's cost model.
/// </summary>
public sealed class Converter
{
    public const int RerankDepth = 32;

    private readonly IDictionarySource _dictionary;

    public Converter(IDictionarySource dictionary)
    {
        _dictionary = dictionary;
    }

    public Converter(DicReader reader)
        : this(new DicReaderSource(reader))
    {
    }

    public DictionaryStatistics Statistics => _dictionary.Statistics;

    public List<Candidate> Convert(string reading, int limit = 9, int? previousRightId = null)
    {
        if (limit <= 0 || string.IsNullOrEmpty(reading))
            return [];

        var runes = new List<Rune>(reading.Length);
        foreach (Rune r in reading.EnumerateRunes())
            runes.Add(r);
        if (runes.Count == 0) return [];

        Rune[] runeArray = runes.ToArray();
        IReadOnlySet<CollocationKey> pairs = _dictionary.Collocations;
        IReadOnlySet<CollocationKey> negativePairs = _dictionary.NegativeCollocations;

        byte[] codes = _dictionary.Encode(reading);
        int? context = previousRightId is int pr && (uint)pr < (uint)_dictionary.PosCount ? pr : null;
        Lattice lattice = Lattice.Build(runeArray, codes, _dictionary, isContinuation: context.HasValue);
        Viterbi viterbi = Viterbi.Run(lattice, _dictionary, initialRightId: context ?? 0);

        NBest.SearchExtension? searchExtension;
        if (negativePairs.Count > 0)
        {
            LatticeNode[] nodes = lattice.Nodes;
            var filter = new Collocation.NegativePairFilter(negativePairs);
            bool AcceptsPath(int[] path)
            {
                var surfaces = new string[path.Length];
                for (int i = 0; i < path.Length; i++)
                    surfaces[i] = nodes[path[i]].Surface;
                return !filter.Matches(surfaces);
            }

            searchExtension = new NBest.SearchExtension(
                limit: pairs.Count == 0 ? limit : Math.Max(limit, RerankDepth),
                ceiling: int.MaxValue,
                window: pairs.Count == 0 ? null : UserDictConstants.CollocationWindow,
                acceptsPath: AcceptsPath);
        }
        else if (pairs.Count > 0)
        {
            long sum = (long)viterbi.TotalCost + UserDictConstants.CollocationWindow;
            int ceiling = sum > int.MaxValue ? int.MaxValue : (int)sum;
            searchExtension = new NBest.SearchExtension(
                limit: Math.Max(limit, RerankDepth),
                ceiling: ceiling);
        }
        else
        {
            searchExtension = null;
        }

        List<NBest.PathResult> paths = NBest.Search(
            lattice, viterbi, _dictionary, limit, extra: searchExtension);

        int initialRightId = context ?? 0;
        var candidates = new List<Candidate>(paths.Count);
        foreach (NBest.PathResult path in paths)
            candidates.Add(BuildCandidate(path, lattice, runeArray, initialRightId));

        if (pairs.Count == 0 && negativePairs.Count == 0)
            return candidates;

        List<Candidate> reranked = Collocation.Rerank(candidates, pairs, negativePairs, _dictionary);
        if (reranked.Count > limit)
            reranked.RemoveRange(limit, reranked.Count - limit);
        return reranked;
    }

    public string Best(string reading, int? previousRightId = null)
    {
        List<Candidate> results = Convert(reading, limit: 1, previousRightId: previousRightId);
        return results.Count > 0 ? results[0].Text : reading;
    }

    private Candidate BuildCandidate(NBest.PathResult path, Lattice lattice, Rune[] reading, int initialRightId)
    {
        var segments = new Segment[path.Nodes.Length];
        var textBuilder = new StringBuilder();
        var readingBuilder = new StringBuilder();
        int wordCost = 0;

        for (int i = 0; i < path.Nodes.Length; i++)
        {
            LatticeNode node = lattice.Nodes[path.Nodes[i]];
            int end = Math.Min(node.End, reading.Length);
            readingBuilder.Clear();
            for (int r = node.Begin; r < end; r++)
                readingBuilder.Append(reading[r]);

            segments[i] = new Segment(readingBuilder.ToString(), node.Surface, node.WCost, node.Lid, node.Rid);
            textBuilder.Append(node.Surface);
            wordCost += node.WCost;
        }

        var boundaries = new List<Boundary>(segments.Length + 1);
        int connectionCost = 0;
        Segment? previous = null;
        for (int i = 0; i < segments.Length; i++)
        {
            Segment segment = segments[i];
            int rid = previous?.Rid ?? initialRightId;
            int cost = _dictionary.TransitionCost(rid, segment.Lid);
            boundaries.Add(new Boundary(boundaries.Count, previous, segment, rid, segment.Lid, cost));
            connectionCost += cost;
            previous = segment;
        }
        if (previous is Segment last)
        {
            int cost = _dictionary.TransitionCost(last.Rid, 0);
            boundaries.Add(new Boundary(boundaries.Count, last, null, last.Rid, 0, cost));
            connectionCost += cost;
        }

        return new Candidate(
            Text: textBuilder.ToString(),
            Cost: wordCost + connectionCost,
            WordCost: wordCost,
            ConnectionCost: connectionCost,
            CollocationCost: 0,
            Collocations: [],
            Segments: segments,
            Boundaries: boundaries);
    }
}
