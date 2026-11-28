using System.Text;
using Vimeu.Engine;

namespace Vimeu.Input;

/// <summary>
/// A prefix of the best path that can be committed while leaving the recent input editable.
/// </summary>
public sealed record PartialCommitResult(
    string Reading,
    string Text,
    string RemainingReading,
    string RemainingText,
    int PreviousRightId)
{
    public static PartialCommitResult? TryCompute(
        PartialCommitBoundaryRules boundaryRules,
        string reading,
        Candidate? candidate,
        PartialCommitSettings settings,
        bool liveConversion = true,
        int stablePrefixScalarCount = 0)
    {
        if (!settings.IsNeeded(reading)) return null;

        int limitUtf16 = TextUnits.Utf16IndexFromEndByGraphemes(reading, settings.RetainedLength);
        if (settings.RequiresStableCandidate)
        {
            if (candidate is null || stablePrefixScalarCount <= 0) return null;
            int totalScalars = TextUnits.ScalarCount(reading);
            int stableEndUtf16 = TextUnits.Utf16IndexByScalars(reading, Math.Min(stablePrefixScalarCount, totalScalars));
            limitUtf16 = Math.Min(limitUtf16, stableEndUtf16);
        }

        if (candidate is null) return null;
        if (!SegmentsMatchReadingAndText(candidate, reading)) return null;

        HashSet<int> graphemeBoundaries = TextUnits.GraphemeBoundaries(reading);
        int endUtf16 = 0;
        int posScalars = 0;
        int segmentCount = 0;

        for (int i = 0; i < candidate.Segments.Count; i++)
        {
            Segment seg = candidate.Segments[i];
            posScalars += TextUnits.ScalarCount(seg.Reading);
            int nextUtf16 = TextUnits.Utf16IndexByScalars(reading, posScalars);
            if (nextUtf16 > limitUtf16) break;

            if (nextUtf16 < reading.Length &&
                graphemeBoundaries.Contains(nextUtf16) &&
                i + 1 < candidate.Segments.Count &&
                boundaryRules.Allows(seg.Rid, candidate.Segments[i + 1].Lid))
            {
                endUtf16 = nextUtf16;
                segmentCount = i + 1;
            }
        }

        if (segmentCount <= 0 || endUtf16 <= 0) return null;

        string committedReading = reading[..endUtf16];
        string committedText = settings.Converts(liveConversion)
            ? string.Concat(candidate.Segments.Take(segmentCount).Select(static s => s.Surface))
            : committedReading;
        string remainingReading = reading[endUtf16..];
        string remainingText = string.Concat(candidate.Segments.Skip(segmentCount).Select(static s => s.Surface));
        int prevRid = candidate.Segments[segmentCount - 1].Rid;

        return new PartialCommitResult(committedReading, committedText, remainingReading, remainingText, prevRid);
    }

    internal static bool SegmentsMatchReadingAndText(Candidate candidate, string reading)
    {
        var joinedReading = new StringBuilder();
        var joinedSurface = new StringBuilder();
        foreach (Segment seg in candidate.Segments)
        {
            joinedReading.Append(seg.Reading);
            joinedSurface.Append(seg.Surface);
        }
        return string.Equals(joinedReading.ToString(), reading, StringComparison.Ordinal) &&
               string.Equals(joinedSurface.ToString(), candidate.Text, StringComparison.Ordinal);
    }
}

/// <summary>
/// Tracks how many additional reading graphemes each leading word has survived in the best conversion.
/// </summary>
public sealed class PartialCommitStability
{
    private readonly record struct Word(string Reading, string Surface, int ObservedAt);

    private List<Word> _words = [];
    private string _previousReading = "";
    private PartialCommitSettings? _previousSettings;

    public void Reset()
    {
        _words = [];
        _previousReading = "";
        _previousSettings = null;
    }

    public int Observe(string reading, Candidate? candidate, PartialCommitSettings settings)
    {
        if (!settings.ObservesStability ||
            candidate is null ||
            !PartialCommitResult.SegmentsMatchReadingAndText(candidate, reading))
        {
            Reset();
            return 0;
        }

        if (_previousSettings != settings || !reading.StartsWith(_previousReading, StringComparison.Ordinal))
        {
            Reset();
        }
        _previousSettings = settings;
        _previousReading = reading;

        int inputLength = TextUnits.GraphemeCount(reading);
        bool matchingPrefix = true;
        var nextWords = new List<Word>(candidate.Segments.Count);

        for (int i = 0; i < candidate.Segments.Count; i++)
        {
            Segment seg = candidate.Segments[i];
            if (matchingPrefix && i < _words.Count &&
                string.Equals(_words[i].Reading, seg.Reading, StringComparison.Ordinal) &&
                string.Equals(_words[i].Surface, seg.Surface, StringComparison.Ordinal))
            {
                nextWords.Add(_words[i]);
            }
            else
            {
                matchingPrefix = false;
                nextWords.Add(new Word(seg.Reading, seg.Surface, inputLength));
            }
        }
        _words = nextWords;

        int stableScalarCount = 0;
        foreach (Word w in _words)
        {
            if (inputLength - w.ObservedAt < settings.StableLength) break;
            stableScalarCount += TextUnits.ScalarCount(w.Reading);
        }
        return stableScalarCount;
    }
}
