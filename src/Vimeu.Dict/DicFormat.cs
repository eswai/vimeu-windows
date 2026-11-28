using System.Text;

namespace Vimeu.Dict;

/// <summary>
/// On-disk layout of <c>vimeu.dic</c> (byte-for-byte compatible with macOS vimeu).
/// </summary>
public static class DicFormat
{
    public static ReadOnlySpan<byte> Magic => "VIMEUDIC"u8;
    public const uint FormatVersion = 1;
    public const int HeaderSize = 192;
    public const int SectionTableOffset = 48;

    /// <summary>
    /// Bytes per entry in the tokens section:
    /// surfaceRef (u32) + cost (i16) + lid (u16) + rid (u16) + reserved (u16) = 12 bytes.
    /// </summary>
    public const int TokenSize = 12;

    /// <summary>
    /// Longest dictionary reading, in Unicode scalars (kana).
    /// </summary>
    public const int MaxReadingLength = 16;

    public const int SectionCount = 9;
}

public enum DicSection
{
    Alphabet = 0,
    KeyOffsets = 1,
    KeyBytes = 2,
    TokenOffsets = 3,
    Tokens = 4,
    SurfacePool = 5,
    Connection = 6,
    Boundary = 7,
    PosNames = 8,
}

/// <summary>
/// One dictionary entry as conversion sees it: a Mozc token.
/// </summary>
public readonly record struct DicToken(string Surface, int Cost, int Lid, int Rid);

public enum DicErrorKind
{
    CannotOpen,
    EmptyFile,
    BadMagic,
    UnsupportedVersion,
    Truncated,
    CorruptContent,
    AlphabetOverflow,
    SurfaceTooLong,
    PosOverflow,
    ConnectionSizeMismatch,
}

public sealed class DicException : Exception
{
    public DicErrorKind Kind { get; }

    public DicException(DicErrorKind kind, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
    }

    public static DicException CannotOpen(string path, Exception inner) =>
        new(DicErrorKind.CannotOpen, $"cannot open {path}: {inner.Message}", inner);

    public static DicException EmptyFile(string path) =>
        new(DicErrorKind.EmptyFile, $"{path} is empty");

    public static DicException BadMagic() =>
        new(DicErrorKind.BadMagic, "not a vimeu dictionary (bad magic)");

    public static DicException UnsupportedVersion(uint version) =>
        new(DicErrorKind.UnsupportedVersion, $"unsupported dictionary format version {version}");

    public static DicException Truncated(DicSection section) =>
        new(DicErrorKind.Truncated, $"dictionary truncated in section {section}");

    public static DicException CorruptContent() =>
        new(DicErrorKind.CorruptContent, "dictionary content hash mismatch");

    public static DicException AlphabetOverflow(int count) =>
        new(DicErrorKind.AlphabetOverflow, $"readings use {count} distinct characters; the 1-byte alphabet holds 255");

    public static DicException SurfaceTooLong(string surface) =>
        new(DicErrorKind.SurfaceTooLong, $"surface longer than 65535 bytes: {(surface.Length > 32 ? surface[..32] : surface)}…");

    public static DicException PosOverflow(int count) =>
        new(DicErrorKind.PosOverflow, $"{count} POS ids; lid/rid are UInt16 and the matrix is posCount²");

    public static DicException ConnectionSizeMismatch(int expected, int got) =>
        new(DicErrorKind.ConnectionSizeMismatch, $"connection matrix has {got} entries, expected {expected} (posCount²)");
}

/// <summary>
/// UTF-8 byte order (identical to Unicode scalar / code-point order).
/// </summary>
public static class Utf8Order
{
    public static int Compare(string a, string b)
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

    public static bool Less(string a, string b) => Compare(a, b) < 0;

    public static int CompareBytes(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) =>
        a.SequenceCompareTo(b);
}
