using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using IPhoneCam.Transport;

// Diagnostics for phone discovery: `browse [sec]` runs BonjourBrowser with full logging, `raw [sec]` sends an
// independent mDNS PTR query for _iphonecam._tcp.local on every interface and prints every answer and its source.
var mode = args.Length > 0 ? args[0] : "both";
int sec = args.Length > 1 ? int.Parse(args[1]) : 15;
if (mode == "usb") { await Usb(); return; }
if (mode == "adb") { await AdbProbe(sec); return; }
if (mode == "sniff") { await Sniff(sec); return; }
if (mode == "two") { await Task.WhenAll(One("A", sec), One("B", sec)); return; }
if (mode == "watch") await Watch(sec, args.Length > 2 ? args[2] : null);
if (mode is "browse" or "both") await Browse(sec);
if (mode is "raw" or "both") await Raw(Math.Min(sec, 8));

static async Task Watch(int sec, string? phoneId)
{
    Console.WriteLine($"== RouteSelector.WatchAsync({phoneId ?? "null"}) with the real BonjourBrowser for {sec}s");
    var t0 = DateTime.UtcNow;
    var sel = new RouteSelector([UsbmuxClient.AppleService], new BonjourBrowser { Log = m => Console.WriteLine($"[{(DateTime.UtcNow - t0).TotalSeconds,5:F1}s] {m}") });
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(sec));
    try { await foreach (var r in sel.WatchAsync(phoneId, cts.Token)) Console.WriteLine($"[{(DateTime.UtcNow - t0).TotalSeconds,5:F1}s] ROUTE {r.Kind}: {r.Description}"); }
    catch (Exception e) { Console.WriteLine("watch failed: " + e); }
    Console.WriteLine("watch done");
}

static async Task Browse(int sec)
{
    Console.WriteLine($"== BonjourBrowser for {sec}s");
    var t0 = DateTime.UtcNow;
    var b = new BonjourBrowser { Log = m => Console.WriteLine($"[{(DateTime.UtcNow - t0).TotalSeconds,5:F1}s] {m}") };
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(sec));
    try { await foreach (var p in b.BrowseAsync(cts.Token)) Console.WriteLine($"[{(DateTime.UtcNow - t0).TotalSeconds,5:F1}s] FOUND {p}"); }
    catch (Exception e) { Console.WriteLine("browse failed: " + e.Message); }
}

static async Task Raw(int sec)
{
    Console.WriteLine($"== raw mDNS PTR query for {sec}s");
    var query = BuildQuery("_iphonecam._tcp.local", 12, unicastResponse: false);
    var queryQu = BuildQuery("_iphonecam._tcp.local", 12, unicastResponse: true);
    var mdns = new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353);
    var ifaces = NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.SupportsMulticast && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .Select(n => (n, ip: n.GetIPProperties().UnicastAddresses.FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork)?.Address))
        .Where(x => x.ip is not null).ToList();
    foreach (var (n, ip) in ifaces) Console.WriteLine($"interface {n.Name} {ip}");
    var tasks = ifaces.Select(x => Task.Run(async () =>
    {
        using var u = new UdpClient(new IPEndPoint(x.ip!, 0));
        u.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, x.ip!.GetAddressBytes());
        u.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
        var end = DateTime.UtcNow.AddSeconds(sec);
        var sendTask = Task.Run(async () => { for (int i = 0; i < 3 && DateTime.UtcNow < end; i++) { await u.SendAsync(i == 1 ? queryQu : query, mdns); await Task.Delay(1500); } });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(sec));
        try
        {
            while (true)
            {
                var r = await u.ReceiveAsync(cts.Token);
                Console.WriteLine($"[{x.n.Name}] reply from {r.RemoteEndPoint}: {Describe(r.Buffer)}");
            }
        }
        catch (OperationCanceledException) { }
        await sendTask;
    })).ToArray();
    await Task.WhenAll(tasks);
    Console.WriteLine("raw done");
}

static byte[] BuildQuery(string name, ushort type, bool unicastResponse)
{
    var m = new List<byte> { 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
    foreach (var l in name.Split('.')) { m.Add((byte)l.Length); m.AddRange(System.Text.Encoding.ASCII.GetBytes(l)); }
    m.Add(0); m.Add((byte)(type >> 8)); m.Add((byte)type); m.Add((byte)(unicastResponse ? 0x80 : 0)); m.Add(1);
    return [.. m];
}

static string Describe(byte[] b)
{
    try
    {
        int an = (b[6] << 8) | b[7], ar = (b[10] << 8) | b[11];
        var text = System.Text.Encoding.ASCII.GetString(b.Select(c => c is >= 32 and < 127 ? c : (byte)'.').ToArray());
        return $"{b.Length} bytes, answers={an} additional={ar}, text: {text[12..Math.Min(text.Length, 200)]}";
    }
    catch { return $"{b.Length} bytes"; }
}

static async Task One(string tag, int sec)
{
    var t0 = DateTime.UtcNow;
    int n = 0;
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(sec));
    try { await foreach (var p in new BonjourBrowser().BrowseAsync(cts.Token)) { n++; if (n <= 2) Console.WriteLine($"[{tag} {(DateTime.UtcNow - t0).TotalSeconds,5:F1}s] {p}"); } }
    catch (Exception e) { Console.WriteLine($"[{tag}] failed {e.Message}"); }
    Console.WriteLine($"[{tag}] total results {n}");
}

// Counts mDNS packets mentioning _iphonecam (queries from Windows, answers/announcements from the phone) while a browse runs.
static async Task Sniff(int sec)
{
    Console.WriteLine($"== sniff 224.0.0.251:5353 for {sec}s while BonjourBrowser runs, restarting it never");
    var t0 = DateTime.UtcNow;
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(sec));
    var browse = Task.Run(async () => { try { await foreach (var _ in new BonjourBrowser().BrowseAsync(cts.Token)) { } } catch { } });
    var local = NetworkInterface.GetAllNetworkInterfaces().First(n => n.Name == "Wi-Fi").GetIPProperties().UnicastAddresses
        .First(a => a.Address.AddressFamily == AddressFamily.InterNetwork).Address;
    using var u = new UdpClient(AddressFamily.InterNetwork);
    u.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
    u.Client.Bind(new IPEndPoint(IPAddress.Any, 5353));
    u.JoinMulticastGroup(IPAddress.Parse("224.0.0.251"), local);
    try
    {
        while (true)
        {
            var r = await u.ReceiveAsync(cts.Token);
            var txt = System.Text.Encoding.ASCII.GetString(r.Buffer);
            if (!txt.Contains("iphonecam")) continue;
            bool response = (r.Buffer[2] & 0x80) != 0;
            Console.WriteLine($"[{(DateTime.UtcNow - t0).TotalSeconds,5:F1}s] {(response ? "RESPONSE" : "QUERY   ")} from {r.RemoteEndPoint} ({r.Buffer.Length} bytes)");
        }
    }
    catch (OperationCanceledException) { }
    await browse;
}

// Real Apple usbmux: daemon status, device list, a HelloPhone probe through the USB tunnel.
static async Task Usb()
{
    var st = new AppleMux().Check();
    Console.WriteLine($"AppleMux: {st} hint={st.Hint} applePresent={new AppleMux().AppleDevicePresent()}");
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var client = new UsbmuxClient(UsbmuxClient.AppleService);
    try
    {
        var devs = await client.ListDevicesAsync(cts.Token);
        foreach (var d in devs) Console.WriteLine($"device {d}");
        foreach (var d in devs.Where(d => d.ConnectionType == "USB"))
        {
            try
            {
                var id = await PhoneSession.ProbePhoneIdAsync(await client.ConnectAsync(d.DeviceId, RouteSelector.PhonePort, cts.Token), cts.Token);
                Console.WriteLine($"probe through usb tunnel: phoneId={id ?? "(null: busy or silent)"}");
            }
            catch (Exception e) { Console.WriteLine($"connect/probe failed: {e.GetType().Name}: {e.Message}"); }
        }
    }
    catch (Exception e) { Console.WriteLine($"usbmux failed: {e.GetType().Name}: {e.Message}"); }
}

static async Task AdbProbe(int sec)
{
    var routes = AdbRoutes.Locate(AppContext.BaseDirectory);
    if (routes is null) { Console.WriteLine("no adb found"); return; }
    Console.WriteLine($"adb: {AdbClient.Locate(AppContext.BaseDirectory)}");
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(sec));
    var sel = new RouteSelector([], (BonjourBrowser?)null) { Adb = routes };
    routes.StatesChanged += () => { foreach (var s in routes.States) Console.WriteLine($"state {s.Device.Serial} {s.Device.State} phoneId={s.PhoneId} -> {s.Hint}"); };
    try { await foreach (var r in sel.WatchAsync(null, cts.Token)) Console.WriteLine($"ROUTE {r.Kind}: {r.Description} id={r.PhoneId}"); }
    catch (Exception e) { Console.WriteLine("failed: " + e); }
    Console.WriteLine("adb watch done (forwards removed)");
}
