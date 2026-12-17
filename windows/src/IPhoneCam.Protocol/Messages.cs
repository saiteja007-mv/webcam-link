using System.Text.Json;
using System.Text.Json.Serialization;

namespace IPhoneCam.Protocol;

public sealed record HelloPc(int V, string PcId, string PcName, string Nonce, string Pub);
public sealed record HelloPhone(int V, string Sender, string PhoneId, string PhoneName, string Model,
    string AppVersion, string Nonce, string Pub, bool Paired);
public sealed record PairConfirm(bool Ok);
/// <summary>PC → phone after HelloPhone: "resume" (known pair, go encrypted) or "pair" (§4 step 3).</summary>
public sealed record Begin(string Mode)
{
    public const string Resume = "resume", Pair = "pair";
}
public sealed record ErrorMsg(string Code, string Text);
public sealed record Ping(long T);
public sealed record Pong(long T, long PhoneT);

/// <summary>camelCase JSON, unknown keys ignored (§3).</summary>
public static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static byte[] Bytes<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Options);

    public static T Parse<T>(ReadOnlySpan<byte> utf8) =>
        JsonSerializer.Deserialize<T>(utf8, Options) ?? throw new ProtocolException($"empty {typeof(T).Name}");
}
