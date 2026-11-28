namespace Vimeu.Engine;

/// <summary>
/// Which ends of dictionary tokens may border a partial commit.
/// Resolved once from the loaded dictionary's POS feature names, never hardcoded IDs.
/// </summary>
public sealed class PartialCommitBoundaryRules
{
    private readonly bool[] _mayStart;
    private readonly bool[] _mayEnd;

    public PartialCommitBoundaryRules(IDictionarySource dictionary)
        : this(ExtractPosNames(dictionary))
    {
    }

    public PartialCommitBoundaryRules(IReadOnlyList<string> posNames)
    {
        _mayStart = new bool[posNames.Count];
        _mayEnd = new bool[posNames.Count];
        for (int i = 0; i < posNames.Count; i++)
        {
            string name = posNames[i];
            string[] parts = name.Split(',');
            bool canStart = parts.Length > 0 &&
                parts[0] is not ("助詞" or "助動詞" or "BOS/EOS") &&
                (parts.Length <= 1 || parts[1] is not ("非自立" or "接尾" or "動詞非自立的"));
            _mayStart[i] = canStart;
            _mayEnd[i] = !name.StartsWith("接頭詞,", StringComparison.Ordinal) &&
                         !name.StartsWith("BOS/EOS,", StringComparison.Ordinal);
        }
    }

    public bool Allows(int leftRightId, int rightLeftId) =>
        (uint)leftRightId < (uint)_mayEnd.Length &&
        (uint)rightLeftId < (uint)_mayStart.Length &&
        _mayEnd[leftRightId] &&
        _mayStart[rightLeftId];

    private static string[] ExtractPosNames(IDictionarySource dictionary)
    {
        var names = new string[dictionary.PosCount];
        for (int i = 0; i < names.Length; i++)
            names[i] = dictionary.PosName(i);
        return names;
    }
}
