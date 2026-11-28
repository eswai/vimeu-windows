using System.Text;

namespace Vimeu.UserDict;

public static class UserDictConstants
{
    public const int MinCost = 0;
    public const int MaxCost = 32767;
    public const int CostStep = 500;

    /// <summary>
    /// Mozc's kCostDiff = 500 * log(1000) = 3453.
    /// </summary>
    public const int CollocationBonus = 3453;
    public const int CollocationWindow = CollocationBonus;

    public const int ForbiddenConnectionCost = MaxCost;

    public static int ClampCost(int value) => Math.Clamp(value, MinCost, MaxCost);

    public static long NowUnixMilliseconds() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>
    /// UTF-8 byte order (identical to Unicode scalar / code-point order).
    /// </summary>
    public static int CompareUtf8(string a, string b)
    {
        var ai = a.EnumerateRunes();
        var bi = b.EnumerateRunes();
        while (true)
        {
            bool hasA = ai.MoveNext();
            bool hasB = bi.MoveNext();
            if (!hasA && !hasB) return 0;
            if (!hasA) return -1;
            if (!hasB) return 1;
            int cmp = ai.Current.Value.CompareTo(bi.Current.Value);
            if (cmp != 0) return cmp;
        }
    }

    public static bool Utf8Less(string a, string b) => CompareUtf8(a, b) < 0;
}

public enum CollocationPolarity
{
    Positive,
    Negative,
}

public static class CollocationPolarityExtensions
{
    public static string ToRawValue(this CollocationPolarity polarity) => polarity switch
    {
        CollocationPolarity.Positive => "positive",
        CollocationPolarity.Negative => "negative",
        _ => "positive",
    };

    public static string ToTitle(this CollocationPolarity polarity) => polarity switch
    {
        CollocationPolarity.Positive => "正の共起",
        CollocationPolarity.Negative => "負の共起",
        _ => "正の共起",
    };

    public static bool TryParse(string value, out CollocationPolarity polarity)
    {
        switch (value)
        {
            case "positive":
                polarity = CollocationPolarity.Positive;
                return true;
            case "negative":
                polarity = CollocationPolarity.Negative;
                return true;
            default:
                polarity = default;
                return false;
        }
    }
}

public readonly record struct CollocationKey(string Left, string Right)
{
    public static CollocationKey Unordered(string left, string right) =>
        UserDictConstants.Utf8Less(left, right)
            ? new CollocationKey(left, right)
            : new CollocationKey(right, left);

    public bool IsUnorderedMatch(CollocationKey other) =>
        this == other || (Left == other.Right && Right == other.Left);
}

public sealed record CollocationEdit
{
    public string Left { get; init; }
    public string Right { get; init; }
    public CollocationPolarity Polarity { get; init; }
    public long UpdatedAt { get; init; }

    public string Id => $"{Left}\t{Right}";
    public CollocationKey Key => new(Left, Right);

    public CollocationEdit(
        string left,
        string right,
        CollocationPolarity polarity = CollocationPolarity.Positive,
        long? updatedAt = null)
    {
        Left = left;
        Right = right;
        Polarity = polarity;
        UpdatedAt = updatedAt ?? UserDictConstants.NowUnixMilliseconds();
    }
}

public readonly record struct WordKey(string Reading, string Surface);

public sealed record WordEdit
{
    public string Reading { get; init; }
    public string Surface { get; init; }
    public int? Cost { get; init; }
    public bool Disabled { get; init; }
    public long UpdatedAt { get; init; }

    public WordKey Key => new(Reading, Surface);

    public WordEdit(
        string reading,
        string surface,
        int? cost,
        bool disabled,
        long? updatedAt = null)
    {
        Reading = reading;
        Surface = surface;
        Cost = cost is int c ? UserDictConstants.ClampCost(c) : null;
        Disabled = disabled;
        UpdatedAt = updatedAt ?? UserDictConstants.NowUnixMilliseconds();
    }
}

public readonly record struct ConnectionKey(string Left, string Right);

public sealed record ConnectionEdit
{
    public string Left { get; init; }
    public string Right { get; init; }
    public int? Cost { get; init; }
    public bool Disabled { get; init; }
    public long UpdatedAt { get; init; }

    public ConnectionKey Key => new(Left, Right);

    public int? EffectiveCost => Disabled ? UserDictConstants.ForbiddenConnectionCost : Cost;

    public ConnectionEdit(
        string left,
        string right,
        int? cost,
        bool disabled,
        long? updatedAt = null)
    {
        Left = left;
        Right = right;
        Cost = cost is int c ? UserDictConstants.ClampCost(c) : null;
        Disabled = disabled;
        UpdatedAt = updatedAt ?? UserDictConstants.NowUnixMilliseconds();
    }
}
