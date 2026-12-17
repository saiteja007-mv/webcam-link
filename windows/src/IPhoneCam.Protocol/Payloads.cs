using System.Buffers.Binary;

namespace IPhoneCam.Protocol;

/// <summary>§6: u64 BE ptsUs ‖ u8 flags ‖ Annex-B access unit.</summary>
public static class VideoPayload
{
    public readonly record struct Parsed(long PtsUs, bool Key, bool Hevc, bool TenBit, ReadOnlyMemory<byte> AnnexB);

    public static byte[] Build(long ptsUs, bool key, bool hevc, ReadOnlySpan<byte> annexB)
    {
        var b = new byte[9 + annexB.Length];
        BinaryPrimitives.WriteInt64BigEndian(b, ptsUs);
        b[8] = (byte)((key ? 1 : 0) | (hevc ? 2 : 0));
        annexB.CopyTo(b.AsSpan(9));
        return b;
    }

    public static Parsed Parse(ReadOnlyMemory<byte> payload)
    {
        if (payload.Length < 9) throw new ProtocolException("video payload too short");
        var s = payload.Span;
        return new(BinaryPrimitives.ReadInt64BigEndian(s), (s[8] & 1) != 0, (s[8] & 2) != 0, (s[8] & 4) != 0, payload[9..]);
    }
}

/// <summary>§7: u64 BE ptsUs ‖ u8 channels ‖ s16le PCM, 48 kHz.</summary>
public static class AudioPayload
{
    public readonly record struct Parsed(long PtsUs, int Channels, ReadOnlyMemory<byte> Pcm);

    public static byte[] Build(long ptsUs, int channels, ReadOnlySpan<byte> pcm)
    {
        var b = new byte[9 + pcm.Length];
        BinaryPrimitives.WriteInt64BigEndian(b, ptsUs);
        b[8] = (byte)channels;
        pcm.CopyTo(b.AsSpan(9));
        return b;
    }

    public static Parsed Parse(ReadOnlyMemory<byte> payload)
    {
        if (payload.Length < 9) throw new ProtocolException("audio payload too short");
        var s = payload.Span;
        if (s[8] is < 1 or > 2) throw new ProtocolException("bad channel count");
        return new(BinaryPrimitives.ReadInt64BigEndian(s), s[8], payload[9..]);
    }
}
