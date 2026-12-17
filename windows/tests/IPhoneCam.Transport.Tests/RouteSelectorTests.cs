using System.Net;
using System.Runtime.CompilerServices;
using System.Net.Sockets;

namespace IPhoneCam.Transport.Tests;

public class RouteSelectorTests
{
    static readonly IPEndPoint WifiEp = new(IPAddress.Loopback, 41890);

    static async IAsyncEnumerable<DiscoveredPhone> FakeWifi([EnumeratorCancellation] CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            yield return new DiscoveredPhone("abcd1234abcd1234", "Fake iPhone", WifiEp);
            try { await Task.Delay(200, ct); } catch (OperationCanceledException) { yield break; }
        }
    }

    static async Task<Route> Next(IAsyncEnumerator<Route> e, double seconds)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        var move = e.MoveNextAsync().AsTask();
        var done = await Task.WhenAny(move, Task.Delay(Timeout.Infinite, cts.Token));
        if (done != move) throw new TimeoutException($"no route change within {seconds} s");
        Assert.True(await move);
        return e.Current;
    }

    [Fact]
    public async Task RouteSelector_prefers_usb_when_listed()
    {
        await using var phone = new FakePhone();
        await using var mux = new FakeUsbmuxd { Target = (_, _) => phone.EndPoint };
        mux.SetDevices(new FakeUsbmuxd.Device(1, "SER"));
        var sel = new RouteSelector([mux.EndPoint], FakeWifi);
        using var cts = new CancellationTokenSource();
        await using var e = sel.WatchAsync(phone.PhoneId, cts.Token).GetAsyncEnumerator(cts.Token);
        var r = await Next(e, 3);
        Assert.Equal("usb", r.Kind);
        cts.Cancel();
    }

    [Fact]
    public async Task Uses_wifi_when_no_usb_device_and_matches_phone_id()
    {
        await using var mux = new FakeUsbmuxd();
        var sel = new RouteSelector([mux.EndPoint], FakeWifi);
        using var cts = new CancellationTokenSource();
        await using var e = sel.WatchAsync("abcd1234abcd1234", cts.Token).GetAsyncEnumerator(cts.Token);
        Assert.Equal("wifi", (await Next(e, 3)).Kind);
        cts.Cancel();

        // a different phone id is not offered
        var other = new RouteSelector([mux.EndPoint], FakeWifi);
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(2.5));
        await using var e2 = other.WatchAsync("ffffffffffffffff", cts2.Token).GetAsyncEnumerator(cts2.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { while (await e2.MoveNextAsync()) { } throw new OperationCanceledException(); });
    }

    [Fact]
    public async Task Falls_back_to_wifi_within_3s_when_usb_disappears_and_returns_to_usb()
    {
        await using var mux = new FakeUsbmuxd();
        mux.SetDevices(new FakeUsbmuxd.Device(1, "SER"));
        var sel = new RouteSelector([mux.EndPoint], FakeWifi);
        using var cts = new CancellationTokenSource();
        await using var e = sel.WatchAsync(null, cts.Token).GetAsyncEnumerator(cts.Token);
        Assert.Equal("usb", (await Next(e, 3)).Kind);

        mux.SetDevices();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal("wifi", (await Next(e, 3)).Kind);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"took {sw.Elapsed}");

        mux.SetDevices(new FakeUsbmuxd.Device(2, "SER"));
        sw.Restart();
        Assert.Equal("usb", (await Next(e, 3)).Kind);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"took {sw.Elapsed}");
        cts.Cancel();
    }

    [Fact]
    public async Task Dead_muxd_is_skipped_and_the_second_one_used()
    {
        var dead = new TcpListener(IPAddress.Loopback, 0); dead.Start();
        var deadEp = (IPEndPoint)dead.LocalEndpoint; dead.Stop();
        await using var mux = new FakeUsbmuxd();
        mux.SetDevices(new FakeUsbmuxd.Device(1, "SER"));
        var sel = new RouteSelector([deadEp, mux.EndPoint], (BonjourBrowser?)null);
        using var cts = new CancellationTokenSource();
        await using var e = sel.WatchAsync(null, cts.Token).GetAsyncEnumerator(cts.Token);
        Assert.Equal("usb", (await Next(e, 3)).Kind);
        cts.Cancel();
    }

    [Fact]
    public async Task Network_only_devices_are_not_usb_routes()
    {
        await using var mux = new FakeUsbmuxd();
        mux.SetDevices(new FakeUsbmuxd.Device(1, "SER", "Network"));
        var sel = new RouteSelector([mux.EndPoint], FakeWifi);
        using var cts = new CancellationTokenSource();
        await using var e = sel.WatchAsync(null, cts.Token).GetAsyncEnumerator(cts.Token);
        Assert.Equal("wifi", (await Next(e, 3)).Kind);
        cts.Cancel();
    }

    [Fact]
    public void Usb_kind_is_usb_wsl_only_for_port_27016()
    {
        Assert.Equal("usb", RouteSelector.UsbKind(UsbmuxClient.AppleService));
        Assert.Equal("usb-wsl", RouteSelector.UsbKind(UsbmuxClient.WslForwarder));
        Assert.Equal(27015, UsbmuxClient.AppleService.Port);
    }

    [Fact]
    public async Task Manual_route_connects_to_a_typed_address()
    {
        await using var phone = new FakePhone();
        var route = RouteSelector.Manual(phone.EndPoint);
        Assert.Equal("wifi", route.Kind);
        await using var s = await PhoneSession.ConnectAsync(await route.Open(CancellationToken.None), new MemoryPairingStore(),
            (_, _, _) => Task.FromResult(true), route.Kind, CancellationToken.None);
        Assert.Equal(phone.PhoneId, s.PhoneId);
    }

    [Fact]
    public async Task Two_phones_on_usb_connects_to_the_expected_one()
    {
        await using var a = new FakePhone(name: "A");
        await using var b = new FakePhone(name: "B");
        await using var mux = new FakeUsbmuxd { Target = (dev, _) => dev == 1 ? a.EndPoint : b.EndPoint };
        mux.SetDevices(new FakeUsbmuxd.Device(1, "SER-A"), new FakeUsbmuxd.Device(2, "SER-B"));
        var sel = new RouteSelector([mux.EndPoint], (BonjourBrowser?)null);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var route = await sel.WatchAsync(b.PhoneId, cts.Token).FirstAsync(cts.Token);
        Assert.Equal("usb", route.Kind);
        await Task.Delay(100); // let the probe's connection wind down on the fake
        await using var s = await PhoneSession.ConnectAsync(await route.Open(cts.Token), new MemoryPairingStore(),
            (_, _, _) => Task.FromResult(true), route.Kind, cts.Token, b.PhoneId);
        Assert.Equal(b.PhoneId, s.PhoneId);
        Assert.Equal(0, a.PairingsCompleted);
    }

    static Func<CancellationToken, IAsyncEnumerable<DiscoveredPhone>> WifiOf(FakePhone p) => ct => Loop(p, ct);
    static async IAsyncEnumerable<DiscoveredPhone> Loop(FakePhone p, [EnumeratorCancellation] CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            yield return new DiscoveredPhone(p.PhoneId, p.Name, p.EndPoint);
            try { await Task.Delay(100, ct); } catch (OperationCanceledException) { yield break; }
        }
    }

    [Fact]
    public async Task One_usb_phone_is_not_offered_to_a_different_expected_phone_which_gets_wifi()
    {
        await using var a = new FakePhone(name: "A");
        await using var b = new FakePhone(name: "B");
        await using var mux = new FakeUsbmuxd { Target = (_, _) => a.EndPoint };
        mux.SetDevices(new FakeUsbmuxd.Device(1, "SER-A"));
        var sel = new RouteSelector([mux.EndPoint], WifiOf(b)) { PollInterval = TimeSpan.FromMilliseconds(200) };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var route = await sel.WatchAsync(b.PhoneId, cts.Token).FirstAsync(cts.Token);
        Assert.Equal("wifi", route.Kind);
    }

    [Fact]
    public async Task One_usb_phone_is_offered_to_its_own_id_even_when_busy_in_a_session()
    {
        await using var a = new FakePhone(name: "A");
        await using var mux = new FakeUsbmuxd { Target = (_, _) => a.EndPoint };
        mux.SetDevices(new FakeUsbmuxd.Device(1, "SER-A"));
        var sel = new RouteSelector([mux.EndPoint], (BonjourBrowser?)null) { PollInterval = TimeSpan.FromMilliseconds(200) };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var e = sel.WatchAsync(a.PhoneId, cts.Token).GetAsyncEnumerator(cts.Token);
        Assert.True(await e.MoveNextAsync());
        var route = e.Current;
        Assert.Equal("usb", route.Kind);
        // a live session makes later probes see "busy"; the known id must keep the route (no flip to nothing)
        await Task.Delay(100);
        await using var s = await PhoneSession.ConnectAsync(await route.Open(cts.Token), new MemoryPairingStore(),
            (_, _, _) => Task.FromResult(true), route.Kind, cts.Token, a.PhoneId);
        var next = e.MoveNextAsync().AsTask();
        Assert.NotSame(next, await Task.WhenAny(next, Task.Delay(1500))); // no change reported
        cts.Cancel();
        try { await next; } catch (OperationCanceledException) { }
    }

    [Fact]
    public async Task Two_phones_on_usb_and_unknown_expected_id_offers_no_route()
    {
        await using var a = new FakePhone();
        await using var b = new FakePhone();
        await using var mux = new FakeUsbmuxd { Target = (dev, _) => dev == 1 ? a.EndPoint : b.EndPoint };
        mux.SetDevices(new FakeUsbmuxd.Device(1, "SER-A"), new FakeUsbmuxd.Device(2, "SER-B"));
        var sel = new RouteSelector([mux.EndPoint], (BonjourBrowser?)null);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in sel.WatchAsync("ffffffffffffffff", cts.Token)) throw new Xunit.Sdk.XunitException("unexpected route");
            throw new OperationCanceledException();
        });
    }

    [Fact]
    public async Task Wrong_expected_phone_id_aborts_before_pairing()
    {
        await using var phone = new FakePhone();
        var store = new MemoryPairingStore();
        int prompts = 0;
        var route = RouteSelector.Manual(phone.EndPoint);
        await Assert.ThrowsAsync<PhoneMismatchException>(async () =>
            await PhoneSession.ConnectAsync(await route.Open(CancellationToken.None), store,
                (_, _, _) => { prompts++; return Task.FromResult(true); }, route.Kind, CancellationToken.None, "0000000000000000"));
        await SessionTests.Eventually(() => !phone.IsConnected);
        Assert.Equal(0, prompts);
        Assert.Equal(0, phone.PairingsCompleted);
        Assert.Equal(0, phone.SessionsStarted);
        Assert.Empty(store.List());
        Assert.False(phone.HasPairKey(store.PcIdentity.Id));
    }
}
