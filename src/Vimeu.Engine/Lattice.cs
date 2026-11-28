using System.Text;

namespace Vimeu.Engine;

public readonly record struct LatticeNode(
    int Begin,
    int End,
    string Surface,
    int WCost,
    int Lid,
    int Rid);

/// <summary>
/// Conversion lattice indexed by both start and end Unicode scalar positions.
/// </summary>
public sealed class Lattice
{
    public const int UnknownCost = 32767;

    public LatticeNode[] Nodes { get; }
    public List<int>[] BeginIndices { get; }
    public List<int>[] EndIndices { get; }
    public int Length { get; }

    private Lattice(LatticeNode[] nodes, List<int>[] beginIndices, List<int>[] endIndices, int length)
    {
        Nodes = nodes;
        BeginIndices = beginIndices;
        EndIndices = endIndices;
        Length = length;
    }

    public static Lattice Build(
        ReadOnlySpan<Rune> reading,
        ReadOnlySpan<byte> codes,
        IDictionarySource dictionary,
        bool isContinuation = false)
    {
        int n = reading.Length;
        var nodes = new List<LatticeNode>(n * 8);
        var beginIndices = new List<int>[Math.Max(n, 1)];
        for (int i = 0; i < beginIndices.Length; i++) beginIndices[i] = [];
        var endIndices = new List<int>[n + 1];
        for (int i = 0; i < endIndices.Length; i++) endIndices[i] = [];

        for (int start = 0; start < n; start++)
        {
            int before = nodes.Count;
            int capturedStart = start;
            dictionary.ForEachToken(codes, start, (length, surface, cost, lid, rid) =>
            {
                int wcost = cost;
                if (capturedStart == 0 && !isContinuation) wcost += dictionary.PrefixPenalty(lid);
                if (capturedStart + length == n) wcost += dictionary.SuffixPenalty(rid);
                nodes.Add(new LatticeNode(capturedStart, capturedStart + length, surface, wcost, lid, rid));
            });

            int unknown = dictionary.UnknownPosId;
            int unknownWCost = UnknownCost;
            if (start == 0 && !isContinuation) unknownWCost += dictionary.PrefixPenalty(unknown);
            if (start + 1 == n) unknownWCost += dictionary.SuffixPenalty(unknown);
            nodes.Add(new LatticeNode(start, start + 1, reading[start].ToString(), unknownWCost, unknown, unknown));

            for (int i = before; i < nodes.Count; i++)
            {
                beginIndices[start].Add(i);
                endIndices[nodes[i].End].Add(i);
            }
        }

        return new Lattice(nodes.ToArray(), beginIndices, endIndices, n);
    }
}
