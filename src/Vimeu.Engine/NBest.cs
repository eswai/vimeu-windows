using System.Text;

namespace Vimeu.Engine;

/// <summary>
/// Exact k-best whole-sentence paths by backward A* over the lattice.
/// </summary>
public static class NBest
{
    public const int MaxExpansions = 20_000;

    public readonly record struct PathResult(int[] Nodes, int Cost);

    public sealed class SearchExtension
    {
        public int Limit { get; init; }
        public int Ceiling { get; init; }
        public int? Window { get; init; }
        public Func<int[], bool>? AcceptsPath { get; init; }

        public SearchExtension(
            int limit,
            int ceiling,
            int? window = null,
            Func<int[], bool>? acceptsPath = null)
        {
            Limit = limit;
            Ceiling = ceiling;
            Window = window;
            AcceptsPath = acceptsPath;
        }
    }

    private readonly record struct Element(int Node, int Parent, int G, int F);

    private readonly struct QueueKey(int f, int index) : IComparable<QueueKey>
    {
        public readonly int F = f;
        public readonly int Index = index;

        public int CompareTo(QueueKey other)
        {
            int c = F.CompareTo(other.F);
            return c != 0 ? c : Index.CompareTo(other.Index);
        }
    }

    public static List<PathResult> Search(
        Lattice lattice,
        Viterbi viterbi,
        IDictionarySource dictionary,
        int limit,
        SearchExtension? extra = null,
        int maxExpansions = MaxExpansions)
    {
        if (lattice.Length == 0 || viterbi.BestFinalNode is null)
            return [];

        var elements = new List<Element>(256);
        var queue = new PriorityQueue<int, QueueKey>();

        static void Push(PriorityQueue<int, QueueKey> q, List<Element> elems, Element elem)
        {
            int idx = elems.Count;
            elems.Add(elem);
            q.Enqueue(idx, new QueueKey(elem.F, idx));
        }

        LatticeNode[] nodes = lattice.Nodes;
        List<int> finalEnds = lattice.EndIndices[lattice.Length];
        for (int i = 0; i < finalEnds.Count; i++)
        {
            int index = finalEnds[i];
            if (viterbi.Cost[index] >= Viterbi.Unreachable) continue;
            LatticeNode node = nodes[index];
            int g = node.WCost + dictionary.TransitionCost(node.Rid, 0);
            Push(queue, elements, new Element(index, -1, g, viterbi.Cost[index] - node.WCost + g));
        }

        var paths = new List<PathResult>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int expansions = 0;

        int hardLimit = Math.Max(limit, extra?.Limit ?? 0);
        int effectiveCeiling = extra?.Ceiling ?? int.MaxValue;
        var textBuilder = new StringBuilder();

        while (expansions < maxExpansions && queue.TryDequeue(out int elementIndex, out _))
        {
            expansions++;
            Element element = elements[elementIndex];
            LatticeNode node = nodes[element.Node];

            if (extra is not null && paths.Count >= limit && element.F > effectiveCeiling)
                break;

            if (node.Begin == 0)
            {
                int[] pathNodes = Unwind(elements, elementIndex);
                if (extra?.AcceptsPath is not null && !extra.AcceptsPath(pathNodes))
                    continue;

                textBuilder.Clear();
                for (int i = 0; i < pathNodes.Length; i++)
                    textBuilder.Append(nodes[pathNodes[i]].Surface);
                string text = textBuilder.ToString();

                if (seen.Add(text))
                {
                    if (paths.Count == 0 && extra?.Window is int window)
                    {
                        long sum = (long)element.F + window;
                        int bounded = sum > int.MaxValue ? int.MaxValue : (int)sum;
                        effectiveCeiling = Math.Min(effectiveCeiling, bounded);
                    }
                    paths.Add(new PathResult(pathNodes, element.F));
                    if (paths.Count >= hardLimit) break;
                }
                continue;
            }

            List<int> lefts = lattice.EndIndices[node.Begin];
            for (int i = 0; i < lefts.Count; i++)
            {
                int leftIndex = lefts[i];
                if (viterbi.Cost[leftIndex] >= Viterbi.Unreachable) continue;
                LatticeNode left = nodes[leftIndex];
                int g = element.G + dictionary.TransitionCost(left.Rid, node.Lid) + left.WCost;
                Push(queue, elements, new Element(leftIndex, elementIndex, g, viterbi.Cost[leftIndex] - left.WCost + g));
            }
        }

        return paths;
    }

    private static int[] Unwind(List<Element> elements, int start)
    {
        var list = new List<int>();
        int cursor = start;
        while (cursor >= 0)
        {
            list.Add(elements[cursor].Node);
            cursor = elements[cursor].Parent;
        }
        return list.ToArray();
    }
}
