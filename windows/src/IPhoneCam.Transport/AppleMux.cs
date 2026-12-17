using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Win32;

namespace IPhoneCam.Transport;

public sealed record AppleMuxStatus(bool Listening, bool ItunesServiceInstalled, bool StoreAppInstalled)
{
    /// <summary>What a person should do next; null when USB to iPhone can work.</summary>
    public string? Hint =>
        Listening ? null :
        StoreAppInstalled ? "Open the Apple Devices app once so its USB service starts" :
        ItunesServiceInstalled ? "Start the \"Apple Mobile Device Service\" (services.msc, needs admin) or open iTunes" :
        "Install Apple Devices from the Microsoft Store (or iTunes from apple.com) to use USB with an iPhone";
}

/// <summary>
/// Apple's usbmux daemon on Windows is <c>AppleMobileDeviceService</c> (iTunes: a real Windows service) or
/// <c>AppleMobileDeviceProcess.exe</c> (Store "Apple Devices": a plain process started on demand by the app). Both listen on
/// 127.0.0.1:27015 and speak the same protocol, so <see cref="UsbmuxClient"/> needs nothing else; this class only finds out
/// whether the daemon is up and, for the Store app, starts it.
/// </summary>
public sealed class AppleMux
{
    public const string StoreAppUserModelId = "AppleInc.AppleDevices_nzyj5cx40ttqa!App";

    public Func<bool> IsListening { get; init; } = () => Listening(UsbmuxClient.AppleService);
    public Func<bool> ItunesServiceInstalled { get; init; } = () => Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Apple Mobile Device Service") is not null;
    public Func<bool> StoreAppInstalled { get; init; } = StoreAppPresent;
    /// <summary>An Apple USB device (VID 05AC) is plugged in right now; the app is never launched without one.</summary>
    public Func<bool> AppleDevicePresent { get; init; } = AppleUsbPresent;
    public Action LaunchStoreApp { get; init; } = () =>
        Process.Start(new ProcessStartInfo("shell:AppsFolder\\" + StoreAppUserModelId) { UseShellExecute = true });

    public AppleMuxStatus Check() => new(IsListening(), ItunesServiceInstalled(), StoreAppInstalled());

    /// <summary>
    /// True when the daemon is (or, after launching the Store app, becomes) reachable within <paramref name="wait"/>.
    /// Launches at most once per call, never touches services, and does nothing for iTunes (starting its service needs admin).
    /// </summary>
    public async Task<bool> EnsureRunningAsync(TimeSpan wait, CancellationToken ct)
    {
        if (IsListening()) return true;
        if (!StoreAppInstalled() || !AppleDevicePresent()) return false;
        try { LaunchStoreApp(); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
        var until = DateTime.UtcNow + wait;
        while (DateTime.UtcNow < until)
        {
            try { await Task.Delay(500, ct); } catch (OperationCanceledException) { return false; }
            if (IsListening()) return true;
        }
        return false;
    }

    static bool Listening(IPEndPoint ep)
    {
        try
        {
            using var c = new TcpClient();
            return c.ConnectAsync(ep).Wait(500) && c.Connected;
        }
        catch { return false; }
    }

    [System.Runtime.InteropServices.DllImport("cfgmgr32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern int CM_Get_Device_ID_List_SizeW(out uint len, string filter, uint flags);
    [System.Runtime.InteropServices.DllImport("cfgmgr32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern int CM_Get_Device_ID_ListW(string filter, char[] buffer, uint len, uint flags);

    static bool AppleUsbPresent()
    {
        const uint EnumeratorPresent = 0x1 | 0x100; // CM_GETIDLIST_FILTER_ENUMERATOR | _PRESENT
        try
        {
            if (CM_Get_Device_ID_List_SizeW(out var len, "USB", EnumeratorPresent) != 0 || len < 2) return false;
            var buf = new char[len];
            if (CM_Get_Device_ID_ListW("USB", buf, len, EnumeratorPresent) != 0) return false;
            return new string(buf).Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Any(id => id.StartsWith(@"USB\VID_05AC&", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    static bool StoreAppPresent()
    {
        // per-user package registry: one key per installed package full name
        using var k = Registry.CurrentUser.OpenSubKey(@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages");
        return k?.GetSubKeyNames().Any(n => n.StartsWith("AppleInc.AppleDevices_", StringComparison.OrdinalIgnoreCase)) == true;
    }
}
