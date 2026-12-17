using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;

namespace IPhoneCam.Transport;

/// <summary>One way to reach the phone. <see cref="Open"/> returns a fresh stream ready for <see cref="PhoneSession.ConnectAsync"/>.</summary>
public sealed record Route(string Kind, string Description, Func<CancellationToken, Task<Stream>> Open)
{
    /// <summary>Identity of the thing the route points at (device or endpoint); the same key means "no change".</summary>
    internal string Key { get; init; } = $"{Kind}:{Description}";
    /// <summary>Phone id when the route already learned it by probing (usb-adb); null otherwise.</summary>
    public string? PhoneId { get; init; }
}

/// <summary>Picks USB over Wi-Fi and reports changes every 2 s (docs/DESIGN.md, plan task 6).</summary>
public sealed class RouteSelector
{
    public const int PhonePort = 41890;
    readonly IReadOnlyList<IPEndPoint> _muxds;
    readonly Func<CancellationToken, IAsyncEnumerable<DiscoveredPhone>>? _wifi;

    /// <summary>Android over adb; null (default) means no Android routes. Created with <see cref="AdbRoutes.Locate"/>.</summary>
    public AdbRoutes? Adb { get; init; }

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>A Wi-Fi phone not seen for this long is forgotten (the browser re-announces about every 3 s).</summary>
    public TimeSpan WifiTtl { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan UsbProbeTimeout { get; init; } = TimeSpan.FromSeconds(1.5);

    public RouteSelector(IReadOnlyList<IPEndPoint> usbmuxEndpoints, BonjourBrowser? wifi)
        : this(usbmuxEndpoints, wifi is null ? null : wifi.BrowseAsync) { }

    /// <summary>Wi-Fi discovery from any source (tests feed a fake).</summary>
    public RouteSelector(IReadOnlyList<IPEndPoint> usbmuxEndpoints, Func<CancellationToken, IAsyncEnumerable<DiscoveredPhone>>? wifiSource)
    {
        _muxds = usbmuxEndpoints;
        _wifi = wifiSource;
    }

    /// <summary>"usb-wsl" for the WSL forwarder port (27016), "usb" for anything else (Apple's service on 27015).</summary>
    public static string UsbKind(IPEndPoint muxd) => muxd.Port == UsbmuxClient.WslForwarder.Port ? "usb-wsl" : "usb";

    /// <summary>A phone at a typed address (always Wi-Fi).</summary>
    public static Route Manual(IPEndPoint ep) => new("wifi", $"manual {ep}", ct => OpenTcp(ep, ct));

    public static async Task<Stream> OpenTcp(IPEndPoint ep, CancellationToken ct)
    {
        var c = new TcpClient { NoDelay = true };
        try { await c.ConnectAsync(ep, ct); }
        catch { c.Dispose(); throw; }
        return c.GetStream();
    }

    /// <summary>
    /// Yields the best route now and again whenever the best route changes (USB appears or vanishes, Wi-Fi phone moves).
    /// Nothing is yielded while no route exists. Ends when <paramref name="ct"/> is cancelled.
    /// </summary>
    public async IAsyncEnumerable<Route> WatchAsync(string? phoneId, [EnumeratorCancellation] CancellationToken ct)
    {
        var wifi = new Dictionary<string, (DiscoveredPhone Phone, DateTime Seen)>();
        var wifiLock = new object();
        using var wifiCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task? wifiTask = null;
        if (_wifi is not null)
            wifiTask = Task.Run(async () =>
            {
                try
                {
                    await foreach (var p in _wifi(wifiCts.Token).WithCancellation(wifiCts.Token))
                        lock (wifiLock) wifi[p.PhoneId] = (p, DateTime.UtcNow);
                }
                catch (OperationCanceledException) { }
                catch (InvalidOperationException) { /* Bonjour unavailable on this Windows: USB and manual IP still work */ }
            }, CancellationToken.None);

        var probed = new Dictionary<string, string?>(); // usb route key -> phone id learned by probing
        string? lastKey = null;
        Adb?.WatcherStarted();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                Route? best;
                try { best = await FindUsb(phoneId, probed, ct) ?? await FindAdb(phoneId, ct); }
                catch (OperationCanceledException) { break; }
                if (best is null)
                    lock (wifiLock)
                    {
                        var cutoff = DateTime.UtcNow - WifiTtl;
                        foreach (var k in wifi.Where(kv => kv.Value.Seen < cutoff).Select(kv => kv.Key).ToList()) wifi.Remove(k);
                        var hit = phoneId is not null
                            ? wifi.TryGetValue(phoneId, out var m) ? m.Phone : null
                            : wifi.Values.OrderByDescending(v => v.Seen).Select(v => v.Phone).FirstOrDefault();
                        if (hit is not null)
                        {
                            var ep = hit.EndPoint;
                            best = new Route("wifi", $"{hit.Name} at {ep}", c => OpenTcp(ep, c)) { Key = $"wifi:{hit.PhoneId}@{ep}" };
                        }
                    }

                if (best?.Key != lastKey)
                {
                    lastKey = best?.Key;
                    if (best is not null) yield return best;
                }
                try { await Task.Delay(PollInterval, ct); }
                catch (OperationCanceledException) { }
            }
        }
        finally
        {
            if (Adb is not null) await Adb.WatcherStoppedAsync();
            wifiCts.Cancel();
            if (wifiTask is not null) try { await wifiTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        }
    }

    async Task<Route?> FindAdb(string? phoneId, CancellationToken ct)
    {
        if (Adb is null) return null;
        var routes = await Adb.PollAsync(ct);
        return routes.FirstOrDefault(r => phoneId is null || r.PhoneId == phoneId);
    }

    async Task<Route?> FindUsb(string? phoneId, Dictionary<string, string?> probed, CancellationToken ct)
    {
        var candidates = new List<Route>();
        foreach (var muxd in _muxds)
        {
            try
            {
                using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct);
                probe.CancelAfter(UsbProbeTimeout);
                var client = new UsbmuxClient(muxd);
                var kind = UsbKind(muxd);
                foreach (var dev in await client.ListDevicesAsync(probe.Token))
                {
                    if (!dev.ConnectionType.Equals("USB", StringComparison.OrdinalIgnoreCase)) continue;
                    var d = dev;
                    candidates.Add(new Route(kind, $"iPhone {d.SerialNumber} via {(kind == "usb" ? "Apple USB service" : "WSL forwarder")}",
                        c => client.ConnectAsync(d.DeviceId, PhonePort, c)) { Key = $"{kind}:{muxd}:{d.DeviceId}:{d.SerialNumber}" });
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or UsbmuxException or FormatException)
            {
                // muxd not running, hung or garbled: try the next one
            }
        }
        // No wanted id: nothing to match. With one: always identify the device, even a lone one, or another phone would be
        // offered somebody else's cable.
        if (phoneId is null) return candidates.FirstOrDefault();

        var live = candidates.Select(c => c.Key).ToHashSet();
        foreach (var k in probed.Keys.Where(k => !live.Contains(k)).ToList()) probed.Remove(k);
        foreach (var c in candidates)
        {
            if (!probed.TryGetValue(c.Key, out var id))
            {
                try
                {
                    using var pc = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    pc.CancelAfter(UsbProbeTimeout * 2);
                    id = await PhoneSession.ProbePhoneIdAsync(await c.Open(pc.Token), pc.Token);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or UsbmuxException) { id = null; }
                if (id is not null) probed[c.Key] = id; // busy/unreadable phones are asked again next round
            }
            if (id == phoneId) return c;
        }
        return null;
    }
}
