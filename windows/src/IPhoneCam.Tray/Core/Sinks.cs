using System.Runtime.InteropServices;
using IPhoneCam.FrameChannel;
using IPhoneCam.Media;

namespace IPhoneCam.Tray;

/// <summary>Where decoded frames go: the virtual camera's frame channel, or a fake in tests.</summary>
public interface IFrameSink : IDisposable
{
    Demand ReadDemand();
    void WriteFrame(ReadOnlySpan<byte> nv12, int width, int height, int stride, long ptsUs);
    void SetState(ChannelState state, string? statusText);
    void SetDeviceName(string name);
    void Heartbeat();
}

public sealed class FrameChannelSink(FrameChannelWriter writer) : IFrameSink
{
    /// <summary>Null until the virtual camera source created the section (a camera app opened it).</summary>
    public static IFrameSink? TryOpen(int slot) => FrameChannelWriter.TryOpen(slot) is { } w ? new FrameChannelSink(w) : null;

    public Demand ReadDemand() => writer.ReadDemand();
    public void WriteFrame(ReadOnlySpan<byte> nv12, int width, int height, int stride, long ptsUs) => writer.WriteFrame(nv12, width, height, stride, ptsUs);
    public void SetState(ChannelState state, string? statusText) => writer.SetState(state, statusText);
    public void SetDeviceName(string name) => writer.SetDeviceName(name);
    public void Heartbeat() => writer.Heartbeat();
    public void Dispose() => writer.Dispose();
}

/// <summary>Where the phone's mic audio goes: a render device (VB-CABLE), or a fake in tests.</summary>
public interface IAudioSink : IDisposable
{
    string DeviceName { get; }
    void Push(long ptsUs, ReadOnlySpan<short> pcm, int channels);
}

/// <summary>Jitter buffer + WASAPI renderer on one output device.</summary>
public sealed class RendererAudioSink : IAudioSink
{
    public const string RecommendedDevice = "CABLE Input";
    readonly AudioJitterBuffer _buffer = new();
    readonly AudioRenderer _renderer;

    public string DeviceName { get; }

    RendererAudioSink(AudioDevice device)
    {
        DeviceName = device.Name;
        _renderer = new AudioRenderer(device.Id);
        _renderer.Start(_buffer);
    }

    /// <summary>The given device, or "CABLE Input" when <paramref name="deviceId"/> is null. Null when there is no such device.</summary>
    public static IAudioSink? Open(string? deviceId)
    {
        try
        {
            var dev = deviceId is null
                ? AudioRenderer.FindDevice(RecommendedDevice)
                : AudioRenderer.RenderDevices().FirstOrDefault(d => d.Id == deviceId);
            return dev is null ? null : new RendererAudioSink(dev);
        }
        catch (Exception e) when (e is COMException or InvalidOperationException or ArgumentException)
        {
            Log.Error($"audio output {deviceId ?? RecommendedDevice} failed", e);
            return null;
        }
    }

    public void Push(long ptsUs, ReadOnlySpan<short> pcm, int channels) => _buffer.Push(ptsUs, pcm, channels);
    public void Dispose() => _renderer.Dispose();
}
