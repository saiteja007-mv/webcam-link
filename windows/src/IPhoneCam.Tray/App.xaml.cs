using System.Windows;
using System.Windows.Threading;
using IPhoneCam.Media;
using IPhoneCam.Transport;
using IPhoneCam.Tray.UI;

namespace IPhoneCam.Tray;

public partial class App : Application
{
    /// <summary>Settings, pairings and logs unless --data-dir says otherwise.</summary>
    internal static string DefaultDataDir => LocalAppData(Product.Id);
    static string LocalAppData(string name) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), name);

    /// <summary>One instance per data folder: the mutex name, with ".Show" / ".Quit" for its events. The default folder
    /// keeps the plain name (the installer quits that one); a --data-dir instance (dev, tests) runs beside it.</summary>
    internal static string InstanceName(string dataDir)
    {
        const string name = @"Local\IPhoneCam.Tray";
        var full = Path.GetFullPath(dataDir).TrimEnd('\\');
        if (string.Equals(full, Path.GetFullPath(DefaultDataDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return name;
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(full.ToUpperInvariant()));
        return $"{name}.{Convert.ToHexString(hash, 0, 6)}";
    }

    Mutex? _single;
    EventWaitHandle? _showEvent, _quitEvent;
    SettingsStore? _settings;
    ConnectionManager? _manager;
    Discovery? _discovery;
    WslBridge? _wsl;
    MainViewModel? _vm;
    MainWindow? _window;
    TrayIcon? _tray;
    DispatcherTimer? _timer;
    bool _quitting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // --data-dir <dir>: developer option, keeps settings/pairings/logs out of %LOCALAPPDATA%\WebcamLink
        var customDir = ArgValue(e.Args, "--data-dir");
        var dataDir = customDir ?? DefaultDataDir;
        var instance = InstanceName(dataDir);
        _single = new Mutex(true, instance, out var first);
        if (!first)
        {
            // second launch: bring the running one forward, or with --quit (scripts, setup) make it exit
            var name = instance + (e.Args.Contains("--quit") ? ".Quit" : ".Show");
            try { EventWaitHandle.OpenExisting(name).Set(); } catch { }
            Shutdown();
            return;
        }
        if (e.Args.Contains("--quit")) { Shutdown(); return; } // nothing running to quit

        bool minimized = e.Args.Contains("--minimized");
        Exception? migrateError = null;
        bool migrated = false;
        if (customDir is null) // the real data folder: carry pre-rename data and start-at-login over, once
        {
            try { migrated = SettingsStore.CopyLegacyData(LocalAppData(Product.LegacyId), dataDir); } catch (Exception ex) { migrateError = ex; }
            try { Autostart.MigrateLegacy(); } catch (Exception ex) { migrateError ??= ex; }
        }
        Log.Init(Path.Combine(dataDir, "logs"));
        Log.Info($"start {Environment.ProcessPath} pid {Environment.ProcessId} data {dataDir}");
        if (migrated) Log.Info($"copied settings, pairings and logs from {LocalAppData(Product.LegacyId)}");
        if (migrateError is not null) Log.Error("moving data from the pre-rename folder", migrateError);
        DispatcherUnhandledException += (_, ex) => { Log.Error("UI thread", ex.Exception); ex.Handled = true; };
        AppDomain.CurrentDomain.UnhandledException += (_, ex) => Log.Error("unhandled", ex.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, ex) => { Log.Error("unobserved task", ex.Exception); ex.SetObserved(); };

        _settings = new SettingsStore(dataDir);
        var pairs = new DpapiPairingStore(dataDir);
        IReadOnlyList<System.Net.IPEndPoint> muxds = [UsbmuxClient.AppleService, UsbmuxClient.WslForwarder];
        var adb = AdbRoutes.Locate(AppContext.BaseDirectory);
        var selector = new RouteSelector(muxds, new BonjourBrowser()) { Adb = adb };
        _ = new AppleMux().EnsureRunningAsync(TimeSpan.FromSeconds(20), CancellationToken.None); // starts the Store "Apple Devices" USB daemon when an iPhone is plugged in

        _wsl = new WslBridge();
        if (_settings.Data.WslBridge) Task.Run(_wsl.Start);
        _discovery = new Discovery(muxds, adb);
        _discovery.Start();
        _manager = new ConnectionManager(_settings, pairs, new HostCameraFactory(),
            id => ct => selector.WatchAsync(id, ct),
            FrameChannelSink.TryOpen, RendererAudioSink.Open, PairDialog.AskAsync);
        _manager.StartPaired();

        _vm = new MainViewModel(_manager, _discovery, _wsl, a => Dispatcher.BeginInvoke(a));
        _ = _vm.CheckUpdatesAsync(userAsked: false); // quiet: shows only when a newer release exists
        _window = new MainWindow(_vm);
        _tray = new TrayIcon(_vm, ShowWindow, () => _ = QuitAsync());
        _timer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) =>
        {
            _vm.Tick();
            _tray.Update(_vm.Dot);
        }, Dispatcher);

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, instance + ".Show");
        _quitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, instance + ".Quit");
        var wait = new Thread(() =>
        {
            while (!_quitting)
            {
                int which = WaitHandle.WaitAny([_showEvent, _quitEvent]);
                if (_quitting) break;
                if (which == 0) Dispatcher.BeginInvoke(ShowWindow);
                else Dispatcher.BeginInvoke(() => _ = QuitAsync());
            }
        }) { IsBackground = true, Name = "show-event" };
        wait.Start();

        if (!minimized) ShowWindow();
    }

    static string? ArgValue(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    void ShowWindow()
    {
        if (_window is null || _quitting) return;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    async Task QuitAsync()
    {
        if (_quitting) return;
        _quitting = true;
        Log.Info("quit");
        _timer?.Stop();
        _tray?.Dispose();
        if (_window is not null) { _window.AllowClose = true; _window.Close(); }
        try
        {
            if (_manager is not null) await _manager.DisposeAsync();
            if (_discovery is not null) await _discovery.DisposeAsync();
        }
        catch (Exception e) { Log.Error("shutdown", e); }
        _wsl?.Dispose();
        _settings?.Save();
        _showEvent?.Set();
        Log.Info("exit");
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _wsl?.Dispose(); // also on logoff / session end
        _single?.Dispose();
        base.OnExit(e);
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        _settings?.Save();
        base.OnSessionEnding(e);
    }
}
