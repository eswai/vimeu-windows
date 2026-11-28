using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Text;

namespace Vimeu.Dict;

public delegate void TokenFieldAction(string surface, int cost, int lid, int rid);

/// <summary>
/// Read-only view over a memory-mapped <c>vimeu.dic</c>.
/// Opening parses only the ~90-entry kana alphabet and the POS-name offset index;
/// everything else is indexed directly out of the mapped bytes.
/// Instances are immutable and thread-safe after construction until <see cref="Dispose"/>.
/// </summary>
public sealed unsafe class DicReader : IDisposable
{
    private readonly MemoryMappedFile _mmf;
    private readonly MemoryMappedViewAccessor _accessor;
    private byte* _basePtr;
    private bool _disposed;

    public int ReadingCount { get; }
    public int TokenCount { get; }
    public int PosCount { get; }
    public int UnknownPosId { get; }
    public long FileSize { get; }

    private readonly long _alphabetOff;
    private readonly int _alphabetCount;
    private readonly long _keyOffsetsOff;
    private readonly long _keyBytesOff;
    private readonly long _tokenOffsetsOff;
    private readonly long _tokensOff;
    private readonly long _surfacePoolOff;
    private readonly long _connectionOff;
    private readonly long _boundaryOff;
    private readonly long _posNamesOff;

    private readonly Dictionary<uint, byte> _codeOfScalar;
    private readonly int[] _posNameOffsets;

    public DicReader(string path, bool verifyContentHash = false)
    {
        FileInfo fi;
        try
        {
            fi = new FileInfo(path);
            if (!fi.Exists)
                throw new FileNotFoundException("Dictionary file not found.", path);
        }
        catch (Exception ex) when (ex is not DicException)
        {
            throw DicException.CannotOpen(path, ex);
        }

        if (fi.Length == 0)
            throw DicException.EmptyFile(path);

        FileSize = fi.Length;

        try
        {
            _mmf = MemoryMappedFile.CreateFromFile(
                path,
                FileMode.Open,
                mapName: null,
                capacity: 0,
                MemoryMappedFileAccess.Read);
            _accessor = _mmf.CreateViewAccessor(0, FileSize, MemoryMappedFileAccess.Read);
            byte* ptr = null;
            _accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
            _basePtr = ptr;
        }
        catch (Exception ex)
        {
            Dispose();
            throw DicException.CannotOpen(path, ex);
        }

        try
        {
            if (FileSize < DicFormat.HeaderSize)
                throw DicException.BadMagic();

            ReadOnlySpan<byte> magic = DicFormat.Magic;
            for (int i = 0; i < magic.Length; i++)
            {
                if (_basePtr[i] != magic[i])
                    throw DicException.BadMagic();
            }

            uint version = ReadU32(8);
            if (version != DicFormat.FormatVersion)
                throw DicException.UnsupportedVersion(version);

            ReadingCount = checked((int)ReadU32(16));
            TokenCount = checked((int)ReadU32(20));
            PosCount = checked((int)ReadU32(24));
            UnknownPosId = checked((int)ReadU32(28));
            _alphabetCount = checked((int)ReadU32(32));
            ulong storedHash = ReadU64(40);

            (long offset, long length) Section(DicSection s)
            {
                long tableBase = DicFormat.SectionTableOffset + (long)s * 16;
                ulong rawOffset = ReadU64(tableBase);
                ulong rawLength = ReadU64(tableBase + 8);
                if (rawOffset > (ulong)FileSize || rawLength > (ulong)FileSize - rawOffset)
                    throw DicException.Truncated(s);
                return ((long)rawOffset, (long)rawLength);
            }

            var alphabetSec = Section(DicSection.Alphabet);
            var keyOffsetsSec = Section(DicSection.KeyOffsets);
            var keyBytesSec = Section(DicSection.KeyBytes);
            var tokenOffsetsSec = Section(DicSection.TokenOffsets);
            var tokensSec = Section(DicSection.Tokens);
            var surfacePoolSec = Section(DicSection.SurfacePool);
            var connectionSec = Section(DicSection.Connection);
            var boundarySec = Section(DicSection.Boundary);
            var posNamesSec = Section(DicSection.PosNames);

            if (_alphabetCount > 255)
                throw DicException.AlphabetOverflow(_alphabetCount);
            if (alphabetSec.length < (long)_alphabetCount * 4)
                throw DicException.Truncated(DicSection.Alphabet);
            if (keyOffsetsSec.length < ((long)ReadingCount + 1) * 4)
                throw DicException.Truncated(DicSection.KeyOffsets);
            if (tokenOffsetsSec.length < ((long)ReadingCount + 1) * 4)
                throw DicException.Truncated(DicSection.TokenOffsets);
            if (tokensSec.length < (long)TokenCount * DicFormat.TokenSize)
                throw DicException.Truncated(DicSection.Tokens);
            if (connectionSec.length < (long)PosCount * PosCount * 2)
                throw DicException.Truncated(DicSection.Connection);
            if (boundarySec.length < (long)PosCount * 4)
                throw DicException.Truncated(DicSection.Boundary);

            _alphabetOff = alphabetSec.offset;
            _keyOffsetsOff = keyOffsetsSec.offset;
            _keyBytesOff = keyBytesSec.offset;
            _tokenOffsetsOff = tokenOffsetsSec.offset;
            _tokensOff = tokensSec.offset;
            _surfacePoolOff = surfacePoolSec.offset;
            _connectionOff = connectionSec.offset;
            _boundaryOff = boundarySec.offset;
            _posNamesOff = posNamesSec.offset;

            _codeOfScalar = new Dictionary<uint, byte>(_alphabetCount);
            for (int i = 0; i < _alphabetCount; i++)
            {
                _codeOfScalar[ReadU32(_alphabetOff + (long)i * 4)] = (byte)(i + 1);
            }

            _posNameOffsets = new int[PosCount];
            long at = 0;
            for (int i = 0; i < PosCount; i++)
            {
                if (at + 2 > posNamesSec.length)
                    throw DicException.Truncated(DicSection.PosNames);
                _posNameOffsets[i] = (int)at;
                int nameLen = ReadU16(_posNamesOff + at);
                if (at + 2 + nameLen > posNamesSec.length)
                    throw DicException.Truncated(DicSection.PosNames);
                at += 2 + nameLen;
            }

            if (verifyContentHash)
            {
                ulong computed = ContentHash.Hash(_basePtr + DicFormat.HeaderSize, FileSize - DicFormat.HeaderSize);
                if (computed != storedHash)
                    throw DicException.CorruptContent();
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_basePtr != null)
        {
            _accessor.SafeMemoryMappedViewHandle.ReleasePointer();
            _basePtr = null;
        }
        _accessor?.Dispose();
        _mmf?.Dispose();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ushort ReadU16(long offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(new ReadOnlySpan<byte>(_basePtr + offset, 2));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private short ReadI16(long offset) =>
        BinaryPrimitives.ReadInt16LittleEndian(new ReadOnlySpan<byte>(_basePtr + offset, 2));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint ReadU32(long offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(_basePtr + offset, 4));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ulong ReadU64(long offset) =>
        BinaryPrimitives.ReadUInt64LittleEndian(new ReadOnlySpan<byte>(_basePtr + offset, 8));

    // ── Readings ────────────────────────────────────────────────────────────

    public byte[] Encode(string reading)
    {
        if (string.IsNullOrEmpty(reading)) return [];
        var list = new List<byte>(reading.Length);
        foreach (Rune rune in reading.EnumerateRunes())
        {
            list.Add(_codeOfScalar.TryGetValue((uint)rune.Value, out byte code) ? code : (byte)0);
        }
        return list.ToArray();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int KeyStart(int id) => (int)ReadU32(_keyOffsetsOff + (long)id * 4);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int KeyLength(int id) => KeyStart(id + 1) - KeyStart(id);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private byte KeyByte(int id, int index) => _basePtr[_keyBytesOff + KeyStart(id) + index];

    /// <summary>
    /// Every dictionary reading that is a prefix of <c>codes[from..]</c>, shortest first.
    /// </summary>
    public void CommonPrefixSearch(
        ReadOnlySpan<byte> codes,
        int from,
        Action<int, int> body,
        int maxLength = DicFormat.MaxReadingLength)
    {
        int lo = 0;
        int hi = ReadingCount;
        int limit = Math.Min(maxLength, codes.Length - from);
        if (limit <= 0) return;

        for (int step = 0; step < limit; step++)
        {
            byte c = codes[from + step];
            if (c == 0) return;
            int depth = step + 1;

            int newLo = PartitionPointLower(lo, hi, depth, step, c);
            int newHi = c == byte.MaxValue
                ? hi
                : PartitionPointUpper(newLo, hi, depth, step, c);

            if (newLo >= newHi) return;

            if (KeyLength(newLo) == depth)
                body(depth, newLo);

            lo = newLo;
            hi = newHi;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int PartitionPointLower(int lo, int hi, int depth, int step, byte c)
    {
        int low = lo;
        int high = hi;
        while (low < high)
        {
            int mid = low + ((high - low) >> 1);
            if (KeyLength(mid) < depth || KeyByte(mid, step) < c)
                low = mid + 1;
            else
                high = mid;
        }
        return low;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int PartitionPointUpper(int lo, int hi, int depth, int step, byte c)
    {
        int low = lo;
        int high = hi;
        while (low < high)
        {
            int mid = low + ((high - low) >> 1);
            if (KeyLength(mid) < depth || KeyByte(mid, step) <= c)
                low = mid + 1;
            else
                high = mid;
        }
        return low;
    }

    public string Decode(ReadOnlySpan<byte> codes)
    {
        var sb = new StringBuilder(codes.Length);
        for (int i = 0; i < codes.Length; i++)
        {
            byte code = codes[i];
            if (code == 0 || code > _alphabetCount) continue;
            uint value = ReadU32(_alphabetOff + (long)(code - 1) * 4);
            if (Rune.TryCreate(value, out Rune rune))
                sb.Append(rune);
        }
        return sb.ToString();
    }

    public int? ReadingId(string reading)
    {
        byte[] codes = Encode(reading);
        if (codes.Length == 0 || codes.Length > DicFormat.MaxReadingLength)
            return null;

        int? found = null;
        CommonPrefixSearch(codes, 0, (length, id) =>
        {
            if (length == codes.Length) found = id;
        });
        return found;
    }

    public List<DicToken> Tokens(string reading, string surface)
    {
        int? id = ReadingId(reading);
        if (id is null) return [];

        var found = new List<DicToken>();
        ForEachToken(id.Value, token =>
        {
            if (token.Surface == surface)
                found.Add(token);
        });
        return found;
    }

    public string Reading(int readingId)
    {
        int start = KeyStart(readingId);
        int length = KeyLength(readingId);
        var sb = new StringBuilder(length);
        for (int i = 0; i < length; i++)
        {
            int code = _basePtr[_keyBytesOff + start + i];
            if (code <= 0 || code > _alphabetCount) continue;
            uint value = ReadU32(_alphabetOff + (long)(code - 1) * 4);
            if (Rune.TryCreate(value, out Rune rune))
                sb.Append(rune);
        }
        return sb.ToString();
    }

    // ── Tokens ──────────────────────────────────────────────────────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int TokenStart(int readingId) => (int)ReadU32(_tokenOffsetsOff + (long)readingId * 4);

    public int GetTokenCount(int readingId) => TokenStart(readingId + 1) - TokenStart(readingId);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ForEachTokenField(int readingId, TokenFieldAction body)
    {
        int start = TokenStart(readingId);
        int end = TokenStart(readingId + 1);
        for (int i = start; i < end; i++)
        {
            long at = _tokensOff + (long)i * DicFormat.TokenSize;
            body(
                ReadSurface((int)ReadU32(at)),
                ReadI16(at + 4),
                ReadU16(at + 6),
                ReadU16(at + 8));
        }
    }

    public void ForEachToken(int readingId, Action<DicToken> body)
    {
        ForEachTokenField(readingId, (surface, cost, lid, rid) =>
            body(new DicToken(surface, cost, lid, rid)));
    }

    public List<DicToken> Tokens(int readingId)
    {
        var list = new List<DicToken>(GetTokenCount(readingId));
        ForEachToken(readingId, token => list.Add(token));
        return list;
    }

    private string ReadSurface(int surfaceRef)
    {
        long at = _surfacePoolOff + surfaceRef;
        int length = ReadU16(at);
        return Encoding.UTF8.GetString(new ReadOnlySpan<byte>(_basePtr + at + 2, length));
    }

    // ── POS-indexed tables ──────────────────────────────────────────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int TransitionCost(int rid, int lid)
    {
        if ((uint)rid >= (uint)PosCount || (uint)lid >= (uint)PosCount)
            return 0;
        return ReadI16(_connectionOff + ((long)rid * PosCount + lid) * 2);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int PrefixPenalty(int lid)
    {
        if ((uint)lid >= (uint)PosCount) return 0;
        return ReadU16(_boundaryOff + (long)lid * 4);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int SuffixPenalty(int rid)
    {
        if ((uint)rid >= (uint)PosCount) return 0;
        return ReadU16(_boundaryOff + (long)rid * 4 + 2);
    }

    public string PosName(int id)
    {
        if ((uint)id >= (uint)PosCount) return "?";
        long at = _posNamesOff + _posNameOffsets[id];
        int length = ReadU16(at);
        return Encoding.UTF8.GetString(new ReadOnlySpan<byte>(_basePtr + at + 2, length));
    }
}
