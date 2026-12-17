using System.Diagnostics;
using System.Text.Json;
using IPhoneCam.FrameChannel;
using IPhoneCam.Transport;

namespace IPhoneCam.Tray.Tests;

/// <summary>Stands in for the virtual camera's frame channel: a test sets the demand and reads what was written.</summary>
sealed class FakeFrameSink : IFrameSink
{
    readonly object _lock = new();
    readonly List<(int W, int H, byte[] Y)> _frames = [];
    public volatile bool Disposed;
    public Demand Demand { get; set; }
    public ChannelState LastState { get; private set; } = ChannelState.None;
    public string? LastStatusText { get; private set; }
    public string? DeviceName { get; private set; }
    public int Heartbeats { get; private set; }

    public Demand ReadDemand() => Demand;
    public void Heartbeat() => Heartbeats++;
    public void SetDeviceName(string name) => DeviceName = name;
    public void SetState(ChannelState state, string? statusText) { LastState = state; LastStatusText = statusText; }

    public void WriteFrame(ReadOnlySpan<byte> nv12, int width, int height, int stride, long ptsUs)
    {
        var y = new byte[width * height];
        for (int row = 0; row < height; row++) nv12.Slice(row * stride, width).CopyTo(y.AsSpan(row * width));
        lock (_lock) _frames.Add((width, height, y));
    }

    public IReadOnlyList<(int W, int H, byte[] Y)> Frames { get { lock (_lock) return [.. _frames]; } }
    public void Dispose() => Disposed = true;
}

static class T
{
    public static async Task Until(Func<bool> condition, int timeoutMs = 5000, string? what = null)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) Assert.Fail($"timed out after {timeoutMs} ms waiting for {what ?? "condition"}");
            await Task.Delay(20);
        }
    }

    public static string? Cmd(JsonElement e) => e.TryGetProperty("cmd", out var c) ? c.GetString() : null;

    public static PhoneConnectionOptions Fast => new() { DemandInterval = TimeSpan.FromMilliseconds(50), DemandOffDelay = TimeSpan.Zero };

    /// <summary>A connection to <paramref name="phone"/> by its address, frame sink in slot 0, no audio device.</summary>
    public static PhoneConnection Connect(FakePhone phone, IFrameSink sink, PhoneSettings? settings = null,
        PhoneConnectionOptions? options = null, IPairingStore? store = null)
    {
        settings ??= new PhoneSettings();
        settings.Slot = 0;
        settings.ManualAddress = phone.EndPoint.ToString();
        var c = new PhoneConnection(null, "test phone", settings, null, store ?? new MemoryPairingStore(),
            (_, _, _) => Task.FromResult(true), _ => sink, _ => null, null, options ?? Fast);
        c.Start();
        return c;
    }
}
