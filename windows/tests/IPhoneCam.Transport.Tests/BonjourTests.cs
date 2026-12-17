using System.Net;
using System.Runtime.InteropServices;

namespace IPhoneCam.Transport.Tests;

public class BonjourTests
{
    [Fact]
    public async Task Browse_starts_and_cancels_cleanly()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try { await foreach (var _ in new BonjourBrowser().BrowseAsync(cts.Token)) { } }
        catch (InvalidOperationException) { /* Windows without the DNS-SD API */ }
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), "browse did not stop on cancel");
    }

    [Fact]
    public async Task Browse_restarts_the_native_request_and_still_cancels_cleanly()
    {
        var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var b = new BonjourBrowser { BrowseRestart = TimeSpan.FromMilliseconds(250), Log = log.Enqueue };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try { await foreach (var _ in b.BrowseAsync(cts.Token)) { } }
        catch (InvalidOperationException) { return; /* Windows without the DNS-SD API */ }
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(6), "browse did not stop on cancel");
        Assert.True(log.Count(l => l.StartsWith("DnsServiceBrowse")) >= 3, "native browse was not restarted");
    }

    /// <summary>
    /// Registers a service on this machine through the same Windows API and finds it again. Needs a working mDNS stack,
    /// so it only runs with IPHONECAM_TEST_MDNS=1.
    /// </summary>
    [Fact]
    public async Task Registered_service_is_found_with_txt_id_name_and_port()
    {
        if (Environment.GetEnvironmentVariable("IPHONECAM_TEST_MDNS") != "1") return;
        var id = Guid.NewGuid().ToString("N")[..16];
        var host = Environment.MachineName + ".local";
        var ip4 = Marshal.AllocHGlobal(4);
        Marshal.Copy(IPAddress.Loopback.GetAddressBytes(), 0, ip4, 4);
        var keys = new[] { "id", "name", "v" }.Select(Marshal.StringToHGlobalUni).ToArray();
        var vals = new[] { id, "Test iPhone", "1" }.Select(Marshal.StringToHGlobalUni).ToArray();
        var inst = Native.DnsServiceConstructInstance($"Test-{id}._iphonecam._tcp.local", host, ip4, IntPtr.Zero, 41890, 0, 0, 3, keys, vals);
        var req = new RegisterRequest { Version = 1, Instance = inst, Callback = Marshal.GetFunctionPointerForDelegate(Cb) };
        var cancel = Marshal.AllocHGlobal(IntPtr.Size);
        Marshal.WriteIntPtr(cancel, IntPtr.Zero);
        Assert.Equal(9506u, Native.DnsServiceRegister(ref req, cancel));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        DiscoveredPhone? found = null;
        await foreach (var p in new BonjourBrowser().BrowseAsync(cts.Token))
            if (p.PhoneId == id) { found = p; break; }
        Assert.NotNull(found);
        Assert.Equal("Test iPhone", found!.Name);
        Assert.Equal(41890, found.EndPoint.Port);
        Native.DnsServiceDeRegister(ref req, IntPtr.Zero);
    }

    static readonly RegisterCallback Cb = (_, _, _) => { };
    delegate void RegisterCallback(uint status, IntPtr context, IntPtr instance);

    [StructLayout(LayoutKind.Sequential)]
    struct RegisterRequest { public uint Version, InterfaceIndex; public IntPtr Instance, Callback, Context, Credentials; public int Unicast; }

    static class Native
    {
        [DllImport("dnsapi.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr DnsServiceConstructInstance(string name, string host, IntPtr ip4, IntPtr ip6, ushort port, ushort priority, ushort weight, uint count, IntPtr[] keys, IntPtr[] values);
        [DllImport("dnsapi.dll")] public static extern uint DnsServiceRegister(ref RegisterRequest req, IntPtr cancel);
        [DllImport("dnsapi.dll")] public static extern uint DnsServiceDeRegister(ref RegisterRequest req, IntPtr cancel);
    }
}
