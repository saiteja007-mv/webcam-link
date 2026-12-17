using System.Diagnostics;
using IPhoneCam.Transport;
using IPhoneCam.Tray.UI;

namespace IPhoneCam.Tray.Tests;

public class ViewModelTests
{
    static readonly HashSet<string?> LoopCommands = ["demand", "mic", "format", "keyframe"];

    static PhoneViewModel Vm(PhoneConnection c) =>
        new(c, a => a(), () => [], conn => "iPhone Cam", (_, _) => { }, _ => Task.CompletedTask);

    static object FullState(double zoom, double kelvin, bool torch) => new
    {
        lenses = new[] { new { id = "wide", name = "1x", minZoom = 1.0, maxZoom = 10.0 }, new { id = "tele", name = "5x", minZoom = 1.0, maxZoom = 5.0 } },
        activeLens = "wide",
        formats = new[] { new { w = 1920, h = 1080, fps = 30 } },
        activeFormat = new { w = 1920, h = 1080, fps = 30 },
        zoom,
        focus = new { mode = "auto", position = 0.4 },
        exposure = new { mode = "auto", bias = 0.0, iso = 100.0, shutterUs = 8000.0, minIso = 50.0, maxIso = 3200.0, minShutterUs = 20.0, maxShutterUs = 33333.0, minBias = -8.0, maxBias = 8.0 },
        whiteBalance = new { mode = "auto", kelvin },
        stabilization = false,
        torch = new { on = torch, available = true, level = 1.0 },
        mirror = false,
        orientation = "landscape",
        bitrateMbps = 0,
        effect = new { blur = 0.0 },
        voiceProcessing = false,
    };

    [Fact]
    public async Task State_updates_do_not_echo_controls()
    {
        await using var phone = new FakePhone();
        phone.StateProvider = null;
        var sink = new FakeFrameSink();
        await using var c = T.Connect(phone, sink);
        var vm = Vm(c);
        await T.Until(() => c.IsConnected, what: "connected");

        for (int i = 0; i < 5; i++)
        {
            await phone.SetStateAsync(FullState(1 + i, 4000 + 100 * i, i % 2 == 0));
            await Task.Delay(60);
        }
        await T.Until(() => Math.Abs(vm.Zoom - 5) < 1e-9 && vm.Kelvin == 4400, what: "view shows the last State");
        Assert.True(vm.HasZoom && vm.HasTorch && vm.HasWhiteBalance, "capabilities enabled from State");
        Assert.Equal("wide", vm.SelectedLens?.Id);
        await Task.Delay(300);

        var sent = phone.Commands.Select(T.Cmd).Where(x => !LoopCommands.Contains(x)).ToList();
        Assert.Empty(sent);
    }

    [Fact]
    public async Task Controls_are_disabled_until_the_phone_reports_them()
    {
        await using var phone = new FakePhone();
        await using var c = T.Connect(phone, new FakeFrameSink());
        var vm = Vm(c);
        await T.Until(() => c.IsConnected, what: "connected");
        await phone.SetStateAsync(new { zoom = 1.0 });
        await T.Until(() => vm.HasZoom, what: "zoom enabled");
        Assert.False(vm.HasTorch);
        Assert.False(vm.HasFocus);
        Assert.False(vm.HasRecording);
    }

    [Fact]
    public async Task Slider_drag_sends_at_most_10_per_second()
    {
        await using var phone = new FakePhone();
        await using var c = T.Connect(phone, new FakeFrameSink());
        var vm = Vm(c);
        await T.Until(() => c.IsConnected, what: "connected");
        await phone.SetStateAsync(FullState(1, 5000, false));
        await T.Until(() => vm.HasWhiteBalance, what: "state");

        var sw = Stopwatch.StartNew();
        double k = 3000;
        while (sw.ElapsedMilliseconds < 1000) { vm.Kelvin = k += 7; await Task.Delay(4); }
        await Task.Delay(300);

        var wb = phone.Commands.Where(e => T.Cmd(e) == "whiteBalance").ToList();
        Assert.InRange(wb.Count, 2, 12);
        Assert.Equal(Math.Round(k), wb[^1].GetProperty("kelvin").GetDouble());
        Assert.Equal("manual", wb[^1].GetProperty("mode").GetString());
    }
}

public class SettingsTests
{
    static string TempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "iphonecam-tray-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    [Fact]
    public void Corrupt_settings_fall_back_to_defaults_and_keep_the_bad_copy()
    {
        var dir = TempDir();
        File.WriteAllText(Path.Combine(dir, "settings.json"), "{ this is not json");
        var s = new SettingsStore(dir);
        Assert.Empty(s.Data.Phones);
        Assert.False(s.Data.WslBridge);
        Assert.Equal("{ this is not json", File.ReadAllText(Path.Combine(dir, "settings.json.bad")));

        s.Data.WslBridge = true;
        s.Save();
        Assert.True(new SettingsStore(dir).Data.WslBridge);
    }

    [Fact]
    public void Slots_are_stable_across_restarts()
    {
        var dir = TempDir();
        var a = new SettingsStore(dir);
        Assert.Equal(0, a.AssignSlot("phone-a"));
        Assert.Equal(1, a.AssignSlot("phone-b"));
        Assert.Equal(0, a.AssignSlot("phone-a"));

        var b = new SettingsStore(dir); // restart
        Assert.Equal(1, b.AssignSlot("phone-b"));
        Assert.Equal(0, b.AssignSlot("phone-a"));
        Assert.Equal(2, b.AssignSlot("phone-c"));
        Assert.Equal(3, b.AssignSlot("phone-d"));
        Assert.Equal(-1, b.AssignSlot("phone-e")); // four cameras at most

        b.Remove("phone-a");
        Assert.Equal(0, new SettingsStore(dir).AssignSlot("phone-e"));
        Assert.Equal("Webcam Link", SettingsStore.DefaultCameraName(0));
        Assert.Equal("Webcam Link 2", SettingsStore.DefaultCameraName(1));
    }
}
