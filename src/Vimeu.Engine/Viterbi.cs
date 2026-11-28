namespace Vimeu.Engine;

/// <summary>
/// Forward Viterbi pass matching Mozc's immutable_converter.cc.
/// </summary>
public sealed class Viterbi
{
    public const int Unreachable = int.MaxValue >> 2;

    public int[] Cost { get; }
    public int[] Previous { get; }
    public int TotalCost { get; }
    public int? BestFinalNode { get; }

    private Viterbi(int[] cost, int[] previous, int totalCost, int? bestFinalNode)
    {
        Cost = cost;
        Previous = previous;
        TotalCost = totalCost;
        BestFinalNode = bestFinalNode;
    }

    public static Viterbi Run(Lattice lattice, IDictionarySource dictionary, int initialRightId = 0)
    {
        LatticeNode[] nodes = lattice.Nodes;
        int[] cost = new int[nodes.Length];
        Array.Fill(cost, Unreachable);
        int[] previous = new int[nodes.Length];
        Array.Fill(previous, -1);

        int cachedLid = -1;
        int cacheGeneration = 0;
        int posCount = dictionary.PosCount;
        int[] cacheValue = new int[posCount];
        int[] cacheStamp = new int[posCount];

        for (int position = 0; position < lattice.Length; position++)
        {
            List<int> begins = lattice.BeginIndices[position];
            List<int> ends = lattice.EndIndices[position];

            for (int bi = 0; bi < begins.Count; bi++)
            {
                int index = begins[bi];
                LatticeNode node = nodes[index];

                if (node.Lid != cachedLid)
                {
                    cachedLid = node.Lid;
                    unchecked { cacheGeneration++; }
                    if (cacheGeneration == 0)
                    {
                        Array.Clear(cacheStamp);
                        cacheGeneration = 1;
                    }
                }

                int best = Unreachable;
                int bestFrom = -1;
                if (position == 0)
                {
                    best = dictionary.TransitionCost(initialRightId, node.Lid);
                }
                else
                {
                    for (int ei = 0; ei < ends.Count; ei++)
                    {
                        int leftIndex = ends[ei];
                        int leftCost = cost[leftIndex];
                        if (leftCost >= Unreachable) continue;

                        int rid = nodes[leftIndex].Rid;
                        int transition;
                        if ((uint)rid < (uint)posCount && cacheStamp[rid] == cacheGeneration)
                        {
                            transition = cacheValue[rid];
                        }
                        else
                        {
                            transition = dictionary.TransitionCost(rid, node.Lid);
                            if ((uint)rid < (uint)posCount)
                            {
                                cacheValue[rid] = transition;
                                cacheStamp[rid] = cacheGeneration;
                            }
                        }

                        int candidate = leftCost + transition;
                        if (candidate < best)
                        {
                            best = candidate;
                            bestFrom = leftIndex;
                        }
                    }
                    if (bestFrom < 0) continue;
                }

                cost[index] = best + node.WCost;
                previous[index] = bestFrom;
            }
        }

        int totalCost = Unreachable;
        int? bestFinal = null;
        List<int> finalEnds = lattice.EndIndices[lattice.Length];
        for (int i = 0; i < finalEnds.Count; i++)
        {
            int index = finalEnds[i];
            if (cost[index] >= Unreachable) continue;
            int candidate = cost[index] + dictionary.TransitionCost(nodes[index].Rid, 0);
            if (candidate < totalCost)
            {
                totalCost = candidate;
                bestFinal = index;
            }
        }

        return new Viterbi(cost, previous, totalCost, bestFinal);
    }

    public int[] BestPath()
    {
        if (BestFinalNode is not int idx) return [];
        var reversed = new List<int> { idx };
        while (Previous[idx] >= 0)
        {
            idx = Previous[idx];
            reversed.Add(idx);
        }
        reversed.Reverse();
        return reversed.ToArray();
    }
}
