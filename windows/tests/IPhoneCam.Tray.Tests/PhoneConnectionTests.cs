using System.Diagnostics;
using System.Text.Json;
using IPhoneCam.FrameChannel;
using IPhoneCam.Media;
using IPhoneCam.Protocol;
using IPhoneCam.Transport;

namespace IPhoneCam.Tray.Tests;

public class PhoneConnectionTests
{
    [Fact]
    public async Task Demand_on_sends_format_then_demand()
    {
        await using var phone = new FakePhone();
        var sink = new FakeFrameSink();
        await using var c = T.Connect(phone, sink);
        await T.Until(() => c.IsConnected, what: "connected");

        sink.Demand = new Demand(true, 1280, 720, 30, 1);
        await T.Until(() => phone.Demand, what: "phone demand on");

        var cmds = phone.Commands.ToList();
        int fi = cmds.FindIndex(e => T.Cmd(e) == "format");
        int di = cmds.FindIndex(e => T.Cmd(e) == "demand" && e.GetProperty("on").GetBoolean());
        Assert.True(fi >= 0, "format sent");
        Assert.True(fi < di, "format before demand");
        Assert.Equal(1280, cmds[fi].GetProperty("w").GetInt32());
        Assert.Equal(720, cmds[fi].GetProperty("h").GetInt32());
        Assert.Equal(30, cmds[fi].GetProperty("fps").GetInt32());
    }

    [Fact]
    public async Task Demand_expiry_sends_demand_off()
    {
        await using var phone = new FakePhone();
        var sink = new FakeFrameSink { Demand = new Demand(true, 1280, 720, 30, 1) };
        await using var c = T.Connect(phone, sink);
        await T.Until(() => phone.Demand, what: "phone demand on");

        sink.Demand = default; // the camera app closed: the source's demand heartbeat expired
        await T.Until(() => !phone.Demand, what: "phone demand off");
        Assert.Contains(phone.Commands, e => T.Cmd(e) == "demand" && !e.GetProperty("on").GetBoolean());
    }

    [Fact]
    public async Task Phone_paused_sets_sink_paused()
    {
        await using var phone = new FakePhone();
        var sink = new FakeFrameSink();
        await using var c = T.Connect(phone, sink);
        await T.Until(() => c.IsConnected, what: "connected");

        await phone.SetStateAsync(new { paused = true });
        await T.Until(() => sink.LastState == ChannelState.Paused, 2000, "sink Paused");
        Assert.Equal(phone.Name, sink.DeviceName); // the phone's own name, learned in the handshake
    }

    [Fact]
    public async Task Session_loss_sets_sink_disconnected_within_1s()
    {
        var phone = new FakePhone();
        var sink = new FakeFrameSink();
        await using var c = T.Connect(phone, sink, options: new PhoneConnectionOptions()); // real 250 ms demand loop
        await T.Until(() => c.IsConnected, what: "connected");
        await T.Until(() => sink.LastState == ChannelState.Connecting, what: "sink Connecting (no frames yet)");

        var sw = Stopwatch.StartNew();
        await phone.DisposeAsync(); // phone gone: socket closed, nothing listening
        await T.Until(() => sink.LastState == ChannelState.Disconnected, 1000, "sink Disconnected");
        Assert.True(sw.ElapsedMilliseconds < 1000, $"took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task Frames_are_scaled_to_the_demand_size()
    {
        var sink = new FakeFrameSink { Demand = new Demand(true, 640, 360, 30, 1) };
        var settings = new PhoneSettings { Slot = 0, AutoConnect = false };
        await using var c = new PhoneConnection(null, "x", settings, null, new MemoryPairingStore(),
            (_, _, _) => Task.FromResult(true), _ => sink, _ => null, null, T.Fast);
        c.Start();
        await T.Until(() => sink.Heartbeats > 1, what: "demand loop read the demand");

        var img = new Nv12Image();
        img.EnsureSize(1920, 1080);
        for (int y = 0; y < 1080; y++)
            for (int x = 0; x < 1920; x++) img.Data[y * img.Stride + x] = (byte)(x * 255 / 1919);
        img.Data.AsSpan(img.UvOffset, img.Stride * 540).Fill(128);
        c.DeliverFrame(img, PcClock.NowUs);

        var f = Assert.Single(sink.Frames);
        Assert.Equal(640, f.W);
        Assert.Equal(360, f.H);
        Assert.True(f.Y[600] > f.Y[40], "the gradient survived scaling");

        // already the demanded size: written as is
        sink.Demand = new Demand(true, 1920, 1080, 30, 1);
        await Task.Delay(150);
        c.DeliverFrame(img, PcClock.NowUs);
        Assert.Equal((1920, 1080), (sink.Frames[1].W, sink.Frames[1].H));
    }

    [Fact]
    public async Task Slider_changes_are_throttled_to_10_per_second()
    {
        await using var phone = new FakePhone();
        var sink = new FakeFrameSink();
        await using var c = T.Connect(phone, sink);
        await T.Until(() => c.IsConnected, what: "connected");

        var sw = Stopwatch.StartNew();
        int n = 0;
        while (sw.ElapsedMilliseconds < 1000)
        {
            c.SendControlThrottled("zoom", new { cmd = "zoom", factor = 1 + n++ * 0.01 });
            await Task.Delay(5);
        }
        double last = 1 + (n - 1) * 0.01;
        await T.Until(() => phone.Commands.LastOrDefault(e => T.Cmd(e) == "zoom") is { ValueKind: JsonValueKind.Object } z
                            && Math.Abs(z.GetProperty("factor").GetDouble() - last) < 1e-9, what: "last zoom value delivered");

        var zooms = phone.Commands.Count(e => T.Cmd(e) == "zoom");
        Assert.True(n > 50, $"only {n} slider changes generated");
        Assert.InRange(zooms, 2, 12); // ≤ 10/s over ~1.1 s, plus the trailing value
    }

    [Fact]
    public async Task Reconnect_reapplies_saved_controls_lens_first()
    {
        await using var phone = new FakePhone();
        var sink = new FakeFrameSink();
        var settings = new PhoneSettings();
        settings.RememberControl("zoom", JsonSerializer.SerializeToElement(new { cmd = "zoom", factor = 2.5 }));
        settings.RememberControl("lens", JsonSerializer.SerializeToElement(new { cmd = "lens", id = "tele" }));
        await using var c = T.Connect(phone, sink, settings);
        await T.Until(() => phone.Commands.Any(e => T.Cmd(e) == "zoom"), what: "saved zoom applied");

        c.SendControl(new { cmd = "torch", on = true, level = 0.5 }); // a change made while connected is saved too
        await T.Until(() => phone.Commands.Any(e => T.Cmd(e) == "torch"), what: "torch sent");

        phone.DropConnection();
        await T.Until(() => phone.SessionsStarted >= 2 && phone.Commands.Count(e => T.Cmd(e) == "torch") >= 2, what: "re-applied after reconnect");
        await T.Until(() => phone.Commands.Count(e => T.Cmd(e) == "zoom") >= 2, what: "zoom re-applied");

        var cmds = phone.Commands.Select(T.Cmd).ToList();
        Assert.True(cmds.IndexOf("lens") < cmds.IndexOf("zoom"), "lens before zoom");
        Assert.Equal(2, cmds.Count(x => x == "lens"));
        Assert.Equal(2.5, phone.Commands.Last(e => T.Cmd(e) == "zoom").GetProperty("factor").GetDouble());
    }

    [Fact]
    public async Task Fixture_streams_through_to_the_camera_as_720p()
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "hevc_1080p60.h265"));
        var aus = AnnexB.SplitAccessUnits(bytes, hevc: true);
        Assert.True(aus.Count > 30);

        await using var phone = new FakePhone();
        var sink = new FakeFrameSink { Demand = new Demand(true, 1280, 720, 30, 1) };
        await using var c = T.Connect(phone, sink);
        await T.Until(() => phone.Demand, what: "phone demand on");

        // paced like a phone (60 fps); a burst far above real time would make the PC drop to the next keyframe
        using var tick = new PeriodicTimer(TimeSpan.FromMilliseconds(16));
        foreach (var au in aus)
        {
            await phone.SendVideoAsync(PcClock.NowUs, IsKey(au.Span), hevc: true, au.ToArray());
            await tick.WaitForNextTickAsync();
        }
        var sw = Stopwatch.StartNew();
        while (sink.Frames.Count < 10 && sw.ElapsedMilliseconds < 15000) await Task.Delay(50);
        Assert.True(sink.Frames.Count >= 10,
            $"frames={sink.Frames.Count} keys={aus.Count(a => IsKey(a.Span))} status={c.Status} '{c.StatusText}' " +
            $"decoderError={c.DecoderError} stats={c.Stats} sessions={phone.SessionsStarted} demand={phone.Demand} connected={c.IsConnected}");

        var f = sink.Frames[^1];
        Assert.Equal((1280, 720), (f.W, f.H));
        Assert.True(f.Y.Max() - f.Y.Min() > 30, "Y plane is not flat");
    }

    /// <summary>The real FrameChannelSink over real shared memory, read back the way the camera source reads it.</summary>
    [Fact]
    public async Task Fixture_reaches_the_real_frame_channel_as_720p()
    {
        var aus = AnnexB.SplitAccessUnits(
            File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "hevc_1080p60.h265")), hevc: true);
        using var reader = IPhoneCam.FrameChannel.FrameChannelReader.CreateOrOpen(3); // source side (Local\ when not a service)
        reader.PublishDemand(1280, 720, 30, 1);
        var sink = FrameChannelSink.TryOpen(3);
        Assert.NotNull(sink);

        using var cts = new CancellationTokenSource();
        var demandLoop = Task.Run(async () =>   // the source refreshes demand while a camera app streams
        {
            while (!cts.IsCancellationRequested) { reader.PublishDemand(1280, 720, 30, 1); await Task.Delay(250); }
        });
        await using var phone = new FakePhone();
        await using var c = T.Connect(phone, sink!);
        await T.Until(() => phone.Demand, what: "phone demand on");

        using var tick = new PeriodicTimer(TimeSpan.FromMilliseconds(16));
        foreach (var au in aus)
        {
            await phone.SendVideoAsync(PcClock.NowUs, IsKey(au.Span), hevc: true, au.ToArray());
            await tick.WaitForNextTickAsync();
        }
        var buf = new byte[1280 * 720 * 3 / 2];
        IPhoneCam.FrameChannel.FrameInfo info = default;
        var sw = Stopwatch.StartNew();
        while (!reader.TryReadLatest(buf, out info) && sw.ElapsedMilliseconds < 10000) await Task.Delay(50);
        cts.Cancel(); await demandLoop;

        Assert.Equal((1280, 720), (info.Width, info.Height));
        Assert.Equal(IPhoneCam.FrameChannel.ChannelState.Live, reader.WriterState(IPhoneCam.FrameChannel.FrameChannelLayout.NowUs()));
        var y = buf.AsSpan(0, 1280 * 720);
        Assert.True(y.ToArray().Max() - y.ToArray().Min() > 30, "Y plane is not flat");
    }

    /// <summary>A keyframe AU carries the parameter sets: HEVC VPS = NAL type 32.</summary>
    static bool IsKey(ReadOnlySpan<byte> au)
    {
        for (int i = 0; i + 3 < au.Length; i++)
            if (au[i] == 0 && au[i + 1] == 0 && au[i + 2] == 1 && ((au[i + 3] >> 1) & 0x3F) is 32 or 19 or 20)
                return true;
        return false;
    }
}
