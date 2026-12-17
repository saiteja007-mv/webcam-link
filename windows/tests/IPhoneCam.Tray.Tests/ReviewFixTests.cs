using System.Diagnostics;
using System.Runtime.CompilerServices;
using IPhoneCam.FrameChannel;
using IPhoneCam.Transport;

namespace IPhoneCam.Tray.Tests;

public class ReviewFixTests
{
    static async IAsyncEnumerable<Route> Yield(Route r, [EnumeratorCancellation] CancellationToken ct)
    {
        yield return r;
        try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
    }

    internal static async IAsyncEnumerable<Route> Never([EnumeratorCancellation] CancellationToken ct)
    {
        try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
        yield break;
    }

    internal static string TempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "iphonecam-tray-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    static readonly Func<string, string, CancellationToken, Task<bool>> Yes = (_, _, _) => Task.FromResult(true);

    // #4 -------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Known_phone_skips_a_route_that_reaches_another_phone_without_pairing_it()
    {
        await using var right = new FakePhone(name: "Right");
        await using var wrong = new FakePhone(name: "Wrong");
        var store = new MemoryPairingStore();
        var asked = new List<string>();
        var wrongRoute = new Route("usb", "someone else's phone", ct => RouteSelector.OpenTcp(wrong.EndPoint, ct));
        var rightRoute = new Route("wifi", "the right phone", ct => RouteSelector.OpenTcp(right.EndPoint, ct));
        async IAsyncEnumerable<Route> Routes([EnumeratorCancellation] CancellationToken ct)
        {
            yield return wrongRoute; // the only route at first
            await Task.Delay(1500, ct);
            yield return rightRoute;
            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
        }
        await using var c = new PhoneConnection(right.PhoneId, "Right", new PhoneSettings(), Routes, store,
            (name, _, _) => { lock (asked) asked.Add(name); return Task.FromResult(true); }, _ => null, _ => null, null, T.Fast);
        c.Start();

        await T.Until(() => c.IsConnected, 8000, "connected to the right phone over the next route");
        Assert.Equal(right.PhoneId, c.PhoneId);
        Assert.DoesNotContain("Wrong", asked);          // no pairing dialog for the wrong phone
        Assert.Equal(0, wrong.PairingsCompleted);
        Assert.False(store.TryGet(wrong.PhoneId, out _)); // nothing stored for it
    }

    // #2 -------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Phone_first_found_on_USB_falls_back_to_WiFi_after_unplug()
    {
        await using var phone = new FakePhone(name: "Cable phone");
        bool plugged = true;
        var usb = new Route("usb", "USB cable", ct => plugged
            ? RouteSelector.OpenTcp(phone.EndPoint, ct)
            : Task.FromException<Stream>(new IOException("unplugged")));
        var wifi = new Route("wifi", "Bonjour", ct => RouteSelector.OpenTcp(phone.EndPoint, ct));
        var watched = new List<string?>();
        await using var m = new ConnectionManager(new SettingsStore(TempDir()), new MemoryPairingStore(), new NoCameras(),
            id => { lock (watched) watched.Add(id); return ct => Yield(wifi, ct); },
            _ => null, _ => null, Yes, T.Fast);

        var c = m.AddDiscovered(new DiscoveredItem("usb:serial", "iPhone on USB", "usb", null, usb));
        await T.Until(() => c.IsConnected && c.RouteKind == "usb", what: "connected over USB");

        plugged = false;
        phone.DropConnection();
        await T.Until(() => c.IsConnected && c.RouteKind == "wifi", 8000, "reconnected over Wi-Fi");
        lock (watched) Assert.Contains(phone.PhoneId, watched); // routes now watched by the phone's id
    }

    // #5 -------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Heartbeat_keeps_beating_while_a_send_is_stalled()
    {
        await using var phone = new FakePhone();
        var gate = new Gate();
        var route = new Route("wifi", "gated", async ct => new GatedStream(await RouteSelector.OpenTcp(phone.EndPoint, ct), gate));
        var sink = new FakeFrameSink();
        await using var c = new PhoneConnection(null, "x", new PhoneSettings { Slot = 0 }, ct => Yield(route, ct),
            new MemoryPairingStore(), Yes, _ => sink, _ => null, null, T.Fast);
        c.Start();
        await T.Until(() => c.IsConnected, what: "connected");

        gate.Close();                                         // every socket write now blocks: a stalled link
        sink.Demand = new Demand(true, 1280, 720, 30, 1);      // gives the tick a format + demand to send
        await Task.Delay(200);
        int before = sink.Heartbeats;
        await Task.Delay(600);
        int after = sink.Heartbeats;
        gate.Open();
        Assert.True(after - before >= 5, $"heartbeats {before} -> {after} while the send was stuck");
    }

    // #6 -------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Camera_start_and_stop_run_off_the_caller_thread_one_at_a_time_per_slot()
    {
        var store = new MemoryPairingStore();
        store.Save("phone-1", "Phone 1", new byte[32]);
        var cams = new SlowCameras();
        var m = new ConnectionManager(new SettingsStore(TempDir()), store, cams, _ => Never,
            _ => null, _ => null, Yes, T.Fast);

        var sw = Stopwatch.StartNew();
        m.StartPaired();
        var c = Assert.Single(m.Connections);
        m.RenameCamera(c, "Desk cam");
        m.RenameCamera(c, "Desk cam 2");
        long callerMs = sw.ElapsedMilliseconds;
        await m.DisposeAsync();

        Assert.True(callerMs < 250, $"callers blocked {callerMs} ms (each camera op takes 300 ms)");
        Assert.Equal(1, cams.MaxBusy);
        Assert.Equal(new[] { "start 0 Webcam Link", "stop 0 Webcam Link", "start 0 Desk cam", "stop 0 Desk cam",
            "start 0 Desk cam 2", "stop 0 Desk cam 2" }, cams.Ops);
    }
}

sealed class NoCameras : IVirtualCameraFactory
{
    public bool IsSourceRegistered(int slot) => false;
    public IVirtualCamera Create(int slot, string name) => throw new NotSupportedException();
}

/// <summary>MFCreateVirtualCamera stand-in: every start/stop takes 300 ms and records overlap.</summary>
sealed class SlowCameras : IVirtualCameraFactory
{
    readonly List<string> _ops = [];
    int _busy, _maxBusy;
    public List<string> Ops { get { lock (_ops) return [.. _ops]; } }
    public int MaxBusy => Volatile.Read(ref _maxBusy);
    public bool IsSourceRegistered(int slot) => true;
    public IVirtualCamera Create(int slot, string name) => new Cam(this, slot, name);

    void Op(string what)
    {
        int b = Interlocked.Increment(ref _busy);
        int m;
        while ((m = Volatile.Read(ref _maxBusy)) < b && Interlocked.CompareExchange(ref _maxBusy, b, m) != m) { }
        Thread.Sleep(300);
        lock (_ops) _ops.Add(what);
        Interlocked.Decrement(ref _busy);
    }

    sealed class Cam(SlowCameras f, int slot, string name) : IVirtualCamera
    {
        public void Start() => f.Op($"start {slot} {name}");
        public void Stop() => f.Op($"stop {slot} {name}");
        public void Dispose() { }
    }
}

sealed class Gate
{
    volatile TaskCompletionSource _tcs = Opened();
    static TaskCompletionSource Opened() { var t = new TaskCompletionSource(); t.SetResult(); return t; }
    public void Close() => _tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    public void Open() => _tcs.TrySetResult();
    public Task WaitAsync(CancellationToken ct) => _tcs.Task.WaitAsync(ct);
}

/// <summary>A socket whose writes stall while the gate is closed (reads keep flowing).</summary>
sealed class GatedStream(Stream inner, Gate gate) : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => inner.ReadAsync(buffer, ct);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => inner.ReadAsync(buffer, offset, count, ct);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) { gate.WaitAsync(default).Wait(); inner.Write(buffer, offset, count); }
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        await gate.WaitAsync(ct);
        await inner.WriteAsync(buffer, ct);
    }
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
    protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
}
