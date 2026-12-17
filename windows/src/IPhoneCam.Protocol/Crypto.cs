using System.Buffers.Binary;
using System.Security.Cryptography;

namespace IPhoneCam.Protocol;

/// <summary>A device's P-256 key-agreement key (§4).</summary>
public sealed class Identity : IDisposable
{
    readonly ECDiffieHellman _ec;
    public byte[] PublicX963 { get; }
    public string Id { get; }

    Identity(ECDiffieHellman ec)
    {
        _ec = ec;
        var q = ec.ExportParameters(false).Q;
        PublicX963 = [0x04, .. q.X!, .. q.Y!];
        Id = DeviceId(PublicX963);
    }

    public static Identity Create() => new(ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256));

    public static Identity ImportPkcs8(byte[] pkcs8)
    {
        var ec = ECDiffieHellman.Create();
        ec.ImportPkcs8PrivateKey(pkcs8, out _);
        return new(ec);
    }

    /// <summary>From a raw private scalar and its X9.63 public point (test vectors).</summary>
    public static Identity FromParameters(byte[] d, byte[] publicX963)
    {
        var ec = ECDiffieHellman.Create();
        ec.ImportParameters(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, D = d, Q = Point(publicX963) });
        return new(ec);
    }

    public byte[] ExportPkcs8() => _ec.ExportPkcs8PrivateKey();
    public byte[] ExportD() => _ec.ExportParameters(true).D!;

    /// <summary>Raw ECDH shared secret Z (32-byte x-coordinate).</summary>
    public byte[] Agree(byte[] peerX963)
    {
        using var peer = ECDiffieHellman.Create();
        peer.ImportParameters(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = Point(peerX963) });
        return _ec.DeriveRawSecretAgreement(peer.PublicKey);
    }

    public static string DeviceId(byte[] publicX963) => Convert.ToHexStringLower(SHA256.HashData(publicX963).AsSpan(0, 8));

    static ECPoint Point(byte[] x963)
    {
        if (x963.Length != 65 || x963[0] != 0x04) throw new ProtocolException("bad public key");
        return new ECPoint { X = x963[1..33], Y = x963[33..65] };
    }

    public void Dispose() => _ec.Dispose();
}

public static class Pairing
{
    public static string Code(byte[] phonePub, byte[] pcPub)
    {
        var h = SHA256.HashData([.. phonePub, .. pcPub]);
        return (BinaryPrimitives.ReadUInt32BigEndian(h) % 1_000_000).ToString("D6");
    }

    public static byte[] PairKey(byte[] z, byte[] phonePub, byte[] pcPub) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, z, 32, "iphonecam-pair-v1"u8.ToArray(), [.. phonePub, .. pcPub]);
}

/// <summary>Per-session AES-256-GCM framing (§2, §4). Callers serialize Seal with the socket write.</summary>
public sealed class SessionCrypto : IDisposable
{
    readonly AesGcm _send, _recv;
    ulong _sendCounter, _recvCounter;
    readonly object _sendLock = new();

    public SessionCrypto(byte[] pairKey, byte[] nonceC, byte[] nonceP, bool isPc)
    {
        var (c2p, p2c) = DeriveKeys(pairKey, nonceC, nonceP);
        _send = new AesGcm(isPc ? c2p : p2c, 16);
        _recv = new AesGcm(isPc ? p2c : c2p, 16);
    }

    public static (byte[] C2P, byte[] P2C) DeriveKeys(byte[] pairKey, byte[] nonceC, byte[] nonceP)
    {
        byte[] salt = [.. nonceC, .. nonceP];
        return (HKDF.DeriveKey(HashAlgorithmName.SHA256, pairKey, 32, salt, "c2p"u8.ToArray()),
                HKDF.DeriveKey(HashAlgorithmName.SHA256, pairKey, 32, salt, "p2c"u8.ToArray()));
    }

    /// <summary>Whole frame including its length header.</summary>
    public byte[] Seal(MsgType type, ReadOnlySpan<byte> payload)
    {
        int n = 1 + payload.Length + 16;
        if (n > Frame.MaxLength) throw new ProtocolException("payload too large");
        var frame = new byte[4 + n];
        BinaryPrimitives.WriteUInt32BigEndian(frame, (uint)n);
        var plain = new byte[1 + payload.Length];
        plain[0] = (byte)type;
        payload.CopyTo(plain.AsSpan(1));
        Span<byte> nonce = stackalloc byte[12];
        lock (_sendLock)
        {
            BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], _sendCounter++);
            _send.Encrypt(nonce, plain, frame.AsSpan(4, plain.Length), frame.AsSpan(4 + plain.Length, 16), frame.AsSpan(0, 4));
        }
        return frame;
    }

    /// <summary>Opens a frame body (the bytes after the length header).</summary>
    public (MsgType Type, byte[] Payload) Open(ReadOnlySpan<byte> body)
    {
        if (body.Length < 17) throw new ProtocolException("encrypted frame too short");
        Span<byte> header = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)body.Length);
        Span<byte> nonce = stackalloc byte[12];
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], _recvCounter);
        var plain = new byte[body.Length - 16];
        try { _recv.Decrypt(nonce, body[..^16], body[^16..], plain, header); }
        catch (CryptographicException) { throw new ProtocolException("frame failed to open (wrong key, replay or skipped frame)"); }
        _recvCounter++;
        return ((MsgType)plain[0], plain[1..]);
    }

    public void Dispose() { _send.Dispose(); _recv.Dispose(); }
}
