using System.Diagnostics;
using System.Net;
using System.Text;

namespace IPhoneCam.Transport;

/// <summary>One line of <c>adb devices -l</c>. <see cref="State"/> is adb's word: device, unauthorized, offline, ...</summary>
public sealed record AdbDevice(string Serial, string State, string Description)
{
    public bool Authorized => State == "device";
    public bool Unauthorized => State == "unauthorized";
}

/// <summary>An Android phone as the user should see it. <see cref="PhoneId"/> is null until the iPhone Cam app answers on it.</summary>
public sealed record AdbPhoneState(AdbDevice Device, string? PhoneId, string? PhoneName = null)
{
    public string Hint =>
        Device.Unauthorized ? "Allow USB debugging on the phone" :
        !Device.Authorized ? $"Phone is {Device.State}: unplug and replug it" :
        PhoneId is null ? "Open Webcam Link on the phone" : "Ready";

    /// <summary>"Pixel 8" from adb's model:Pixel_8, else the serial.</summary>
    public string DisplayName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(PhoneName)) return PhoneName; // what the phone calls itself, same as its Wi-Fi name
            var m = Device.Description.Split(' ').FirstOrDefault(f => f.StartsWith("model:"));
            return m is { Length: > 6 } ? m[6..].Replace('_', ' ') : Device.Serial;
        }
    }
}

/// <summary>Thin wrapper over the adb command line (the same binary a developer has; nothing is linked in).</summary>
public sealed class AdbClient(string adbPath)
{
    public string Path { get; } = adbPath;
    public TimeSpan CommandTimeout { get; init; } = TimeSpan.FromSeconds(8);

    /// <summary>
    /// Finds adb: <c>adb\adb.exe</c> under <paramref name="bundledDir"/> (the folder of the tray exe), else PATH,
    /// else %LOCALAPPDATA%\Android\Sdk\platform-tools. Null when none exists.
    /// </summary>
    public static string? Locate(string? bundledDir)
    {
        var candidates = new List<string>();
        if (bundledDir is not null) candidates.Add(System.IO.Path.Combine(bundledDir, "adb", "adb.exe"));
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            candidates.Add(System.IO.Path.Combine(dir.Trim().Trim('"'), "adb.exe"));
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        candidates.Add(System.IO.Path.Combine(local, "Android", "Sdk", "platform-tools", "adb.exe"));
        return candidates.FirstOrDefault(c => { try { return File.Exists(c); } catch { return false; } });
    }

    public async Task<IReadOnlyList<AdbDevice>> ListDevicesAsync(CancellationToken ct) =>
        ParseDevices((await RunAsync(["devices", "-l"], ct)).Out);

    /// <summary>Opens a new local port that reaches <paramref name="devicePort"/> on the phone. adb picks the local port.</summary>
    public async Task<int> ForwardAsync(string serial, int devicePort, CancellationToken ct)
    {
        var (code, output) = await RunAsync(["-s", serial, "forward", "tcp:0", $"tcp:{devicePort}"], ct);
        if (code != 0 || !int.TryParse(output.Trim(), out var port) || port <= 0)
            throw new IOException($"adb forward failed ({code}): {output.Trim()}");
        return port;
    }

    /// <summary>Local ports forwarded to <paramref name="devicePort"/>, keyed by serial.</summary>
    public async Task<ILookup<string, int>> ListForwardsAsync(int devicePort, CancellationToken ct)
    {
        var rows = new List<(string, int)>();
        foreach (var line in Lines((await RunAsync(["forward", "--list"], ct)).Out))
        {
            var f = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (f.Length >= 3 && f[1].StartsWith("tcp:") && f[2] == $"tcp:{devicePort}" && int.TryParse(f[1][4..], out var p))
                rows.Add((f[0], p));
        }
        return rows.ToLookup(r => r.Item1, r => r.Item2);
    }

    public Task RemoveForwardAsync(string serial, int port, CancellationToken ct) =>
        RunAsync(["-s", serial, "forward", "--remove", $"tcp:{port}"], ct);

    /// <summary>Synchronous remove for process exit.</summary>
    public void RemoveForwardNow(string serial, int port)
    {
        try { RemoveForwardAsync(serial, port, CancellationToken.None).Wait(CommandTimeout); } catch { }
    }

    /// <summary>adb on Windows ends lines with \r\n: split on \n and trim, drop empty lines.</summary>
    static IEnumerable<string> Lines(string text) =>
        text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0);

    public static IReadOnlyList<AdbDevice> ParseDevices(string text)
    {
        var list = new List<AdbDevice>();
        foreach (var line in Lines(text))
        {
            // "* daemon not running ..." / "List of devices attached" are noise
            if (line.StartsWith('*') || line.StartsWith("List of devices")) continue;
            var f = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 2) continue;
            list.Add(new AdbDevice(f[0], f[1], string.Join(' ', f.Skip(2))));
        }
        return list;
    }

    async Task<(int Code, string Out)> RunAsync(IEnumerable<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(Path)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new IOException("could not start adb");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CommandTimeout);
        var err = p.StandardError.ReadToEndAsync(cts.Token);
        try
        {
            var output = await p.StandardOutput.ReadToEndAsync(cts.Token);
            await p.WaitForExitAsync(cts.Token);
            await err;
            return (p.ExitCode, output);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch { } // our own adb client process only; the adb server is never touched
            if (ct.IsCancellationRequested) throw;
            throw new TimeoutException("adb did not answer in time");
        }
    }
}

/// <summary>
/// Android over USB: for each authorized device keeps one <c>adb forward tcp:0 tcp:41890</c>, probes the phone's
/// HelloPhone through it, and offers the forward as a "usb-adb" route. Opt-in on <see cref="RouteSelector.Adb"/>.
/// </summary>
public sealed class AdbRoutes
{
    public const string Kind = "usb-adb";
    readonly AdbClient _adb;
    readonly Dictionary<string, int> _forwards = []; // serial -> local port we created
    readonly Dictionary<string, PhoneProbe?> _probed = []; // "serial:port" -> what the phone said (cache while the app answers)
    readonly object _lock = new();
    readonly SemaphoreSlim _poll = new(1, 1);
    int _watchers;

    public AdbRoutes(AdbClient adb)
    {
        _adb = adb;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => RemoveAllNow();
    }

    /// <summary>Null when adb cannot be found, so callers can skip Android silently.</summary>
    public static AdbRoutes? Locate(string? bundledDir) => AdbClient.Locate(bundledDir) is { } p ? new AdbRoutes(new AdbClient(p)) : null;

    public TimeSpan ProbeTimeout { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Latest result of <see cref="PollAsync"/>, for the UI.</summary>
    public IReadOnlyList<AdbPhoneState> States { get; private set; } = [];
    public event Action? StatesChanged;

    /// <summary>Lists devices and returns the routes of phones whose app answers. Never throws for adb trouble.</summary>
    public async Task<IReadOnlyList<Route>> PollAsync(CancellationToken ct)
    {
        await _poll.WaitAsync(ct); // the route watch and the Add list share one instance: one poll at a time
        try { return await PollCoreAsync(ct); }
        finally { _poll.Release(); }
    }

    async Task<IReadOnlyList<Route>> PollCoreAsync(CancellationToken ct)
    {
        IReadOnlyList<AdbDevice> devices;
        try { devices = await _adb.ListDevicesAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e) when (e is IOException or TimeoutException or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            Publish([]);
            return [];
        }

        // Only phones a person can act on: ready, or waiting for "Allow USB debugging". Offline/recovery/no-permissions entries and
        // the adb server's own address (a bundled server may list itself as an offline device) are noise.
        devices = [.. devices.Where(d => (d.Authorized || d.Unauthorized) && !IsServerAddress(d.Serial))];

        ILookup<string, int>? live = null;
        var states = new List<AdbPhoneState>();
        var routes = new List<Route>();
        foreach (var d in devices)
        {
            PhoneProbe? id = null;
            if (d.Authorized)
            {
                try
                {
                    live ??= await _adb.ListForwardsAsync(RouteSelector.PhonePort, ct);
                    int port;
                    lock (_lock) _forwards.TryGetValue(d.Serial, out port);
                    if (port == 0 || !live[d.Serial].Contains(port))
                    {
                        port = await _adb.ForwardAsync(d.Serial, RouteSelector.PhonePort, ct);
                        lock (_lock) { _forwards[d.Serial] = port; _probed.Remove($"{d.Serial}:{port}"); }
                    }
                    var key = $"{d.Serial}:{port}";
                    lock (_lock) _probed.TryGetValue(key, out id);
                    if (id is null)
                    {
                        using var pc = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        pc.CancelAfter(ProbeTimeout);
                        try { id = await PhoneSession.ProbeAsync(await RouteSelector.OpenTcp(new IPEndPoint(IPAddress.Loopback, port), pc.Token), pc.Token); }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or OperationCanceledException) { id = null; }
                        lock (_lock) _probed[key] = id;
                    }
                    // ponytail: a known id is kept while the forward lives, so a busy phone (mid-session probe returns null) keeps its route
                    if (id is not null)
                    {
                        var ep = new IPEndPoint(IPAddress.Loopback, port);
                        routes.Add(new Route(Kind, $"Android {d.Serial} via adb", c => RouteSelector.OpenTcp(ep, c))
                        { Key = $"{Kind}:{d.Serial}:{port}", PhoneId = id.Id });
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception e) when (e is IOException or TimeoutException or System.ComponentModel.Win32Exception or OperationCanceledException) { }
            }
            states.Add(new AdbPhoneState(d, id?.Id, id?.Name));
        }
        lock (_lock)
            foreach (var gone in _forwards.Keys.Where(s => devices.All(d => d.Serial != s)).ToList())
                _forwards.Remove(gone); // the device left; adb drops its forwards itself
        Publish(states);
        return routes;
    }

    static bool IsServerAddress(string serial) =>
        serial is "127.0.0.1:5037" or "localhost:5037" or "[::1]:5037"
        || (Environment.GetEnvironmentVariable("ANDROID_ADB_SERVER_PORT") is { Length: > 0 } p && serial is { } x && (x == $"127.0.0.1:{p}" || x == $"localhost:{p}"));

    void Publish(IReadOnlyList<AdbPhoneState> now)
    {
        var changed = now.Count != States.Count || now.Zip(States).Any(z => z.First != z.Second);
        States = now;
        if (changed) StatesChanged?.Invoke();
    }

    /// <summary>Whoever polls registers here; forwards are removed when the last one calls <see cref="WatcherStoppedAsync"/>.</summary>
    public void WatcherStarted() => Interlocked.Increment(ref _watchers);

    public async Task WatcherStoppedAsync()
    {
        if (Interlocked.Decrement(ref _watchers) > 0) return;
        List<(string, int)> mine;
        lock (_lock) { mine = [.. _forwards.Select(kv => (kv.Key, kv.Value))]; _forwards.Clear(); _probed.Clear(); }
        foreach (var (serial, port) in mine)
            try { await _adb.RemoveForwardAsync(serial, port, CancellationToken.None); } catch { }
    }

    void RemoveAllNow()
    {
        List<(string, int)> mine;
        lock (_lock) { mine = [.. _forwards.Select(kv => (kv.Key, kv.Value))]; _forwards.Clear(); }
        foreach (var (serial, port) in mine) _adb.RemoveForwardNow(serial, port);
    }
}
