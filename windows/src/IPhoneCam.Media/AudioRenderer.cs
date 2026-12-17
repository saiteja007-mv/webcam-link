using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace IPhoneCam.Media;

public sealed record AudioDevice(string Id, string Name);

/// <summary>Plays an <see cref="AudioJitterBuffer"/> into a WASAPI render endpoint (shared mode, ~20 ms, 48 kHz 16-bit stereo; Windows converts if the device mix format differs).</summary>
public sealed class AudioRenderer : IDisposable
{
    private readonly string? _deviceId;
    private WasapiOut? _out;

    public static IReadOnlyList<AudioDevice> RenderDevices()
    {
        using var en = new MMDeviceEnumerator();
        var list = new List<AudioDevice>();
        foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            list.Add(new AudioDevice(d.ID, d.FriendlyName));
            d.Dispose();
        }
        return list;
    }

    public static AudioDevice? FindDevice(string nameContains) =>
        RenderDevices().FirstOrDefault(d => d.Name.Contains(nameContains, StringComparison.OrdinalIgnoreCase));

    /// <param name="deviceId">Endpoint id from <see cref="RenderDevices"/>; null = default render device.</param>
    public AudioRenderer(string? deviceId) => _deviceId = deviceId;

    public void Start(AudioJitterBuffer buffer)
    {
        Stop();
        using var en = new MMDeviceEnumerator();
        using var dev = _deviceId is null ? en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia) : en.GetDevice(_deviceId);
        var wo = new WasapiOut(dev, AudioClientShareMode.Shared, true, 20);
        wo.Init(new BufferProvider(buffer));
        wo.Play();
        _out = wo;
    }

    public void Stop()
    {
        var wo = Interlocked.Exchange(ref _out, null);
        if (wo is null) return;
        try { wo.Stop(); } catch { }
        wo.Dispose();
    }

    public void Dispose() => Stop();

    private sealed class BufferProvider(AudioJitterBuffer buffer) : IWaveProvider
    {
        public WaveFormat WaveFormat { get; } = new WaveFormat(48000, 16, 2);

        public int Read(Span<byte> data)
        {
            int n = data.Length & ~3;
            buffer.Read(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(data.Slice(0, n)), 2);
            return n;
        }
    }
}
