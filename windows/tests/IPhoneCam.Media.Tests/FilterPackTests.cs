using System.Text;

namespace IPhoneCam.Media.Tests;

public class FilterPackTests
{
    static FrameFilter NewF(Func<DateTime>? clock = null) => new() { Clock = clock ?? (() => new DateTime(2026, 12, 16, 14, 3, 22)) };

    static Nv12Image Copy(Nv12Image s)
    {
        var c = new Nv12Image { PtsUs = s.PtsUs };
        c.EnsureSize(s.Width, s.Height);
        Buffer.BlockCopy(s.Data, 0, c.Data, 0, s.Stride * s.Height * 3 / 2);
        return c;
    }

    static bool SameBytes(Nv12Image a, Nv12Image b) => a.Data.AsSpan(0, a.Stride * a.Height * 3 / 2).SequenceEqual(b.Data.AsSpan(0, b.Stride * b.Height * 3 / 2));

    static long RegionDiff(Nv12Image a, Nv12Image b, int x0, int y0, int x1, int y1)
    {
        long d = 0;
        for (int y = y0; y < y1; y++) for (int x = x0; x < x1; x++) d += Math.Abs(a.Data[y * a.Stride + x] - b.Data[y * b.Stride + x]);
        return d;
    }

    // ------------------------------------------------------------------ ghost trails

    [Fact]
    public void Ghost_leaves_a_trail_of_earlier_pictures_and_resets_when_the_size_changes()
    {
        var f = NewF();
        var a = TestScene.Make(640, 360, 1_000_000); var b = TestScene.Make(640, 360, 1_033_000);
        f.Apply(FilterKind.Ghost, 1, a, 1_000_000);
        // second picture is different (a bright square moved): the result still holds a part of the first
        for (int y = 100; y < 160; y++) for (int x = 300; x < 360; x++) b.Data[y * 640 + x] = 235;
        var plain = Copy(b);
        f.Apply(FilterKind.Ghost, 1, b, 1_033_000);
        Assert.False(SameBytes(plain, b));

        // a different size: the memory is dropped, the result equals a fresh filter on the same picture
        var small1 = TestScene.Make(320, 180, 1_066_000); var small2 = Copy(small1);
        f.Apply(FilterKind.Ghost, 1, small1, 1_066_000);
        NewF().Apply(FilterKind.Ghost, 1, small2, 1_066_000);
        Assert.True(SameBytes(small1, small2));

        // a stream that stopped for a while starts clean too
        var c1 = TestScene.Make(320, 180, 9_000_000); var c2 = Copy(c1);
        f.Apply(FilterKind.Ghost, 1, c1, 9_000_000);
        NewF().Apply(FilterKind.Ghost, 1, c2, 9_000_000);
        Assert.True(SameBytes(c1, c2));
    }

    // ------------------------------------------------------------------ time code and CCTV stamp

    [Fact]
    public void Camcorder_time_code_runs_from_when_the_filter_was_picked()
    {
        var src = TestScene.Make(1280, 720);
        var f = NewF();
        var first = Copy(src); f.Apply(FilterKind.Camcorder, 1, first, 50_000_000);
        var later = Copy(src); f.Apply(FilterKind.Camcorder, 1, later, 53_000_000);       // 3 s on, same blink phase
        var fresh = Copy(src); NewF().Apply(FilterKind.Camcorder, 1, fresh, 53_000_000);     // a new filter starts at 00:00:00:00
        // the time code sits bottom left
        Assert.True(RegionDiff(first, later, 60, 600, 400, 680) > 0, "time code did not change");
        Assert.Equal(0, RegionDiff(first, fresh, 60, 600, 400, 680));
        // and the red dot / REC top left blinks
        var on = Copy(src); NewF().Apply(FilterKind.Camcorder, 1, on, 0);
        var off = Copy(src); NewF().Apply(FilterKind.Camcorder, 1, off, 500_000);
        Assert.True(RegionDiff(on, off, 40, 40, 200, 100) > 0);
    }

    [Fact]
    public void Cctv_stamps_the_wall_clock()
    {
        var src = TestScene.Make(1280, 720);
        var a = Copy(src); NewF(() => new DateTime(2026, 1, 2, 3, 4, 5)).Apply(FilterKind.Cctv, 1, a, 1_000_000);
        var b = Copy(src); NewF(() => new DateTime(2026, 1, 2, 3, 4, 5)).Apply(FilterKind.Cctv, 1, b, 1_000_000);
        var c = Copy(src); NewF(() => new DateTime(2026, 1, 2, 3, 4, 6)).Apply(FilterKind.Cctv, 1, c, 1_000_000);
        Assert.True(SameBytes(a, b));
        Assert.True(RegionDiff(a, c, 40, 70, 500, 130) > 0);
        Assert.Equal(0, RegionDiff(a, c, 700, 400, 1200, 700));                      // everything else is the same
    }

    // ------------------------------------------------------------------ .cube LUTs

    static string Identity(int size, string header = "")
    {
        var sb = new StringBuilder(header).Append($"LUT_3D_SIZE {size}\n");
        for (int b = 0; b < size; b++) for (int g = 0; g < size; g++) for (int r = 0; r < size; r++)
            sb.Append((r / (double)(size - 1)).ToString("0.######")).Append(' ').Append((g / (double)(size - 1)).ToString("0.######")).Append(' ').Append((b / (double)(size - 1)).ToString("0.######")).Append('\n');
        return sb.ToString();
    }

    static string Invert(int size)
    {
        var sb = new StringBuilder($"TITLE \"Invert\"\nLUT_3D_SIZE {size}\n");
        for (int b = 0; b < size; b++) for (int g = 0; g < size; g++) for (int r = 0; r < size; r++)
            sb.Append((1 - r / (double)(size - 1)).ToString("0.######")).Append(' ').Append((1 - g / (double)(size - 1)).ToString("0.######")).Append(' ').Append((1 - b / (double)(size - 1)).ToString("0.######")).Append('\n');
        return sb.ToString();
    }

    [Theory]
    [InlineData(2)] [InlineData(17)] [InlineData(33)] [InlineData(65)]
    public void A_valid_cube_parses_at_every_size_and_identity_stays_identity(int size)
    {
        var lut = CubeLut.Parse(Identity(size, "# made by a test\nTITLE \"Plain\"\n"));
        Assert.Equal(size, lut.Size);
        Assert.Equal("Plain", lut.Title);
        lut.Sample(0.3, 0.6, 0.9, out var r, out var g, out var b);
        Assert.Equal(0.3, r, 3); Assert.Equal(0.6, g, 3); Assert.Equal(0.9, b, 3);
    }

    [Fact]
    public void The_title_falls_back_to_the_given_name_and_windows_line_endings_work()
    {
        var lut = CubeLut.Parse(Identity(2).Replace("\n", "\r\n"), "my grade");
        Assert.Equal("my grade", lut.Title);
    }

    [Fact]
    public void The_domain_scales_the_input()
    {
        // data is the identity over 0..1; with DOMAIN 0..2 an input of 1.0 lands in the middle of the cube
        var lut = CubeLut.Parse(Identity(5, "DOMAIN_MIN 0 0 0\nDOMAIN_MAX 2 2 2\n"));
        lut.Sample(1.0, 2.0, 0.0, out var r, out var g, out var b);
        Assert.Equal(0.5, r, 3); Assert.Equal(1.0, g, 3); Assert.Equal(0.0, b, 3);
        Assert.Equal(new[] { 2.0, 2.0, 2.0 }, lut.DomainMax);
    }

    [Theory]
    [InlineData("", "LUT_3D_SIZE")]
    [InlineData("TITLE \"x\"\n0 0 0\n", "before LUT_3D_SIZE")]
    [InlineData("LUT_1D_SIZE 4\n0 0 0\n", "1D")]
    [InlineData("LUT_3D_SIZE 1\n0 0 0\n", "not supported")]
    [InlineData("LUT_3D_SIZE 66\n", "not supported")]
    [InlineData("LUT_3D_SIZE abc\n", "whole number")]
    [InlineData("LUT_3D_SIZE 2\n0 0 0\n1 1 1\n", "Expected 8 entries")]
    [InlineData("LUT_3D_SIZE 2\n0 0 0\n0 0 0\n0 0 0\n0 0 0\n0 0 0\n0 0 0\n0 0 0\n0 0 x\n", "not a number")]
    [InlineData("LUT_3D_SIZE 2\n0 0\n", "three numbers")]
    [InlineData("WHATEVER 3\n", "unknown keyword")]
    [InlineData("DOMAIN_MIN 1 1 1\nDOMAIN_MAX 0 0 0\nLUT_3D_SIZE 2\n0 0 0\n0 0 1\n0 1 0\n0 1 1\n1 0 0\n1 0 1\n1 1 0\n1 1 1\n", "DOMAIN_MAX")]
    public void A_bad_cube_is_refused_with_a_clear_message(string text, string part)
    {
        var e = Assert.Throws<CubeLutException>(() => CubeLut.Parse(text));
        Assert.Contains(part, e.Message);
    }

    [Fact]
    public void Too_many_entries_are_refused()
    {
        var e = Assert.Throws<CubeLutException>(() => CubeLut.Parse(Identity(2) + "0 0 0\n"));
        Assert.Contains("More than 8", e.Message);
    }

    [Fact]
    public void Loading_a_missing_or_huge_file_says_so()
    {
        Assert.Contains("does not exist", Assert.Throws<CubeLutException>(() => CubeLut.Load(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".cube"))).Message);
    }

    [Fact]
    public void An_identity_lut_leaves_the_picture_alone_and_an_invert_lut_inverts_it()
    {
        var src = TestScene.Make(640, 360);
        var id = Copy(src);
        new FrameFilter { ActiveLut = CubeLut.Parse(Identity(33)) }.Apply(FilterKind.Lut, 1, id, 0);
        long d = 0; int n = src.Stride * src.Height * 3 / 2;
        for (int i = 0; i < n; i++) d += Math.Abs(src.Data[i] - id.Data[i]);
        Assert.True(d < n * 3L / 2, $"identity moved the picture by {d / (double)n:0.00} per byte");

        var white = new Nv12Image(); white.EnsureSize(64, 64);
        white.Data.AsSpan(0, 64 * 64).Fill(235); white.Data.AsSpan(64 * 64, 64 * 32).Fill(128);
        var inv = new FrameFilter { ActiveLut = CubeLut.Parse(Invert(17)) };
        var w2 = Copy(white); inv.Apply(FilterKind.Lut, 1, w2, 0);
        Assert.InRange((int)w2.Data[0], 16, 30);                                    // white became (nearly) black
        var half = Copy(white); inv.Apply(FilterKind.Lut, 0.5, half, 0);
        Assert.InRange((int)half.Data[0], 110, 140);                                // half way between the two
        var none = Copy(white); new FrameFilter().Apply(FilterKind.Lut, 1, none, 0);  // no LUT loaded: nothing happens
        Assert.True(SameBytes(white, none));
    }

    [Fact]
    public void Lut_ids_resolve_to_the_lut_kind()
    {
        Assert.Equal(FilterKind.Lut, FrameFilter.KindOf("lut:Teal.cube"));
        Assert.Null(FrameFilter.Find("lut:Teal.cube"));
    }

    [Fact]
    public void Lut_apply_is_fast_at_4k()
    {
        var img = TestScene.Make(3840, 2160);
        var f = new FrameFilter { ActiveLut = CubeLut.Parse(Invert(33)) };
        var work = Copy(img);
        f.Apply(FilterKind.Lut, 1, work, 0);                                          // builds the table
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 5; i++) { Buffer.BlockCopy(img.Data, 0, work.Data, 0, img.Data.Length); f.Apply(FilterKind.Lut, 1, work, 0); }
        Assert.True(sw.Elapsed.TotalMilliseconds / 5 < 50, $"{sw.Elapsed.TotalMilliseconds / 5:0.0} ms");
    }
}
