using System.Net;

namespace IPhoneCam.Transport.Tests;

public class AdbTests
{
    [Fact]
    public void ParseDevices_reads_states_and_ignores_noise()
    {
        var d = AdbClient.ParseDevices("* daemon not running; starting now\r\nList of devices attached\r\nAAA\tdevice product:p model:Pixel_8 transport_id:1\r\nBBB\tunauthorized usb:1-2 transport_id:2\r\nCCC\toffline\r\n\r\n");
        Assert.Equal(["AAA", "BBB", "CCC"], d.Select(x => x.Serial));
        Assert.True(d[0].Authorized);
        Assert.True(d[1].Unauthorized);
        Assert.Contains("Pixel_8", d[0].Description);
    }

    [Fact]
    public async Task Forward_list_with_windows_line_endings_is_understood()
    {
        using var adb = new FakeAdb();
        File.WriteAllText(Path.Combine(adb.Dir, "forwards.txt"), "SER1 tcp:5555 tcp:41890\r\nSER2 tcp:6666 tcp:9999\r\n");
        var l = await new AdbClient(adb.Exe).ListForwardsAsync(41890, CancellationToken.None);
        Assert.Equal([5555], l["SER1"]);
        Assert.Empty(l["SER2"]);
    }

    [Fact]
    public void Locate_prefers_the_bundled_adb()
    {
        using var f = new FakeAdb();
        Directory.CreateDirectory(Path.Combine(f.Dir, "adb"));
        File.WriteAllText(Path.Combine(f.Dir, "adb", "adb.exe"), "x");
        Assert.Equal(Path.Combine(f.Dir, "adb", "adb.exe"), AdbClient.Locate(f.Dir));
    }

    [Fact]
    public async Task Authorized_android_becomes_a_usb_adb_route_and_forwards_are_removed_on_exit()
    {
        using var adb = new FakeAdb();
        await using var phone = new FakePhone(name: "Pixel");
        adb.PortFor("SER1", phone.Port);
        adb.Devices("SER1 device product:p model:Pixel_8 transport_id:1");
        var routes = new AdbRoutes(new AdbClient(adb.Exe));
        var sel = new RouteSelector([], (BonjourBrowser?)null) { Adb = routes, PollInterval = TimeSpan.FromMilliseconds(200) };
        using var cts = new CancellationTokenSource();
        await using var e = sel.WatchAsync(phone.PhoneId, cts.Token).GetAsyncEnumerator(cts.Token);
        var first = e.MoveNextAsync().AsTask();
        Assert.Same(first, await Task.WhenAny(first, Task.Delay(8000)));
        Assert.True(await first);
        Assert.Equal("usb-adb", e.Current.Kind);
        Assert.Equal(phone.PhoneId, e.Current.PhoneId);

        // the route really reaches the phone: full session over it
        var store = new MemoryPairingStore("pc", Protocol.Identity.Create());
        await using (var s = await PhoneSession.ConnectAsync(await e.Current.Open(cts.Token), store, (_, _, _) => Task.FromResult(true), e.Current.Kind, cts.Token, phone.PhoneId))
        {
            Assert.Equal("Pixel", s.PhoneName);
            var next = e.MoveNextAsync().AsTask(); // keeps the watch polling while the session is up
            await Task.Delay(1200); // ~6 polls: no new forwards, no re-probes that hit "busy"
            Assert.Single(adb.Calls, c => c.Contains("forward tcp:0 tcp:41890")); // one forward, not one per poll
            Assert.True(phone.IsConnected, "polls must not disturb the live session");
            Assert.False(next.IsCompleted, "route must not change");
            cts.Cancel();
            try { await next; } catch (OperationCanceledException) { }
        }
        try { while (await e.MoveNextAsync()) { } } catch (OperationCanceledException) { }
        Assert.Contains(adb.Calls, c => c.Contains($"-s SER1 forward --remove tcp:{phone.Port}"));
    }

    [Fact]
    public async Task Unauthorized_device_is_reported_with_a_hint_and_gets_no_route()
    {
        using var adb = new FakeAdb();
        adb.Devices("SER2 unauthorized usb:1-2 transport_id:2");
        var routes = new AdbRoutes(new AdbClient(adb.Exe));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var changed = new TaskCompletionSource();
        routes.StatesChanged += () => changed.TrySetResult();
        var r = await routes.PollAsync(cts.Token);
        Assert.Empty(r);
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("Allow USB debugging on the phone", Assert.Single(routes.States).Hint);
        Assert.DoesNotContain(adb.Calls, c => c.Contains("forward tcp:0"));
    }

    [Fact]
    public async Task Only_device_and_unauthorized_states_are_listed_and_the_adb_servers_own_address_is_ignored()
    {
        using var adb = new FakeAdb();
        adb.Devices("127.0.0.1:5037 offline", "SER9 offline", "SER8 no permissions (user in plugdev group)", "SER7 recovery", "SER6 unauthorized usb:1-2");
        var routes = new AdbRoutes(new AdbClient(adb.Exe));
        Assert.Empty(await routes.PollAsync(CancellationToken.None));
        Assert.Equal(["SER6"], routes.States.Select(x => x.Device.Serial));
        adb.Devices("127.0.0.1:5037 device");
        await routes.PollAsync(CancellationToken.None);
        Assert.Empty(routes.States);
        Assert.DoesNotContain(adb.Calls, c => c.Contains("-s 127.0.0.1:5037"));
    }

    [Fact]
    public async Task Authorized_device_without_the_app_says_so_and_is_not_a_route()
    {
        using var adb = new FakeAdb();
        // forwarded port with nobody listening: adb accepts, our probe fails
        using var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); l.Start();
        int dead = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
        adb.PortFor("SER3", dead);
        adb.Devices("SER3 device product:p model:Moto transport_id:3");
        var routes = new AdbRoutes(new AdbClient(adb.Exe));
        Assert.Empty(await routes.PollAsync(CancellationToken.None));
        Assert.Equal("Open Webcam Link on the phone", Assert.Single(routes.States).Hint);
    }

    [Fact]
    public async Task Expected_phone_id_picks_the_matching_android_only()
    {
        using var adb = new FakeAdb();
        await using var a = new FakePhone(name: "A");
        await using var b = new FakePhone(name: "B");
        adb.PortFor("SA", a.Port); adb.PortFor("SB", b.Port);
        adb.Devices("SA device model:A", "SB device model:B");
        var routes = new AdbRoutes(new AdbClient(adb.Exe));
        var sel = new RouteSelector([], (BonjourBrowser?)null) { Adb = routes, PollInterval = TimeSpan.FromMilliseconds(200) };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var e = sel.WatchAsync(b.PhoneId, cts.Token).GetAsyncEnumerator(cts.Token);
        Assert.True(await e.MoveNextAsync());
        Assert.Equal(b.PhoneId, e.Current.PhoneId);
        cts.Cancel();
    }

    [Fact]
    public async Task Usb_adb_beats_wifi()
    {
        using var adb = new FakeAdb();
        await using var phone = new FakePhone();
        adb.PortFor("SER1", phone.Port);
        adb.Devices("SER1 device");
        async IAsyncEnumerable<DiscoveredPhone> Wifi([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                yield return new DiscoveredPhone(phone.PhoneId, "w", new IPEndPoint(IPAddress.Loopback, phone.Port));
                try { await Task.Delay(100, ct); } catch (OperationCanceledException) { yield break; }
            }
        }
        var sel = new RouteSelector([], Wifi) { Adb = new AdbRoutes(new AdbClient(adb.Exe)), PollInterval = TimeSpan.FromMilliseconds(200) };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var e = sel.WatchAsync(phone.PhoneId, cts.Token).GetAsyncEnumerator(cts.Token);
        Assert.True(await e.MoveNextAsync());
        // first poll may already see adb (route usb-adb) or wifi for one tick; USB must win within a few polls
        for (int i = 0; i < 5 && e.Current.Kind != "usb-adb"; i++) Assert.True(await e.MoveNextAsync());
        Assert.Equal("usb-adb", e.Current.Kind);
        cts.Cancel();
    }
}

public class AppleMuxTests
{
    [Fact]
    public async Task Store_app_is_launched_once_when_the_daemon_is_down_and_becomes_reachable()
    {
        bool up = false; int launches = 0;
        var m = new AppleMux { IsListening = () => up, StoreAppInstalled = () => true, ItunesServiceInstalled = () => false, AppleDevicePresent = () => true,
            LaunchStoreApp = () => { launches++; Task.Delay(700).ContinueWith(_ => up = true); } };
        Assert.True(await m.EnsureRunningAsync(TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.Equal(1, launches);
        Assert.True(await m.EnsureRunningAsync(TimeSpan.FromSeconds(1), CancellationToken.None));
        Assert.Equal(1, launches); // already up: no second launch
    }

    [Fact]
    public async Task Store_app_is_not_launched_when_no_apple_device_is_plugged_in()
    {
        int launches = 0;
        var m = new AppleMux { IsListening = () => false, StoreAppInstalled = () => true, AppleDevicePresent = () => false, LaunchStoreApp = () => launches++ };
        Assert.False(await m.EnsureRunningAsync(TimeSpan.FromSeconds(1), CancellationToken.None));
        Assert.Equal(0, launches);
    }

    [Fact]
    public void Real_device_probe_and_registry_checks_do_not_throw()
    {
        var s = new AppleMux().Check(); // touches cfgmgr32-free parts only: listening + registry
        _ = new AppleMux().AppleDevicePresent();
        Assert.NotNull(s);
    }

    [Fact]
    public async Task Nothing_is_launched_without_the_store_app_and_the_hint_names_the_fix()
    {
        int launches = 0;
        var m = new AppleMux { IsListening = () => false, StoreAppInstalled = () => false, ItunesServiceInstalled = () => false, LaunchStoreApp = () => launches++ };
        Assert.False(await m.EnsureRunningAsync(TimeSpan.FromSeconds(1), CancellationToken.None));
        Assert.Equal(0, launches);
        Assert.Contains("Apple Devices", m.Check().Hint);
        Assert.Contains("services.msc", new AppleMux { IsListening = () => false, StoreAppInstalled = () => false, ItunesServiceInstalled = () => true }.Check().Hint);
        Assert.Null(new AppleMux { IsListening = () => true, StoreAppInstalled = () => true, ItunesServiceInstalled = () => false }.Check().Hint);
    }

    [Fact]
    public async Task Real_apple_service_port_is_the_one_the_client_defaults_to()
    {
        // Same protocol on the same port for iTunes and the Store app: the standard client reaches both. Prove the client
        // speaks it by listing devices on a fake daemon bound to an arbitrary port.
        await using var mux = new FakeUsbmuxd();
        mux.SetDevices(new FakeUsbmuxd.Device(1, "SER"));
        var list = await new UsbmuxClient(mux.EndPoint).ListDevicesAsync(CancellationToken.None);
        Assert.Equal(27015, UsbmuxClient.AppleService.Port);
        Assert.Single(list);
    }
}
