using System.Net;
using System.Text;
using IPhoneCam.Protocol;

namespace IPhoneCam.Transport.Tests;

public class UsbmuxTests
{
    [Fact]
    public async Task ListDevices_parses_two_devices()
    {
        await using var mux = new FakeUsbmuxd();
        mux.SetDevices(new FakeUsbmuxd.Device(3, "00008140-AAAA"), new FakeUsbmuxd.Device(7, "00008140-BBBB", "Network"));
        var list = await new UsbmuxClient(mux.EndPoint).ListDevicesAsync(CancellationToken.None);
        Assert.Equal([new UsbDevice(3, "00008140-AAAA", "USB"), new UsbDevice(7, "00008140-BBBB", "Network")], list);
        var req = Assert.Single(mux.Requests);
        Assert.Equal(("ListDevices", "iphonecam", "iphonecam"), (req.Type, req.ClientVersion, req.ProgName));
    }

    [Fact]
    public async Task ListDevices_empty_when_none_attached()
    {
        await using var mux = new FakeUsbmuxd();
        Assert.Empty(await new UsbmuxClient(mux.EndPoint).ListDevicesAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Connect_success_returns_tunnel_stream_that_echoes()
    {
        await using var mux = new FakeUsbmuxd();
        mux.SetDevices(new FakeUsbmuxd.Device(3, "X"));
        await using var tunnel = await new UsbmuxClient(mux.EndPoint).ConnectAsync(3, 41890, CancellationToken.None);
        var msg = Encoding.ASCII.GetBytes("hello over usb");
        await tunnel.WriteAsync(msg);
        var back = new byte[msg.Length];
        await tunnel.ReadExactlyAsync(back);
        Assert.Equal(msg, back);
        var req = mux.Requests.Single(r => r.Type == "Connect");
        Assert.Equal(3, req.DeviceId);
        Assert.Equal(41890, ((req.PortNumber & 0xff) << 8) | (req.PortNumber >> 8));
        Assert.Equal(41635, req.PortNumber); // 0xA3A2 byte-swapped
    }

    [Fact]
    public async Task Connect_failure_result_3_throws_UsbmuxException()
    {
        await using var mux = new FakeUsbmuxd { ConnectResult = 3 };
        mux.SetDevices(new FakeUsbmuxd.Device(3, "X"));
        var ex = await Assert.ThrowsAsync<UsbmuxException>(() => new UsbmuxClient(mux.EndPoint).ConnectAsync(3, 41890, CancellationToken.None));
        Assert.Equal(3, ex.Result);
    }

    [Fact]
    public async Task Connect_to_unknown_device_throws_UsbmuxException_result_2()
    {
        await using var mux = new FakeUsbmuxd();
        var ex = await Assert.ThrowsAsync<UsbmuxException>(() => new UsbmuxClient(mux.EndPoint).ConnectAsync(99, 41890, CancellationToken.None));
        Assert.Equal(2, ex.Result);
    }

    [Fact]
    public async Task Paired_session_runs_through_the_usbmux_tunnel()
    {
        await using var phone = new FakePhone();
        await using var mux = new FakeUsbmuxd { Target = (_, port) => port == 41890 ? phone.EndPoint : null };
        mux.SetDevices(new FakeUsbmuxd.Device(1, "SER"));
        var route = new RouteSelector([mux.EndPoint], (BonjourBrowser?)null);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var r = await route.WatchAsync(null, cts.Token).FirstAsync(cts.Token);
        Assert.Equal("usb", r.Kind);
        await using var s = await PhoneSession.ConnectAsync(await r.Open(cts.Token), new MemoryPairingStore(),
            (_, _, _) => Task.FromResult(true), r.Kind, cts.Token);
        Assert.Equal("usb", s.RouteKind);
        Assert.Equal(MsgType.State, (await s.ReadAllAsync(cts.Token).FirstAsync(cts.Token)).Type);
    }

    [Fact]
    public void Plist_parses_apple_style_xml_with_doctype_and_nested_values()
    {
        const string xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0"><dict><key>a</key><integer>5</integer><key>b</key><array><string>x &amp; y</string><true/><real>1.5</real></array>
            <key>c</key><dict/><key>d</key><data>AQID</data></dict></plist>
            """;
        var d = Assert.IsType<Dictionary<string, object?>>(Plist.Parse(Encoding.UTF8.GetBytes(xml)));
        Assert.Equal(5L, d["a"]);
        var arr = Assert.IsType<List<object?>>(d["b"]);
        Assert.Equal(["x & y", true, 1.5], arr);
        Assert.Empty(Assert.IsType<Dictionary<string, object?>>(d["c"]));
        Assert.Equal(new byte[] { 1, 2, 3 }, (byte[])d["d"]!);
    }
}
