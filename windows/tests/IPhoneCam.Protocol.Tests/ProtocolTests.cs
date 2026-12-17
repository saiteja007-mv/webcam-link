using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IPhoneCam.Protocol;

namespace IPhoneCam.Protocol.Tests;

public class ProtocolTests
{
    static readonly JsonElement V = LoadVectors();

    static JsonElement LoadVectors()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "protocol", "test-vectors.json")))
            dir = Path.GetDirectoryName(dir);
        if (dir == null) throw new FileNotFoundException("protocol/test-vectors.json not found above " + AppContext.BaseDirectory);
        return JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "protocol", "test-vectors.json"))).RootElement;
    }

    static byte[] Hex(string name) => Convert.FromHexString(V.GetProperty(name).GetString()!);
    static byte[] Hex(JsonElement e, string name) => Convert.FromHexString(e.GetProperty(name).GetString()!);

    [Fact]
    public void Hkdf_matches_rfc5869_case1()
    {
        var okm = HKDF.DeriveKey(HashAlgorithmName.SHA256,
            Convert.FromHexString("0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b"), 42,
            Convert.FromHexString("000102030405060708090a0b0c"), Convert.FromHexString("f0f1f2f3f4f5f6f7f8f9"));
        Assert.Equal("3cb25f25faacd57a90434f64d0362f2a2d2d0a90cf1a5a4c5db02d56ecc4c5bf34007208d5b887185865",
            Convert.ToHexStringLower(okm));
    }

    [Fact]
    public void Identities_match_vectors()
    {
        foreach (var side in new[] { "phone", "pc" })
        {
            var s = V.GetProperty(side);
            using var id = Identity.FromParameters(Hex(s, "d"), Hex(s, "pub"));
            Assert.Equal(Hex(s, "pub"), id.PublicX963);
            Assert.Equal(s.GetProperty("id").GetString(), id.Id);
            Assert.Equal(id.Id, Identity.DeviceId(Hex(s, "pub")));
            Assert.Equal(16, id.Id.Length);
        }
    }

    [Fact]
    public void Ecdh_both_ways_matches_vector_z()
    {
        var p = V.GetProperty("phone"); var c = V.GetProperty("pc");
        using var phone = Identity.FromParameters(Hex(p, "d"), Hex(p, "pub"));
        using var pc = Identity.FromParameters(Hex(c, "d"), Hex(c, "pub"));
        Assert.Equal(Hex("z"), phone.Agree(pc.PublicX963));
        Assert.Equal(Hex("z"), pc.Agree(phone.PublicX963));
    }

    [Fact]
    public void Pairing_code_and_key_match_vectors()
    {
        var phonePub = Hex(V.GetProperty("phone"), "pub"); var pcPub = Hex(V.GetProperty("pc"), "pub");
        var code = Pairing.Code(phonePub, pcPub);
        Assert.Equal(V.GetProperty("code").GetString(), code);
        Assert.Matches("^[0-9]{6}$", code);
        Assert.NotEqual(code, Pairing.Code(pcPub, phonePub));
        Assert.Equal(Hex("pairKey"), Pairing.PairKey(Hex("z"), phonePub, pcPub));
    }

    [Fact]
    public void Session_keys_match_vectors()
    {
        var (c2p, p2c) = SessionCrypto.DeriveKeys(Hex("pairKey"), Hex("nonceC"), Hex("nonceP"));
        Assert.Equal(Hex("keyC2P"), c2p);
        Assert.Equal(Hex("keyP2C"), p2c);
    }

    [Fact]
    public void Sealed_frames_match_vectors_and_open_on_the_other_side()
    {
        using var pc = new SessionCrypto(Hex("pairKey"), Hex("nonceC"), Hex("nonceP"), isPc: true);
        using var phone = new SessionCrypto(Hex("pairKey"), Hex("nonceC"), Hex("nonceP"), isPc: false);
        foreach (var f in V.GetProperty("frames").EnumerateArray())
        {
            var type = (MsgType)f.GetProperty("type").GetInt32();
            var payload = Hex(f, "payload");
            var fromPc = f.GetProperty("dir").GetString() == "c2p";
            var sealedFrame = (fromPc ? pc : phone).Seal(type, payload);
            Assert.Equal(Hex(f, "frame"), sealedFrame);
            var (t, p) = (fromPc ? phone : pc).Open(sealedFrame.AsSpan(4));
            Assert.Equal(type, t);
            Assert.Equal(payload, p);
        }
    }

    [Fact]
    public void Plain_frame_matches_vector()
    {
        var f = V.GetProperty("plainFrame");
        var frame = Frame.EncodePlain((MsgType)f.GetProperty("type").GetInt32(), Hex(f, "payload"));
        Assert.Equal(Hex(f, "frame"), frame);
        var (t, p) = Frame.DecodePlain(frame.AsSpan(4));
        Assert.Equal(MsgType.HelloPc, t);
        Assert.Equal(Hex(f, "payload"), p);
    }

    [Fact]
    public void Open_rejects_tampered_tag()
    {
        using var pc = new SessionCrypto(Hex("pairKey"), Hex("nonceC"), Hex("nonceP"), true);
        using var phone = new SessionCrypto(Hex("pairKey"), Hex("nonceC"), Hex("nonceP"), false);
        var f = pc.Seal(MsgType.Ping, "{\"t\":1}"u8);
        f[^1] ^= 1;
        Assert.Throws<ProtocolException>(() => phone.Open(f.AsSpan(4)));
    }

    [Fact]
    public void Open_rejects_replayed_or_skipped_counter()
    {
        using var pc = new SessionCrypto(Hex("pairKey"), Hex("nonceC"), Hex("nonceP"), true);
        using var phone = new SessionCrypto(Hex("pairKey"), Hex("nonceC"), Hex("nonceP"), false);
        var a = pc.Seal(MsgType.Ping, "{\"t\":1}"u8);
        var b = pc.Seal(MsgType.Ping, "{\"t\":2}"u8);
        var c = pc.Seal(MsgType.Ping, "{\"t\":3}"u8);
        phone.Open(a.AsSpan(4));
        Assert.Throws<ProtocolException>(() => phone.Open(a.AsSpan(4)));   // replay
        using var phone2 = new SessionCrypto(Hex("pairKey"), Hex("nonceC"), Hex("nonceP"), false);
        phone2.Open(a.AsSpan(4));
        Assert.Throws<ProtocolException>(() => phone2.Open(c.AsSpan(4)));  // skipped b
        _ = b;
    }

    [Fact]
    public async Task FrameReader_rejects_over_8MiB()
    {
        var buf = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buf, Frame.MaxLength + 1);
        var r = new FrameReader(new MemoryStream(buf));
        await Assert.ThrowsAsync<ProtocolException>(() => r.ReadFrameAsync(CancellationToken.None));
    }

    [Fact]
    public async Task FrameReader_throws_on_eof_mid_frame()
    {
        var full = Frame.EncodePlain(MsgType.Ping, "{\"t\":1}"u8);
        var r = new FrameReader(new MemoryStream(full[..^2]));
        await Assert.ThrowsAsync<ProtocolException>(() => r.ReadFrameAsync(CancellationToken.None));
    }

    [Fact]
    public async Task FrameReader_reads_consecutive_frames()
    {
        var ms = new MemoryStream();
        ms.Write(Frame.EncodePlain(MsgType.Ping, "a"u8));
        ms.Write(Frame.EncodePlain(MsgType.Pong, "bc"u8));
        ms.Position = 0;
        var r = new FrameReader(ms);
        Assert.Equal(Frame.DecodePlain(await r.ReadFrameAsync(default)).Type, MsgType.Ping);
        var (t, p) = Frame.DecodePlain(await r.ReadFrameAsync(default));
        Assert.Equal(MsgType.Pong, t);
        Assert.Equal("bc"u8.ToArray(), p);
    }

    [Fact]
    public void Video_and_audio_payload_roundtrip_and_match_vectors()
    {
        var v = V.GetProperty("video");
        var built = VideoPayload.Build(v.GetProperty("ptsUs").GetInt64(), true, true, Hex(v, "annexB"));
        Assert.Equal(Hex(v, "payload"), built);
        var pv = VideoPayload.Parse(built);
        Assert.Equal(v.GetProperty("ptsUs").GetInt64(), pv.PtsUs);
        Assert.True(pv.Key); Assert.True(pv.Hevc); Assert.False(pv.TenBit);
        Assert.Equal(Hex(v, "annexB"), pv.AnnexB.ToArray());

        var a = V.GetProperty("audio");
        var ab = AudioPayload.Build(a.GetProperty("ptsUs").GetInt64(), 1, Hex(a, "pcm"));
        Assert.Equal(Hex(a, "payload"), ab);
        var pa = AudioPayload.Parse(ab);
        Assert.Equal(1, pa.Channels);
        Assert.Equal(a.GetProperty("ptsUs").GetInt64(), pa.PtsUs);
        Assert.Equal(Hex(a, "pcm"), pa.Pcm.ToArray());
    }

    [Fact]
    public void Json_messages_use_camel_case_and_ignore_unknown_keys()
    {
        var bytes = Json.Bytes(new HelloPc(1, "aabbccddeeff0011", "BOBBY", "bm9uY2U=", "cHVi"));
        var text = Encoding.UTF8.GetString(bytes);
        Assert.Contains("\"pcId\":\"aabbccddeeff0011\"", text);
        Assert.Contains("\"pcName\":\"BOBBY\"", text);
        var hp = Json.Parse<HelloPhone>("{\"v\":1,\"sender\":\"ios\",\"phoneId\":\"x\",\"phoneName\":\"P\",\"model\":\"iPhone17,1\",\"appVersion\":\"0.1.0\",\"nonce\":\"n\",\"pub\":\"p\",\"paired\":true,\"extra\":5}"u8);
        Assert.True(hp.Paired);
        Assert.Equal("ios", hp.Sender);
    }

    [Fact]
    public void Identity_pkcs8_roundtrip_keeps_id()
    {
        using var a = Identity.Create();
        using var b = Identity.ImportPkcs8(a.ExportPkcs8());
        Assert.Equal(a.Id, b.Id);
        Assert.Equal(a.PublicX963, b.PublicX963);
    }
}
