using IPhoneCam.Transport;
using IPhoneCam.Transport.Tests;

namespace IPhoneCam.Tray.Tests;

/// <summary>Android phones on USB appear in the Add list next to Bonjour/iPhone ones, with a hint when not ready.</summary>
public class DiscoveryAndroidTests
{
    [Fact]
    public async Task Ready_android_is_listed_with_its_phone_id_and_a_usb_adb_route()
    {
        using var adb = new FakeAdb();
        await using var phone = new FakePhone(name: "Pixel");
        adb.PortFor("SER1", phone.Port);
        adb.Devices("SER1 device product:p model:Pixel_8 transport_id:1");
        await using var d = new Discovery([], new AdbRoutes(new AdbClient(adb.Exe)), _ => AsyncEnumerable.Empty<DiscoveredPhone>());
        d.Start();
        await T.Until(() => d.Items.Count == 1, 20000, "android listed");
        var item = d.Items[0];
        Assert.Equal("usb-adb", item.Kind);
        Assert.Equal(phone.PhoneId, item.PhoneId);
        Assert.Equal("Pixel", item.Name); // the phone's own name, not adb's model
        Assert.Null(item.Hint);
    }

    [Fact]
    public async Task Unauthorized_and_app_silent_android_are_listed_with_hints_and_cannot_be_paired()
    {
        using var adb = new FakeAdb();
        using var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); l.Start();
        int dead = ((System.Net.IPEndPoint)l.LocalEndpoint).Port; l.Stop();
        adb.PortFor("SER3", dead);
        adb.Devices("SER2 unauthorized usb:1-2 transport_id:2", "SER3 device model:Moto_G transport_id:3");
        await using var d = new Discovery([], new AdbRoutes(new AdbClient(adb.Exe)), _ => AsyncEnumerable.Empty<DiscoveredPhone>());
        d.Start();
        await T.Until(() => d.Items.Count == 2, 20000, "both listed");
        Assert.Contains(d.Items, i => i.Hint == "Allow USB debugging on the phone");
        Assert.Contains(d.Items, i => i.Hint == "Open Webcam Link on the phone");
        var vm = new IPhoneCam.Tray.UI.DiscoveredViewModel(d.Items[0], _ => { });
        Assert.False(vm.CanPair);
        Assert.Contains(d.Items[0].Hint!, vm.Detail);
    }

    [Fact]
    public async Task Item_updates_when_the_user_allows_debugging()
    {
        using var adb = new FakeAdb();
        await using var phone = new FakePhone();
        adb.PortFor("SER2", phone.Port);
        adb.Devices("SER2 unauthorized usb:1-2");
        await using var d = new Discovery([], new AdbRoutes(new AdbClient(adb.Exe)), _ => AsyncEnumerable.Empty<DiscoveredPhone>());
        d.Start();
        await T.Until(() => d.Items.Count == 1 && d.Items[0].Hint is not null, 20000, "unauthorized listed");
        adb.Devices("SER2 device model:Pixel_8");
        await T.Until(() => d.Items.Count == 1 && d.Items[0].Hint is null && d.Items[0].PhoneId == phone.PhoneId, 20000, "now ready");
    }

    [Fact]
    public async Task Same_phone_over_usb_and_wifi_is_one_entry_named_by_the_phone_with_both_routes()
    {
        using var adb = new FakeAdb();
        await using var phone = new FakePhone(name: "realme 8");
        adb.PortFor("SER1", phone.Port);
        adb.Devices("SER1 device product:p model:RMX3085 transport_id:1");
        async IAsyncEnumerable<DiscoveredPhone> Wifi([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                yield return new DiscoveredPhone(phone.PhoneId, "realme 8", phone.EndPoint);
                try { await Task.Delay(200, ct); } catch (OperationCanceledException) { yield break; }
            }
        }
        await using var d = new Discovery([], new AdbRoutes(new AdbClient(adb.Exe)), Wifi);
        d.Start();
        await T.Until(() => d.Items.Any(i => i.Kind == "usb-adb") && d.Items.Count == 1 && d.Items[0].AlsoKinds?.Contains("wifi") == true, 20000, "merged");
        var item = d.Items[0];
        Assert.Equal("realme 8", item.Name);
        Assert.Equal(phone.PhoneId, item.PhoneId);
        Assert.Contains("USB (Android) and Wi-Fi", new IPhoneCam.Tray.UI.DiscoveredViewModel(item, _ => { }).Detail);
    }

    [Fact]
    public async Task Android_without_wifi_is_named_by_the_phone_not_by_adbs_model()
    {
        using var adb = new FakeAdb();
        await using var phone = new FakePhone(name: "realme 8");
        adb.PortFor("SER1", phone.Port);
        adb.Devices("SER1 device model:RMX3085");
        await using var d = new Discovery([], new AdbRoutes(new AdbClient(adb.Exe)), _ => AsyncEnumerable.Empty<DiscoveredPhone>());
        d.Start();
        await T.Until(() => d.Items.Count == 1, 20000, "listed");
        Assert.Equal("realme 8", d.Items[0].Name);
    }
}
