using System.Buffers.Binary;
using System.Text;

namespace Vimeu.Ipc;

/// <summary>
/// Zero-reflection length-prefixed binary framing for Named Pipe IPC.
/// Fully NativeAOT-compatible (safe for both Vimeu.Tsf and Vimeu.Host).
/// </summary>
public static class IpcCodec
{
    public const int MaxFrameBytes = 1024 * 1024; // 1 MB safety cap

    public static byte[] EncodeRequest(IpcRequest req)
    {
        using var ms = new MemoryStream(64);
        ms.WriteByte((byte)req.Kind);
        WriteU64(ms, req.RequestId);
        WriteU64(ms, req.SessionId);
        WriteU16(ms, req.VirtualKey);
        if (req.Character is char ch)
        {
            ms.WriteByte(1);
            WriteU16(ms, ch);
        }
        else
        {
            ms.WriteByte(0);
        }
        ms.WriteByte(req.Modifiers);
        ms.WriteByte(req.Flag ? (byte)1 : (byte)0);
        WriteNullableString(ms, req.Text);
        return ms.ToArray();
    }

    public static IpcRequest DecodeRequest(ReadOnlySpan<byte> payload)
    {
        int pos = 0;
        var kind = (IpcRequestKind)ReadByte(payload, ref pos);
        ulong requestId = ReadU64(payload, ref pos);
        ulong sessionId = ReadU64(payload, ref pos);
        ushort vk = ReadU16(payload, ref pos);
        char? ch = ReadByte(payload, ref pos) != 0 ? (char)ReadU16(payload, ref pos) : null;
        byte mods = ReadByte(payload, ref pos);
        bool flag = ReadByte(payload, ref pos) != 0;
        string? text = ReadNullableString(payload, ref pos);
        return new IpcRequest(requestId, kind, sessionId, vk, ch, mods, flag, text);
    }

    public static byte[] EncodeResponse(IpcResponse res)
    {
        using var ms = new MemoryStream(128);
        ms.WriteByte((byte)res.Kind);
        WriteU64(ms, res.RequestId);
        WriteU64(ms, res.SessionId);
        WriteU64(ms, res.Generation);

        byte flags = 0;
        if (res.Handled) flags |= 1 << 0;
        if (res.ClearComposition) flags |= 1 << 1;
        if (res.HideCandidates) flags |= 1 << 2;
        if (res.OpenStateChanged.HasValue)
        {
            flags |= 1 << 3;
            if (res.OpenStateChanged.Value) flags |= 1 << 4;
        }
        if (res.Candidates is not null) flags |= 1 << 5;
        ms.WriteByte(flags);

        WriteNullableString(ms, res.CommitText);
        WriteNullableString(ms, res.ComposingText);
        WriteNullableString(ms, res.PendingReconvertExpectedText);
        WriteI32(ms, res.HostProcessId);
        WriteNullableString(ms, res.ErrorMessage);

        if (res.Candidates is IpcCandidatePage page)
        {
            WriteI32(ms, page.SelectedInPage);
            WriteI32(ms, page.PageIndex);
            WriteI32(ms, page.TotalPages);
            WriteI32(ms, page.TotalCandidates);
            WriteI32(ms, page.Items.Length);
            for (int i = 0; i < page.Items.Length; i++)
                WriteNullableString(ms, page.Items[i]);
        }

        return ms.ToArray();
    }

    public static IpcResponse DecodeResponse(ReadOnlySpan<byte> payload)
    {
        int pos = 0;
        var kind = (IpcResponseKind)ReadByte(payload, ref pos);
        ulong requestId = ReadU64(payload, ref pos);
        ulong sessionId = ReadU64(payload, ref pos);
        ulong generation = ReadU64(payload, ref pos);
        byte flags = ReadByte(payload, ref pos);

        bool handled = (flags & (1 << 0)) != 0;
        bool clearComp = (flags & (1 << 1)) != 0;
        bool hideCand = (flags & (1 << 2)) != 0;
        bool? openChanged = (flags & (1 << 3)) != 0 ? (flags & (1 << 4)) != 0 : null;
        bool hasCand = (flags & (1 << 5)) != 0;

        string? commitText = ReadNullableString(payload, ref pos);
        string? composingText = ReadNullableString(payload, ref pos);
        string? reconvertText = ReadNullableString(payload, ref pos);
        int hostPid = ReadI32(payload, ref pos);
        string? errorMsg = ReadNullableString(payload, ref pos);

        IpcCandidatePage? page = null;
        if (hasCand)
        {
            int selected = ReadI32(payload, ref pos);
            int pageIndex = ReadI32(payload, ref pos);
            int totalPages = ReadI32(payload, ref pos);
            int totalCands = ReadI32(payload, ref pos);
            int count = ReadI32(payload, ref pos);
            if (count < 0 || count > 1000)
                throw new InvalidDataException($"Invalid candidate page count: {count}");
            var items = new string[count];
            for (int i = 0; i < count; i++)
                items[i] = ReadNullableString(payload, ref pos) ?? "";
            page = new IpcCandidatePage(items, selected, pageIndex, totalPages, totalCands);
        }

        return new IpcResponse(
            requestId, kind, sessionId, generation, handled,
            commitText, composingText, clearComp, hideCand,
            page, openChanged, reconvertText, hostPid, errorMsg);
    }

    public static void WriteFrame(Stream stream, ReadOnlySpan<byte> payload)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lenBuf, payload.Length);
        stream.Write(lenBuf);
        stream.Write(payload);
        stream.Flush();
    }

    public static async Task WriteFrameAsync(Stream stream, byte[] payload, CancellationToken ct = default)
    {
        byte[] lenBuf = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lenBuf, payload.Length);
        await stream.WriteAsync(lenBuf, ct).ConfigureAwait(false);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static byte[]? ReadFrame(Stream stream)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        if (!ReadExact(stream, lenBuf)) return null;
        int len = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
        if (len <= 0 || len > MaxFrameBytes)
            throw new InvalidDataException($"Invalid IPC frame length: {len}");
        byte[] buf = new byte[len];
        if (!ReadExact(stream, buf)) return null;
        return buf;
    }

    public static async Task<byte[]?> ReadFrameAsync(Stream stream, CancellationToken ct = default)
    {
        byte[] lenBuf = new byte[4];
        if (!await ReadExactAsync(stream, lenBuf, ct).ConfigureAwait(false)) return null;
        int len = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
        if (len <= 0 || len > MaxFrameBytes)
            throw new InvalidDataException($"Invalid IPC frame length: {len}");
        byte[] buf = new byte[len];
        if (!await ReadExactAsync(stream, buf, ct).ConfigureAwait(false)) return null;
        return buf;
    }

    private static bool ReadExact(Stream stream, Span<byte> buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = stream.Read(buffer[total..]);
            if (n == 0) return false;
            total += n;
        }
        return true;
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct).ConfigureAwait(false);
            if (n == 0) return false;
            total += n;
        }
        return true;
    }

    private static void WriteU16(Stream s, ushort v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(b, v);
        s.Write(b);
    }

    private static void WriteI32(Stream s, int v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(b, v);
        s.Write(b);
    }

    private static void WriteU64(Stream s, ulong v)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(b, v);
        s.Write(b);
    }

    private static void WriteNullableString(Stream s, string? value)
    {
        if (value is null)
        {
            WriteI32(s, -1);
            return;
        }
        byte[] utf8 = Encoding.UTF8.GetBytes(value);
        WriteI32(s, utf8.Length);
        s.Write(utf8);
    }

    private static byte ReadByte(ReadOnlySpan<byte> span, ref int pos) => span[pos++];

    private static ushort ReadU16(ReadOnlySpan<byte> span, ref int pos)
    {
        ushort v = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(pos, 2));
        pos += 2;
        return v;
    }

    private static int ReadI32(ReadOnlySpan<byte> span, ref int pos)
    {
        int v = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(pos, 4));
        pos += 4;
        return v;
    }

    private static ulong ReadU64(ReadOnlySpan<byte> span, ref int pos)
    {
        ulong v = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(pos, 8));
        pos += 8;
        return v;
    }

    private static string? ReadNullableString(ReadOnlySpan<byte> span, ref int pos)
    {
        int len = ReadI32(span, ref pos);
        if (len < 0) return null;
        string s = Encoding.UTF8.GetString(span.Slice(pos, len));
        pos += len;
        return s;
    }
}
