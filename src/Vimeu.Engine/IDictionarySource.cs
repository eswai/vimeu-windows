using Vimeu.Dict;
using Vimeu.UserDict;

namespace Vimeu.Engine;

public delegate void LatticeTokenAction(int length, string surface, int cost, int lid, int rid);

public readonly record struct DictionaryStatistics(
    int Readings,
    int Tokens,
    int PosCount,
    int UserWordEdits = 0,
    int UserConnectionEdits = 0);

/// <summary>
/// What conversion needs from a dictionary.
/// </summary>
public interface IDictionarySource
{
    byte[] Encode(string reading);
    void ForEachToken(ReadOnlySpan<byte> codes, int from, LatticeTokenAction body);
    int TransitionCost(int rid, int lid);
    int PrefixPenalty(int lid);
    int SuffixPenalty(int rid);
    int PosCount { get; }
    int UnknownPosId { get; }
    string PosName(int id);
    DictionaryStatistics Statistics { get; }
    IReadOnlySet<CollocationKey> Collocations { get; }
    IReadOnlySet<CollocationKey> NegativeCollocations { get; }
}

/// <summary>
/// Adapts a packed <see cref="DicReader"/> directly as an <see cref="IDictionarySource"/>.
/// </summary>
public sealed class DicReaderSource(DicReader reader) : IDictionarySource
{
    private static readonly HashSet<CollocationKey> EmptyCollocations = [];

    public DicReader Reader { get; } = reader;

    public byte[] Encode(string reading) => Reader.Encode(reading);

    public void ForEachToken(ReadOnlySpan<byte> codes, int from, LatticeTokenAction body)
    {
        Reader.CommonPrefixSearch(codes, from, (length, readingId) =>
        {
            Reader.ForEachTokenField(readingId, (surface, cost, lid, rid) =>
                body(length, surface, cost, lid, rid));
        });
    }

    public int TransitionCost(int rid, int lid) => Reader.TransitionCost(rid, lid);
    public int PrefixPenalty(int lid) => Reader.PrefixPenalty(lid);
    public int SuffixPenalty(int rid) => Reader.SuffixPenalty(rid);
    public int PosCount => Reader.PosCount;
    public int UnknownPosId => Reader.UnknownPosId;
    public string PosName(int id) => Reader.PosName(id);

    public DictionaryStatistics Statistics =>
        new(Reader.ReadingCount, Reader.TokenCount, Reader.PosCount);

    public IReadOnlySet<CollocationKey> Collocations => EmptyCollocations;
    public IReadOnlySet<CollocationKey> NegativeCollocations => EmptyCollocations;
}
