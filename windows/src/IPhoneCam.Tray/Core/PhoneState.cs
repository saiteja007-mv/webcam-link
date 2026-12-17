using System.Text.Json;
using IPhoneCam.Protocol;

namespace IPhoneCam.Tray;

public sealed record FormatInfo(int W, int H, int Fps)
{
    public override string ToString() => $"{W}×{H} @ {Fps}";
}
public sealed record SizeInfo(int W, int H);
public sealed record LensInfo(string Id, string? Name, double MinZoom, double MaxZoom)
{
    public override string ToString() => Name ?? Id;
}
public sealed record FocusInfo(string? Mode, double? Position);
public sealed record ExposureInfo(string? Mode, double? Bias, double? Iso, double? ShutterUs,
    double? MinIso, double? MaxIso, double? MinShutterUs, double? MaxShutterUs, double? MinBias, double? MaxBias);
public sealed record WhiteBalanceInfo(string? Mode, double? Kelvin);
public sealed record TorchInfo(bool? On, bool? Available, double? Level);
public sealed record MicInfo(int? Channels);
public sealed record RecordingInfo(bool? On, string? Codec, double? Seconds);
public sealed record EffectInfo(double? Blur);
public sealed record StepDownInfo(FormatInfo? From, FormatInfo? To, string? Reason);

/// <summary>The phone's State message (docs/PROTOCOL.md §9). Every key is optional: null = unknown / not supported.</summary>
public sealed class PhoneState
{
    public string? AppVersion { get; init; }
    public bool? Streaming { get; init; }
    public string? Codec { get; init; }
    public List<LensInfo>? Lenses { get; init; }
    public string? ActiveLens { get; init; }
    public List<FormatInfo>? Formats { get; init; }
    public FormatInfo? ActiveFormat { get; init; }
    public SizeInfo? SentSize { get; init; }
    public double? BitrateMbps { get; init; }
    public double? Zoom { get; init; }
    public FocusInfo? Focus { get; init; }
    public ExposureInfo? Exposure { get; init; }
    public WhiteBalanceInfo? WhiteBalance { get; init; }
    public bool? Stabilization { get; init; }
    public TorchInfo? Torch { get; init; }
    public bool? Mirror { get; init; }
    public string? Orientation { get; init; }
    public bool? VoiceProcessing { get; init; }
    public MicInfo? Mic { get; init; }
    public RecordingInfo? Recording { get; init; }
    public EffectInfo? Effect { get; init; }
    public string? Thermal { get; init; }
    public double? Battery { get; init; }
    public bool? Charging { get; init; }
    public bool? Paused { get; init; }
    public StepDownInfo? StepDown { get; init; }
    public bool? ScreenDim { get; init; }

    public static PhoneState? TryParse(ReadOnlySpan<byte> json)
    {
        try { return JsonSerializer.Deserialize<PhoneState>(json, Json.Options); }
        catch (JsonException e) { Log.Warn($"bad State: {e.Message}"); return null; }
    }
}
