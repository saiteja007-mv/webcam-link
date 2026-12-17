using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using IPhoneCam.Media;
using IPhoneCam.Transport;
using IPhoneCam.Tray.UI;

namespace IPhoneCam.Tray.Tests;

public class LayoutRenderTests
{
    /// <summary>Set IPHONECAM_LAYOUT_PNG=&lt;path prefix&gt; to render the real window (whole page, no scrolling) to PNGs; otherwise a no-op.</summary>
    [Fact]
    public async Task Render_the_window_to_png()
    {
        var prefix = Environment.GetEnvironmentVariable("IPHONECAM_LAYOUT_PNG");
        if (string.IsNullOrEmpty(prefix)) return;
        await using var phone = new FakePhone(name: "Saiteja's iPhone") { StateInterval = TimeSpan.FromHours(1) };
        await Ui.Run(async () =>
        {
            var tdir = ReviewFixTests.TempDir();
            await using var m = new ConnectionManager(new SettingsStore(tdir), new MemoryPairingStore(), new NoCameras(),
                _ => ReviewFixTests.Never, _ => new FakeFrameSink(), _ => null, (_, _, _) => Task.FromResult(true));
            var ui = Dispatcher.CurrentDispatcher;
            var vm = new MainViewModel(m, new Discovery([]), new WslBridge(), a => ui.BeginInvoke(a));
            var c = m.AddManual(phone.EndPoint, "Saiteja's iPhone");
            await T.Until(() => c.IsConnected && vm.SelectedPhone is not null, what: "phone shown");
            var pvm = vm.SelectedPhone!;
            pvm.ApplyState(new PhoneState
            {
                Recording = new RecordingInfo(false, "hevc", 0), Effect = new EffectInfo(0),
                Lenses = FormatComboTests.AndroidState.Lenses, Formats = FormatComboTests.AndroidState.Formats, Torch = FormatComboTests.AndroidState.Torch,
                Focus = new FocusInfo("auto", 0.5), Exposure = new ExposureInfo("auto", 0, 100, 8000, 50, 3200, 20, 33333, -2, 2),
            });
            pvm.PreviewOn = true;
            var img = new Nv12Image { PtsUs = 1_000_000 };
            img.EnsureSize(1280, 720);
            for (int y = 0; y < 720; y++)
                for (int x = 0; x < 1280; x++) img.Data[y * 1280 + x] = (byte)(40 + (y < 400 ? 120 - y / 5 : 60 + (x / 8) % 40));
            for (int i = 0; i < 1280 * 360; i += 2) { img.Data[img.UvOffset + i] = (byte)(90 + (i / 2) % 1280 / 12); img.Data[img.UvOffset + i + 1] = 150; }
            c.DeliverFrame(img, PcClock.NowUs);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            pvm.FilterId = "vhs";
            // two LUTs for the My LUTs tab
            foreach (var (name, inv) in new[] { ("Teal and orange", false), ("Invert", true) })
            {
                var f = Path.Combine(tdir, name + ".cube");
                var sb = new System.Text.StringBuilder("LUT_3D_SIZE 5\n");
                for (int b = 0; b < 5; b++) for (int g = 0; g < 5; g++) for (int r = 0; r < 5; r++)
                    sb.Append(inv ? 1 - r / 4.0 : r / 4.0).Append(' ').Append(inv ? 1 - g / 4.0 : g / 4.0).Append(' ').Append(inv ? 1 - b / 4.0 : Math.Min(1, b / 4.0 + 0.2)).Append('\n');
                File.WriteAllText(f, sb.ToString().Replace(',', '.'));
                pvm.AddLut(f);
            }
            pvm.FilterId = "vhs";
            pvm.SelectedFilterTab = "Retro TV";

            foreach (var (w, h, tag, collapsed, tab) in new[] { (1940, 2600, "wide", false, "Retro TV"), (1000, 3400, "narrow", false, "Creator"), (1940, 2600, "wide-collapsed", true, "Retro TV"), (1940, 2600, "wide-luts", false, "My LUTs"), (1000, 3400, "narrow-sci", false, "Sci-fi") })
            {
                pvm.FilterCollapsed = collapsed; pvm.SelectedFilterTab = tab;
                c.DeliverFrame(img, PcClock.NowUs);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                await Task.Delay(300);
                var win = new MainWindow(vm) { Left = -20000, Top = 0, Width = w, Height = h, ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None };
                win.Show();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                win.UpdateLayout();
                var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
                rtb.Render((Visual)win.Content);
                var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(rtb));
                using (var f = File.Create($"{prefix}-{tag}.png")) enc.Save(f);
                win.AllowClose = true; win.Close();
            }
        });
    }
}
