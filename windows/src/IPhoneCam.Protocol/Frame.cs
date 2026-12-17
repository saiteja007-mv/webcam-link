using System.Buffers.Binary;

namespace IPhoneCam.Protocol;

/// <summary>Message type byte, docs/PROTOCOL.md §3.</summary>
public enum MsgType : byte
{
    HelloPc = 0x01, HelloPhone = 0x02, PairConfirm = 0x03, Error = 0x04, Begin = 0x05,
    Video = 0x10, Audio = 0x11, State = 0x12, Control = 0x13, Ping = 0x14, Pong = 0x15,
}

public sealed class ProtocolException(string message) : Exception(message);

/// <summary>Frame = u32 BE length ‖ body (§2).</summary>
public static class Frame
{
    public const int MaxLength = 8 * 1024 * 1024;

    public static byte[] EncodePlain(MsgType type, ReadOnlySpan<byte> payload)
    {
        var b = new byte[5 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(b, (uint)(1 + payload.Length));
        b[4] = (byte)type;
        payload.CopyTo(b.AsSpan(5));
        return b;
    }

    public static (MsgType Type, byte[] Payload) DecodePlain(ReadOnlySpan<byte> body)
    {
        if (body.Length < 1) throw new ProtocolException("empty frame");
        return ((MsgType)body[0], body[1..].ToArray());
    }
}

/// <summary>Reads frame bodies (the bytes after the length header) from a stream.</summary>
public sealed class FrameReader(Stream stream)
{
    readonly byte[] _len = new byte[4];

    public async Task<byte[]> ReadFrameAsync(CancellationToken ct)
    {
        await ReadExact(_len, ct);
        var n = BinaryPrimitives.ReadUInt32BigEndian(_len);
        if (n > Frame.MaxLength) throw new ProtocolException($"frame too large ({n} bytes)");
        var body = new byte[n];
        await ReadExact(body, ct);
        return body;
    }

    async Task ReadExact(byte[] buf, CancellationToken ct)
    {
        try { await stream.ReadExactlyAsync(buf, ct); }
        catch (EndOfStreamException) { throw new ProtocolException("connection closed mid-frame"); }
    }
}
