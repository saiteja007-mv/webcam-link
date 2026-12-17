using System.Collections.Concurrent;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using IPhoneCam.FrameChannel;
using IPhoneCam.Media;
using IPhoneCam.Protocol;
using IPhoneCam.Transport;
using IPhoneCam.Tray.UI;
using Xunit.Abstractions;

namespace IPhoneCam.Tray.Tests;

/// <summary>Bugs found with the real iPhone 16 Pro: format stuck at 4K60, clipped cards, invisible decode failures.</summary>
public class LiveFixTests(ITestOutputHelper output)
{
    static readonly FormatInfo P1080 = new(1920, 1080, 30);

    static PhoneViewModel Vm(PhoneConnection c) =>
        new(c, a => a(), () => [], _ => "iPhone Cam", (_, _) => { }, _ => Task.CompletedTask);

    static List<FormatInfo> SentFormats(FakePhone phone) => phone.Commands.Where(e => T.Cmd(e) == "format")
        .Select(e => new FormatInfo(e.GetProperty("w").GetInt32(), e.GetProperty("h").GetInt32(), e.GetProperty("fps").GetInt32())).ToList();

    static object State(FormatInfo active) => new
    {
        lenses = new[] { new { id = "wide", name = "1x", minZoom = 1.0, maxZoom = 10.0 } },
        activeLens = "wide",
        formats = new[] { new { w = 1280, h = 720, fps = 30 }, new { w = 1920, h = 1080, fps = 30 }, new { w = 1920, h = 1080, fps = 60 },
                          new { w = 3840, h = 2160, fps = 30 }, new { w = 3840, h = 2160, fps = 60 } },
        activeFormat = new { w = active.W, h = active.H, fps = active.Fps },
        zoom = 1.0,
        focus = new { mode = "auto", position = 0.4 },
        exposure = new { mode = "auto", bias = 0.0, iso = 100.0, shutterUs = 8000.0, minIso = 50.0, maxIso = 3200.0, minShutterUs = 20.0, maxShutterUs = 33333.0, minBias = -8.0, maxBias = 8.0 },
        whiteBalance = new { mode = "auto", kelvin = 5000.0 },
        stabilization = false,
        torch = new { on = false, available = true, level = 1.0 },
        mirror = false,
        orientation = "landscape",
        bitrateMbps = 0,
        effect = new { blur = 0.0 },
        voiceProcessing = false,
        recording = new { on = false, codec = "hevc" },
    };

    // ------------------------------------------------------------ #1 format

    [Fact]
    public async Task Preview_alone_runs_at_1080p30_and_a_reported_format_never_becomes_the_pick()
    {
        await using var phone = new FakePhone();
        phone.StateProvider = null;
        var settings = new PhoneSettings();
        await using var c = T.Connect(phone, new FakeFrameSink(), settings);
        var vm = Vm(c);
        await T.Until(() => c.IsConnected, what: "connected");

        c.PreviewOpen = true;
        await T.Until(() => phone.Demand, what: "demand on");
        Assert.Equal([P1080], SentFormats(phone));

        // the phone reports 4K60 (left over from an earlier camera app)
        await phone.SetStateAsync(State(new FormatInfo(3840, 2160, 60)));
        await T.Until(() => vm.Formats.Count == 5, what: "formats in the view");
        await Task.Delay(300);
        Assert.Null(settings.Format);
        Assert.Equal(P1080, vm.SelectedFormat);
        Assert.Equal([P1080], SentFormats(phone));

        // only an explicit pick changes it
        vm.SelectedFormat = new FormatInfo(1280, 720, 30);
        await T.Until(() => SentFormats(phone).Count == 2, what: "picked format sent");
        Assert.Equal(new FormatInfo(1280, 720, 30), SentFormats(phone)[1]);
        Assert.Equal(new FormatInfo(1280, 720, 30), settings.Format);
    }

    [Fact]
    public async Task Last_camera_app_stopping_returns_the_phone_to_the_preview_format()
    {
        await using var phone = new FakePhone();
        var sink = new FakeFrameSink();
        await using var c = T.Connect(phone, sink);
        c.PreviewOpen = true;
        await T.Until(() => SentFormats(phone).Count == 1, what: "preview format");

        sink.Demand = new Demand(true, 1280, 720, 30, 1);
        await T.Until(() => SentFormats(phone).Count == 2, what: "camera app's format");
        Assert.Equal(new FormatInfo(1280, 720, 30), SentFormats(phone)[1]);

        sink.Demand = default; // the camera app closed
        await T.Until(() => SentFormats(phone).Count == 3, what: "back to the preview format");
        Assert.Equal(P1080, SentFormats(phone)[2]);
        Assert.True(phone.Demand, "preview still wants video");
    }

    [Fact]
    public async Task WiFi_never_asks_for_4K_above_30_fps()
    {
        await using var phone = new FakePhone();
        var sink = new FakeFrameSink();
        await using var c = T.Connect(phone, sink); // by address: a Wi-Fi route
        await T.Until(() => c.IsConnected, what: "connected");
        Assert.Equal("wifi", c.RouteKind);

        sink.Demand = new Demand(true, 1920, 1080, 60, 1);
        await T.Until(() => SentFormats(phone).Count == 1, what: "1080p60");
        Assert.Equal(new FormatInfo(1920, 1080, 60), SentFormats(phone)[0]); // below 4K stays as asked

        sink.Demand = new Demand(true, 3840, 2160, 60, 1);
        await T.Until(() => SentFormats(phone).Count == 2, what: "4K");
        Assert.Equal(new FormatInfo(3840, 2160, 30), SentFormats(phone)[1]);

        Assert.Equal(new FormatInfo(3840, 2160, 60), PhoneConnection.CapForRoute(new(3840, 2160, 60), "usb"));
    }

    [Fact]
    public void Formats_saved_before_the_fix_are_dropped_once_and_new_picks_kept()
    {
        var dir = ReviewFixTests.TempDir();
        // version 1 saved whatever the Format box showed, including formats the mouse wheel picked
        File.WriteAllText(Path.Combine(dir, "settings.json"),
            """{"version":1,"phones":{"p1":{"slot":0,"format":{"w":3840,"h":2160,"fps":60},"controls":{}}}}""");
        var s = new SettingsStore(dir);
        Assert.Null(s.Phone("p1").Format);
        Assert.Equal(2, s.Data.Version);

        s.Phone("p1").Format = new FormatInfo(1280, 720, 30); // an explicit pick after the fix survives
        s.Save();
        Assert.Equal(new FormatInfo(1280, 720, 30), new SettingsStore(dir).Phone("p1").Format);
    }

    [Fact]
    public Task Wheel_over_a_closed_combo_scrolls_the_page_instead_of_changing_the_selection() => Ui.Run(async () =>
    {
        foreach (bool guarded in new[] { false, true })
        {
            var combo = new ComboBox { ItemsSource = new[] { "a", "b", "c", "d" }, SelectedIndex = 0 };
            var panel = new StackPanel();
            panel.Children.Add(new Border { Height = 40 });
            panel.Children.Add(combo);
            panel.Children.Add(new Border { Height = 3000 });
            var sv = new ScrollViewer { Content = panel };
            var win = new Window { Content = sv, Width = 300, Height = 300, Left = -20000, ShowActivated = false, ShowInTaskbar = false };
            if (guarded) win.AddHandler(UIElement.PreviewMouseWheelEvent, new MouseWheelEventHandler(MainWindow.ScrollPastClosedCombos));
            win.Show();
            await Idle();
            combo.Focus();
            await Idle();
            for (int i = 0; i < 3; i++) { Wheel(combo, -120); await Idle(); }

            if (guarded)
            {
                Assert.Equal(0, combo.SelectedIndex);
                Assert.True(sv.VerticalOffset > 0, "the page scrolled");
            }
            else Assert.NotEqual(0, combo.SelectedIndex); // what happened to the Format box: WPF steps the selection
            win.Close();
        }
    });

    static void Wheel(UIElement target, int delta)
    {
        var e = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = UIElement.PreviewMouseWheelEvent };
        target.RaiseEvent(e);
        if (e.Handled) return;
        e = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = UIElement.MouseWheelEvent };
        target.RaiseEvent(e);
    }

    // ------------------------------------------------------------ #5 decode failures

    [Fact]
    public async Task Decode_failures_log_once_then_one_summary_per_interval_and_show_an_error_until_a_good_frame()
    {
        string name = "decodefail-" + Guid.NewGuid().ToString("N")[..8];
        var lines = new ConcurrentQueue<string>();
        void OnLine(string l) { if (l.Contains(name)) lines.Enqueue(l); }
        Log.Written += OnLine;
        try
        {
            await using var phone = new FakePhone(name: name); // the connection takes the phone's name on connect
            var opts = new PhoneConnectionOptions
            {
                DemandInterval = TimeSpan.FromMilliseconds(50), DemandOffDelay = TimeSpan.Zero,
                DecodeFailureLogInterval = TimeSpan.FromMilliseconds(400), DecodeErrorAfter = TimeSpan.FromMilliseconds(300),
            };
            var settings = new PhoneSettings { Slot = 0, ManualAddress = phone.EndPoint.ToString() };
            await using var c = new PhoneConnection(null, name, settings, null, new MemoryPairingStore(),
                (_, _, _) => Task.FromResult(true), _ => new FakeFrameSink(), _ => null, null, opts);
            c.Start();
            c.PreviewOpen = true;
            await T.Until(() => c.IsConnected, what: "connected");

            var junk = new byte[2000];
            new Random(5).NextBytes(junk);
            junk[0] = 0xAB; // not Annex-B
            int sent = 0;
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 1300) { await phone.SendVideoAsync(PcClock.NowUs, true, true, junk); sent++; await Task.Delay(16); }
            await T.Until(() => c.DecoderError is not null, what: "decoder error shown");
            Assert.Contains("Annex-B", c.DecoderError);

            var got = lines.ToList();
            foreach (var l in got) output.WriteLine(l);
            Assert.Single(got, l => l.Contains("ERROR") && l.Contains("video decode failed") && l.Contains("ArgumentException"));
            int summaries = got.Count(l => l.Contains("decode failures in the last 0.4 s"));
            Assert.InRange(summaries, 1, 4);
            Assert.True(sent >= 40, $"sent {sent}");
            int decodeLines = got.Count(l => l.Contains("video decode failed") || l.Contains("decode failures in the last"));
            Assert.True(decodeLines <= 5, $"{decodeLines} log lines for {sent} failures");

            // a good stream clears the error
            var aus = AnnexB.SplitAccessUnits(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "hevc_1080p60.h265")), true);
            for (int i = 0; i < 30 && c.DecoderError is not null; i++)
            {
                await phone.SendVideoAsync(PcClock.NowUs, i == 0, true, aus[i].ToArray());
                await Task.Delay(16);
            }
            await T.Until(() => c.DecoderError is null, what: "error cleared by a good frame");
        }
        finally { Log.Written -= OnLine; }
    }

    // ------------------------------------------------------------ #4 layout

    [Fact]
    public async Task Main_window_cards_are_never_cut_off()
    {
        await using var phone = new FakePhone();
        await phone.SetStateAsync(State(P1080));
        string dir = Environment.GetEnvironmentVariable("IPHONECAM_LAYOUT_DIR") ?? Path.Combine(AppContext.BaseDirectory, "layout");
        Directory.CreateDirectory(dir);

        await Ui.Run(async () =>
        {
            await using var m = new ConnectionManager(new SettingsStore(ReviewFixTests.TempDir()), new MemoryPairingStore(), new NoCameras(),
                _ => ReviewFixTests.Never, _ => new FakeFrameSink(), _ => null, (_, _, _) => Task.FromResult(true));
            var ui = Dispatcher.CurrentDispatcher;
            var vm = new MainViewModel(m, new Discovery([]), new WslBridge(), a => ui.BeginInvoke(a));
            var c = m.AddManual(phone.EndPoint, "iPhone 16 Pro");
            await T.Until(() => c.IsConnected && vm.SelectedPhone?.HasFormats == true, what: "phone shown");

            var win = new MainWindow(vm) { Left = -20000, Top = 0, ShowActivated = false, ShowInTaskbar = false };
            foreach (var (w, h, twoColumns) in new[] { (900, 650, false), (1400, 900, true) })
            {
                win.Width = w; win.Height = h;
                win.Show();
                await Idle();
                var cards = (Grid)win.FindName("Cards");
                var sv = Ancestor<ScrollViewer>(cards)!;
                Assert.Equal(twoColumns, Grid.GetRow((UIElement)win.FindName("CardsRight")) == 0);

                // nothing sticks out past the page's right edge
                foreach (var card in ((Panel)win.FindName("CardsLeft")).Children.Cast<FrameworkElement>()
                             .Concat(((Panel)win.FindName("CardsRight")).Children.Cast<FrameworkElement>()))
                {
                    var r = card.TransformToAncestor(sv).TransformBounds(new Rect(card.RenderSize));
                    Assert.True(r.Right <= sv.ViewportWidth + 0.5, $"{w}x{h}: card right edge {r.Right:0} > viewport {sv.ViewportWidth:0}");
                    foreach (var fe in Descendants(card).OfType<FrameworkElement>().Where(x => x.IsVisible && x is TextBlock or CheckBox or ComboBox or Slider or Button))
                    {
                        var b = fe.TransformToAncestor(card).TransformBounds(new Rect(fe.RenderSize));
                        Assert.True(b.Right <= card.ActualWidth + 0.5, $"{w}x{h}: {Describe(fe)} ends at {b.Right:0} in a {card.ActualWidth:0} wide card");
                        // DesiredSize includes the margin, ActualWidth does not
                        Assert.True(fe.ActualWidth + fe.Margin.Left + fe.Margin.Right + 0.5 >= fe.DesiredSize.Width,
                            $"{w}x{h}: {Describe(fe)} squeezed to {fe.ActualWidth:0} of {fe.DesiredSize.Width:0}");
                    }
                }

                SavePng((FrameworkElement)win.Content, Path.Combine(dir, $"tray-layout-{w}x{h}.png"));
                SavePng((FrameworkElement)sv.Content, Path.Combine(dir, $"tray-layout-{w}x{h}-full.png"));
                output.WriteLine($"{w}x{h}: viewport {sv.ViewportWidth:0}, two columns {twoColumns} -> {dir}");
            }
            win.AllowClose = true;
            win.Close();
        });
    }

    static string Describe(FrameworkElement fe) => fe switch
    {
        TextBlock t => $"text \"{t.Text}\"",
        ContentControl cc => $"{fe.GetType().Name} \"{cc.Content}\"",
        _ => fe.GetType().Name,
    };

    static IEnumerable<DependencyObject> Descendants(DependencyObject d)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
        {
            var ch = VisualTreeHelper.GetChild(d, i);
            yield return ch;
            foreach (var x in Descendants(ch)) yield return x;
        }
    }

    static TA? Ancestor<TA>(DependencyObject? d) where TA : DependencyObject
    {
        do d = d is null ? null : VisualTreeHelper.GetParent(d); while (d is not null and not TA);
        return d as TA;
    }

    static void SavePng(FrameworkElement fe, string path)
    {
        // the brush draws the element at its layout offset (its margin), so make room for the margin
        int w = (int)Math.Ceiling(fe.ActualWidth + fe.Margin.Left + fe.Margin.Right), h = (int)Math.Ceiling(fe.ActualHeight + fe.Margin.Top + fe.Margin.Bottom);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x10, 0x12, 0x15)), null, new Rect(0, 0, w, h));
            dc.DrawRectangle(new VisualBrush(fe) { Viewbox = new Rect(0, 0, w, h), ViewboxUnits = BrushMappingMode.Absolute, Stretch = Stretch.None,
                AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, null, new Rect(0, 0, w, h));
        }
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(rtb));
        using var f = File.Create(path);
        png.Save(f);
    }

    static async Task Idle() => await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
}

/// <summary>One shared STA thread with the app's look (UI/Theme.xaml, dark) for every WPF test: WPF allows one Application
/// per process. Never <c>new App()</c>: its OnStartup runs once the dispatcher starts and would talk to a running tray.</summary>
static class Ui
{
    static readonly Lazy<Dispatcher> D = new(() =>
    {
        Dispatcher? d = null;
        using var ready = new ManualResetEventSlim();
        var t = new Thread(() =>
        {
#pragma warning disable WPF0001 // ThemeMode is experimental
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown, ThemeMode = ThemeMode.Dark };
#pragma warning restore WPF0001
            app.Resources.MergedDictionaries.Add((ResourceDictionary)Application.LoadComponent(new Uri("/IPhoneCam.Tray;component/UI/Theme.xaml", UriKind.Relative)));
            d = Dispatcher.CurrentDispatcher;
            ready.Set();
            Dispatcher.Run();
        }) { IsBackground = true, Name = "WPF tests" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        ready.Wait();
        return d!;
    });

    public static Task Run(Func<Task> f) => D.Value.InvokeAsync(f).Task.Unwrap();
}
