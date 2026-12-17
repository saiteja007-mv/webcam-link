using System.Runtime.CompilerServices;
using IPhoneCam.Transport;

namespace IPhoneCam.Tray.Tests;

/// <summary>Several phones at once: a USB cable carries one phone, but the route watch offers it to every phone id.</summary>
public class MultiPhoneTests
{
    static async IAsyncEnumerable<Route> Forever(Route r, [EnumeratorCancellation] CancellationToken ct)
    {
        yield return r;
        try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
    }

    [Fact]
    public async Task WiFi_session_stays_up_when_the_USB_route_on_offer_failed()
    {
        await using var wifiPhone = new FakePhone(name: "Wi-Fi phone");
        await using var cablePhone = new FakePhone(name: "Busy cable phone") { ForceBusy = true }; // serving another PC
        var usb = new Route("usb", "iPhone on the cable", ct => RouteSelector.OpenTcp(cablePhone.EndPoint, ct));
        var settings = new PhoneSettings { Slot = 0, ManualAddress = wifiPhone.EndPoint.ToString() };
        await using var c = new PhoneConnection(null, "x", settings, ct => Forever(usb, ct), new MemoryPairingStore(),
            (_, _, _) => Task.FromResult(true), _ => null, _ => null, null, T.Fast);
        c.Start();

        await T.Until(() => c.IsConnected, 8000, "connected over the typed Wi-Fi address");
        await Task.Delay(3000);
        Assert.True(c.IsConnected);
        Assert.Equal("wifi", c.RouteKind);
        Assert.True(wifiPhone.SessionsStarted <= 2, $"Wi-Fi session restarted {wifiPhone.SessionsStarted} times (flapping to USB)");
    }

    [Fact]
    public async Task A_replugged_cable_gets_a_fresh_try()
    {
        await using var phone = new FakePhone(name: "Replug phone");
        bool plugged = false;
        Route Usb() => new("usb", "iPhone XYZ via Apple USB service", ct => plugged
            ? RouteSelector.OpenTcp(phone.EndPoint, ct) : Task.FromException<Stream>(new IOException("not plugged in")));
        var replug = new TaskCompletionSource();
        async IAsyncEnumerable<Route> Routes([EnumeratorCancellation] CancellationToken ct)
        {
            yield return Usb();          // fails
            await replug.Task.WaitAsync(ct);
            yield return Usb();          // the watch hands out a new route when the cable comes back
            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
        }
        var settings = new PhoneSettings { Slot = 0, ManualAddress = phone.EndPoint.ToString() };
        await using var c = new PhoneConnection(null, "x", settings, Routes, new MemoryPairingStore(),
            (_, _, _) => Task.FromResult(true), _ => null, _ => null, null, T.Fast);
        c.Start();

        await T.Until(() => c.IsConnected && c.RouteKind == "wifi", 8000, "on Wi-Fi after the USB attempt failed");
        plugged = true;
        replug.SetResult();
        await T.Until(() => c.IsConnected && c.RouteKind == "usb", 8000, "on USB once the cable is back");
    }

    [Fact]
    public async Task Second_phone_never_drops_its_WiFi_session_for_the_cable_the_first_phone_uses()
    {
        await using var cablePhone = new FakePhone(name: "Cable phone");
        await using var wifiPhone = new FakePhone(name: "Wi-Fi phone");
        var usb = new Route("usb", "iPhone ABC via Apple USB service", ct => RouteSelector.OpenTcp(cablePhone.EndPoint, ct));
        await using var m = new ConnectionManager(new SettingsStore(ReviewFixTests.TempDir()), new MemoryPairingStore(), new NoCameras(),
            _ => ct => Forever(usb, ct), // like RouteSelector with one cable: offered for every phone id
            _ => null, _ => null, (_, _, _) => Task.FromResult(true), T.Fast);

        var a = m.AddDiscovered(new DiscoveredItem("usb:ABC", "iPhone on USB", "usb", null, usb));
        await T.Until(() => a.IsConnected && a.RouteKind == "usb", 8000, "first phone over USB");
        var b = m.AddManual(wifiPhone.EndPoint, "Phone at 127.0.0.1");
        await T.Until(() => b.IsConnected, 8000, "second phone over Wi-Fi");

        await Task.Delay(3000);
        Assert.True(a.IsConnected && b.IsConnected);
        Assert.Equal(1, cablePhone.SessionsStarted); // the second phone never knocked on the first phone's cable
        Assert.Equal(1, wifiPhone.SessionsStarted);
        Assert.NotEqual(a.Settings.Slot, b.Settings.Slot); // two cameras
    }

    [Fact]
    public async Task Phone_with_no_other_route_waits_instead_of_knocking_on_the_cable_another_phone_uses()
    {
        await using var cablePhone = new FakePhone(name: "Cable phone");
        await using var wifiPhone = new FakePhone(name: "Bonjour phone");
        int opens = 0;
        var usb = new Route("usb", "iPhone ABC via Apple USB service", ct =>
        {
            Interlocked.Increment(ref opens);
            return RouteSelector.OpenTcp(cablePhone.EndPoint, ct);
        });
        await using var m = new ConnectionManager(new SettingsStore(ReviewFixTests.TempDir()), new MemoryPairingStore(), new NoCameras(),
            _ => ct => Forever(usb, ct), _ => null, _ => null, (_, _, _) => Task.FromResult(true), T.Fast);

        var a = m.AddDiscovered(new DiscoveredItem("usb:ABC", "iPhone on USB", "usb", null, usb));
        await T.Until(() => a.IsConnected, 8000, "first phone over USB");
        int before = Volatile.Read(ref opens);
        var wifi = new Route("wifi", "Bonjour", ct => RouteSelector.OpenTcp(wifiPhone.EndPoint, ct));
        var b = m.AddDiscovered(new DiscoveredItem("wifi:" + wifiPhone.PhoneId, "Bonjour phone", "wifi", wifiPhone.PhoneId, wifi));

        await Task.Delay(2500);
        Assert.Equal(before, Volatile.Read(ref opens)); // the second phone never opened the first phone's cable
        Assert.True(a.IsConnected);
        Assert.Contains("another phone", b.StatusText);
    }
}
