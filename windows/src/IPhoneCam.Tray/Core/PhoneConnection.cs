using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using IPhoneCam.FrameChannel;
using IPhoneCam.Media;
using IPhoneCam.Protocol;
using IPhoneCam.Transport;

namespace IPhoneCam.Tray;

public enum LinkStatus { Stopped, Searching, Connecting, Pairing, Connected, Error }

public sealed record ConnectionStats(double Fps, double Mbps, long Dropped, double DelayMs, double RttMs, int Width, int Height)
{
    public static readonly ConnectionStats Empty = new(0, 0, 0, 0, 0, 0, 0);
}

public sealed class PhoneConnectionOptions
{
    public TimeSpan DemandInterval { get; init; } = TimeSpan.FromMilliseconds(250);
    /// <summary>Camera stays on this long after the last consumer / the preview let go. The frame channel's own 2 s
    /// demand timeout comes on top, so the phone camera turns off about 5 s after the last app (DESIGN.md).</summary>
    public TimeSpan DemandOffDelay { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan PreviewInterval { get; init; } = TimeSpan.FromMilliseconds(33);
    /// <summary>Slider controls are sent at most once per interval (10 / s).</summary>
    public TimeSpan ControlInterval { get; init; } = TimeSpan.FromMilliseconds(100);
    public TimeSpan OpenTimeout { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>While video keeps failing to decode, one summary line per interval (the first failure is logged in full).</summary>
    public TimeSpan DecodeFailureLogInterval { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>Continuous decode failure this long shows <see cref="PhoneConnection.DecoderError"/>.</summary>
    public TimeSpan DecodeErrorAfter { get; init; } = TimeSpan.FromSeconds(2);
}

/// <summary>
/// One phone (docs/TRAY.md "Per phone"): route watching, session + reconnect, decode thread, frame sink, audio,
/// the 250 ms demand loop and stats. UI-free; events fire on background threads.
/// </summary>
public sealed class PhoneConnection : IAsyncDisposable
{
    // Decode falls behind when the oldest queued frame has waited this long: drop to the next keyframe instead of
    // building delay. Judged by age, not count: Wi-Fi delivers frames in bursts that a ~4 ms decode clears at once.
    const long MaxQueueAgeUs = 150_000;
    const int MaxQueued = 90; // hard cap, also covers a new decoder's start-up (MF takes a few hundred ms)
    static readonly HashSet<string> NotRemembered = ["demand", "mic", "format", "keyframe", "record"];

    readonly IPairingStore _store;
    readonly Func<string, string, CancellationToken, Task<bool>> _confirm;
    readonly Func<int, IFrameSink?> _openSink;
    readonly Func<string?, IAudioSink?> _openAudio;
    Func<CancellationToken, IAsyncEnumerable<Route>>? _routes;
    CancellationTokenSource? _watch;
    readonly Action? _settingsChanged;
    readonly PhoneConnectionOptions _o;
    readonly CancellationTokenSource _life = new();
    readonly object _linkLock = new();
    CancellationTokenSource? _link;
    Task _linkTask = Task.CompletedTask, _demandTask = Task.CompletedTask, _routeTask = Task.CompletedTask;
    Task _phoneTick = Task.CompletedTask; // the demand loop's sends to the phone; may stall on a bad link
    bool _started;

    sealed class SessionCtx(PhoneSession session, string routeKind)
    {
        public readonly PhoneSession Session = session;
        public readonly string RouteKind = routeKind;
        public bool SentDemand, SentMic; // protocol defaults: both off at session start
        public FormatInfo? SentFormat;
    }
    volatile SessionCtx? _ctx;
    volatile PhoneState? _state;
    volatile bool _handshaking;

    Route? _route;
    TaskCompletionSource _routeSignal = NewSignal();

    // The route watch now identifies every USB device before offering it to a phone id, so a cable should only reach its own
    // phone. This is the safety net for the rest (a phone that answers differently than probed, a typed IP): never use a cable
    // another of our phones is connected over; while another route works, don't retry a failed cable for a while (for good once
    // it reached a different phone). The watch hands out a new Route when a cable comes back: a fresh try.
    (Route Route, DateTime Until)? _badUsb; // LinkLoop thread only
    static readonly TimeSpan UsbRetryAfterFailure = TimeSpan.FromMinutes(5);
    /// <summary>Set by <see cref="ConnectionManager"/>: true when another phone's session runs over that route.</summary>
    internal Func<string, bool>? RouteTakenElsewhere { get; set; }
    /// <summary>Route of the running session ("kind:description"), null between sessions.</summary>
    internal string? SessionRoute { get; private set; }

    static string KeyOf(Route r) => $"{r.Kind}:{r.Description}";
    static bool IsUsb(Route r) => r.Kind.StartsWith("usb", StringComparison.Ordinal);
    bool UsbTaken(Route? r) => r is not null && IsUsb(r) && RouteTakenElsewhere?.Invoke(KeyOf(r)) == true;
    bool UsbFailed(Route? r) =>
        r is not null && IsUsb(r) && _badUsb is { } bad && ReferenceEquals(bad.Route, r) && DateTime.UtcNow < bad.Until;

    // frame sink (FrameChannelWriter is single-threaded: every call under _sinkLock)
    readonly object _sinkLock = new();
    IFrameSink? _sink;
    Demand _demand;
    readonly Nv12Image _scaled = new();

    IAudioSink? _audio;

    // decode thread
    readonly Queue<(VideoPayload.Parsed V, long AtUs)> _queue = new();
    bool _waitKey = true, _recovering, _resetDecoder, _stopping;
    volatile bool _primed; // the current decoder has produced a picture
    Thread? _decodeThread;

    // counters
    long _framesDecoded, _bytesReceived, _dropped, _delaySumUs, _delayCount;
    long _lastFrameUs, _lastWriteUs, _lastPreviewUs, _lastWantedUs, _lastKeyReqUs;
    int _keyWanted, _width, _height;
    long _statsAtUs, _statsFrames, _statsBytes;

    // slider throttle
    sealed class ThrottleSlot { public long LastUs = long.MinValue / 2; public object? Pending; public bool Armed; }
    readonly Dictionary<string, ThrottleSlot> _throttle = new();

    public PhoneConnection(string? phoneId, string name, PhoneSettings settings,
        Func<CancellationToken, IAsyncEnumerable<Route>>? routes, IPairingStore store,
        Func<string, string, CancellationToken, Task<bool>> confirmPairing,
        Func<int, IFrameSink?> openSink, Func<string?, IAudioSink?> openAudio,
        Action? settingsChanged = null, PhoneConnectionOptions? options = null)
    {
        PhoneId = phoneId; Name = name; Settings = settings;
        _routes = routes; _store = store; _confirm = confirmPairing;
        _openSink = openSink; _openAudio = openAudio; _settingsChanged = settingsChanged;
        _o = options ?? new();
        SyncFilterFromSettings();
    }

    public string? PhoneId { get; private set; }
    public string Name { get; private set; }
    public PhoneSettings Settings { get; private set; }
    public LinkStatus Status { get; private set; } = LinkStatus.Stopped;
    public string StatusText { get; private set; } = "Not connected";
    public PhoneState? State => _state;
    public ConnectionStats Stats { get; private set; } = ConnectionStats.Empty;
    public string? DecoderError { get; private set; }
    public string? RouteKind => _ctx?.RouteKind;
    public bool IsConnected => _ctx is { } c && !c.Session.IsClosed;
    public bool IsRunning { get { lock (_linkLock) return _link is not null && !_linkTask.IsCompleted; } }
    /// <summary>Frames reached the virtual camera in the last second.</summary>
    public bool CameraLive => PcClock.NowUs - Interlocked.Read(ref _lastWriteUs) < 1_000_000;
    public bool PreviewOpen { get; set; }
    public string? AudioDeviceName => Volatile.Read(ref _audio)?.DeviceName;

    public bool UseMic
    {
        get => Settings.UseMic;
        set { if (Settings.UseMic == value) return; Settings.UseMic = value; _settingsChanged?.Invoke(); ReopenAudio(); }
    }

    /// <summary>Render endpoint id; null = "CABLE Input".</summary>
    public string? AudioDeviceId
    {
        get => Settings.AudioDeviceId;
        set { if (Settings.AudioDeviceId == value) return; Settings.AudioDeviceId = value; _settingsChanged?.Invoke(); ReopenAudio(); }
    }

    public static readonly FormatInfo DefaultPreviewFormat = new(1920, 1080, 30);

    /// <summary>The preview format: what the phone runs at while no camera app streams. Only the user's pick changes it.</summary>
    public FormatInfo PreferredFormat
    {
        get => Settings.Format ?? DefaultPreviewFormat;
        set { if (value == PreferredFormat) return; Settings.Format = value; _settingsChanged?.Invoke(); }
    }

    /// <summary>Over Wi-Fi 4K runs at 30 fps at most (60 overruns the link: delay and drops climb).</summary>
    internal static FormatInfo CapForRoute(FormatInfo f, string routeKind) =>
        routeKind == "wifi" && (long)f.W * f.H >= 3840L * 2160 && f.Fps > 30 ? f with { Fps = 30 } : f;

    /// <summary>Called after every handshake with (phoneId, phone name); returns the settings to use from then on.</summary>
    public Func<string, string, PhoneSettings>? OnIdentified { get; set; }

    /// <summary>Status, stats or state changed.</summary>
    public event Action? Changed;
    public event Action<PhoneState>? StateReceived;
    /// <summary>A decoded picture for the preview (≤ 30 / s, decode thread; copy it before returning). Already filtered.</summary>
    public event Action<Nv12Image>? PreviewFrame;
    /// <summary>
    /// About every 2 s while the preview is open: a small (≤ 160 wide) copy of the picture before the filter is applied, for
    /// the filter gallery's thumbnails. Decode thread; the image is the receiver's to keep.
    /// </summary>
    public event Action<Nv12Image>? ThumbnailSource;

    // ---------------------------------------------------------------- camera filter

    // The choice lives in Settings (persisted per phone); these are the copies the decode thread reads without a lock.
    FilterKind _filterKind;
    long _filterStrengthBits = BitConverter.DoubleToInt64Bits(1.0);
    readonly FrameFilter _filter = new();
    readonly Nv12Image _thumbScratch = new();
    long _lastThumbUs;
    bool _thumbsOpen = true;

    /// <summary>False while nobody looks at the gallery (card folded): no thumbnail sources, no copy, no work. True again asks for a fresh set at once.</summary>
    public bool ThumbnailsOpen
    {
        get => _thumbsOpen;
        set { if (value && !_thumbsOpen) _lastThumbUs = 0; _thumbsOpen = value; }
    }

    /// <summary>Id of the filter on this camera (FrameFilter.All), "none" when off. Applied before the camera and the preview.</summary>
    public string FilterId
    {
        get => Settings.FilterId ?? "none";
        set
        {
            var id = value is not null && value.StartsWith(FrameFilter.LutPrefix, StringComparison.Ordinal) && value.Length > FrameFilter.LutPrefix.Length
                ? value : FrameFilter.Find(value)?.Id ?? "none";
            if (id == FilterId) return;
            Settings.FilterId = id == "none" ? null : id;
            _filterKind = FrameFilter.KindOf(id);
            ResolveLut();
            _settingsChanged?.Invoke();
        }
    }

    /// <summary>0..1 (1 = full effect).</summary>
    public double FilterStrength
    {
        get => Settings.FilterStrength;
        set
        {
            value = Math.Clamp(value, 0, 1);
            if (value == Settings.FilterStrength) return;
            Settings.FilterStrength = value;
            Interlocked.Exchange(ref _filterStrengthBits, BitConverter.DoubleToInt64Bits(value));
            _settingsChanged?.Invoke();
        }
    }

    volatile CubeLut? _lut;
    Func<string, CubeLut?>? _lutResolver;

    /// <summary>Finds an imported LUT by filter id ("lut:" + file name); set by the connection manager.</summary>
    public Func<string, CubeLut?>? LutResolver { get => _lutResolver; set { _lutResolver = value; ResolveLut(); } }

    /// <summary>Loads the chosen LUT off the decode thread (a big cube takes a moment); until it is ready the picture passes unchanged.</summary>
    void ResolveLut()
    {
        var id = Settings.FilterId;
        if (_filterKind != FilterKind.Lut || id is null || _lutResolver is not { } resolve) { _lut = null; return; }
        _lut = null;
        _ = Task.Run(() =>
        {
            try { var l = resolve(id); if (Settings.FilterId == id) { _lut = l; l?.Prepare(); } }   // building the table here keeps it off the decode thread
            catch (Exception e) { Log.Warn($"{Name}: LUT {id}: {e.Message}"); }
        });
    }

    void SyncFilterFromSettings()
    {
        _filterKind = FrameFilter.KindOf(Settings.FilterId);
        ResolveLut();
        Interlocked.Exchange(ref _filterStrengthBits, BitConverter.DoubleToInt64Bits(Settings.FilterStrength));
    }

    // ---------------------------------------------------------------- lifecycle

    public void Start()
    {
        if (_started) return;
        _started = true;
        ReopenAudio();
        _decodeThread = new Thread(DecodeLoop) { IsBackground = true, Name = "decode " + Name };
        _decodeThread.Start();
        _demandTask = Task.Run(() => DemandLoop(_life.Token));
        if (_routes is { } routes) UseRoutes(routes);
        if (Settings.AutoConnect) Connect();
    }

    /// <summary>
    /// Replaces where routes come from and restarts the watch, e.g. once a phone first reached over one USB cable
    /// has identified itself and should be found by id on USB and Wi-Fi from then on.
    /// </summary>
    public void UseRoutes(Func<CancellationToken, IAsyncEnumerable<Route>> routes)
    {
        lock (_linkLock)
        {
            _routes = routes;
            if (!_started) return;
            var old = _watch;
            old?.Cancel();
            _watch = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
            var ct = _watch.Token;
            var oldTask = _routeTask;
            _routeTask = Task.Run(() => WatchRoutes(routes, ct));
            if (old is not null) oldTask.ContinueWith(_ => old.Dispose(), TaskScheduler.Default);
        }
    }

    /// <summary>Starts connecting (again), e.g. after the user cancelled pairing or pressed Disconnect.</summary>
    public void Connect()
    {
        lock (_linkLock)
        {
            if (_link is not null && !_linkTask.IsCompleted) return;
            _link?.Dispose();
            _link = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
            var ct = _link.Token;
            _linkTask = Task.Run(() => LinkLoop(ct));
        }
        if (!Settings.AutoConnect) { Settings.AutoConnect = true; _settingsChanged?.Invoke(); }
    }

    /// <summary>User pressed Disconnect: drop the session and stay disconnected (also after a restart).</summary>
    public async Task DisconnectAsync()
    {
        if (Settings.AutoConnect) { Settings.AutoConnect = false; _settingsChanged?.Invoke(); }
        await StopLinkAsync();
        SetStatus(LinkStatus.Stopped, "Disconnected");
    }

    async Task StopLinkAsync()
    {
        CancellationTokenSource? link; Task task;
        lock (_linkLock) { link = _link; task = _linkTask; _link = null; }
        if (link is null) return;
        link.Cancel();
        try { await task.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        link.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await StopLinkAsync();
        _life.Cancel();
        lock (_queue) { _stopping = true; Monitor.PulseAll(_queue); }
        _decodeThread?.Join(TimeSpan.FromSeconds(2));
        try { await Task.WhenAll(_demandTask, _routeTask, _phoneTick).WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
        lock (_sinkLock)
        {
            try { _sink?.SetState(ChannelState.Disconnected, null); } catch (Exception e) { Log.Warn($"sink: {e.Message}"); }
            _sink?.Dispose();
            _sink = null;
        }
        Interlocked.Exchange(ref _audio, null)?.Dispose();
        _life.Dispose();
    }

    void SetStatus(LinkStatus status, string text)
    {
        Status = status;
        StatusText = text;
        Changed?.Invoke();
    }

    public static string KindText(string? kind) => kind switch
    {
        "usb" => "USB",
        "usb-wsl" => "USB via WSL",
        "usb-adb" => "USB (Android)",
        "wifi" => "Wi-Fi",
        _ => kind ?? "",
    };

    // ---------------------------------------------------------------- routes and sessions

    static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    void SignalRoute() => Interlocked.Exchange(ref _routeSignal, NewSignal()).TrySetResult();

    /// <summary>Waits for a route change after <paramref name="signal"/> was read (read it before looking at the route).</summary>
    static async Task WaitRouteAsync(Task signal, TimeSpan max, CancellationToken ct) =>
        await Task.WhenAny(signal, Task.Delay(max, ct));

    async Task WatchRoutes(Func<CancellationToken, IAsyncEnumerable<Route>> routes, CancellationToken ct)
    {
        try
        {
            await foreach (var r in routes(ct).WithCancellation(ct))
            {
                if (ct.IsCancellationRequested) break; // replaced by UseRoutes
                Log.Info($"{Name}: route {r.Kind} ({r.Description})");
                Volatile.Write(ref _route, r);
                SignalRoute();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Log.Error($"{Name}: route watch failed", e); }
    }

    Route? ManualRoute()
    {
        if (!IPEndPoint.TryParse(Settings.ManualAddress ?? "", out var ep)) return null;
        if (ep.Port == 0) ep.Port = RouteSelector.PhonePort;
        return RouteSelector.Manual(ep);
    }

    async Task LinkLoop(CancellationToken ct)
    {
        int attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            var signal = Volatile.Read(ref _routeSignal).Task; // before reading the route: no lost wake-up
            var primary = Volatile.Read(ref _route);
            var manual = ManualRoute();
            // USB/Bonjour route first; when it keeps failing, alternate with the typed address
            bool taken = UsbTaken(primary);
            if (taken) primary = null;
            var route = primary is null ? manual : manual is not null && (attempt % 2 == 1 || UsbFailed(primary)) ? manual : primary;
            if (route is null)
            {
                SetStatus(LinkStatus.Searching, taken
                    ? "Looking for the phone (the USB cable carries another phone): add it by IP if it is on Wi-Fi"
                    : "Looking for the phone on USB and Wi-Fi…");
                // a taken cable frees up when the other phone disconnects, which the route watch does not report
                await WaitRouteAsync(signal, taken ? TimeSpan.FromSeconds(5) : Timeout.InfiniteTimeSpan, ct);
                continue;
            }

            SetStatus(LinkStatus.Connecting, $"Connecting over {KindText(route.Kind)}…");
            PhoneSession session;
            try { session = await OpenSessionAsync(route, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (PairingRejectedException e)
            {
                Log.Info($"{Name}: {e.Message}");
                SetStatus(LinkStatus.Error, "Pairing cancelled. Press Connect to try again.");
                return;
            }
            catch (Exception e)
            {
                var delay = Reconnect.Delay(attempt++);
                if (IsUsb(route))
                    _badUsb = (route, e is PhoneMismatchException ? DateTime.MaxValue : DateTime.UtcNow + UsbRetryAfterFailure);
                var why = e switch
                {
                    PhoneBusyException => "the phone is busy with another PC",
                    PairingInvalidException => "the pairing is no longer valid, pairing again",
                    PhoneMismatchException => "that route reached another phone",
                    _ => e.Message,
                };
                if (e is PhoneMismatchException) Log.Warn($"{Name}: {route.Kind} route {route.Description}: {e.Message}");
                else Log.Info($"{Name}: connect over {route.Kind} failed: {why}");
                SetStatus(e is PhoneBusyException ? LinkStatus.Error : LinkStatus.Searching,
                    $"Not reachable ({why}). Retrying…");
                if (e is not PairingInvalidException) await WaitRouteAsync(signal, delay, ct);
                continue;
            }

            attempt = 0;
            if (ReferenceEquals(_badUsb?.Route, route)) _badUsb = null;
            SessionRoute = KeyOf(route);
            try { await RunSessionAsync(session, route, ct); }
            finally { SessionRoute = null; }
        }
    }

    async Task<PhoneSession> OpenSessionAsync(Route route, CancellationToken ct)
    {
        Stream stream;
        using (var t = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            t.CancelAfter(_o.OpenTimeout);
            try { stream = await route.Open(t.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TransportException("connect timed out"); }
        }
        _handshaking = true; // the camera shows "Connecting" only while the phone actually answers
        // a known phone: the handshake stops after HelloPhone if the route reached another phone (nothing paired)
        try { return await PhoneSession.ConnectAsync(stream, _store, ConfirmAsync, route.Kind, ct, PhoneId); }
        finally { _handshaking = false; }
    }

    async Task<bool> ConfirmAsync(string phoneName, string code, CancellationToken ct)
    {
        SetStatus(LinkStatus.Pairing, $"Pairing with {phoneName}: code {code}");
        try { return await _confirm(phoneName, code, ct); }
        finally { SetStatus(LinkStatus.Connecting, "Pairing…"); }
    }

    async Task RunSessionAsync(PhoneSession s, Route route, CancellationToken ct)
    {
        PhoneId = s.PhoneId;
        Name = s.PhoneName;
        if (OnIdentified is { } identify)
        {
            try { Adopt(identify(s.PhoneId, s.PhoneName)); }
            catch (Exception e) { Log.Error($"{Name}: identify failed", e); }
        }

        var ctx = new SessionCtx(s, route.Kind);
        lock (_queue) { _queue.Clear(); _waitKey = true; _recovering = false; _resetDecoder = true; _primed = false; }
        _state = null;
        var closed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        s.Closed += r => closed.TrySetResult(r);
        if (s.IsClosed) closed.TrySetResult("closed");
        _ctx = ctx;
        Log.Info($"connected to {Name} ({s.PhoneId}, {s.Model}, app {s.AppVersion}) over {route.Kind}: {route.Description}");
        SetStatus(LinkStatus.Connected, $"Connected over {KindText(route.Kind)}");

        await ReapplyControlsAsync(ctx);
        var reader = Task.Run(() => ReadLoop(ctx, ct));
        string reason;
        var cancelled = Task.Delay(Timeout.Infinite, ct);
        while (true)
        {
            var routeChanged = Volatile.Read(ref _routeSignal).Task; // read before checking the route
            if (route.Kind == "wifi" && Volatile.Read(ref _route) is { } r && IsUsb(r) && !UsbTaken(r) && !UsbFailed(r))
            {
                reason = "switching to USB";
                break;
            }
            var done = await Task.WhenAny(closed.Task, routeChanged, cancelled);
            if (done == closed.Task) { reason = closed.Task.Result; break; }
            if (ct.IsCancellationRequested) { reason = "disconnected"; break; }
        }

        _ctx = null;
        await s.DisposeAsync();
        try { await reader; } catch { }
        Log.Info($"session with {Name} ended: {reason}");
        if (!ct.IsCancellationRequested) SetStatus(LinkStatus.Searching, $"Connection lost ({reason}). Reconnecting…");
    }

    void Adopt(PhoneSettings s)
    {
        var old = Settings;
        if (ReferenceEquals(s, old)) return;
        s.ManualAddress ??= old.ManualAddress;
        s.Format ??= old.Format;
        if (s.FilterId is null && old.FilterId is not null) { s.FilterId = old.FilterId; s.FilterStrength = old.FilterStrength; }
        foreach (var kv in old.Controls) s.Controls.TryAdd(kv.Key, kv.Value);
        Settings = s;
        SyncFilterFromSettings();
        if (s.Slot != old.Slot) lock (_sinkLock) { _sink?.Dispose(); _sink = null; }
        if (s.UseMic != old.UseMic || s.AudioDeviceId != old.AudioDeviceId) ReopenAudio();
        _settingsChanged?.Invoke();
    }

    async Task ReapplyControlsAsync(SessionCtx ctx)
    {
        // lens first: a lens switch resets zoom on the phone
        foreach (var kv in Settings.Controls.ToArray().OrderBy(kv => kv.Key == "lens" ? 0 : 1))
            await SendAsync(ctx, kv.Value);
    }

    async Task ReadLoop(SessionCtx ctx, CancellationToken ct)
    {
        try
        {
            await foreach (var (type, payload) in ctx.Session.ReadAllAsync(ct))
            {
                switch (type)
                {
                    case MsgType.Video: OnVideo(payload); break;
                    case MsgType.Audio: OnAudio(payload); break;
                    case MsgType.State: OnState(payload); break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Log.Error($"{Name}: read loop", e); }
    }

    void OnState(byte[] payload)
    {
        var st = PhoneState.TryParse(payload);
        if (st is null) return;
        _state = st;
        StateReceived?.Invoke(st);
        Changed?.Invoke();
    }

    void OnAudio(byte[] payload)
    {
        var sink = Volatile.Read(ref _audio);
        if (sink is null) return;
        AudioPayload.Parsed a;
        try { a = AudioPayload.Parse(payload); }
        catch (ProtocolException) { return; }
        sink.Push(a.PtsUs, MemoryMarshal.Cast<byte, short>(a.Pcm.Span), a.Channels);
    }

    void OnVideo(byte[] payload)
    {
        Interlocked.Add(ref _bytesReceived, payload.Length);
        VideoPayload.Parsed v;
        try { v = VideoPayload.Parse(payload); }
        catch (ProtocolException) { return; }
        EnqueueVideo(v);
    }

    internal void EnqueueVideo(VideoPayload.Parsed v)
    {
        lock (_queue)
        {
            long now = PcClock.NowUs;
            if (_queue.Count >= MaxQueued || (_primed && _queue.Count > 0 && now - _queue.Peek().AtUs > MaxQueueAgeUs))
            {
                Interlocked.Add(ref _dropped, _queue.Count);
                _queue.Clear();
                _waitKey = _recovering = true;
            }
            if (_waitKey)
            {
                if (!v.Key)
                {
                    if (_recovering) Interlocked.Increment(ref _dropped);
                    Interlocked.Exchange(ref _keyWanted, 1);
                    return;
                }
                _waitKey = _recovering = false;
            }
            _queue.Enqueue((v, now));
            Monitor.Pulse(_queue);
        }
    }

    // ---------------------------------------------------------------- decode and frames

    void DecodeLoop()
    {
        VideoDecoder? dec = null;
        var img = new Nv12Image();
        long retryAt = 0;
        try
        {
            while (true)
            {
                VideoPayload.Parsed v;
                bool reset;
                lock (_queue)
                {
                    while (_queue.Count == 0 && !_stopping) Monitor.Wait(_queue);
                    if (_stopping) return;
                    v = _queue.Dequeue().V;
                    reset = _resetDecoder;
                    _resetDecoder = false;
                }
                if (reset || (dec is not null && dec.Hevc != v.Hevc)) { dec?.Dispose(); dec = null; _primed = false; }
                if (dec is null)
                {
                    if (PcClock.NowUs < retryAt) continue;
                    try { dec = new VideoDecoder(v.Hevc); DecoderError = null; }
                    catch (Exception e)
                    {
                        DecoderError = v.Hevc
                            ? "No HEVC decoder: install \"HEVC Video Extensions\" from the Microsoft Store"
                            : "No H.264 decoder found";
                        Log.Error($"{Name}: decoder", e);
                        retryAt = PcClock.NowUs + 5_000_000;
                        Changed?.Invoke();
                        continue;
                    }
                }
                if (!dec.Decode(v.AnnexB.Span, v.PtsUs, img)) { NoteDecodeFailure(dec, v); continue; }
                _failingSinceUs = 0;
                if (DecoderError is not null) { DecoderError = null; Changed?.Invoke(); }
                OnDecoded(img);
            }
        }
        finally { dec?.Dispose(); }
    }

    // decode-failure reporting, decode thread only
    VideoDecoder? _failDec;
    long _failSeen, _failWindowUs, _failingSinceUs;
    long _failWindowCount;

    /// <summary>First failure per decoder logged in full, then one summary per interval; UI error after continuous failure.</summary>
    void NoteDecodeFailure(VideoDecoder dec, in VideoPayload.Parsed v)
    {
        bool same = ReferenceEquals(dec, _failDec);
        if (dec.FailureCount == (same ? _failSeen : 0)) return; // just no picture yet
        long now = PcClock.NowUs;
        if (!same)
        {
            _failDec = dec; _failWindowUs = now; _failWindowCount = 0;
            Log.Error($"{Name}: video decode failed ({(v.Hevc ? "HEVC" : "H.264")}, {v.AnnexB.Length} bytes{(v.Key ? ", keyframe" : "")}): {dec.LastError}");
        }
        else
        {
            if (_failWindowCount == 0) _failWindowUs = now; // a window starts at its first failure
            _failWindowCount += dec.FailureCount - _failSeen;
            var every = _o.DecodeFailureLogInterval;
            if (now - _failWindowUs >= (long)every.TotalMicroseconds)
            {
                Log.Warn($"{Name}: {_failWindowCount} decode failures in the last {every.TotalSeconds:0.#} s, last: {dec.LastError?.Message}");
                _failWindowUs = now; _failWindowCount = 0;
            }
        }
        _failSeen = dec.FailureCount;
        if (_failingSinceUs == 0) _failingSinceUs = now;
        else if (DecoderError is null && now - _failingSinceUs >= (long)_o.DecodeErrorAfter.TotalMicroseconds)
        {
            DecoderError = $"Video won't decode: {dec.LastError?.Message}";
            Changed?.Invoke();
        }
    }

    void OnDecoded(Nv12Image img)
    {
        long now = PcClock.NowUs;
        _primed = true;
        Interlocked.Increment(ref _framesDecoded);
        Volatile.Write(ref _lastFrameUs, now);
        _width = img.Width; _height = img.Height;
        if (_ctx is { } ctx)
        {
            long delay = now - (img.PtsUs - ctx.Session.ClockOffsetUs);
            if (delay is > -1_000_000 and < 10_000_000)
            {
                Interlocked.Add(ref _delaySumUs, delay);
                Interlocked.Increment(ref _delayCount);
            }
        }
        DeliverFrame(img, now);
    }

    /// <summary>To the camera at the demanded size (letterboxed) when a consumer streams, and to the preview.</summary>
    internal void DeliverFrame(Nv12Image img, long nowUs)
    {
        IFrameSink? sink; Demand d;
        lock (_sinkLock) { sink = _sink; d = _demand; }
        bool previewDue = PreviewOpen && nowUs - _lastPreviewUs >= (long)_o.PreviewInterval.TotalMicroseconds;
        if (PreviewOpen && _thumbsOpen && ThumbnailSource is { } thumbs && nowUs - _lastThumbUs >= 2_000_000)
        {
            _lastThumbUs = nowUs;
            Scaler.Scale(img, _thumbScratch, 160, Math.Max(2, img.Height * 160 / Math.Max(1, img.Width)), letterbox: false);
            var copy = new Nv12Image { PtsUs = img.PtsUs };
            copy.EnsureSize(_thumbScratch.Width, _thumbScratch.Height);
            Buffer.BlockCopy(_thumbScratch.Data, 0, copy.Data, 0, _thumbScratch.Stride * _thumbScratch.Height * 3 / 2);
            try { thumbs(copy); } catch (Exception e) { Log.Error($"{Name}: thumbnail", e); }
        }
        // The filter changes the picture itself (decode thread owns it), so the camera and the preview both see it.
        var kind = _filterKind;
        if (kind != FilterKind.None && ((sink is not null && d.Active) || previewDue))
        {
            if (kind == FilterKind.Lut) _filter.ActiveLut = _lut;
            try { _filter.Apply(kind, BitConverter.Int64BitsToDouble(Interlocked.Read(ref _filterStrengthBits)), img, img.PtsUs); }
            catch (Exception e) { Log.Error($"{Name}: filter {kind}", e); }
        }
        if (sink is not null && d.Active)
        {
            var output = img;
            bool sizeOk = d.Width is >= 2 and <= FrameChannelLayout.MaxWidth && d.Height is >= 2 and <= FrameChannelLayout.MaxHeight;
            if (sizeOk && (img.Width != (d.Width & ~1) || img.Height != (d.Height & ~1)))
            {
                Scaler.Scale(img, _scaled, d.Width, d.Height, letterbox: true);
                output = _scaled;
            }
            if (output.Width <= FrameChannelLayout.MaxWidth && output.Height <= FrameChannelLayout.MaxHeight)
                lock (_sinkLock)
                {
                    if (ReferenceEquals(sink, _sink))
                        try
                        {
                            sink.WriteFrame(output.Data.AsSpan(0, output.Stride * output.Height * 3 / 2), output.Width, output.Height, output.Stride, nowUs);
                            Interlocked.Exchange(ref _lastWriteUs, nowUs);
                        }
                        catch (Exception e) { Log.Error($"{Name}: write frame", e); }
                }
        }
        if (previewDue)
        {
            _lastPreviewUs = nowUs;
            PreviewFrame?.Invoke(img);
        }
    }

    // ---------------------------------------------------------------- demand loop

    async Task DemandLoop(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_o.DemandInterval);
        try
        {
            do
            {
                try { Tick(); }
                catch (Exception e) when (e is not OperationCanceledException) { Log.Error($"{Name}: demand tick", e); }
            }
            while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException) { }
    }

    (ChannelState, string?) ChannelStateNow(long now)
    {
        if (_ctx is { } ctx && !ctx.Session.IsClosed)
        {
            if (_state is { Paused: true } st)
                return (ChannelState.Paused, st.StepDown?.Reason?.Contains("critical", StringComparison.OrdinalIgnoreCase) == true
                    ? "Phone is too hot: paused to cool down" : null);
            return now - Volatile.Read(ref _lastFrameUs) < 1_000_000 ? (ChannelState.Live, null) : (ChannelState.Connecting, null);
        }
        return _handshaking ? (ChannelState.Connecting, null) : (ChannelState.Disconnected, null);
    }

    /// <summary>
    /// One demand-loop step. The frame channel (heartbeat, state, demand) is served here synchronously; what has to
    /// go to the phone is sent by <see cref="TellPhoneAsync"/> beside it, so a stalled socket write never lets the
    /// heartbeat go stale (the camera would show the wrong card).
    /// </summary>
    void Tick()
    {
        long now = PcClock.NowUs;

        // 1. frame channel: open (null until the source exists), heartbeat, state, demand
        Demand demand = default;
        var slot = Settings.Slot;
        IFrameSink? sink;
        lock (_sinkLock) sink = _sink;
        if (sink is null && slot >= 0 && _openSink(slot) is { } opened)
        {
            lock (_sinkLock) { _sink?.Dispose(); _sink = sink = opened; }
            Log.Info($"{Name}: frame channel slot {slot} open");
        }
        if (sink is not null)
        {
            var (state, text) = ChannelStateNow(now);
            lock (_sinkLock)
            {
                try
                {
                    sink.Heartbeat();
                    sink.SetDeviceName(Name);
                    sink.SetState(state, text);
                    _demand = demand = sink.ReadDemand();
                }
                catch (Exception e)
                {
                    Log.Error($"{Name}: frame channel", e);
                    sink.Dispose();
                    _sink = null;
                    _demand = default;
                }
            }
        }

        // 2. tell the phone what is wanted, unless the previous sends are still stuck
        if (_ctx is { } ctx && !ctx.Session.IsClosed && _phoneTick.IsCompleted)
            _phoneTick = TellPhoneAsync(ctx, demand, now);

        // 3. stats, once a second
        if (now - _statsAtUs >= 1_000_000)
        {
            double dt = _statsAtUs == 0 ? 1 : (now - _statsAtUs) / 1e6;
            long frames = Interlocked.Read(ref _framesDecoded), bytes = Interlocked.Read(ref _bytesReceived);
            long dsum = Interlocked.Exchange(ref _delaySumUs, 0), dcount = Interlocked.Exchange(ref _delayCount, 0);
            bool live = now - Volatile.Read(ref _lastFrameUs) < 1_000_000;
            Stats = new ConnectionStats(
                (frames - _statsFrames) / dt, (bytes - _statsBytes) * 8 / dt / 1e6, Interlocked.Read(ref _dropped),
                dcount > 0 ? dsum / (double)dcount / 1000 : 0, (_ctx?.Session.RttUs ?? 0) / 1000.0,
                live ? _width : 0, live ? _height : 0);
            _statsAtUs = now; _statsFrames = frames; _statsBytes = bytes;
            Changed?.Invoke();
        }
    }

    async Task TellPhoneAsync(SessionCtx ctx, Demand demand, long now)
    {
        try
        {
            bool raw = demand.Active || PreviewOpen;
            if (raw) _lastWantedUs = now;
            bool wanted = raw || (_lastWantedUs != 0 && now - _lastWantedUs < (long)_o.DemandOffDelay.TotalMicroseconds);
            // a camera app's demand wins; without one the phone goes back to the preview format
            var fmt = CapForRoute(demand.Active && demand.Width > 0 && demand.Height > 0
                ? new FormatInfo(demand.Width, demand.Height, demand.FpsDen > 0 ? (int)Math.Round((double)demand.FpsNum / demand.FpsDen) : 30)
                : PreferredFormat, ctx.RouteKind);
            if (wanted && fmt != ctx.SentFormat)
            {
                ctx.SentFormat = fmt;
                await SendAsync(ctx, new { cmd = "format", w = fmt.W, h = fmt.H, fps = fmt.Fps });
            }
            if (wanted != ctx.SentDemand)
            {
                ctx.SentDemand = wanted;
                Log.Info($"{Name}: demand {(wanted ? "on" : "off")}");
                await SendAsync(ctx, new { cmd = "demand", on = wanted });
            }
            bool mic = Volatile.Read(ref _audio) is not null;
            if (mic != ctx.SentMic)
            {
                ctx.SentMic = mic;
                await SendAsync(ctx, new { cmd = "mic", on = mic });
            }
            if (Volatile.Read(ref _keyWanted) == 1 && wanted && now - _lastKeyReqUs > 1_000_000)
            {
                Interlocked.Exchange(ref _keyWanted, 0);
                _lastKeyReqUs = now;
                await SendAsync(ctx, new { cmd = "keyframe" });
            }
        }
        catch (Exception e) { Log.Error($"{Name}: demand send", e); }
    }

    // ---------------------------------------------------------------- controls

    /// <summary>
    /// Sends one Control command (§8) now, without waiting for the phone's State echo, and remembers it so it is
    /// re-applied on the next connect. Offline: only remembered.
    /// </summary>
    public void SendControl(object command)
    {
        var el = command is JsonElement je ? je : JsonSerializer.SerializeToElement(command, Json.Options);
        var cmd = el.TryGetProperty("cmd", out var c) ? c.GetString() : null;
        if (string.IsNullOrEmpty(cmd)) throw new ArgumentException("control command without cmd", nameof(command));
        if (!NotRemembered.Contains(cmd))
        {
            Settings.RememberControl(cmd, el);
            _settingsChanged?.Invoke();
        }
        if (_ctx is { } ctx) _ = SendAsync(ctx, el);
    }

    /// <summary>For sliders: at most one message per <see cref="PhoneConnectionOptions.ControlInterval"/> per key; the last value always goes out.</summary>
    public void SendControlThrottled(string key, object command)
    {
        long now = PcClock.NowUs, interval = (long)_o.ControlInterval.TotalMicroseconds, wait;
        lock (_throttle)
        {
            if (!_throttle.TryGetValue(key, out var t)) _throttle[key] = t = new ThrottleSlot();
            if (t.Armed) { t.Pending = command; return; }
            wait = t.LastUs + interval - now;
            if (wait <= 0) t.LastUs = now;
            else { t.Pending = command; t.Armed = true; }
        }
        if (wait <= 0) SendControl(command);
        else _ = FlushLater(key, wait);
    }

    async Task FlushLater(string key, long waitUs)
    {
        try { await Task.Delay(TimeSpan.FromMicroseconds(waitUs), _life.Token); }
        catch (OperationCanceledException) { return; }
        object? cmd;
        lock (_throttle)
        {
            var t = _throttle[key];
            cmd = t.Pending; t.Pending = null; t.Armed = false; t.LastUs = PcClock.NowUs;
        }
        if (cmd is not null) SendControl(cmd);
    }

    async Task SendAsync(SessionCtx ctx, object command)
    {
        try
        {
            var bytes = command is JsonElement je ? Json.Bytes(je) : Json.Bytes(command);
            await ctx.Session.SendAsync(MsgType.Control, bytes, _life.Token);
        }
        catch (Exception e) when (e is IOException or TransportException or OperationCanceledException or ObjectDisposedException)
        {
            Log.Warn($"{Name}: control not sent ({e.Message})");
        }
    }

    void ReopenAudio()
    {
        var next = Settings.UseMic ? _openAudio(Settings.AudioDeviceId) : null;
        Interlocked.Exchange(ref _audio, next)?.Dispose();
        if (Settings.UseMic) Log.Info($"{Name}: mic output {(next?.DeviceName ?? "none (VB-CABLE not installed?)")}");
        Changed?.Invoke();
    }
}
