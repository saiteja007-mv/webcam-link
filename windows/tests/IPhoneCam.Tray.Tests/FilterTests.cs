using IPhoneCam.FrameChannel;
using IPhoneCam.Media;
using IPhoneCam.Transport;
using IPhoneCam.Tray.UI;

namespace IPhoneCam.Tray.Tests;

/// <summary>Camera filters: chosen per phone, kept in settings, applied before the camera and the preview see the picture.</summary>
public class FilterWiringTests
{
    static Nv12Image Picture(int w = 640, int h = 360)
    {
        var img = new Nv12Image { PtsUs = 1_000_000 };
        img.EnsureSize(w, h);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++) img.Data[y * img.Stride + x] = (byte)(16 + (x + y) * 200 / (w + h));
        for (int i = 0; i < img.Stride * h / 2; i += 2) { img.Data[img.UvOffset + i] = 100; img.Data[img.UvOffset + i + 1] = 160; }
        return img;
    }

    static async Task<(PhoneConnection c, FakeFrameSink sink)> Open(PhoneSettings settings)
    {
        var sink = new FakeFrameSink { Demand = new Demand(true, 640, 360, 30, 1) };
        var c = new PhoneConnection(null, "x", settings, null, new MemoryPairingStore(),
            (_, _, _) => Task.FromResult(true), _ => sink, _ => null, null, T.Fast);
        c.Start();
        await T.Until(() => sink.Heartbeats > 1, what: "demand loop read the demand");
        return (c, sink);
    }

    [Fact]
    public async Task The_filter_is_applied_to_the_frame_the_camera_gets()
    {
        var (c, sink) = await Open(new PhoneSettings { Slot = 0, AutoConnect = false });
        await using var _ = c;
        c.DeliverFrame(Picture(), PcClock.NowUs);                       // no filter: as is
        c.FilterId = "noir"; c.FilterStrength = 1;
        c.DeliverFrame(Picture(), PcClock.NowUs);
        c.FilterStrength = 0;                                           // strength 0: as is again
        c.DeliverFrame(Picture(), PcClock.NowUs);
        c.FilterStrength = 1; c.FilterId = "none";
        c.DeliverFrame(Picture(), PcClock.NowUs);

        var f = sink.Frames;
        Assert.Equal(4, f.Count);
        Assert.Equal(f[0].Y, f[2].Y);
        Assert.Equal(f[0].Y, f[3].Y);
        Assert.NotEqual(f[0].Y, f[1].Y);
    }

    [Fact]
    public async Task The_preview_shows_the_filtered_picture_too()
    {
        var (c, _) = await Open(new PhoneSettings { Slot = 0, AutoConnect = false });
        await using var _ = c;
        c.PreviewOpen = true;
        var seen = new List<byte[]>();
        c.PreviewFrame += i => seen.Add(i.Data.AsSpan(0, i.Stride * i.Height * 3 / 2).ToArray());
        var plain = Picture();
        c.DeliverFrame(plain, PcClock.NowUs);
        c.FilterId = "sepia";
        await Task.Delay(120);                                          // past the preview throttle
        c.DeliverFrame(Picture(), PcClock.NowUs);

        Assert.Equal(2, seen.Count);
        Assert.NotEqual(seen[0], seen[1]);
        var uv = Picture().UvOffset;
        Assert.Equal(104, seen[1][uv]);                                 // sepia: fixed chroma
    }

    [Fact]
    public async Task Thumbnail_sources_are_small_unfiltered_and_only_come_while_the_preview_is_open()
    {
        var (c, _) = await Open(new PhoneSettings { Slot = 0, AutoConnect = false });
        await using var _ = c;
        c.FilterId = "sepia";
        var thumbs = new List<Nv12Image>();
        c.ThumbnailSource += thumbs.Add;
        c.DeliverFrame(Picture(1280, 720), PcClock.NowUs);
        Assert.Empty(thumbs);                                           // preview closed

        c.PreviewOpen = true;
        c.DeliverFrame(Picture(1280, 720), PcClock.NowUs);
        var t = Assert.Single(thumbs);
        Assert.Equal(160, t.Width);
        Assert.Equal(90, t.Height);
        Assert.NotEqual(104, t.Data[t.UvOffset]);                       // still the phone's own colours, not sepia

        c.DeliverFrame(Picture(1280, 720), PcClock.NowUs);
        Assert.Single(thumbs);                                          // about every 2 s
    }

    [Fact]
    public void The_choice_is_saved_per_phone_and_survives_a_restart()
    {
        var dir = Path.Combine(Path.GetTempPath(), "filt-" + Guid.NewGuid().ToString("N"));
        var s = new SettingsStore(dir);
        s.Phone("a").FilterId = "crt"; s.Phone("a").FilterStrength = 0.4;
        s.Phone("b").FilterId = "vhs";
        s.Phone("c");                                                   // never touched: no filter at full strength
        s.Save();

        var r = new SettingsStore(dir);
        Assert.Equal("crt", r.Phone("a").FilterId);
        Assert.Equal(0.4, r.Phone("a").FilterStrength);
        Assert.Equal("vhs", r.Phone("b").FilterId);
        Assert.Equal(1.0, r.Phone("b").FilterStrength);
        Assert.Null(r.Phone("c").FilterId);
        Directory.Delete(dir, true);
    }

    [Fact]
    public async Task A_connection_starts_with_its_saved_filter_and_reports_changes_for_saving()
    {
        int saves = 0;
        var settings = new PhoneSettings { Slot = 0, AutoConnect = false, FilterId = "glitch", FilterStrength = 0.5 };
        await using var c = new PhoneConnection(null, "x", settings, null, new MemoryPairingStore(),
            (_, _, _) => Task.FromResult(true), _ => new FakeFrameSink(), _ => null, () => saves++, T.Fast);
        Assert.Equal("glitch", c.FilterId);
        Assert.Equal(0.5, c.FilterStrength);
        c.FilterId = "film"; c.FilterStrength = 0.9;
        c.FilterId = "film";                                            // no change: no save
        Assert.Equal(2, saves);
        c.FilterId = "no-such-filter";                                  // unknown ids mean none
        Assert.Equal("none", c.FilterId);
        Assert.Null(settings.FilterId);
    }

    [Fact]
    public async Task The_gallery_picks_a_filter_and_draws_every_thumbnail()
    {
        var (c, _) = await Open(new PhoneSettings { Slot = 0, AutoConnect = false });
        await using var _ = c;
        var vm = new PhoneViewModel(c, a => a(), () => [], _ => "x", (_, _) => { }, _ => Task.CompletedTask);
        Assert.Equal(41, vm.FilterTiles.Count);                         // 40 filters + None
        Assert.Equal("Retro TV", vm.SelectedFilterTab);
        Assert.Equal(FrameFilter.Groups.Count, vm.FilterTabs.Count);
        Assert.True(vm.FilterTiles[0].IsSelected);                      // None
        Assert.False(vm.HasFilter);

        vm.VisibleFilterTiles.First(t => t.Info.Id == "vhs").PickCommand.Execute(null);
        Assert.Equal("vhs", c.FilterId);
        Assert.True(vm.HasFilter);
        Assert.Equal("VHS tape", vm.FilterName);
        Assert.Equal(["vhs"], vm.FilterTiles.Where(t => t.IsSelected).Select(t => t.Info.Id));
        vm.FilterPercent = 35;
        Assert.Equal(0.35, c.FilterStrength, 3);

        vm.PreviewOn = true;
        c.DeliverFrame(Picture(1280, 720), PcClock.NowUs);
        await T.Until(() => vm.VisibleFilterTiles.All(t => t.HasThumb), what: "thumbnails of the shown tab");
        Assert.DoesNotContain(vm.FilterTiles.Except(vm.VisibleFilterTiles), t => t.HasThumb);   // other tabs are not drawn
    }

    [Fact]
    public void The_folded_state_is_saved_in_settings_for_all_phones_and_survives_a_restart()
    {
        var dir = Path.Combine(Path.GetTempPath(), "fold-" + Guid.NewGuid().ToString("N"));
        var s = new SettingsStore(dir);
        Assert.False(s.Data.FilterCollapsed);                           // default: expanded
        s.Data.FilterCollapsed = true; s.Save();
        Assert.True(new SettingsStore(dir).Data.FilterCollapsed);
        Directory.Delete(dir, true);
    }

    [Fact]
    public async Task While_folded_no_thumbnails_are_made_and_unfolding_refreshes_them_at_once()
    {
        var (c, _) = await Open(new PhoneSettings { Slot = 0, AutoConnect = false });
        await using var _ = c;
        bool collapsed = false;
        var vm = new PhoneViewModel(c, a => a(), () => [], _ => "x", (_, _) => { }, _ => Task.CompletedTask, () => collapsed, v => collapsed = v);
        int sources = 0;
        c.ThumbnailSource += _ => sources++;
        vm.PreviewOn = true;

        vm.FilterCollapsed = true;
        Assert.True(collapsed);                                         // went to the settings hook
        Assert.False(c.ThumbnailsOpen);
        c.DeliverFrame(Picture(1280, 720), PcClock.NowUs);
        Assert.Equal(0, sources);
        Assert.All(vm.FilterTiles, t => Assert.False(t.HasThumb));

        vm.FilterCollapsed = false;
        c.DeliverFrame(Picture(1280, 720), PcClock.NowUs);              // no 2 s wait after unfolding
        Assert.Equal(1, sources);
        await T.Until(() => vm.VisibleFilterTiles.All(t => t.HasThumb), what: "thumbnails after unfolding");
    }

    [Fact]
    public async Task The_summary_names_the_filter_and_strength_and_a_new_view_starts_folded_when_settings_say_so()
    {
        var (c, _) = await Open(new PhoneSettings { Slot = 0, AutoConnect = false });
        await using var _ = c;
        var vm = new PhoneViewModel(c, a => a(), () => [], _ => "x", (_, _) => { }, _ => Task.CompletedTask, () => true, _ => { });
        Assert.True(vm.FilterCollapsed);
        Assert.False(c.ThumbnailsOpen);
        Assert.Equal("None", vm.FilterSummary);
        vm.FilterId = "vhs"; vm.FilterPercent = 60;
        Assert.Equal("VHS tape · 60%", vm.FilterSummary);
    }

    // ------------------------------------------------------------------ tabs and LUTs

    [Fact]
    public async Task The_tabs_show_one_group_each_and_start_on_the_selected_filters_group()
    {
        var (c, _) = await Open(new PhoneSettings { Slot = 0, AutoConnect = false, FilterId = "matrix", FilterStrength = 1 });
        await using var _ = c;
        var vm = new PhoneViewModel(c, a => a(), () => [], _ => "x", (_, _) => { }, _ => Task.CompletedTask);
        Assert.Equal("Retro screens", vm.SelectedFilterTab);
        Assert.Equal(FrameFilter.Groups, vm.FilterTabs.Select(t => t.Name));
        Assert.Single(vm.FilterTabs, t => t.IsSelected);
        Assert.Equal("none", vm.VisibleFilterTiles[0].Info.Id);
        Assert.All(vm.VisibleFilterTiles.Skip(1), t => Assert.Equal("Retro screens", t.Info.Group));
        Assert.Contains(vm.VisibleFilterTiles, t => t.Info.Id == "matrix");

        vm.FilterTabs.First(t => t.Name == "Creator").SelectCommand.Execute(null);
        Assert.Equal("Creator", vm.SelectedFilterTab);
        Assert.Contains(vm.VisibleFilterTiles, t => t.Info.Id == "camcorder");
        Assert.DoesNotContain(vm.VisibleFilterTiles, t => t.Info.Id == "matrix");
        Assert.True(vm.HasFilter);                                      // the chosen filter stays chosen while browsing
        Assert.Equal("Matrix code · 100%", vm.FilterSummary);
    }

    static string CubeText(int size, bool invert)
    {
        var sb = new System.Text.StringBuilder("TITLE \"Test grade\"\nLUT_3D_SIZE " + size + "\n");
        for (int b = 0; b < size; b++) for (int g = 0; g < size; g++) for (int r = 0; r < size; r++)
        {
            double f(int v) { var x = v / (double)(size - 1); return invert ? 1 - x : x; }
            sb.Append(f(r).ToString("0.######", System.Globalization.CultureInfo.InvariantCulture)).Append(' ')
              .Append(f(g).ToString("0.######", System.Globalization.CultureInfo.InvariantCulture)).Append(' ')
              .Append(f(b).ToString("0.######", System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
        }
        return sb.ToString();
    }

    [Fact]
    public void The_lut_library_imports_copies_lists_and_removes_and_refuses_bad_files_with_a_reason()
    {
        var dir = Path.Combine(Path.GetTempPath(), "luts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var lib = new LutLibrary(Path.Combine(dir, "luts"));
            Assert.Empty(lib.Entries());
            int changes = 0; lib.Changed += () => changes++;

            var src = Path.Combine(dir, "Teal.cube"); File.WriteAllText(src, CubeText(17, invert: false));
            var e = lib.Import(src);
            Assert.Equal("lut:Teal.cube", e.Id);
            Assert.Equal("Test grade", e.Name);                         // the TITLE line
            Assert.True(File.Exists(Path.Combine(lib.Dir, "Teal.cube")));
            Assert.Equal(e.Id, Assert.Single(lib.Entries()).Id);
            Assert.NotNull(lib.Get(e.Id));
            Assert.Equal(17, lib.Get(e.Id)!.Size);

            Assert.Equal("lut:Teal (2).cube", lib.Import(src).Id);      // same name twice: a new copy, nothing overwritten
            Assert.Equal(2, lib.Entries().Count);

            var bad = Path.Combine(dir, "bad.cube"); File.WriteAllText(bad, "LUT_3D_SIZE 2\n0 0 0\n");
            Assert.Contains("Expected 8", Assert.Throws<CubeLutException>(() => lib.Import(bad)).Message);
            Assert.Contains(".cube", Assert.Throws<CubeLutException>(() => lib.Import(Path.Combine(dir, "x.txt"))).Message);
            Assert.Equal(2, lib.Entries().Count);

            Assert.Null(lib.Get("lut:../../secret.cube"));             // never leaves its folder
            lib.Remove(e.Id);
            Assert.Null(lib.Get(e.Id));
            Assert.Equal(["lut:Teal (2).cube"], lib.Entries().Select(x => x.Id));
            Assert.Equal(3, changes);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Adding_a_lut_selects_it_shows_a_tile_and_applies_it_to_the_picture_and_removing_it_clears_the_filter()
    {
        var dir = Path.Combine(Path.GetTempPath(), "luts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var lib = new LutLibrary(Path.Combine(dir, "luts"));
            var (c, sink) = await Open(new PhoneSettings { Slot = 0, AutoConnect = false });
            await using var _ = c;
            c.LutResolver = lib.Get;
            var vm = new PhoneViewModel(c, a => a(), () => [], _ => "x", (_, _) => { }, _ => Task.CompletedTask, null, null, lib);

            var bad = Path.Combine(dir, "bad.cube"); File.WriteAllText(bad, "nonsense\n");
            Assert.False(vm.AddLut(bad));
            Assert.True(vm.HasLutError);
            Assert.Contains("bad.cube", vm.LutError);

            var good = Path.Combine(dir, "Invert.cube"); File.WriteAllText(good, CubeText(17, invert: true));
            Assert.True(vm.AddLut(good));
            Assert.False(vm.HasLutError);
            Assert.Equal("My LUTs", vm.SelectedFilterTab);
            Assert.Equal("lut:Invert.cube", c.FilterId);
            Assert.Equal("Test grade · 100%", vm.FilterSummary);
            Assert.Contains(vm.VisibleFilterTiles, t => t.IsLut && t.IsSelected);

            // the connection loads the LUT in the background, then the picture is inverted
            var white = Picture(640, 360);
            white.Data.AsSpan(0, 640 * 360).Fill(235); white.Data.AsSpan(640 * 360, 640 * 180).Fill(128);
            await T.Until(() =>
            {
                var probe = new Nv12Image(); probe.EnsureSize(640, 360);
                Buffer.BlockCopy(white.Data, 0, probe.Data, 0, 640 * 360 * 3 / 2);
                c.DeliverFrame(probe, PcClock.NowUs);
                return sink.Frames[^1].Y[0] < 40;
            }, what: "lut applied");

            vm.VisibleFilterTiles.First(t => t.IsLut).RemoveCommand.Execute(null);
            Assert.Equal("none", c.FilterId);
            Assert.Empty(lib.Entries());
            Assert.DoesNotContain(vm.FilterTiles, t => t.IsLut);
        }
        finally { Directory.Delete(dir, true); }
    }
}
