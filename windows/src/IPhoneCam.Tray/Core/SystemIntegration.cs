using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Win32;

namespace IPhoneCam.Tray;

/// <summary>Start at login: HKCU Run value "WebcamLink" (<see cref="Product.Id"/>) = "&lt;exe&gt;" --minimized.
/// The installer's "start when I sign in" task writes the same value.</summary>
public static class Autostart
{
    internal static string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run"; // tests point it elsewhere

    public static string Command => $"\"{Environment.ProcessPath}\" --minimized";

    public static bool IsEnabled
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue(Product.Id) is string s && s.Length > 0;
        }
    }

    public static void Set(bool on)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) k.SetValue(Product.Id, Command);
        else k.DeleteValue(Product.Id, throwOnMissingValue: false);
        k.DeleteValue(Product.LegacyId, throwOnMissingValue: false); // the value pre-rename builds wrote
        Log.Info($"start at login {(on ? "on" : "off")}");
    }

    /// <summary>Pre-rename builds wrote the "IPhoneCam" value: keep start-at-login on, under the new value, for this exe.</summary>
    public static void MigrateLegacy()
    {
        bool legacy;
        using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) legacy = k?.GetValue(Product.LegacyId) is not null;
        if (legacy) Set(on: true);
    }
}

/// <summary>
/// Dev convenience: runs the WSL usbmux forwarder (scripts/wsl-usbmux-forward.py, 127.0.0.1:27016) while Apple's
/// USB service (27015) is absent. Keeps the Process and stops it by that handle, never by name.
/// </summary>
public sealed class WslBridge : IDisposable
{
    public const string Script = "/mnt/d/Projects/iphone-cam/scripts/wsl-usbmux-forward.py";
    readonly object _lock = new();
    Process? _process;

    public bool Running { get { lock (_lock) return _process is { HasExited: false }; } }

    /// <summary>Starts the forwarder unless it already runs or a usbmux service already listens. Blocks up to ~0.6 s.</summary>
    public void Start()
    {
        lock (_lock)
        {
            if (_process is { HasExited: false }) return;
            if (PortOpen(27015)) { Log.Info("WSL bridge not started: Apple's USB service is on 27015"); return; }
            if (PortOpen(27016)) { Log.Info("WSL bridge not started: something already listens on 27016"); return; }
            var psi = new ProcessStartInfo("wsl.exe")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var a in new[] { "-e", "python3", Script }) psi.ArgumentList.Add(a);
            try
            {
                var p = Process.Start(psi)!;
                p.OutputDataReceived += (_, e) => { if (e.Data is { Length: > 0 } d) Log.Info("wsl-usbmux: " + d); };
                p.ErrorDataReceived += (_, e) => { if (e.Data is { Length: > 0 } d) Log.Warn("wsl-usbmux: " + d); };
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                _process = p;
                Log.Info($"WSL bridge started (pid {p.Id})");
            }
            catch (Exception e) { Log.Error("WSL bridge start", e); }
        }
    }

    public void Stop()
    {
        Process? p;
        lock (_lock) { p = _process; _process = null; }
        if (p is null) return;
        try
        {
            if (!p.HasExited) p.Kill(entireProcessTree: true);
            p.WaitForExit(2000);
            Log.Info($"WSL bridge stopped (pid {p.Id})");
        }
        catch (Exception e) { Log.Error("WSL bridge stop", e); }
        p.Dispose();
    }

    static bool PortOpen(int port)
    {
        using var c = new TcpClient();
        try { return c.ConnectAsync(IPAddress.Loopback, port).Wait(300) && c.Connected; }
        catch (AggregateException) { return false; }
    }

    public void Dispose() => Stop();
}
