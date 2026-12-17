using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using IPhoneCam.Media;
using IPhoneCam.Transport;

namespace IPhoneCam.Tray.UI;

/// <summary>One cell of the filter gallery: the filter's name, its live thumbnail and whether it is the chosen one.</summary>
public sealed class FilterTile : ObservableObject
{
    readonly Action<string> _pick;
    WriteableBitmap? _bitmap;
    bool _selected;

    public FilterTile(FilterInfo info, Action<string> pick, Action<string>? remove = null)
    {
        Info = info; _pick = pick;
        PickCommand = new RelayCommand(() => _pick(Info.Id));
        RemoveCommand = new RelayCommand(() => remove?.Invoke(Info.Id));
    }

    public FilterInfo Info { get; }
    public string Name => Info.Name;
    public ICommand PickCommand { get; }
    /// <summary>Only imported LUTs can be removed.</summary>
    public ICommand RemoveCommand { get; }
    public bool IsLut => Info.Kind == FilterKind.Lut;
    public ImageSource? Thumb => _bitmap;
    public bool HasThumb => _bitmap is not null;
    public bool IsSelected { get => _selected; set => Set(ref _selected, value); }

    /// <summary>UI thread.</summary>
    internal void Draw(byte[] bgra, int w, int h)
    {
        if (_bitmap is null || _bitmap.PixelWidth != w || _bitmap.PixelHeight != h)
        {
            _bitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
            OnPropertyChanged(nameof(Thumb)); OnPropertyChanged(nameof(HasThumb));
        }
        _bitmap.WritePixels(new Int32Rect(0, 0, w, h), bgra, w * 4, 0);
    }
}

/// <summary>A pill button above the gallery.</summary>
public sealed class FilterTab : ObservableObject
{
    bool _selected;
    public FilterTab(string name, Action<string> select) { Name = name; SelectCommand = new RelayCommand(() => select(Name)); }
    public string Name { get; }
    public ICommand SelectCommand { get; }
    public bool IsSelected { get => _selected; set => Set(ref _selected, value); }
}

public sealed record AudioChoice(string? Id, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// One phone in the window: status, preview and the control panel bound to the phone's State. User changes send one
/// Control each (sliders throttled to 10 / s by the connection); a State that arrives only updates the view, it never
/// sends anything back.
/// </summary>
public sealed class PhoneViewModel : ObservableObject
{
    public static IReadOnlyList<string> FocusModes { get; } = ["auto", "locked", "manual"];
    public static IReadOnlyList<string> ExposureModes { get; } = ["auto", "locked", "manual"];
    public static IReadOnlyList<string> WhiteBalanceModes { get; } = ["auto", "locked", "manual"];
    public static IReadOnlyList<string> Orientations { get; } = ["auto", "landscape", "landscapeFlipped", "portrait"];
    public static IReadOnlyList<string> RecordCodecs { get; } = ["hevc", "prores", "hevcHdr"];
    const long HoldUserUs = 800_000; // a State older than the user's own change must not yank the slider back

    readonly PhoneConnection _c;
    readonly Action<Action> _post;
    readonly Func<IReadOnlyList<AudioDevice>> _listDevices;
    readonly Func<PhoneConnection, string> _cameraNameOf;
    readonly Dictionary<string, long> _touched = [];
    bool _applying;

    public PhoneViewModel(PhoneConnection connection, Action<Action> post, Func<IReadOnlyList<AudioDevice>> listDevices,
        Func<PhoneConnection, string> cameraNameOf, Action<PhoneConnection, string?> rename, Func<PhoneConnection, Task> forget,
        Func<bool>? getFilterCollapsed = null, Action<bool>? setFilterCollapsed = null, LutLibrary? luts = null)
    {
        _c = connection;
        _getCollapsed = getFilterCollapsed; _setCollapsed = setFilterCollapsed;
        _c.ThumbnailsOpen = !FilterCollapsed; _post = post; _listDevices = listDevices; _cameraNameOf = cameraNameOf;
        ConnectCommand = new RelayCommand(() => { _c.Connect(); Refresh(); });
        DisconnectCommand = new RelayCommand(async () => { await _c.DisconnectAsync(); Refresh(); });
        ForgetCommand = new RelayCommand(() => _ = forget(_c));
        RenameCommand = new RelayCommand(() => { rename(_c, _cameraName); _cameraNameDirty = false; Refresh(); });
        RefreshDevicesCommand = new RelayCommand(RefreshDevices);
        _c.Changed += () => _post(Refresh);
        _c.StateReceived += s => _post(() => ApplyState(s));
        _c.PreviewFrame += OnPreviewFrame;
        _c.ThumbnailSource += OnThumbnailSource;
        _luts = luts;
        _builtinTiles = FrameFilter.All.Select(f => new FilterTile(f, id => FilterId = id)).ToList();
        FilterTabs = FrameFilter.Groups.Select(g => new FilterTab(g, t => SelectedFilterTab = t)).ToList();
        RebuildLuts();
        _filterTab = TabOf(_c.FilterId);
        BuildVisible();
        if (_luts is not null) _luts.Changed += () => _post(RebuildLuts);
        _cameraName = cameraNameOf(_c);
        RefreshDevices();
        Refresh();
        if (_c.State is { } st) ApplyState(st);
    }

    public PhoneConnection Connection => _c;
    public ICommand ConnectCommand { get; }
    public ICommand DisconnectCommand { get; }
    public ICommand ForgetCommand { get; }
    public ICommand RenameCommand { get; }
    public ICommand RefreshDevicesCommand { get; }

    // ------------------------------------------------------------ status

    public string Name => _c.Name;
    public string StatusText => _c.DecoderError ?? _c.StatusText;
    public bool IsConnected => _c.IsConnected;
    public bool CanConnect => !_c.IsRunning;
    public bool CanDisconnect => _c.IsRunning;
    public bool IsPaired => _c.PhoneId is not null && _c.Settings.Slot >= 0;
    public bool IsLive => _c.CameraLive;
    public bool HasError => _c.Status == LinkStatus.Error || _c.DecoderError is not null;

    public string DotColor => HasError ? "#F85149"
        : _c.CameraLive ? "#3FB950"
        : _c.IsConnected ? "#D29922"
        : "#8B949E";

    public string StatusLine
    {
        get
        {
            if (!_c.IsConnected) return StatusText;
            var st = _c.State;
            var s = _c.Stats;
            var parts = new List<string> { PhoneConnection.KindText(_c.RouteKind) };
            if (s.Width > 0) parts.Add($"{s.Width}×{s.Height} @ {s.Fps:0}");
            else if (st?.ActiveFormat is { } f) parts.Add($"{f} (idle)");
            if (s.Mbps > 0) parts.Add($"{s.Mbps:0.0} Mbit/s");
            if (s.DelayMs > 0) parts.Add($"delay ~{s.DelayMs:0} ms");
            if (s.RttMs > 0) parts.Add(s.RttMs < 10 ? $"rtt {s.RttMs:0.0} ms" : $"rtt {s.RttMs:0} ms");
            if (s.Dropped > 0) parts.Add($"{s.Dropped} dropped");
            if (st?.Thermal is { } t) parts.Add($"thermal {t}");
            if (st?.Battery is { } b) parts.Add($"battery {b * 100:0}%{(st.Charging == true ? " (charging)" : "")}");
            return string.Join("  ·  ", parts);
        }
    }

    public string? NoticeText
    {
        get
        {
            var st = _c.State;
            if (st is null) return null;
            if (st.Paused == true) return $"Paused on the phone: open the {Product.Name} app to continue.";
            if (st.StepDown is { } sd)
                return $"The phone lowered quality: {sd.From} → {sd.To}{(sd.Reason is { } r ? $" ({r})" : "")}";
            return null;
        }
    }

    public string CameraSlotText => _c.Settings.Slot >= 0 ? $"Windows camera slot {_c.Settings.Slot + 1}" : "No camera slot (pair first, at most 4)";

    void Refresh()
    {
        _applying = true;
        try
        {
            if (!_cameraNameDirty) _cameraName = _cameraNameOf(_c);
            OnPropertyChanged(string.Empty);
        }
        finally { _applying = false; }
    }

    // ------------------------------------------------------------ preview

    bool _previewOn;
    WriteableBitmap? _bitmap;
    byte[] _bgra = [];
    readonly Nv12Image _small = new();
    int _previewBusy;

    public bool PreviewOn
    {
        get => _previewOn;
        set { if (Set(ref _previewOn, value)) _c.PreviewOpen = value; }
    }

    public ImageSource? PreviewImage => _bitmap;

    // ------------------------------------------------------------ camera filter

    readonly LutLibrary? _luts;
    readonly List<FilterTile> _builtinTiles;
    List<FilterTile> _lutTiles = [];
    List<FilterTile> _visibleTiles = [];
    string _filterTab = "Retro TV";
    string? _lutError;

    /// <summary>Every tile there is (built-in filters, then imported LUTs).</summary>
    public IReadOnlyList<FilterTile> FilterTiles => [.. _builtinTiles, .. _lutTiles];
    public IReadOnlyList<FilterTab> FilterTabs { get; }
    /// <summary>What the grid shows: None, then the tab's filters.</summary>
    public IReadOnlyList<FilterTile> VisibleFilterTiles => _visibleTiles;

    public string SelectedFilterTab
    {
        get => _filterTab;
        set
        {
            if (value == _filterTab || FilterTabs.All(t => t.Name != value)) return;
            _filterTab = value; _lutError = null;
            OnPropertyChanged(); OnPropertyChanged(nameof(LutError)); OnPropertyChanged(nameof(HasLutError)); OnPropertyChanged(nameof(ShowLutBar));
            BuildVisible();
            if (_lastSmall is { } small && !FilterCollapsed) RenderTiles(small);
        }
    }

    /// <summary>Why the last imported .cube was refused; null when there is nothing to say.</summary>
    public string? LutError => _lutError;
    public bool HasLutError => _lutError is not null;
    public bool HasLutHint => LutHint is not null;
    /// <summary>The "Add LUT" row shows on the My LUTs tab.</summary>
    public bool ShowLutBar => _filterTab == "My LUTs";
    public string? LutHint => _filterTab == "My LUTs" && _lutTiles.Count == 0 ? "No LUTs yet. Add a .cube file with Add LUT\u2026 (the files are copied to your Webcam Link folder)." : null;

    static string TabOf(string id) => id.StartsWith(FrameFilter.LutPrefix, StringComparison.Ordinal) ? "My LUTs"
        : FrameFilter.Find(id) is { Group.Length: > 0 } f ? f.Group : "Retro TV";

    void RebuildLuts()
    {
        var old = _lutTiles.ToDictionary(t => t.Info.Id);
        _lutTiles = (_luts?.Entries() ?? []).Select(e => old.TryGetValue(e.Id, out var t) && t.Name == e.Name ? t
            : new FilterTile(new FilterInfo(e.Id, e.Name, "My LUTs", FilterKind.Lut), id => FilterId = id, RemoveLut)).ToList();
        RefreshSelection();
        if (_visibleTiles.Count > 0) BuildVisible();
        OnPropertyChanged(nameof(FilterName)); OnPropertyChanged(nameof(FilterSummary)); OnPropertyChanged(nameof(LutHint));
    }

    void BuildVisible()
    {
        foreach (var t in FilterTabs) t.IsSelected = t.Name == _filterTab;
        var none = _builtinTiles[0];
        _visibleTiles = [none, .. (_filterTab == "My LUTs" ? _lutTiles : _builtinTiles.Skip(1).Where(t => t.Info.Group == _filterTab))];
        OnPropertyChanged(nameof(VisibleFilterTiles)); OnPropertyChanged(nameof(LutHint)); OnPropertyChanged(nameof(HasLutHint));
    }

    void RefreshSelection()
    {
        foreach (var t in FilterTiles) t.IsSelected = t.Info.Id == _c.FilterId;
    }

    /// <summary>Copies a .cube in, shows it and selects it. False (with <see cref="LutError"/> set) when the file cannot be used.</summary>
    public bool AddLut(string path)
    {
        if (_luts is null) return false;
        try
        {
            var e = _luts.Import(path);
            _lutError = null;
            _filterTab = "My LUTs"; OnPropertyChanged(nameof(SelectedFilterTab)); OnPropertyChanged(nameof(LutError)); OnPropertyChanged(nameof(HasLutError)); OnPropertyChanged(nameof(ShowLutBar));
            RebuildLuts(); BuildVisible();
            FilterId = e.Id;
            if (_lastSmall is { } small && !FilterCollapsed) RenderTiles(small);
            return true;
        }
        catch (Exception e) when (e is CubeLutException or IOException or UnauthorizedAccessException)
        {
            _lutError = $"{Path.GetFileName(path)}: {e.Message}";
            OnPropertyChanged(nameof(LutError)); OnPropertyChanged(nameof(HasLutError));
            return false;
        }
    }

    void RemoveLut(string id)
    {
        if (_c.FilterId == id) FilterId = "none";
        _luts?.Remove(id);
        // the library raises Changed, which rebuilds the tiles
    }

    readonly Func<bool>? _getCollapsed;
    readonly Action<bool>? _setCollapsed;
    bool _collapsedLocal;

    /// <summary>The Filter card is folded to its header row (kept in the settings, the same for every phone).</summary>
    public bool FilterCollapsed
    {
        get => _getCollapsed?.Invoke() ?? _collapsedLocal;
        set
        {
            if (value == FilterCollapsed) return;
            _collapsedLocal = value; _setCollapsed?.Invoke(value);
            _c.ThumbnailsOpen = !value;
            OnPropertyChanged(); OnPropertyChanged(nameof(FilterExpanded));
        }
    }

    public bool FilterExpanded => !FilterCollapsed;

    /// <summary>"VHS tape · 60%", or "None".</summary>
    public string FilterSummary => HasFilter ? $"{FilterName} · {FilterPercent:0}%" : "None";

    public string FilterId
    {
        get => _c.FilterId;
        set
        {
            if (value == _c.FilterId) return;
            _c.FilterId = value;
            RefreshSelection();
            OnPropertyChanged(); OnPropertyChanged(nameof(HasFilter)); OnPropertyChanged(nameof(FilterName)); OnPropertyChanged(nameof(FilterSummary));
        }
    }

    public bool HasFilter => _c.FilterId != "none";
    public string FilterName => FrameFilter.Find(_c.FilterId)?.Name
        ?? _lutTiles.FirstOrDefault(t => t.Info.Id == _c.FilterId)?.Name
        ?? (HasFilter && _c.FilterId.StartsWith(FrameFilter.LutPrefix, StringComparison.Ordinal) ? Path.GetFileNameWithoutExtension(_c.FilterId[FrameFilter.LutPrefix.Length..]) : "None");

    /// <summary>0..100 for the slider.</summary>
    public double FilterPercent
    {
        get => Math.Round(_c.FilterStrength * 100);
        set { _c.FilterStrength = value / 100; OnPropertyChanged(); OnPropertyChanged(nameof(FilterSummary)); }
    }

    readonly Nv12Image _tileWork = new();
    byte[] _tileBgra = [];
    int _thumbBusy;

    Nv12Image? _lastSmall;

    /// <summary>Decode thread, ~every 2 s while the preview is open and the card is unfolded: keep the picture and redraw the tiles off-thread.</summary>
    void OnThumbnailSource(Nv12Image small)
    {
        _lastSmall = small;
        if (!FilterCollapsed) RenderTiles(small);
    }

    /// <summary>Draws the shown tiles on the small unfiltered picture (thread pool: a big LUT or a slow filter must not hold up the video).</summary>
    void RenderTiles(Nv12Image small)
    {
        if (Interlocked.CompareExchange(ref _thumbBusy, 1, 0) != 0) return;
        var tiles = _visibleTiles;
        _ = Task.Run(() =>
        {
            try
            {
                int w = small.Width, h = small.Height, stride = w * 4;
                var frames = new byte[tiles.Count][];
                for (int i = 0; i < tiles.Count; i++)
                {
                    var filter = new FrameFilter();
                    if (tiles[i].Info.Kind == FilterKind.Lut)
                    {
                        filter.ActiveLut = _luts?.Get(tiles[i].Info.Id);
                        filter.ActiveLut?.Prepare();
                    }
                    _tileWork.EnsureSize(w, h);
                    Buffer.BlockCopy(small.Data, 0, _tileWork.Data, 0, small.Stride * h * 3 / 2);
                    _tileWork.PtsUs = small.PtsUs;
                    filter.Apply(tiles[i].Info.Kind, 1.0, _tileWork, small.PtsUs);
                    if (_tileBgra.Length < stride * h) _tileBgra = new byte[stride * h];
                    Nv12ToBgra.Convert(_tileWork, _tileBgra, stride);
                    frames[i] = _tileBgra[..(stride * h)];
                }
                _post(() =>
                {
                    try { for (int i = 0; i < frames.Length; i++) tiles[i].Draw(frames[i], w, h); }
                    finally { Volatile.Write(ref _thumbBusy, 0); }
                });
            }
            catch (Exception e) { Volatile.Write(ref _thumbBusy, 0); Log.Error("filter thumbnails", e); }
        });
    }

    void OnPreviewFrame(Nv12Image img)
    {
        if (Interlocked.CompareExchange(ref _previewBusy, 1, 0) != 0) return; // UI still drawing the last one
        var src = img;
        if (img.Width > 1280) // 4K: convert a smaller copy
        {
            Scaler.Scale(img, _small, 1280, Math.Max(2, img.Height * 1280 / img.Width), letterbox: false);
            src = _small;
        }
        int w = src.Width, h = src.Height, stride = w * 4;
        if (_bgra.Length < stride * h) _bgra = new byte[stride * h];
        Nv12ToBgra.Convert(src, _bgra, stride);
        var buf = _bgra;
        _post(() =>
        {
            try
            {
                if (!_previewOn) return;
                if (_bitmap is null || _bitmap.PixelWidth != w || _bitmap.PixelHeight != h)
                {
                    _bitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
                    OnPropertyChanged(nameof(PreviewImage));
                }
                _bitmap.WritePixels(new Int32Rect(0, 0, w, h), buf, stride, 0);
            }
            finally { Volatile.Write(ref _previewBusy, 0); }
        });
    }

    /// <summary>Tap on the preview at (x, y), both 0..1.</summary>
    public void TapToFocus(double x, double y)
    {
        if (!HasFocus) return;
        _focusMode = "point";
        _c.SendControl(new { cmd = "focus", mode = "point", x = Math.Round(Math.Clamp(x, 0, 1), 3), y = Math.Round(Math.Clamp(y, 0, 1), 3) });
        OnPropertyChanged(nameof(FocusMode));
    }

    // ------------------------------------------------------------ state → view

    /// <summary>Copies the phone's State into the view. Never sends a control.</summary>
    internal void ApplyState(PhoneState s)
    {
        _applying = true;
        try
        {
            var lenses = s.Lenses ?? [];
            if (!lenses.SequenceEqual(_lenses)) _lenses = lenses;
            if (!Held("lens")) _lens = _lenses.FirstOrDefault(l => l.Id == s.ActiveLens);
            var formats = s.Formats ?? [];
            if (!formats.SequenceEqual(_formats)) _formats = formats;
            _activeFormat = s.ActiveFormat;
            RebuildFormats();

            _hasZoom = s.Zoom is not null;
            if (!Held("zoom") && s.Zoom is { } z) _zoom = z;

            _hasFocus = s.Focus is not null;
            if (s.Focus is { } fo)
            {
                if (!Held("focusMode") && fo.Mode is { } fm) _focusMode = fm;
                if (!Held("focus") && fo.Position is { } fp) _focusPos = fp;
            }

            _hasExposure = s.Exposure is not null;
            if (s.Exposure is { } ex)
            {
                if (!Held("exposureMode") && ex.Mode is { } em) _exposureMode = em;
                if (!Held("bias") && ex.Bias is { } eb) _bias = eb;
                if (!Held("exposureManual"))
                {
                    if (ex.Iso is { } iso) _iso = iso;
                    if (ex.ShutterUs is { } sh) _shutterUs = sh;
                }
                _minBias = ex.MinBias ?? -8; _maxBias = ex.MaxBias ?? 8;
                _minIso = ex.MinIso ?? 50; _maxIso = ex.MaxIso ?? 3200;
                _minShutter = ex.MinShutterUs ?? 20; _maxShutter = ex.MaxShutterUs ?? 33333;
            }

            _hasWb = s.WhiteBalance is not null;
            if (s.WhiteBalance is { } wb)
            {
                if (!Held("wbMode") && wb.Mode is { } wm) _wbMode = wm;
                if (!Held("kelvin") && wb.Kelvin is { } k) _kelvin = k;
            }

            _hasStabilization = s.Stabilization is not null;
            if (!Held("stabilization") && s.Stabilization is { } stab) _stabilization = stab;
            _hasTorch = s.Torch?.Available == true;
            if (!Held("torch") && s.Torch is { } t)
            {
                if (t.On is { } on) _torch = on;
                if (t.Level is { } lv) _torchLevel = lv;
            }
            _hasMirror = s.Mirror is not null;
            if (!Held("mirror") && s.Mirror is { } mi) _mirror = mi;
            _hasOrientation = s.Orientation is not null;
            if (!Held("orientation") && s.Orientation is { } or) _orientation = or;
            _hasBitrate = s.BitrateMbps is not null;
            if (!Held("bitrate") && s.BitrateMbps is { } br) _bitrate = br;
            _hasBlur = s.Effect is not null;
            if (!Held("blur") && s.Effect?.Blur is { } bl) _blur = bl;
            _hasRecording = s.Recording is not null;
            if (!Held("record") && s.Recording is { } rec)
            {
                if (rec.On is { } ro) _recording = ro;
                if (rec.Codec is { } rc) _recordCodec = rc;
                _recordSeconds = rec.Seconds ?? 0;
            }
            _hasVoiceProcessing = s.VoiceProcessing is not null;
            if (!Held("voiceProcessing") && s.VoiceProcessing is { } vp) _voiceProcessing = vp;
            if (!Held("screenDim") && s.ScreenDim is { } sd) _screenDim = sd;

            OnPropertyChanged(string.Empty);
        }
        finally { _applying = false; }
    }

    bool Held(string key) => _touched.TryGetValue(key, out var at) && PcClock.NowUs - at < HoldUserUs;

    /// <summary>True when the change came from the user (not from applying a State or a binding refresh).</summary>
    bool User(string key)
    {
        if (_applying) return false;
        _touched[key] = PcClock.NowUs;
        return true;
    }

    // ------------------------------------------------------------ camera

    IReadOnlyList<LensInfo> _lenses = [];
    LensInfo? _lens;
    public IReadOnlyList<LensInfo> Lenses => _lenses;
    public bool HasLenses => _lenses.Count > 0 && IsConnected;
    public LensInfo? SelectedLens
    {
        get => _lens;
        set
        {
            if (value is null || value == _lens) return;
            _lens = value;
            OnPropertyChanged(nameof(ZoomMin)); OnPropertyChanged(nameof(ZoomMax));
            if (User("lens")) _c.SendControl(new { cmd = "lens", id = value.Id });
        }
    }

    FormatInfo? _activeFormat;

    /// <summary>The user's pick when the phone offers it; otherwise what the phone runs (or the nearest offered format), so the combo is never blank.
    /// Display only: it is never stored as the pick.</summary>
    FormatInfo Shown(FormatInfo preferred)
    {
        if (_shownFormats.Count == 0 || _shownFormats.Contains(preferred)) return preferred;
        if (_activeFormat is { } a && _shownFormats.Contains(a)) return a;
        return _shownFormats.OrderBy(f => Math.Abs((long)f.W * f.H - (long)preferred.W * preferred.H)).ThenBy(f => Math.Abs(f.Fps - preferred.Fps)).First();
    }

    IReadOnlyList<FormatInfo> _formats = [];
    /// <summary>What the phone offers, plus the format it is running when that one is not on the list (a phone can run a format it does
    /// not offer; the combo must be able to show it, or it goes blank or shows a different one).</summary>
    public IReadOnlyList<FormatInfo> Formats => _shownFormats;
    IReadOnlyList<FormatInfo> _shownFormats = [];
    void RebuildFormats()
    {
        var list = _formats.ToList();
        if (_activeFormat is { } a && list.Count > 0 && !list.Contains(a))
            list = [.. list.Append(a).OrderBy(f => (long)f.W * f.H).ThenBy(f => f.Fps)];
        if (!list.SequenceEqual(_shownFormats)) _shownFormats = list;
    }
    // A State key the phone never sends means "not supported" (PROTOCOL.md section 9): the control is hidden, not just disabled.
    // Disabled-while-disconnected (HasX) is a separate matter and keeps the last known layout.
    public bool ShowLens => _lenses.Count > 0;
    public bool ShowFormats => _formats.Count > 0;
    public bool ShowZoom => _hasZoom;
    public bool ShowOrientation => _hasOrientation;
    public bool ShowMirror => _hasMirror;
    public bool ShowStabilization => _hasStabilization;
    public bool ShowFocus => _hasFocus;
    public bool ShowExposure => _hasExposure;
    public bool ShowWhiteBalance => _hasWb;
    public bool ShowTorch => _hasTorch;
    public bool ShowBlur => _hasBlur;
    public bool ShowBitrate => _hasBitrate;
    public bool ShowRecording => _hasRecording;
    public bool ShowVoiceProcessing => _hasVoiceProcessing;
    public bool ShowCameraCard => ShowLens || ShowFormats || ShowZoom || ShowOrientation || ShowMirror || ShowStabilization;
    public bool ShowLightCard => ShowTorch || ShowBlur;
    public bool HasFormats => _formats.Count > 0 && IsConnected;
    /// <summary>The preview format (default 1920×1080 @ 30; a camera app's demand wins while it streams). Shows the user's
    /// pick, never the phone's reported format, so a State can't round-trip into a saved pick.</summary>
    public FormatInfo? SelectedFormat
    {
        get => Shown(_c.PreferredFormat);
        set { if (value is not null && !_applying) _c.PreferredFormat = value; }
    }

    bool _hasZoom;
    double _zoom = 1;
    public bool HasZoom => _hasZoom && IsConnected;
    public double ZoomMin => _lens is { MinZoom: > 0 } l ? l.MinZoom : 1;
    public double ZoomMax => _lens is { MaxZoom: > 0 } l ? Math.Max(l.MaxZoom, ZoomMin + 0.1) : 10;
    public double Zoom
    {
        get => _zoom;
        set { if (Set(ref _zoom, value) && User("zoom")) _c.SendControlThrottled("zoom", new { cmd = "zoom", factor = Math.Round(value, 2) }); }
    }

    bool _hasOrientation;
    string _orientation = "auto";
    public bool HasOrientation => _hasOrientation && IsConnected;
    public string Orientation
    {
        get => _orientation;
        set { if (value is not null && Set(ref _orientation, value) && User("orientation")) _c.SendControl(new { cmd = "orientation", mode = value }); }
    }

    bool _hasMirror, _mirror;
    public bool HasMirror => _hasMirror && IsConnected;
    public bool Mirror
    {
        get => _mirror;
        set { if (Set(ref _mirror, value) && User("mirror")) _c.SendControl(new { cmd = "mirror", on = value }); }
    }

    bool _hasStabilization, _stabilization;
    public bool HasStabilization => _hasStabilization && IsConnected;
    public bool Stabilization
    {
        get => _stabilization;
        set { if (Set(ref _stabilization, value) && User("stabilization")) _c.SendControl(new { cmd = "stabilization", on = value }); }
    }

    // ------------------------------------------------------------ focus

    bool _hasFocus;
    string _focusMode = "auto";
    double _focusPos = 0.5;
    public bool HasFocus => _hasFocus && IsConnected;
    public bool IsFocusManual => _focusMode == "manual";
    public string FocusMode
    {
        get => _focusMode;
        set
        {
            if (value is null || !Set(ref _focusMode, value)) return;
            OnPropertyChanged(nameof(IsFocusManual));
            if (User("focusMode"))
                _c.SendControl(value == "manual" ? new { cmd = "focus", mode = value, position = (double?)Math.Round(_focusPos, 3) } : new { cmd = "focus", mode = value, position = (double?)null });
        }
    }
    public double FocusPosition
    {
        get => _focusPos;
        set
        {
            if (!Set(ref _focusPos, value) || !User("focus")) return;
            if (_focusMode != "manual") { _focusMode = "manual"; _touched["focusMode"] = PcClock.NowUs; OnPropertyChanged(nameof(FocusMode)); OnPropertyChanged(nameof(IsFocusManual)); }
            _c.SendControlThrottled("focus", new { cmd = "focus", mode = "manual", position = Math.Round(value, 3) });
        }
    }

    // ------------------------------------------------------------ exposure

    bool _hasExposure;
    string _exposureMode = "auto";
    double _bias, _iso = 125, _shutterUs = 8333;
    double _minBias = -8, _maxBias = 8, _minIso = 50, _maxIso = 3200, _minShutter = 20, _maxShutter = 33333;
    public bool HasExposure => _hasExposure && IsConnected;
    public bool IsExposureManual => _exposureMode == "manual";
    public bool IsExposureAuto => _exposureMode == "auto";
    /// <summary>EV bias works whenever the phone meters by itself (auto, or point = auto at a spot); it is moot in manual and locked.</summary>
    public bool IsBiasEnabled => _exposureMode is not ("manual" or "locked");
    public string ExposureMode
    {
        get => _exposureMode;
        set
        {
            if (value is null || !Set(ref _exposureMode, value)) return;
            OnPropertyChanged(nameof(IsExposureManual)); OnPropertyChanged(nameof(IsExposureAuto)); OnPropertyChanged(nameof(IsBiasEnabled));
            if (!User("exposureMode")) return;
            if (value == "manual") _c.SendControl(new { cmd = "exposure", mode = value, iso = Math.Round(_iso), shutterUs = Math.Round(_shutterUs) });
            else _c.SendControl(new { cmd = "exposure", mode = value });
        }
    }
    public double MinBias => _minBias;
    public double MaxBias => _maxBias;
    public double Bias
    {
        get => _bias;
        set { if (Set(ref _bias, value) && User("bias")) _c.SendControlThrottled("bias", new { cmd = "exposure", bias = Math.Round(value, 2) }); }
    }
    public double MinIso => _minIso;
    public double MaxIso => _maxIso;
    public double Iso
    {
        get => _iso;
        set { if (Set(ref _iso, value) && User("exposureManual")) SendManualExposure(); }
    }
    /// <summary>Shutter on a log10 scale so the slider is usable from 1/50000 s to 1/30 s.</summary>
    public double ShutterLogMin => Math.Log10(Math.Max(1, _minShutter));
    public double ShutterLogMax => Math.Log10(Math.Max(2, _maxShutter));
    public double ShutterLog
    {
        get => Math.Log10(Math.Max(1, _shutterUs));
        set
        {
            var us = Math.Round(Math.Pow(10, value));
            if (us == _shutterUs) return;
            _shutterUs = us;
            OnPropertyChanged(); OnPropertyChanged(nameof(ShutterText));
            if (User("exposureManual")) SendManualExposure();
        }
    }
    public string ShutterText => _shutterUs >= 1_000_000 ? $"{_shutterUs / 1e6:0.#} s" : $"1/{Math.Round(1_000_000 / Math.Max(1, _shutterUs))} s";

    void SendManualExposure()
    {
        if (_exposureMode != "manual")
        {
            _exposureMode = "manual"; _touched["exposureMode"] = PcClock.NowUs;
            OnPropertyChanged(nameof(ExposureMode)); OnPropertyChanged(nameof(IsExposureManual)); OnPropertyChanged(nameof(IsExposureAuto)); OnPropertyChanged(nameof(IsBiasEnabled));
        }
        _c.SendControlThrottled("exposureManual", new { cmd = "exposure", mode = "manual", iso = Math.Round(_iso), shutterUs = Math.Round(_shutterUs) });
    }

    // ------------------------------------------------------------ white balance

    bool _hasWb;
    string _wbMode = "auto";
    double _kelvin = 5200;
    public bool HasWhiteBalance => _hasWb && IsConnected;
    public bool IsWhiteBalanceManual => _wbMode == "manual";
    public string WhiteBalanceMode
    {
        get => _wbMode;
        set
        {
            if (value is null || !Set(ref _wbMode, value)) return;
            OnPropertyChanged(nameof(IsWhiteBalanceManual));
            if (!User("wbMode")) return;
            if (value == "manual") _c.SendControl(new { cmd = "whiteBalance", mode = value, kelvin = Math.Round(_kelvin) });
            else _c.SendControl(new { cmd = "whiteBalance", mode = value });
        }
    }
    public double Kelvin
    {
        get => _kelvin;
        set
        {
            if (!Set(ref _kelvin, value) || !User("kelvin")) return;
            if (_wbMode != "manual") { _wbMode = "manual"; _touched["wbMode"] = PcClock.NowUs; OnPropertyChanged(nameof(WhiteBalanceMode)); OnPropertyChanged(nameof(IsWhiteBalanceManual)); }
            _c.SendControlThrottled("kelvin", new { cmd = "whiteBalance", mode = "manual", kelvin = Math.Round(value) });
        }
    }

    // ------------------------------------------------------------ light, effects, stream

    bool _hasTorch, _torch;
    double _torchLevel = 1;
    public bool HasTorch => _hasTorch && IsConnected;
    public bool Torch
    {
        get => _torch;
        set { if (Set(ref _torch, value) && User("torch")) _c.SendControl(new { cmd = "torch", on = value, level = Math.Round(_torchLevel, 2) }); }
    }
    public double TorchLevel
    {
        get => _torchLevel;
        set { if (Set(ref _torchLevel, value) && User("torch") && _torch) _c.SendControlThrottled("torch", new { cmd = "torch", on = true, level = Math.Round(value, 2) }); }
    }

    bool _hasBlur;
    double _blur;
    public bool HasBlur => _hasBlur && IsConnected;
    public double Blur
    {
        get => _blur;
        set { if (Set(ref _blur, value) && User("blur")) _c.SendControlThrottled("blur", new { cmd = "effect", blur = Math.Round(value, 2) }); }
    }

    bool _hasBitrate;
    double _bitrate;
    public bool HasBitrate => _hasBitrate && IsConnected;
    public double Bitrate
    {
        get => _bitrate;
        set
        {
            var v = Math.Round(value);
            if (!Set(ref _bitrate, v)) return;
            OnPropertyChanged(nameof(BitrateText));
            if (User("bitrate")) _c.SendControlThrottled("bitrate", new { cmd = "bitrate", mbps = v });
        }
    }
    public string BitrateText => _bitrate <= 0 ? "automatic" : $"{_bitrate:0} Mbit/s";

    // ------------------------------------------------------------ recording and phone

    bool _hasRecording, _recording;
    string _recordCodec = "hevc";
    double _recordSeconds;
    public bool HasRecording => _hasRecording && IsConnected;
    public bool Recording
    {
        get => _recording;
        set { if (Set(ref _recording, value) && User("record")) _c.SendControl(new { cmd = "record", on = value, codec = _recordCodec }); }
    }
    public string RecordCodec
    {
        get => _recordCodec;
        set { if (value is not null && Set(ref _recordCodec, value)) User("record"); }
    }
    public string RecordingText => _recording ? $"Recording on the phone: {TimeSpan.FromSeconds(_recordSeconds):mm\\:ss}" : "Records to the phone's Photos while streaming";

    bool _hasVoiceProcessing, _voiceProcessing;
    public bool HasVoiceProcessing => _hasVoiceProcessing && IsConnected;
    public bool VoiceProcessing
    {
        get => _voiceProcessing;
        set { if (Set(ref _voiceProcessing, value) && User("voiceProcessing")) _c.SendControl(new { cmd = "voiceProcessing", on = value }); }
    }

    bool _screenDim = true;
    public bool ScreenDim
    {
        get => _screenDim;
        set { if (Set(ref _screenDim, value) && User("screenDim")) _c.SendControl(new { cmd = "screenDim", on = value }); }
    }

    // ------------------------------------------------------------ mic

    IReadOnlyList<AudioChoice> _devices = [];
    public IReadOnlyList<AudioChoice> AudioDevices => _devices;
    public AudioChoice? SelectedAudio
    {
        get => _devices.FirstOrDefault(d => d.Id == _c.AudioDeviceId) ?? _devices.FirstOrDefault();
        set { if (value is not null && !_applying) { _c.AudioDeviceId = value.Id; Refresh(); } }
    }
    public bool UseMic
    {
        get => _c.UseMic;
        set { if (!_applying) { _c.UseMic = value; Refresh(); } }
    }
    public string MicNote => !_c.UseMic ? "Mic off"
        : _c.AudioDeviceName is { } n ? $"Playing into \"{n}\": pick \"CABLE Output\" as the microphone in your apps"
        : "Install VB-CABLE to use the phone mic (no \"CABLE Input\" output found)";

    void RefreshDevices()
    {
        IReadOnlyList<AudioDevice> devs;
        try { devs = _listDevices(); }
        catch (Exception e) { Log.Error("listing audio devices", e); devs = []; }
        var list = new List<AudioChoice> { new(null, $"Auto: \"{RendererAudioSink.RecommendedDevice}\" (recommended)") };
        list.AddRange(devs.Select(d => new AudioChoice(d.Id, d.Name)));
        _devices = list;
        OnPropertyChanged(nameof(AudioDevices));
        OnPropertyChanged(nameof(SelectedAudio));
    }

    // ------------------------------------------------------------ camera name

    string _cameraName;
    bool _cameraNameDirty;
    public string CameraName
    {
        get => _cameraName;
        set { if (Set(ref _cameraName, value ?? "")) _cameraNameDirty = !_applying; }
    }
}
