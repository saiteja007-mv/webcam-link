using System.Diagnostics;
using Xunit.Abstractions;

namespace IPhoneCam.Media.Tests;

public class FilterTests(ITestOutputHelper output)
{
    /// <summary>A filter with a fixed wall clock (the CCTV stamp), so runs are repeatable.</summary>
    static FrameFilter NewF() => new() { Clock = () => new DateTime(2026, 12, 16, 14, 3, 22) };

    static IEnumerable<FilterInfo> Real => FrameFilter.All.Where(f => f.Kind != FilterKind.None);
    public static IEnumerable<object[]> Ids => Real.Select(f => new object[] { f.Id });

    static Nv12Image Copy(Nv12Image s)
    {
        var c = new Nv12Image { PtsUs = s.PtsUs };
        c.EnsureSize(s.Width, s.Height);
        Buffer.BlockCopy(s.Data, 0, c.Data, 0, s.Stride * s.Height * 3 / 2);
        return c;
    }

    static long Diff(Nv12Image a, Nv12Image b)
    {
        long d = 0; int n = a.Stride * a.Height * 3 / 2;
        for (int i = 0; i < n; i++) d += Math.Abs(a.Data[i] - b.Data[i]);
        return d;
    }

    static bool Same(Nv12Image a, Nv12Image b) => a.Data.AsSpan(0, a.Stride * a.Height * 3 / 2).SequenceEqual(b.Data.AsSpan(0, b.Stride * b.Height * 3 / 2));

    /// <summary>Glitch only corrupts some moments (bursts): find one.</summary>
    static long BusyPts(FilterKind k, Nv12Image src)
    {
        if (k != FilterKind.Glitch) return 1_000_000;
        var f = NewF();
        for (long pts = 0; pts < 20_000_000; pts += 100_000)
        {
            var c = Copy(src); f.Apply(k, 1, c, pts);
            if (!Same(c, src)) return pts;
        }
        throw new Xunit.Sdk.XunitException("glitch never fired in 20 s");
    }

    [Fact]
    public void There_are_40_filters_with_unique_ids_and_the_default_is_none()
    {
        Assert.Equal(41, FrameFilter.All.Count);
        Assert.Equal(41, FrameFilter.All.Select(f => f.Id).Distinct().Count());
        Assert.All(FrameFilter.All.Skip(1), f => Assert.Contains(f.Group, FrameFilter.Groups));
        Assert.Equal(FilterKind.None, FrameFilter.All[0].Kind);
        Assert.Equal(FilterKind.None, FrameFilter.KindOf(null));
        Assert.Equal(FilterKind.None, FrameFilter.KindOf("nonsense"));
        Assert.Equal(FilterKind.Crt, FrameFilter.KindOf("crt"));
    }

    [Theory, MemberData(nameof(Ids))]
    public void Each_filter_changes_the_picture_at_full_strength_and_not_at_zero(string id)
    {
        var kind = FrameFilter.KindOf(id);
        var src = TestScene.Make(640, 360);
        long pts = BusyPts(kind, src);

        var full = Copy(src);
        Assert.True(NewF().Apply(kind, 1, full, pts));
        Assert.True(Diff(src, full) > 640L * 360 / 8, $"{id} barely changes the picture");

        var zero = Copy(src);
        Assert.False(NewF().Apply(kind, 0, zero, pts));
        Assert.True(Same(src, zero));
    }

    [Theory, MemberData(nameof(Ids))]
    public void Strength_fades_in_smoothly_a_little_is_near_the_original_half_is_between(string id)
    {
        var kind = FrameFilter.KindOf(id);
        var src = TestScene.Make(640, 360);
        long pts = BusyPts(kind, src);
        long Run(double s) { var c = Copy(src); NewF().Apply(kind, s, c, pts); return Diff(src, c); }
        long d1 = Run(0.02), d50 = Run(0.5), d100 = Run(1.0);
        Assert.True(d1 <= d50 && d50 <= d100, $"{id}: {d1} {d50} {d100}");
        Assert.True(d1 < d100 / 3 + 1, $"{id}: 2% must be close to untouched ({d1} vs {d100})");
    }

    [Theory, MemberData(nameof(Ids))]
    public void Output_stays_valid_nv12_for_odd_tiny_and_portrait_sizes(string id)
    {
        var kind = FrameFilter.KindOf(id);
        foreach (var (w, h) in new[] { (1280, 720), (1080, 1920), (641, 361), (1001, 563), (8, 8), (6, 10), (4, 4) })
        {
            var img = TestScene.Make(w, h);
            int len = img.Stride * h * 3 / 2;
            var before = (byte[])img.Data.Clone();
            var f = NewF();
            for (long pts = 0; pts < 3_000_000; pts += 700_000) f.Apply(kind, 1, img, pts); // no crash, any phase of the animation
            Assert.Equal(before.Length, img.Data.Length);
            int w2 = w & ~1, h2 = h & ~1;
            for (int y = 0; y < h2; y++)
                for (int x = 0; x < w2; x++)
                {
                    byte p = img.Data[y * w + x];
                    Assert.True(p is >= 16 and <= 235, $"{id} {w}x{h}: luma {p} at {x},{y}");
                }
            for (int y = 0; y < h2 / 2; y++)
                for (int x = 0; x < w2; x++)
                {
                    byte p = img.Data[w * h + y * w + x];
                    Assert.True(p is >= 16 and <= 240, $"{id} {w}x{h}: chroma {p}");
                }
            // pixels outside the even-cropped area are never touched
            if (w != w2) for (int y = 0; y < h; y++) Assert.Equal(before[y * w + w2], img.Data[y * w + w2]);
            if (h != h2) for (int x = 0; x < w; x++) Assert.Equal(before[h2 * w + x], img.Data[h2 * w + x]);
        }
    }

    [Theory, MemberData(nameof(Ids))]
    public void Same_pts_gives_the_same_picture_and_moving_filters_move(string id)
    {
        var kind = FrameFilter.KindOf(id);
        var src = TestScene.Make(640, 360);
        long pts = BusyPts(kind, src);
        Nv12Image Run(long p) { var c = Copy(src); NewF().Apply(kind, 1, c, p); return c; }
        Assert.True(Same(Run(pts), Run(pts)));
        bool animated = kind is FilterKind.Crt or FilterKind.Vhs or FilterKind.BwTv or FilterKind.Film or FilterKind.NightVision
            or FilterKind.Camcorder or FilterKind.Cctv or FilterKind.Projector or FilterKind.Matrix or FilterKind.Hologram or FilterKind.Neon;
        if (animated) Assert.False(Same(Run(pts), Run(pts + 700_000)), $"{id} should move with time");
        else if (kind is not FilterKind.Glitch) Assert.True(Same(Run(pts), Run(pts + 700_000)), $"{id} is static");
    }

    [Fact]
    public void A_scratch_buffer_is_reused_and_a_picture_size_change_is_fine()
    {
        var f = NewF();
        var a = TestScene.Make(640, 360); f.Apply(FilterKind.Sharpen, 1, a, 0);
        var b = TestScene.Make(1280, 720); f.Apply(FilterKind.Sharpen, 1, b, 0);
        var c = TestScene.Make(320, 180); f.Apply(FilterKind.Comic, 1, c, 0);
    }

    [Fact]
    public void Benchmark_every_filter_at_1080p_and_4k()
    {
        // 2x the targets (8 ms at 1080p, 25 ms at 4K) so a busy machine does not fail the run; the table is the real report.
        var rows = new List<string> { "filter           1080p ms   4K ms" };
        var worst1080 = 0.0; var worst4k = 0.0;
        var s1080 = TestScene.Make(1920, 1080); var s4k = TestScene.Make(3840, 2160);
        var w1080 = Copy(s1080); var w4k = Copy(s4k);
        foreach (var info in Real)
        {
            double Time(Nv12Image src, Nv12Image work)
            {
                var f = NewF();
                for (int i = 0; i < 3; i++) { Buffer.BlockCopy(src.Data, 0, work.Data, 0, src.Data.Length); f.Apply(info.Kind, 1, work, i * 33_000); }
                var times = new List<double>();
                for (int i = 0; i < 12; i++)
                {
                    Buffer.BlockCopy(src.Data, 0, work.Data, 0, src.Data.Length);
                    var sw = Stopwatch.StartNew(); f.Apply(info.Kind, 1, work, 1_000_000 + i * 33_000); sw.Stop();
                    times.Add(sw.Elapsed.TotalMilliseconds);
                }
                times.Sort();
                return times[times.Count / 2];
            }
            double t1 = Time(s1080, w1080), t2 = Time(s4k, w4k);
            worst1080 = Math.Max(worst1080, t1); worst4k = Math.Max(worst4k, t2);
            rows.Add($"{info.Id,-14} {t1,10:0.00} {t2,8:0.00}");
        }
        output.WriteLine(string.Join(Environment.NewLine, rows));
        Assert.True(worst1080 <= 16, $"slowest 1080p filter {worst1080:0.0} ms");
        Assert.True(worst4k <= 50, $"slowest 4K filter {worst4k:0.0} ms");
    }
}

public class FilterSheet
{
    /// <summary>Set IPHONECAM_FILTER_SHEET=&lt;folder&gt; to dump every filter as a PPM tile for a contact sheet; otherwise a no-op.</summary>
    [Fact]
    public void Dump_tiles_for_the_contact_sheet()
    {
        var dir = Environment.GetEnvironmentVariable("IPHONECAM_FILTER_SHEET");
        if (string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        var src = TestScene.Make(480, 270, 3_000_000);
        var f = new FrameFilter { Clock = () => new DateTime(2026, 12, 16, 14, 3, 22) };
        void Dump(string name, FilterKind k, double s)
        {
            var c = new Nv12Image { PtsUs = 3_000_000 }; c.EnsureSize(480, 270);
            Buffer.BlockCopy(src.Data, 0, c.Data, 0, 480 * 270 * 3 / 2);
            long pts = 3_000_000;
            if (k == FilterKind.Glitch) for (pts = 0; pts < 20_000_000; pts += 100_000) { Buffer.BlockCopy(src.Data, 0, c.Data, 0, 480 * 270 * 3 / 2); f.Apply(k, 1, c, pts); if (!c.Data.AsSpan(0, 480 * 270).SequenceEqual(src.Data.AsSpan(0, 480 * 270))) break; }
            else f.Apply(k, s, c, pts);
            var bgra = new byte[480 * 270 * 4];
            Nv12ToBgra.Convert(c, bgra, 480 * 4);
            using var o = File.Create(Path.Combine(dir, name + ".ppm"));
            o.Write(System.Text.Encoding.ASCII.GetBytes("P6\n480 270\n255\n"));
            var rgb = new byte[480 * 270 * 3];
            for (int i = 0; i < 480 * 270; i++) { rgb[i * 3] = bgra[i * 4 + 2]; rgb[i * 3 + 1] = bgra[i * 4 + 1]; rgb[i * 3 + 2] = bgra[i * 4]; }
            o.Write(rgb);
        }
        foreach (var info in FrameFilter.All) Dump(info.Id + "-100", info.Kind, 1.0);
        Dump("crt-50", FilterKind.Crt, 0.5);
        Dump("vhs-50", FilterKind.Vhs, 0.5);
    }
}
