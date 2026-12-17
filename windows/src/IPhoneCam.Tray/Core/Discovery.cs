using System.Net;
using System.Net.Sockets;
using IPhoneCam.Transport;

namespace IPhoneCam.Tray;

/// <summary>A phone seen on Wi-Fi (Bonjour, id known) or on USB (usbmux, id known only after the handshake).</summary>
/// <param name="Hint">Set for a phone that is listed but not ready (e.g. "Allow USB debugging on the phone"); it cannot be paired yet.</param>
public sealed record DiscoveredItem(string Key, string Name, string Kind, string? PhoneId, Route Route, string? Hint = null, IReadOnlyList<string>? AlsoKinds = null);

/// <summary>Lists phones that could be paired: Bonjour on Wi-Fi and usbmux devices on USB.</summary>
public sealed class Discovery : IAsyncDisposable
{
    static readonly TimeSpan WifiTtl = TimeSpan.FromSeconds(10);
    readonly IReadOnlyList<IPEndPoint> _muxds;
    readonly CancellationTokenSource _cts = new();
    readonly object _lock = new();
    readonly Dictionary<string, (DiscoveredItem Item, DateTime Seen)> _items = [];
    readonly AdbRoutes? _adb;
    Task _wifi = Task.CompletedTask, _usb = Task.CompletedTask, _android = Task.CompletedTask;

    /// <param name="adb">Android over USB; share the instance the route selector uses (null: no Android).</param>
    /// <param name="wifi">Wi-Fi source (tests); default is Bonjour.</param>
    public Discovery(IReadOnlyList<IPEndPoint> usbmuxEndpoints, AdbRoutes? adb = null,
        Func<CancellationToken, IAsyncEnumerable<DiscoveredPhone>>? wifi = null)
    { _muxds = usbmuxEndpoints; _adb = adb; _wifiSource = wifi ?? (ct => new BonjourBrowser().BrowseAsync(ct)); }
    readonly Func<CancellationToken, IAsyncEnumerable<DiscoveredPhone>> _wifiSource;

    public event Action? Changed;

    public IReadOnlyList<DiscoveredItem> Items
    {
        get
        {
            List<DiscoveredItem> all;
            lock (_lock) all = [.. _items.Values.Select(v => v.Item)];
            // One entry per phone id: the same phone seen over USB and Wi-Fi is listed once, USB route first, named by the phone.
            var merged = all.Where(i => i.PhoneId is null).ToList();
            foreach (var g in all.Where(i => i.PhoneId is not null).GroupBy(i => i.PhoneId))
            {
                var best = g.OrderBy(i => i.Kind == "wifi" ? 1 : 0).First();
                var others = g.Where(i => i != best).Select(i => i.Kind).Distinct().ToList();
                var name = g.FirstOrDefault(i => i.Kind == "wifi")?.Name ?? best.Name;
                merged.Add(best with { Name = name, AlsoKinds = others.Count > 0 ? others : null });
            }
            return [.. merged.OrderBy(i => i.Name)];
        }
    }

    public void Start()
    {
        _wifi = Task.Run(() => WifiLoop(_cts.Token));
        _usb = Task.Run(() => UsbLoop(_cts.Token));
        if (_adb is not null) _android = Task.Run(() => AdbLoop(_cts.Token));
    }

    async Task AdbLoop(CancellationToken ct)
    {
        _adb!.WatcherStarted();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var seen = new HashSet<string>();
                try
                {
                    var routes = await _adb.PollAsync(ct);
                    foreach (var st in _adb.States)
                    {
                        var ready = st.PhoneId is not null && routes.FirstOrDefault(r => r.PhoneId == st.PhoneId) is not null;
                        var route = ready ? routes.First(r => r.PhoneId == st.PhoneId)
                            : new Route(AdbRoutes.Kind, $"Android {st.Device.Serial}", _ => throw new IOException(st.Hint));
                        var key = $"usb-adb:{st.Device.Serial}:{(ready ? "ready" : st.Hint)}";
                        seen.Add(key);
                        Upsert(new DiscoveredItem(key, st.DisplayName, AdbRoutes.Kind, ready ? st.PhoneId : null, route, ready ? null : st.Hint));
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                bool changed = false;
                lock (_lock)
                    foreach (var k in _items.Keys.Where(k => k.StartsWith("usb-adb:", StringComparison.Ordinal) && !seen.Contains(k)).ToList())
                        changed |= _items.Remove(k);
                if (changed) Changed?.Invoke();
                try { await Task.Delay(TimeSpan.FromSeconds(2), ct); } catch (OperationCanceledException) { return; }
            }
        }
        finally { await _adb.WatcherStoppedAsync(); }
    }

    async Task WifiLoop(CancellationToken ct)
    {
        try
        {
            await foreach (var p in _wifiSource(ct).WithCancellation(ct))
            {
                var ep = p.EndPoint;
                Upsert(new DiscoveredItem("wifi:" + p.PhoneId, p.Name, "wifi", p.PhoneId,
                    new Route("wifi", $"{p.Name} at {ep}", c => RouteSelector.OpenTcp(ep, c))));
            }
        }
        catch (OperationCanceledException) { }
        catch (InvalidOperationException e) { Log.Warn($"Bonjour unavailable: {e.Message}"); }
    }

    async Task UsbLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var seen = new HashSet<string>();
            foreach (var muxd in _muxds)
            {
                try
                {
                    using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    probe.CancelAfter(TimeSpan.FromSeconds(1.5));
                    var client = new UsbmuxClient(muxd);
                    foreach (var d in await client.ListDevicesAsync(probe.Token))
                    {
                        if (!d.ConnectionType.Equals("USB", StringComparison.OrdinalIgnoreCase)) continue;
                        var kind = RouteSelector.UsbKind(muxd);
                        var key = $"{kind}:{d.SerialNumber}";
                        seen.Add(key);
                        var dev = d;
                        Upsert(new DiscoveredItem(key, $"iPhone on {PhoneConnection.KindText(kind)}", kind, null,
                            new Route(kind, $"iPhone {dev.SerialNumber}", c => client.ConnectAsync(dev.DeviceId, RouteSelector.PhonePort, c))));
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or UsbmuxException or FormatException) { }
            }
            bool changed = false;
            lock (_lock)
            {
                var cutoff = DateTime.UtcNow - WifiTtl;
                foreach (var k in _items.Where(kv => kv.Key.StartsWith("usb-adb:", StringComparison.Ordinal) ? false : kv.Key.StartsWith("usb", StringComparison.Ordinal) ? !seen.Contains(kv.Key) : kv.Value.Seen < cutoff)
                             .Select(kv => kv.Key).ToList())
                    changed |= _items.Remove(k);
            }
            if (changed) Changed?.Invoke();
            try { await Task.Delay(TimeSpan.FromSeconds(2), ct); } catch (OperationCanceledException) { return; }
        }
    }

    void Upsert(DiscoveredItem item)
    {
        bool isNew;
        lock (_lock)
        {
            isNew = !_items.ContainsKey(item.Key);
            _items[item.Key] = (item, DateTime.UtcNow);
        }
        if (isNew) Changed?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { await Task.WhenAll(_wifi, _usb, _android).WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
        _cts.Dispose();
    }
}
