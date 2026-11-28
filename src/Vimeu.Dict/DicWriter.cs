using System.Buffers.Binary;
using System.Text;

namespace Vimeu.Dict;

/// <summary>
/// Builds a deterministic <c>vimeu.dic</c> binary (byte-for-byte compatible with macOS vimeu).
/// </summary>
public sealed class DicWriter
{
    public readonly record struct Stats(
        int ReadingCount,
        int TokenCount,
        int SurfaceCount,
        int PosCount,
        int DroppedLongReadings,
        long FileSize);

    private readonly record struct Token(string Surface, int Cost, int Lid, int Rid);

    private readonly Dictionary<string, List<Token>> _tokensByReading = [];
    private readonly Dictionary<string, uint> _surfaceRefs = [];
    private readonly MemoryStream _surfacePool = new();
    private int _droppedLongReadings;

    private short[] _connection = [];
    private string[] _posNames = [];
    private ushort[] _prefixPenalty = [];
    private ushort[] _suffixPenalty = [];
    private int _unknownPosId;

    public void SetPosTable(
        IReadOnlyList<string> names,
        short[] connection,
        ushort[] prefixPenalty,
        ushort[] suffixPenalty,
        int unknownPosId = 0)
    {
        int n = names.Count;
        if (n > ushort.MaxValue)
            throw DicException.PosOverflow(n);
        if (connection.Length != n * n)
            throw DicException.ConnectionSizeMismatch(n * n, connection.Length);
        if (prefixPenalty.Length != n || suffixPenalty.Length != n)
            throw new ArgumentException("prefixPenalty and suffixPenalty must have length posCount.");

        _posNames = names is string[] arr ? arr : [.. names];
        _connection = connection;
        _prefixPenalty = prefixPenalty;
        _suffixPenalty = suffixPenalty;
        _unknownPosId = unknownPosId;
    }

    public void Add(string reading, string surface, int cost, int lid, int rid)
    {
        if (string.IsNullOrEmpty(reading) || string.IsNullOrEmpty(surface))
            return;

        int scalarCount = 0;
        foreach (Rune _ in reading.EnumerateRunes())
            scalarCount++;

        if (scalarCount > DicFormat.MaxReadingLength)
        {
            _droppedLongReadings++;
            return;
        }

        if (Encoding.UTF8.GetByteCount(surface) > ushort.MaxValue)
            throw DicException.SurfaceTooLong(surface);

        if (!_tokensByReading.TryGetValue(reading, out List<Token>? list))
        {
            list = [];
            _tokensByReading[reading] = list;
        }
        list.Add(new Token(surface, cost, lid, rid));
    }

    private uint Intern(string surface)
    {
        if (_surfaceRefs.TryGetValue(surface, out uint existing))
            return existing;

        byte[] utf8 = Encoding.UTF8.GetBytes(surface);
        uint surfaceRef = checked((uint)_surfacePool.Length);
        WriteU16(_surfacePool, (ushort)utf8.Length);
        _surfacePool.Write(utf8);
        _surfaceRefs[surface] = surfaceRef;
        return surfaceRef;
    }

    public Stats Write(string path)
    {
        // 1. Collect and sort distinct Unicode scalars across all readings.
        var scalarSet = new HashSet<uint>();
        foreach (string reading in _tokensByReading.Keys)
        {
            foreach (Rune rune in reading.EnumerateRunes())
                scalarSet.Add((uint)rune.Value);
        }

        uint[] alphabet = [.. scalarSet];
        Array.Sort(alphabet);
        if (alphabet.Length > 255)
            throw DicException.AlphabetOverflow(alphabet.Length);

        var codeOfScalar = new Dictionary<uint, byte>(alphabet.Length);
        for (int i = 0; i < alphabet.Length; i++)
            codeOfScalar[alphabet[i]] = (byte)(i + 1);

        // 2. Encode and sort readings lexicographically by code sequence.
        var keys = new (byte[] Codes, string Reading)[_tokensByReading.Count];
        int keyIdx = 0;
        foreach (string reading in _tokensByReading.Keys)
        {
            var codes = new List<byte>(reading.Length);
            foreach (Rune rune in reading.EnumerateRunes())
                codes.Add(codeOfScalar[(uint)rune.Value]);
            keys[keyIdx++] = (codes.ToArray(), reading);
        }
        Array.Sort(keys, static (a, b) => Utf8Order.CompareBytes(a.Codes, b.Codes));

        // 3. Flatten keys and tokens.
        using var keyOffsets = new MemoryStream((keys.Length + 1) * 4);
        using var keyBytes = new MemoryStream();
        using var tokenOffsets = new MemoryStream((keys.Length + 1) * 4);
        using var tokens = new MemoryStream();

        int tokenCount = 0;
        foreach ((byte[] codes, string reading) in keys)
        {
            WriteU32(keyOffsets, checked((uint)keyBytes.Length));
            keyBytes.Write(codes);
            WriteU32(tokenOffsets, checked((uint)tokenCount));

            List<Token> group = _tokensByReading[reading];
            group.Sort(static (a, b) =>
            {
                int c = a.Cost.CompareTo(b.Cost);
                if (c != 0) return c;
                if (a.Surface != b.Surface)
                {
                    int s = Utf8Order.Compare(a.Surface, b.Surface);
                    if (s != 0) return s;
                }
                c = a.Lid.CompareTo(b.Lid);
                if (c != 0) return c;
                return a.Rid.CompareTo(b.Rid);
            });

            foreach (Token t in group)
            {
                WriteU32(tokens, Intern(t.Surface));
                short clampedCost = (short)Math.Clamp(t.Cost, short.MinValue, short.MaxValue);
                WriteI16(tokens, clampedCost);
                WriteU16(tokens, checked((ushort)t.Lid));
                WriteU16(tokens, checked((ushort)t.Rid));
                WriteU16(tokens, 0); // reserved
            }
            tokenCount += group.Count;
        }
        WriteU32(keyOffsets, checked((uint)keyBytes.Length));
        WriteU32(tokenOffsets, checked((uint)tokenCount));

        // 4. POS-indexed tables.
        using var alphabetBytes = new MemoryStream(alphabet.Length * 4);
        foreach (uint scalar in alphabet)
            WriteU32(alphabetBytes, scalar);

        using var connectionBytes = new MemoryStream(_connection.Length * 2);
        foreach (short c in _connection)
            WriteI16(connectionBytes, c);

        using var boundaryBytes = new MemoryStream(_posNames.Length * 4);
        for (int i = 0; i < _posNames.Length; i++)
        {
            WriteU16(boundaryBytes, _prefixPenalty[i]);
            WriteU16(boundaryBytes, _suffixPenalty[i]);
        }

        using var posNameBytes = new MemoryStream();
        foreach (string name in _posNames)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(name);
            if (utf8.Length > ushort.MaxValue)
                throw DicException.SurfaceTooLong(name);
            WriteU16(posNameBytes, (ushort)utf8.Length);
            posNameBytes.Write(utf8);
        }

        // 5. Lay out sections 8-byte aligned.
        (DicSection Section, MemoryStream Data)[] sections =
        [
            (DicSection.Alphabet, alphabetBytes),
            (DicSection.KeyOffsets, keyOffsets),
            (DicSection.KeyBytes, keyBytes),
            (DicSection.TokenOffsets, tokenOffsets),
            (DicSection.Tokens, tokens),
            (DicSection.SurfacePool, _surfacePool),
            (DicSection.Connection, connectionBytes),
            (DicSection.Boundary, boundaryBytes),
            (DicSection.PosNames, posNameBytes),
        ];

        using var body = new MemoryStream();
        var table = new (ulong Offset, ulong Length)[DicFormat.SectionCount];
        foreach ((DicSection section, MemoryStream data) in sections)
        {
            AlignTo8(body);
            table[(int)section] = ((ulong)(DicFormat.HeaderSize + body.Length), (ulong)data.Length);
            data.Position = 0;
            data.CopyTo(body);
        }

        byte[] bodyBytes = body.ToArray();
        ulong contentHash = ContentHash.Hash(bodyBytes);

        // 6. Write header + body atomically.
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string tmpPath = $"{path}.tmp.{Guid.NewGuid():N}";
        long totalSize;
        try
        {
            using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                Span<byte> header = stackalloc byte[DicFormat.HeaderSize];
                header.Clear();
                DicFormat.Magic.CopyTo(header);
                BinaryPrimitives.WriteUInt32LittleEndian(header[8..], DicFormat.FormatVersion);
                BinaryPrimitives.WriteUInt32LittleEndian(header[12..], 0); // flags
                BinaryPrimitives.WriteUInt32LittleEndian(header[16..], (uint)keys.Length);
                BinaryPrimitives.WriteUInt32LittleEndian(header[20..], (uint)tokenCount);
                BinaryPrimitives.WriteUInt32LittleEndian(header[24..], (uint)_posNames.Length);
                BinaryPrimitives.WriteUInt32LittleEndian(header[28..], (uint)_unknownPosId);
                BinaryPrimitives.WriteUInt32LittleEndian(header[32..], (uint)alphabet.Length);
                BinaryPrimitives.WriteUInt32LittleEndian(header[36..], 0); // reserved
                BinaryPrimitives.WriteUInt64LittleEndian(header[40..], contentHash);

                for (int i = 0; i < table.Length; i++)
                {
                    int entryOff = DicFormat.SectionTableOffset + i * 16;
                    BinaryPrimitives.WriteUInt64LittleEndian(header[entryOff..], table[i].Offset);
                    BinaryPrimitives.WriteUInt64LittleEndian(header[(entryOff + 8)..], table[i].Length);
                }

                fs.Write(header);
                fs.Write(bodyBytes);
                totalSize = fs.Length;
            }

            File.Move(tmpPath, path, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            throw;
        }

        return new Stats(
            ReadingCount: keys.Length,
            TokenCount: tokenCount,
            SurfaceCount: _surfaceRefs.Count,
            PosCount: _posNames.Length,
            DroppedLongReadings: _droppedLongReadings,
            FileSize: totalSize);
    }

    private static void AlignTo8(MemoryStream stream)
    {
        int rem = (int)(stream.Length & 7);
        if (rem == 0) return;
        Span<byte> pad = stackalloc byte[8 - rem];
        pad.Clear();
        stream.Write(pad);
    }

    private static void WriteU16(Stream s, ushort value)
    {
        Span<byte> buf = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteI16(Stream s, short value)
    {
        Span<byte> buf = stackalloc byte[2];
        BinaryPrimitives.WriteInt16LittleEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteU32(Stream s, uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
        s.Write(buf);
    }
}
