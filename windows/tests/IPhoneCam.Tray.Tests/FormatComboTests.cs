using IPhoneCam.Transport;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using System.Windows;
using IPhoneCam.Tray.UI;

namespace IPhoneCam.Tray.Tests;

/// <summary>The format combo must show a value even when the phone does not offer the default 1080p30 (e.g. an Android phone with only 720p30).</summary>
public class FormatComboTests
{
    [Fact]
    public async Task Combo_selects_the_phones_active_format_when_the_preferred_one_is_not_offered_and_keeps_the_pick_unchanged()
    {
        await using var phone = new FakePhone(name: "realme 8");
        var settings = new PhoneSettings();
        await using var c = T.Connect(phone, new FakeFrameSink(), settings);
        var vm = new PhoneViewModel(c, a => a(), () => [], _ => "x", (_, _) => { }, _ => Task.CompletedTask);
        await T.Until(() => c.IsConnected, what: "connected");
        await phone.SetStateAsync(new
        {
            formats = new[] { new { w = 1280, h = 720, fps = 30 } },
            activeFormat = new { w = 1280, h = 720, fps = 30 },
        });
        await T.Until(() => vm.Formats.Count == 1, what: "formats");
        Assert.Contains(vm.SelectedFormat, vm.Formats); // blank combo = SelectedItem not in ItemsSource
        Assert.Equal(new FormatInfo(1280, 720, 30), vm.SelectedFormat);
        Assert.Null(settings.Format); // showing it does not turn it into the user's pick
    }

    [Fact]
    public async Task Without_an_active_format_the_nearest_offered_one_is_shown()
    {
        await using var phone = new FakePhone();
        await using var c = T.Connect(phone, new FakeFrameSink(), new PhoneSettings());
        var vm = new PhoneViewModel(c, a => a(), () => [], _ => "x", (_, _) => { }, _ => Task.CompletedTask);
        await T.Until(() => c.IsConnected, what: "connected");
        await phone.SetStateAsync(new { formats = new[] { new { w = 1280, h = 720, fps = 30 }, new { w = 3840, h = 2160, fps = 30 } } });
        await T.Until(() => vm.Formats.Count == 2, what: "formats");
        Assert.Equal(new FormatInfo(1280, 720, 30), vm.SelectedFormat); // 1080p30 is nearer to 720p30 than to 4K30
    }

    static ExposureInfo Exp(string mode) => new(mode, 0, 100, 8000, 50, 3200, 20, 33333, -2, 2);
    static FormatInfo F(int h, int fps) => new(h * 16 / 9, h, fps);

    /// <summary>The real bindings of the tray's combo and bias slider, driven with States the way a reconnect does.</summary>
    static async Task WithView(Action<PhoneViewModel> setup, Func<PhoneViewModel, ComboBox, Slider, Task> body)
    {
        await using var phone = new FakePhone();
        await using var c = T.Connect(phone, new FakeFrameSink(), new PhoneSettings());
        await Ui.Run(async () =>
        {
            var vm = new PhoneViewModel(c, a => Dispatcher.CurrentDispatcher.BeginInvoke(a), () => [], _ => "x", (_, _) => { }, _ => Task.CompletedTask);
            var combo = new ComboBox { DataContext = vm };
            combo.SetBinding(ItemsControl.ItemsSourceProperty, new Binding("Formats"));
            combo.SetBinding(System.Windows.Controls.Primitives.Selector.SelectedItemProperty, new Binding("SelectedFormat"));
            var slider = new Slider { DataContext = vm };
            slider.SetBinding(IsEnabledProperty, new Binding("IsBiasEnabled"));
            setup(vm);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            await body(vm, combo, slider);
        });
    }
    static System.Windows.DependencyProperty IsEnabledProperty => UIElement.IsEnabledProperty;

    [Fact]
    public Task Combo_is_never_blank_after_a_reconnect_brings_a_new_State()
    {
        return WithView(vm => vm.ApplyState(new PhoneState { Formats = [F(720, 30), F(1080, 30)], ActiveFormat = F(1080, 30) }), async (vm, combo, _) =>
        {
            Assert.Equal(F(1080, 30), combo.SelectedItem);
            // reconnect: the phone now offers a different list (new instance, new contents)
            vm.ApplyState(new PhoneState { Formats = [F(720, 30), F(1080, 30), F(1080, 60)], ActiveFormat = F(1080, 60) });
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.NotNull(combo.SelectedItem);
            Assert.Equal(F(1080, 30), combo.SelectedItem); // the pick is offered, so the pick
            // and a State with a list that lacks the pick, delivered after the combo already had a selection
            vm.ApplyState(new PhoneState { Formats = [F(720, 30), F(2160, 30)], ActiveFormat = F(720, 30) });
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.NotNull(combo.SelectedItem);
        });
    }

    [Fact]
    public Task Combo_shows_what_the_phone_runs_even_when_that_format_is_not_in_its_offered_list_and_follows_changes()
    {
        // the phone streams 1080p30 but offers only 720p30 and 4K30; the user's pick (default 1080p30) is therefore "not offered"
        return WithView(vm => vm.ApplyState(new PhoneState { Formats = [F(720, 30), F(2160, 30)], ActiveFormat = F(1080, 30) }), async (vm, combo, _) =>
        {
            Assert.Equal(F(1080, 30), combo.SelectedItem); // not 720p: the combo must not lie about the running format
            Assert.Contains(F(1080, 30), vm.Formats);
            vm.ApplyState(new PhoneState { Formats = [F(720, 30), F(2160, 30)], ActiveFormat = F(2160, 30) });
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal(F(2160, 30), combo.SelectedItem); // follows the phone's change
            vm.ApplyState(new PhoneState { Formats = [F(720, 30), F(2160, 30)], ActiveFormat = F(720, 30) });
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal(F(720, 30), combo.SelectedItem);
        });
    }

    [Theory]
    [InlineData("auto", true)]
    [InlineData("point", true)]
    [InlineData("locked", false)]
    [InlineData("manual", false)]
    public Task Bias_slider_is_enabled_in_auto_style_modes_only(string mode, bool enabled)
    {
        return WithView(vm => vm.ApplyState(new PhoneState { Exposure = Exp(mode) }), (vm, _, slider) =>
        {
            Assert.Equal(enabled, slider.IsEnabled);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public Task Bias_enables_again_when_the_mode_returns_to_auto()
    {
        return WithView(vm => vm.ApplyState(new PhoneState { Exposure = Exp("manual") }), async (vm, _, slider) =>
        {
            Assert.False(slider.IsEnabled);
            vm.ApplyState(new PhoneState { Exposure = Exp("auto") });
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.True(slider.IsEnabled);
        });
    }

    /// <summary>Android's State: no recording, effect, voiceProcessing, stabilization or mirror keys.</summary>
    internal static readonly PhoneState AndroidState = new()
    {
        Lenses = [new LensInfo("wide", "Wide", 1, 8)], ActiveLens = "wide",
        Formats = [F(720, 30)], ActiveFormat = F(720, 30),
        Zoom = 1, Focus = new FocusInfo("auto", 0.3), Exposure = Exp("auto"), WhiteBalance = new WhiteBalanceInfo("auto", 5000),
        Torch = new TorchInfo(false, true, 1), Orientation = "landscape", BitrateMbps = 8,
    };

    [Fact]
    public async Task Controls_the_phone_does_not_report_are_hidden_and_reported_ones_shown()
    {
        await using var phone = new FakePhone();
        await using var c = T.Connect(phone, new FakeFrameSink(), new PhoneSettings());
        var vm = new PhoneViewModel(c, a => a(), () => [], _ => "x", (_, _) => { }, _ => Task.CompletedTask);
        vm.ApplyState(AndroidState);
        Assert.False(vm.ShowRecording);
        Assert.False(vm.ShowBlur);
        Assert.False(vm.ShowVoiceProcessing);
        Assert.False(vm.ShowStabilization);
        Assert.False(vm.ShowMirror);
        Assert.True(vm.ShowLens && vm.ShowFormats && vm.ShowZoom && vm.ShowFocus && vm.ShowExposure && vm.ShowWhiteBalance
                    && vm.ShowTorch && vm.ShowOrientation && vm.ShowBitrate);
        Assert.True(vm.ShowCameraCard);
        Assert.True(vm.ShowLightCard); // torch is there

        // a phone that sends nothing optional shows no optional card at all
        vm.ApplyState(new PhoneState());
        Assert.False(vm.ShowCameraCard || vm.ShowLightCard || vm.ShowFocus || vm.ShowExposure || vm.ShowWhiteBalance || vm.ShowRecording);
        // torch key present but unavailable = not supported
        vm.ApplyState(new PhoneState { Torch = new TorchInfo(false, false, 1) });
        Assert.False(vm.ShowTorch);
    }

    [Fact]
    public async Task The_window_hides_record_and_blur_for_an_android_style_state_and_shows_them_for_an_ios_style_one()
    {
        await using var phone = new FakePhone { StateInterval = TimeSpan.FromHours(1) }; // the test feeds the View Model its own States
        await Ui.Run(async () =>
        {
            await using var m = new ConnectionManager(new SettingsStore(ReviewFixTests.TempDir()), new MemoryPairingStore(), new NoCameras(),
                _ => ReviewFixTests.Never, _ => new FakeFrameSink(), _ => null, (_, _, _) => Task.FromResult(true));
            var ui = Dispatcher.CurrentDispatcher;
            var vm = new MainViewModel(m, new Discovery([]), new WslBridge(), a => ui.BeginInvoke(a));
            var c = m.AddManual(phone.EndPoint, "phone");
            await T.Until(() => c.IsConnected && vm.SelectedPhone is not null, what: "phone shown");
            var win = new MainWindow(vm) { Left = -20000, Top = 0, ShowActivated = false, ShowInTaskbar = false };
            win.Show();
            var pvm = vm.SelectedPhone!;

            bool Visible(string text) => Find<TextBlock>(win).Any(t => t.Text == text && t.IsVisible);

            pvm.ApplyState(AndroidState);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.False(Visible("Record on the phone"));
            Assert.False(Visible("Background blur"));
            Assert.True(Visible("Torch level"));
            Assert.True(Visible("Lens"));

            pvm.ApplyState(new PhoneState
            {
                Recording = new RecordingInfo(false, "hevc", 0), Effect = new EffectInfo(0),
                Lenses = AndroidState.Lenses, Formats = AndroidState.Formats, Torch = AndroidState.Torch,
            });
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.True(Visible("Record on the phone"));
            Assert.True(Visible("Background blur"));
            win.AllowClose = true;
            win.Close();
        });
    }

    static IEnumerable<T> Find<T>(DependencyObject d) where T : DependencyObject
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(d); i++)
        {
            var ch = System.Windows.Media.VisualTreeHelper.GetChild(d, i);
            if (ch is T t) yield return t;
            foreach (var x in Find<T>(ch)) yield return x;
        }
    }
}
