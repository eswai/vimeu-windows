namespace Vimeu.Input;

/// <summary>
/// Remembers the text just committed, with the reading and left POS context it came from,
/// so the very next Backspace (or Ctrl+Backspace) can bring it back as a conversion.
/// </summary>
public sealed class CommitUndo
{
    public sealed record Entry(string Text, string Reading, int? PreviousRightId);

    public Entry? Current { get; private set; }

    public void Record(string text, string reading, int? previousRightId)
    {
        Current = string.IsNullOrEmpty(text) || string.IsNullOrEmpty(reading)
            ? null
            : new Entry(text, reading, previousRightId);
    }

    public void Clear() => Current = null;

    /// <summary>
    /// Builds candidates for the restored conversion, selecting the committed text.
    /// If the fresh conversion no longer lists it (e.g., Ctrl+J/F6 forced kana),
    /// prepends it at index 0.
    /// </summary>
    public static (IReadOnlyList<string> Candidates, int Selected) ReconversionCandidates(
        string committed,
        IReadOnlyList<string> candidates)
    {
        for (int i = 0; i < candidates.Count; i++)
        {
            if (string.Equals(candidates[i], committed, StringComparison.Ordinal))
                return (candidates, i);
        }
        var prepended = new List<string>(candidates.Count + 1) { committed };
        prepended.AddRange(candidates);
        return (prepended, 0);
    }
}
