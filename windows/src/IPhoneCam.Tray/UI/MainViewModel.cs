using System.Collections.ObjectModel;
using System.Net;
using System.Net.Http;
using System.Windows.Input;
using IPhoneCam.Media;
using IPhoneCam.Transport;

namespace IPhoneCam.Tray.UI;

public enum TrayDot { Grey, Yellow, Green, Red }

public sealed class DiscoveredViewModel(DiscoveredItem item, Action<DiscoveredItem> pair)
{
    public DiscoveredItem Item { get; } = item;
    public string Name => Item.Name;
    public string Detail => Item.Hint is { } h ? $"{PhoneConnection.KindText(Item.Kind)}: {h}"
        : $"{string.Join(" and ", new[] { Item.Kind }.Concat(Item.AlsoKinds ?? []).Select(PhoneConnection.KindText))}, not paired";
    /// <summary>False while the phone still needs something done on its side (see <see cref="Detail"/>).</summary>
    public bool CanPair => Item.Hint is null;
    public ICommand PairCommand { get; } = new RelayCommand(() => { if (item.Hint is null) pair(item); });
}

public sealed class MainViewModel : ObservableObject
{
    readonly ConnectionManager _m;
    readonly Discovery _discovery;
    readonly WslBridge _wsl;
    readonly Action<Action> _post;

    public MainViewModel(ConnectionManager manager, Discovery discovery, WslBridge wsl, Action<Action> post)
    {
        _m = manager; _discovery = discovery; _wsl = wsl; _post = post;
        Banner = manager.VirtualCameraInstalled ? null : $"Virtual camera not installed: run the {Product.Name} installer again, or scripts\\register-source.ps1 (preview and mic still work)";
        _m.ConnectionsChanged += () => _post(Sync);
        _discovery.Changed += () => _post(SyncDiscovered);
        Sync();
    }

    public ObservableCollection<PhoneViewModel> Phones { get; } = [];
    public ObservableCollection<DiscoveredViewModel> Discovered { get; } = [];
    public string? Banner { get; }
    public bool HasPhones => Phones.Count > 0;
    public bool HasDiscovered => Discovered.Count > 0;

    PhoneViewModel? _selected;
    public PhoneViewModel? SelectedPhone
    {
        get => _selected;
        set { if (Set(ref _selected, value)) OnPropertyChanged(nameof(HasSelection)); }
    }
    public bool HasSelection => _selected is not null;

    // ------------------------------------------------------------ updates (read only: never downloads)

    public string VersionText => $"Version {UpdateCheck.Current}";
    string? _updateText, _updateUrl;
    /// <summary>Result of the last check; null = nothing to say (the quiet startup check found no update).</summary>
    public string? UpdateText { get => _updateText; private set => Set(ref _updateText, value); }
    /// <summary>Release page of a newer version, or null.</summary>
    public string? UpdateUrl
    {
        get => _updateUrl;
        private set { if (Set(ref _updateUrl, value)) OnPropertyChanged(nameof(HasUpdate)); }
    }
    public bool HasUpdate => _updateUrl is not null;
    public ICommand CheckUpdatesCommand => new RelayCommand(() => _ = CheckUpdatesAsync(userAsked: true));
    public ICommand OpenUpdateCommand => new RelayCommand(() =>
    {
        if (_updateUrl is { } url) System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
    });

    /// <summary>Startup check (quiet: only a newer version shows) or the button (always answers, in a short note).</summary>
    internal async Task CheckUpdatesAsync(bool userAsked, HttpMessageHandler? handler = null)
    {
        if (userAsked) UpdateText = "Checking for updates…";
        var latest = await UpdateCheck.LatestAsync(handler);
        bool newer = latest is not null && latest.Version > UpdateCheck.Current;
        UpdateUrl = newer ? latest!.Url : null;
        UpdateText = newer ? $"Version {latest!.Version} is available"
            : !userAsked ? null
            : latest is null ? "Couldn't check for updates right now"
            : $"You have the latest version ({UpdateCheck.Current})";
    }

    public bool StartAtLogin
    {
        get { try { return Autostart.IsEnabled; } catch { return false; } }
        set
        {
            try { Autostart.Set(value); } catch (Exception e) { Log.Error("autostart", e); }
            OnPropertyChanged();
        }
    }

    public bool WslBridgeOn
    {
        get => _m.Settings.Data.WslBridge;
        set
        {
            if (_m.Settings.Data.WslBridge == value) return;
            _m.Settings.Data.WslBridge = value;
            _m.Settings.Save();
            OnPropertyChanged();
            Task.Run(() => { if (value) _wsl.Start(); else _wsl.Stop(); });
        }
    }

    public TrayDot Dot
    {
        get
        {
            var all = _m.Connections;
            if (all.Any(c => c.CameraLive)) return TrayDot.Green;
            if (all.Any(c => c.Status == LinkStatus.Error || c.DecoderError is not null)) return TrayDot.Red;
            if (all.Any(c => c.IsConnected)) return TrayDot.Yellow;
            return TrayDot.Grey;
        }
    }

    /// <summary>"ip" or "ip:port". Returns an error text, or null when the phone was added.</summary>
    public string? AddByIp(string text)
    {
        text = text.Trim();
        if (!IPEndPoint.TryParse(text, out var ep)) return "Type an IP address like 192.168.1.20 (port optional, default 41890).";
        if (ep.Port == 0) ep.Port = RouteSelector.PhonePort;
        var c = _m.AddManual(ep, $"Phone at {ep.Address}");
        SelectedPhone = Phones.FirstOrDefault(p => p.Connection == c);
        return null;
    }

    void Pair(DiscoveredItem item)
    {
        var c = _m.AddDiscovered(item);
        SelectedPhone = Phones.FirstOrDefault(p => p.Connection == c);
        SyncDiscovered();
    }

    void Sync()
    {
        var conns = _m.Connections;
        foreach (var vm in Phones.Where(p => !conns.Contains(p.Connection)).ToList()) Phones.Remove(vm);
        foreach (var c in conns.Where(c => Phones.All(p => p.Connection != c)))
            Phones.Add(new PhoneViewModel(c, _post, ListDevices, conn => _m.CameraName(conn.Settings), _m.RenameCamera, _m.ForgetAsync,
                () => _m.Settings.Data.FilterCollapsed, v => { _m.Settings.Data.FilterCollapsed = v; _m.Settings.Save(); }, _m.Luts));
        if (SelectedPhone is null || !Phones.Contains(SelectedPhone)) SelectedPhone = Phones.FirstOrDefault();
        OnPropertyChanged(nameof(HasPhones));
        SyncDiscovered();
    }

    void SyncDiscovered()
    {
        var conns = _m.Connections;
        bool usbInUse = conns.Any(c => c.RouteKind?.StartsWith("usb", StringComparison.Ordinal) == true || (c.PhoneId is null && c.IsRunning));
        var wanted = _discovery.Items
            .Where(i => i.PhoneId is null ? !usbInUse : conns.All(c => c.PhoneId != i.PhoneId))
            .ToList();
        foreach (var d in Discovered.Where(d => wanted.All(w => w.Key != d.Item.Key)).ToList()) Discovered.Remove(d);
        foreach (var w in wanted.Where(w => Discovered.All(d => d.Item.Key != w.Key))) Discovered.Add(new DiscoveredViewModel(w, Pair));
        OnPropertyChanged(nameof(HasDiscovered));
    }

    /// <summary>Once a second from the UI timer: tray dot and discovered list stay current.</summary>
    public void Tick()
    {
        OnPropertyChanged(nameof(Dot));
        SyncDiscovered();
    }

    static IReadOnlyList<AudioDevice> ListDevices() => AudioRenderer.RenderDevices();
}
