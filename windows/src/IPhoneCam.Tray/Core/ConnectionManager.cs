using System.Net;
using IPhoneCam.Transport;

namespace IPhoneCam.Tray;

/// <summary>
/// All phones (up to 4 cameras at once): one <see cref="PhoneConnection"/> each, slot assignment (persisted in
/// settings), and one virtual camera per paired phone that has a slot.
/// </summary>
public sealed class ConnectionManager : IAsyncDisposable
{
    readonly SettingsStore _settings;
    readonly IPairingStore _store;
    readonly IVirtualCameraFactory _cameras;
    readonly Func<string?, Func<CancellationToken, IAsyncEnumerable<Route>>> _routesFor;
    readonly Func<int, IFrameSink?> _openSink;
    readonly Func<string?, IAudioSink?> _openAudio;
    readonly Func<string, string, CancellationToken, Task<bool>> _confirm;
    readonly PhoneConnectionOptions? _options;
    readonly object _lock = new();
    readonly List<PhoneConnection> _connections = [];
    readonly Dictionary<string, Cam> _running = [];          // phone id -> the camera it should have
    readonly Dictionary<int, Task> _slotWork = [];           // per slot: the last queued start/stop
    readonly HashSet<PhoneConnection> _byIdRoutes = [];      // connections already watching routes by phone id

    /// <summary>A wanted camera; <see cref="Camera"/> is set once its start ran on the slot queue.</summary>
    sealed class Cam(int slot, string name)
    {
        public readonly int Slot = slot;
        public readonly string Name = name;
        public IVirtualCamera? Camera;
    }

    public ConnectionManager(SettingsStore settings, IPairingStore store, IVirtualCameraFactory cameras,
        Func<string?, Func<CancellationToken, IAsyncEnumerable<Route>>> routesFor,
        Func<int, IFrameSink?> openSink, Func<string?, IAudioSink?> openAudio,
        Func<string, string, CancellationToken, Task<bool>> confirmPairing, PhoneConnectionOptions? options = null)
    {
        _settings = settings; _store = store; _cameras = cameras; _routesFor = routesFor;
        _openSink = openSink; _openAudio = openAudio; _confirm = confirmPairing; _options = options;
        Luts = new LutLibrary(Path.Combine(Path.GetDirectoryName(settings.FilePath)!, "luts"));
    }

    /// <summary>The user's imported .cube LUTs (next to settings.json).</summary>
    public LutLibrary Luts { get; }

    public SettingsStore Settings => _settings;
    public IReadOnlyList<PhoneConnection> Connections { get { lock (_lock) return [.. _connections]; } }
    /// <summary>A connection was added or removed.</summary>
    public event Action? ConnectionsChanged;

    /// <summary>Slot 0's media source is registered (scripts\setup-pc.ps1 ran).</summary>
    public bool VirtualCameraInstalled
    {
        get { try { return _cameras.IsSourceRegistered(0); } catch { return false; } }
    }

    public string CameraName(PhoneSettings s) => s.CameraName ?? SettingsStore.DefaultCameraName(s.Slot);

    /// <summary>Every paired phone: camera started (apps see "Connect your phone" right away) and connecting.</summary>
    public void StartPaired()
    {
        foreach (var p in _store.List())
        {
            var s = _settings.Phone(p.PhoneId);
            s.Name ??= p.PhoneName;
            _settings.AssignSlot(p.PhoneId);
            EnsureCamera(p.PhoneId, s);
            Add(new PhoneConnection(p.PhoneId, s.Name, s, _routesFor(p.PhoneId), _store, _confirm, _openSink, _openAudio,
                _settings.SaveSoon, _options), byIdRoutes: true);
        }
    }

    /// <summary>A phone at a typed address (pairs on first connect).</summary>
    public PhoneConnection AddManual(IPEndPoint ep, string label)
    {
        var temp = new PhoneSettings { ManualAddress = ep.ToString() };
        return Add(new PhoneConnection(null, label, temp, null, _store, _confirm, _openSink, _openAudio, _settings.SaveSoon, _options));
    }

    /// <summary>A discovered (unpaired) phone: connects, which pairs.</summary>
    public PhoneConnection AddDiscovered(DiscoveredItem item)
    {
        var temp = new PhoneSettings();
        // a USB device has no id until the handshake: use that one cable now, switch to id-based routes on identify
        bool usb = item.PhoneId is null;
        Func<CancellationToken, IAsyncEnumerable<Route>> routes = usb ? ct => Once(item.Route, ct) : _routesFor(item.PhoneId);
        return Add(new PhoneConnection(item.PhoneId, item.Name, temp, routes, _store, _confirm, _openSink, _openAudio,
            _settings.SaveSoon, _options), byIdRoutes: !usb);
    }

    PhoneConnection Add(PhoneConnection c, bool byIdRoutes = false)
    {
        c.OnIdentified = (id, name) => Identified(c, id, name);
        c.LutResolver = Luts.Get;
        c.RouteTakenElsewhere = key => { lock (_lock) return _connections.Any(o => o != c && o.SessionRoute == key); };
        lock (_lock)
        {
            _connections.Add(c);
            if (byIdRoutes) _byIdRoutes.Add(c);
        }
        c.Start();
        ConnectionsChanged?.Invoke();
        return c;
    }

    /// <summary>Handshake done: the phone is paired, so it gets settings, a slot and a camera.</summary>
    PhoneSettings Identified(PhoneConnection c, string phoneId, string name)
    {
        var s = _settings.Phone(phoneId);
        s.Name = name;
        if (!ReferenceEquals(s, c.Settings)) s.ManualAddress ??= c.Settings.ManualAddress;
        _settings.AssignSlot(phoneId);
        EnsureCamera(phoneId, s);
        _settings.SaveSoon();
        bool switchRoutes;
        lock (_lock) switchRoutes = _byIdRoutes.Add(c);
        // found by typed address or on one USB cable: from now on look for it by id, USB first, Wi-Fi fallback
        if (switchRoutes) c.UseRoutes(_routesFor(phoneId));
        return s;
    }

    /// <summary>
    /// Makes the phone's camera match its slot and name. Returns at once: MFCreateVirtualCamera can take seconds, so
    /// starts and stops run on a background queue per slot, in order, never two at a time on one slot.
    /// </summary>
    void EnsureCamera(string phoneId, PhoneSettings s)
    {
        if (s.Slot < 0) return;
        var want = new Cam(s.Slot, CameraName(s));
        lock (_lock)
        {
            if (_running.TryGetValue(phoneId, out var r) && r.Slot == want.Slot && r.Name == want.Name) return;
            StopCameraLocked(phoneId);
            _running[phoneId] = want;
            OnSlot(want.Slot, () =>
            {
                bool registered;
                try { registered = _cameras.IsSourceRegistered(want.Slot); }
                catch (Exception e) { Log.Error("IsSourceRegistered", e); registered = false; }
                if (!registered)
                {
                    Log.Warn($"virtual camera source for slot {want.Slot} is not registered (run scripts\\setup-pc.ps1)");
                    return;
                }
                var cam = _cameras.Create(want.Slot, want.Name);
                cam.Start();
                want.Camera = cam;
                Log.Info($"virtual camera \"{want.Name}\" started (slot {want.Slot})");
            });
        }
    }

    void StopCamera(string phoneId)
    {
        lock (_lock) StopCameraLocked(phoneId);
    }

    void StopCameraLocked(string phoneId)
    {
        if (!_running.Remove(phoneId, out var r)) return;
        OnSlot(r.Slot, () => // queued after its start, so Camera is set by now (or the start failed)
        {
            if (r.Camera is not { } cam) return;
            try { cam.Stop(); }
            finally { cam.Dispose(); }
            Log.Info($"virtual camera \"{r.Name}\" stopped (slot {r.Slot})");
        });
    }

    /// <summary>Runs <paramref name="work"/> on the thread pool (MTA, as MF wants) after the slot's earlier work. Call under _lock.</summary>
    void OnSlot(int slot, Action work)
    {
        var prev = _slotWork.GetValueOrDefault(slot, Task.CompletedTask);
        _slotWork[slot] = prev.ContinueWith(_ =>
        {
            try { work(); }
            catch (Exception e) { Log.Error($"virtual camera slot {slot}", e); }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    /// <summary>Two Windows cameras with one name can't be told apart in apps: a name another phone's camera already
    /// has gets this phone's slot number appended.</summary>
    internal string UniqueCameraName(string phoneId, string wanted)
    {
        var data = _settings.Data.Phones; // ponytail: read on the UI thread, phones change only on pair/forget
        bool taken = data.Any(kv => kv.Key != phoneId && string.Equals(CameraName(kv.Value), wanted, StringComparison.OrdinalIgnoreCase));
        return taken && data.TryGetValue(phoneId, out var me) ? $"{wanted} {me.Slot + 1}" : wanted;
    }

    /// <summary>Rename = restart that virtual camera under the new name.</summary>
    public void RenameCamera(PhoneConnection c, string? name)
    {
        if (c.PhoneId is null) return;
        c.Settings.CameraName = string.IsNullOrWhiteSpace(name) ? null : UniqueCameraName(c.PhoneId, name.Trim());
        _settings.Save();
        EnsureCamera(c.PhoneId, c.Settings);
    }

    /// <summary>Unpair: stop, delete the pair key, settings and camera.</summary>
    public async Task ForgetAsync(PhoneConnection c)
    {
        lock (_lock) { _connections.Remove(c); _byIdRoutes.Remove(c); }
        await c.DisposeAsync();
        if (c.PhoneId is { } id)
        {
            _store.Forget(id);
            StopCamera(id);
            _settings.Remove(id);
        }
        ConnectionsChanged?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        PhoneConnection[] all;
        lock (_lock) { all = [.. _connections]; _connections.Clear(); }
        await Task.WhenAll(all.Select(c => c.DisposeAsync().AsTask()));
        Task[] work;
        lock (_lock)
        {
            foreach (var id in _running.Keys.ToList()) StopCameraLocked(id);
            work = [.. _slotWork.Values];
        }
        try { await Task.WhenAll(work).WaitAsync(TimeSpan.FromSeconds(10)); }
        catch (TimeoutException) { Log.Warn("virtual cameras did not stop within 10 s"); }
        _settings.Save();
    }

    static async IAsyncEnumerable<Route> Once(Route r, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        yield return r;
        try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
    }
}
