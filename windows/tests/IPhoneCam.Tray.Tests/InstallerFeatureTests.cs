using System.Net;
using System.Net.Http;
using IPhoneCam.Transport;
using IPhoneCam.Tray.UI;

namespace IPhoneCam.Tray.Tests;

/// <summary>Standalone-app features: update check, one instance per data folder, camera names.</summary>
public class InstallerFeatureTests
{
    sealed class Reply(HttpStatusCode code, string body = "") : HttpMessageHandler
    {
        public Uri? Asked;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body) });
        }
    }

    sealed class Offline : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new HttpRequestException("no network");
    }

    static MainViewModel Vm()
    {
        var m = new ConnectionManager(new SettingsStore(ReviewFixTests.TempDir()), new MemoryPairingStore(), new NoCameras(),
            _ => ReviewFixTests.Never, _ => null, _ => null, (_, _, _) => Task.FromResult(true));
        return new MainViewModel(m, new Discovery([]), new WslBridge(), a => a());
    }

    [Fact]
    public async Task Newer_release_is_offered_with_its_page_and_nothing_is_downloaded()
    {
        var h = new Reply(HttpStatusCode.OK, """{"tag_name":"v99.1.0","html_url":"https://github.com/o/r/releases/tag/v99.1.0","assets":[]}""");
        var vm = Vm();
        await vm.CheckUpdatesAsync(userAsked: false, h);
        Assert.Equal($"https://api.github.com/repos/{Product.UpdateRepo}/releases/latest", h.Asked?.ToString());
        Assert.True(vm.HasUpdate);
        Assert.Equal("https://github.com/o/r/releases/tag/v99.1.0", vm.UpdateUrl);
        Assert.Contains("99.1.0", vm.UpdateText);
    }

    [Fact]
    public async Task Private_repo_or_offline_fails_quietly()
    {
        var vm = Vm();
        await vm.CheckUpdatesAsync(userAsked: false, new Reply(HttpStatusCode.NotFound, """{"message":"Not Found"}"""));
        Assert.False(vm.HasUpdate);
        Assert.Null(vm.UpdateText); // the startup check says nothing

        await vm.CheckUpdatesAsync(userAsked: true, new Offline());
        Assert.False(vm.HasUpdate);
        Assert.Contains("Couldn't check", vm.UpdateText); // a click gets a short note, never a dialog
    }

    [Fact]
    public async Task Same_or_older_release_is_not_an_update()
    {
        var vm = Vm();
        await vm.CheckUpdatesAsync(userAsked: true, new Reply(HttpStatusCode.OK, $$"""{"tag_name":"v{{UpdateCheck.Current}}","html_url":"x"}"""));
        Assert.False(vm.HasUpdate);
        Assert.Contains("latest", vm.UpdateText);
        Assert.Equal(new Version(1, 2, 3), UpdateCheck.ParseVersion("v1.2.3-beta.1"));
        Assert.Null(UpdateCheck.ParseVersion("nightly"));
    }

    [Fact]
    public void Each_data_folder_has_its_own_instance_and_the_default_keeps_the_installer_name()
    {
        Assert.Equal(@"Local\IPhoneCam.Tray", App.InstanceName(App.DefaultDataDir));
        Assert.Equal(@"Local\IPhoneCam.Tray", App.InstanceName(App.DefaultDataDir.ToUpperInvariant() + "\\"));
        var a = App.InstanceName(@"C:\scratch\a");
        Assert.StartsWith(@"Local\IPhoneCam.Tray.", a);
        Assert.Equal(a, App.InstanceName(@"c:\SCRATCH\a\"));
        Assert.NotEqual(a, App.InstanceName(@"C:\scratch\b"));
    }

    [Fact]
    public void Camera_names_are_unique_by_slot_and_a_rename_cannot_duplicate_another_phone()
    {
        Assert.Equal(["Webcam Link", "Webcam Link 2", "Webcam Link 3", "Webcam Link 4"], Enumerable.Range(0, 4).Select(Product.DefaultCameraName));
        var store = new SettingsStore(ReviewFixTests.TempDir());
        store.Phone("a").Slot = 0;
        store.Phone("b").Slot = 1;
        store.Phone("b").CameraName = "Desk";
        var m = new ConnectionManager(store, new MemoryPairingStore(), new NoCameras(), _ => ReviewFixTests.Never, _ => null, _ => null,
            (_, _, _) => Task.FromResult(true));
        Assert.Equal("desk 1", m.UniqueCameraName("a", "desk")); // b has it: made unique with a's slot number
        Assert.Equal("Desk", m.UniqueCameraName("b", "Desk"));   // its own name
        Assert.Equal("Lab", m.UniqueCameraName("a", "Lab"));
    }

    [Fact]
    public void Pre_rename_data_is_copied_once_and_the_old_folder_is_left_alone()
    {
        var root = ReviewFixTests.TempDir();
        string oldDir = Path.Combine(root, "IPhoneCam"), newDir = Path.Combine(root, "WebcamLink");
        Directory.CreateDirectory(Path.Combine(oldDir, "logs"));
        Directory.CreateDirectory(Path.Combine(oldDir, "phonesim"));
        File.WriteAllText(Path.Combine(oldDir, "settings.json"), "{}");
        File.WriteAllText(Path.Combine(oldDir, "pairs.json"), "[]");
        File.WriteAllText(Path.Combine(oldDir, "logs", "tray.log"), "x");
        File.WriteAllText(Path.Combine(oldDir, "phonesim", "pairs.json"), "dev");

        Assert.True(SettingsStore.CopyLegacyData(oldDir, newDir));
        Assert.True(File.Exists(Path.Combine(newDir, "settings.json")));
        Assert.True(File.Exists(Path.Combine(newDir, "pairs.json")));
        Assert.True(File.Exists(Path.Combine(newDir, "logs", "tray.log")));
        Assert.False(Directory.Exists(Path.Combine(newDir, "phonesim"))); // the simulator's data is not the app's
        Assert.True(File.Exists(Path.Combine(oldDir, "settings.json")));   // old folder untouched

        File.WriteAllText(Path.Combine(newDir, "settings.json"), "{\"new\":1}");
        Assert.False(SettingsStore.CopyLegacyData(oldDir, newDir));        // never again once the new folder exists
        Assert.Equal("{\"new\":1}", File.ReadAllText(Path.Combine(newDir, "settings.json")));
        Assert.False(SettingsStore.CopyLegacyData(Path.Combine(root, "none"), Path.Combine(root, "x")));
    }

    [Fact]
    public void Pre_rename_start_at_login_moves_to_the_new_run_value()
    {
        var saved = Autostart.RunKey;
        var key = $@"Software\IPhoneCamTests\Run-{Guid.NewGuid():N}";
        Autostart.RunKey = key; // never the real Run key
        try
        {
            using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(key)) k.SetValue(Product.LegacyId, "\"old.exe\"");
            Autostart.MigrateLegacy();
            using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(key)!)
            {
                Assert.Null(k.GetValue(Product.LegacyId));
                Assert.Equal(Autostart.Command, k.GetValue(Product.Id));
            }
            Autostart.Set(false);
            Assert.False(Autostart.IsEnabled);
            Autostart.MigrateLegacy(); // nothing legacy left: stays off
            Assert.False(Autostart.IsEnabled);
        }
        finally
        {
            Autostart.RunKey = saved;
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(@"Software\IPhoneCamTests", throwOnMissingSubKey: false);
        }
    }
}
