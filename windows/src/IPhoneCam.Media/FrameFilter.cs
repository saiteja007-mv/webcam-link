using System.Runtime.CompilerServices;

namespace IPhoneCam.Media;

public enum FilterKind
{
    None, Crt, Vhs, BwTv, Film, Sepia, Noir, TealOrange, Warm, Cool,
    Glitch, Pixel, Comic, Thermal, NightVision, Enhance, Sharpen, SoftSkin, Vignette,
    // Creator overlays
    Camcorder, Cctv, Polaroid, Projector,
    // Retro screens
    GameBoy, Ascii, Matrix, Halftone, LedWall, Teletext, Cga,
    // Sci-fi / glow
    Hologram, Neon, Dreamy, Ghost,
    // Art / lens
    Sketch, Oil, Duotone, PopArt, TiltShift, Fisheye, Kaleidoscope,
    /// <summary>A 3D LUT from a .cube file (FrameFilter.ActiveLut).</summary>
    Lut,
}

/// <summary>A filter as the user sees it. <see cref="Id"/> is what settings store.</summary>
public sealed record FilterInfo(string Id, string Name, string Group, FilterKind Kind);

/// <summary>
/// Camera filters on a decoded NV12 picture, in place, on the CPU. Strength 0 leaves the picture alone, 1 is the full effect
/// (every filter blends its result with the original, so it is a smooth fade). Moving filters take their time from the
/// frame's pts, so the same pts always gives the same picture. One instance per camera: it keeps a scratch copy of the
/// picture for the filters that look at neighbours or move pixels. Not thread safe; call from one thread at a time.
/// </summary>
public sealed partial class FrameFilter
{
    public static readonly IReadOnlyList<FilterInfo> All =
    [
        new("none", "None", "", FilterKind.None),
        new("crt", "Old CRT TV", "Retro TV", FilterKind.Crt),
        new("vhs", "VHS tape", "Retro TV", FilterKind.Vhs),
        new("bwtv", "Black & white TV", "Retro TV", FilterKind.BwTv),
        new("film", "Vintage film", "Film", FilterKind.Film),
        new("sepia", "Sepia", "Film", FilterKind.Sepia),
        new("noir", "Noir", "Film", FilterKind.Noir),
        new("tealorange", "Teal & orange", "Film", FilterKind.TealOrange),
        new("warm", "Warm", "Film", FilterKind.Warm),
        new("cool", "Cool", "Film", FilterKind.Cool),
        new("glitch", "Glitch", "Fun", FilterKind.Glitch),
        new("pixel", "Pixel / 8-bit", "Fun", FilterKind.Pixel),
        new("comic", "Comic", "Fun", FilterKind.Comic),
        new("thermal", "Thermal", "Fun", FilterKind.Thermal),
        new("nightvision", "Night vision", "Fun", FilterKind.NightVision),
        new("enhance", "Enhance", "Clean-up", FilterKind.Enhance),
        new("sharpen", "Sharpen", "Clean-up", FilterKind.Sharpen),
        new("softskin", "Soft skin", "Clean-up", FilterKind.SoftSkin),
        new("vignette", "Vignette", "Clean-up", FilterKind.Vignette),
        new("camcorder", "Camcorder", "Creator", FilterKind.Camcorder),
        new("cctv", "CCTV camera", "Creator", FilterKind.Cctv),
        new("polaroid", "Polaroid", "Creator", FilterKind.Polaroid),
        new("projector", "Old film projector", "Creator", FilterKind.Projector),
        new("gameboy", "Game Boy", "Retro screens", FilterKind.GameBoy),
        new("ascii", "ASCII", "Retro screens", FilterKind.Ascii),
        new("matrix", "Matrix code", "Retro screens", FilterKind.Matrix),
        new("halftone", "Halftone newspaper", "Retro screens", FilterKind.Halftone),
        new("ledwall", "LED dot wall", "Retro screens", FilterKind.LedWall),
        new("teletext", "Teletext", "Retro screens", FilterKind.Teletext),
        new("cga", "CGA", "Retro screens", FilterKind.Cga),
        new("hologram", "Hologram", "Sci-fi", FilterKind.Hologram),
        new("neon", "Neon edges", "Sci-fi", FilterKind.Neon),
        new("dreamy", "Dreamy glow", "Sci-fi", FilterKind.Dreamy),
        new("ghost", "Ghost trails", "Sci-fi", FilterKind.Ghost),
        new("sketch", "Pencil sketch", "Art", FilterKind.Sketch),
        new("oil", "Oil paint", "Art", FilterKind.Oil),
        new("duotone", "Duotone", "Art", FilterKind.Duotone),
        new("popart", "Pop-art 4-up", "Art", FilterKind.PopArt),
        new("tiltshift", "Tilt-shift", "Art", FilterKind.TiltShift),
        new("fisheye", "Fisheye", "Art", FilterKind.Fisheye),
        new("kaleidoscope", "Kaleidoscope", "Art", FilterKind.Kaleidoscope),
    ];

    /// <summary>The tab names of the gallery, in order ("My LUTs" last; it is filled from the user's .cube files).</summary>
    public static readonly IReadOnlyList<string> Groups = ["Retro TV", "Film", "Fun", "Clean-up", "Creator", "Retro screens", "Sci-fi", "Art", "My LUTs"];

    /// <summary>Id prefix of imported LUT filters ("lut:" + file name).</summary>
    public const string LutPrefix = "lut:";

    public static FilterInfo? Find(string? id) => id is null ? null : All.FirstOrDefault(f => f.Id == id);
    public static FilterKind KindOf(string? id) =>
        id is not null && id.StartsWith(LutPrefix, StringComparison.Ordinal) ? FilterKind.Lut : Find(id)?.Kind ?? FilterKind.None;

    byte[] _scratch = [];
    float[] _colU = [], _colU2 = [];
    int[] _rowShift = [];
    byte[] _rowFlag = [];

    /// <summary>Filters <paramref name="img"/> in place. Returns false when nothing was done (None or strength 0).</summary>
    public bool Apply(FilterKind kind, double strength, Nv12Image img, long ptsUs)
    {
        if (kind == FilterKind.None || !(strength > 0)) return false;
        int w = img.Width & ~1, h = img.Height & ~1;
        if (w < 4 || h < 4 || img.Stride < w || img.Data.Length < img.Stride * img.Height * 3 / 2) return false;

        var c = new C
        {
            D = img.Data, St = img.Stride, W = w, H = h, UvO = img.Stride * img.Height,
            S256 = (int)Math.Round(Math.Clamp(strength, 0, 1) * 256), T = ptsUs / 1e6f, Td = ptsUs / 1e6, PtsUs = ptsUs, Seed = (int)(ptsUs / 16667),
        };
        TrackKind(kind, ptsUs);
        if (kind >= FilterKind.Camcorder)
        {
            if (kind == FilterKind.Lut && ActiveLut is null) return false;
            if (c.W >= 16 && c.H >= 16) ApplyPack(kind, c, img);
            return true;
        }
        if (NeedsCopy(kind))
        {
            int len = img.Stride * img.Height * 3 / 2;
            if (_scratch.Length < len) _scratch = new byte[len];
            Buffer.BlockCopy(img.Data, 0, _scratch, 0, len);
            c.S = _scratch;
        }
        else c.S = img.Data;

        Action<C, int, int> band = kind switch
        {
            FilterKind.Crt => Crt, FilterKind.Vhs => Vhs, FilterKind.BwTv => BwTv, FilterKind.Film => Film,
            FilterKind.Sepia => Sepia, FilterKind.Noir => Noir, FilterKind.TealOrange => TealOrange,
            FilterKind.Warm => Warm, FilterKind.Cool => Cool, FilterKind.Glitch => Glitch, FilterKind.Pixel => Pixel,
            FilterKind.Comic => Comic, FilterKind.Thermal => Thermal, FilterKind.NightVision => NightVision,
            FilterKind.Enhance => Enhance, FilterKind.Sharpen => Sharpen, FilterKind.SoftSkin => SoftSkin,
            FilterKind.Vignette => Vignette, _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        if (kind is FilterKind.Crt or FilterKind.Vignette or FilterKind.BwTv or FilterKind.Film or FilterKind.NightVision) PrepColumns(c);
        if (kind is FilterKind.Vhs) PrepVhs(c);
        if (kind is FilterKind.Glitch) PrepGlitch(c);
        c.ColU = _colU; c.ColU2 = _colU2; c.RowShift = _rowShift; c.RowFlag = _rowFlag;

        int uvRows = h / 2, per = 16, bands = (uvRows + per - 1) / per;
        Parallel.For(0, bands, b => band(c, b * per, Math.Min(uvRows, b * per + per)));
        if (kind == FilterKind.Film) Dust(c);
        return true;
    }

    static bool NeedsCopy(FilterKind k) => k is FilterKind.Crt or FilterKind.Vhs or FilterKind.Glitch or FilterKind.Pixel
        or FilterKind.Comic or FilterKind.Sharpen or FilterKind.SoftSkin;

    // ------------------------------------------------------------------ shared

    sealed class C
    {
        public byte[] D = [], S = [];
        public int St, W, H, UvO, S256, Seed;
        public float T;
        public double Td;
        public long PtsUs;
        public float[] ColU = [], ColU2 = [];
        public int[] RowShift = [];
        public byte[] RowFlag = [];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int Mx(int a, int b, int s) => a + (((b - a) * s + 128) >> 8);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static byte ClY(int v) => (byte)(v < 16 ? 16 : v > 235 ? 235 : v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static byte ClC(int v) => (byte)(v < 16 ? 16 : v > 240 ? 240 : v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int Hash(int x, int y, int seed)
    {
        uint h = (uint)x * 374761393u + (uint)y * 668265263u + (uint)seed * 2246822519u;
        h = (h ^ (h >> 13)) * 1274126177u;
        return (int)(h ^ (h >> 16));
    }
    /// <summary>Noise in [-128, 127].</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int Noise(int x, int y, int seed) => ((Hash(x, y, seed) >> 8) & 0xFF) - 128;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int Cl(int v, int lo, int hi) => v < lo ? lo : v > hi ? hi : v;

    /// <summary>Per-column helpers for the radial filters: u = -1..1 across the picture and u squared.</summary>
    void PrepColumns(C c)
    {
        if (_colU.Length < c.W) { _colU = new float[c.W]; _colU2 = new float[c.W]; }
        for (int x = 0; x < c.W; x++) { float u = (x + 0.5f) / c.W * 2 - 1; _colU[x] = u; _colU2[x] = u * u; }
    }

    /// <summary>The luma rows of UV row r are 2r and 2r+1; these offsets are the start of each luma row and of the UV row.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static (int a, int b, int u) Rows(C c, int r) => (2 * r * c.St, (2 * r + 1) * c.St, c.UvO + r * c.St);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static float Vig(float u2, float v2, float k) => 1f - k * (u2 + v2) * 0.5f;

    // ------------------------------------------------------------------ colour filters (pointwise)

    /// <summary>One pass over 2x2 blocks: <paramref name="f"/> gets the four luma values and the chroma and returns the new values.</summary>
    delegate void BlockFn(int y00, int y01, int y10, int y11, int u, int v, int x, int y, out int ny00, out int ny01, out int ny10, out int ny11, out int nu, out int nv);

    static void Blocks(C c, int r0, int r1, BlockFn f)
    {
        var D = c.D; int s = c.S256, w = c.W;
        for (int r = r0; r < r1; r++)
        {
            var (a, b, uo) = Rows(c, r);
            for (int x = 0; x < w; x += 2)
            {
                int y00 = D[a + x], y01 = D[a + x + 1], y10 = D[b + x], y11 = D[b + x + 1], u = D[uo + x], v = D[uo + x + 1];
                f(y00, y01, y10, y11, u, v, x, 2 * r, out var n00, out var n01, out var n10, out var n11, out var nu, out var nv);
                D[a + x] = ClY(Mx(y00, n00, s)); D[a + x + 1] = ClY(Mx(y01, n01, s));
                D[b + x] = ClY(Mx(y10, n10, s)); D[b + x + 1] = ClY(Mx(y11, n11, s));
                D[uo + x] = ClC(Mx(u, nu, s)); D[uo + x + 1] = ClC(Mx(v, nv, s));
            }
        }
    }

    static void Sepia(C c, int r0, int r1) => Blocks(c, r0, r1, (int y00, int y01, int y10, int y11, int u, int v, int x, int y, out int n00, out int n01, out int n10, out int n11, out int nu, out int nv) =>
    { n00 = y00; n01 = y01; n10 = y10; n11 = y11; nu = 104; nv = 150; });

    static readonly byte[] NoirLut = BuildLut(t => 0.5f + (t - 0.5f) * 1.5f + 0.1f * MathF.Sin((t - 0.5f) * 6.2832f) * -0.5f);
    static void Noir(C c, int r0, int r1) => Blocks(c, r0, r1, (int y00, int y01, int y10, int y11, int u, int v, int x, int y, out int n00, out int n01, out int n10, out int n11, out int nu, out int nv) =>
    { n00 = NoirLut[y00]; n01 = NoirLut[y01]; n10 = NoirLut[y10]; n11 = NoirLut[y11]; nu = 128; nv = 128; });

    /// <summary>A luma curve: t in 0..1 (limited range) to 0..1, as a 256 entry table.</summary>
    static byte[] BuildLut(Func<float, float> curve)
    {
        var lut = new byte[256];
        for (int i = 0; i < 256; i++) lut[i] = ClY((int)MathF.Round(16 + 219 * Math.Clamp(curve(Math.Clamp((i - 16) / 219f, 0, 1)), 0, 1)));
        return lut;
    }

    static void Warm(C c, int r0, int r1) => Blocks(c, r0, r1, (int y00, int y01, int y10, int y11, int u, int v, int x, int y, out int n00, out int n01, out int n10, out int n11, out int nu, out int nv) =>
    { n00 = y00; n01 = y01; n10 = y10; n11 = y11; nu = u - 11; nv = v + 9; });

    static void Cool(C c, int r0, int r1) => Blocks(c, r0, r1, (int y00, int y01, int y10, int y11, int u, int v, int x, int y, out int n00, out int n01, out int n10, out int n11, out int nu, out int nv) =>
    { n00 = y00; n01 = y01; n10 = y10; n11 = y11; nu = u + 11; nv = v - 7; });

    static readonly byte[] TealLut = BuildLut(t => t + 0.12f * MathF.Sin((t - 0.5f) * 6.2832f) * -0.5f + (t - 0.5f) * 0.1f);
    static void TealOrange(C c, int r0, int r1) => Blocks(c, r0, r1, (int y00, int y01, int y10, int y11, int u, int v, int x, int y, out int n00, out int n01, out int n10, out int n11, out int nu, out int nv) =>
    {
        int avg = (y00 + y01 + y10 + y11) >> 2;
        int t = Cl((avg - 16) * 256 / 219, 0, 256);           // 0 shadow .. 256 highlight
        nu = u + (((256 - t) * 22 - t * 20) >> 8);              // shadows toward teal (U up), highlights toward orange (U down)
        nv = v + ((-(256 - t) * 16 + t * 20) >> 8);
        n00 = TealLut[y00]; n01 = TealLut[y01]; n10 = TealLut[y10]; n11 = TealLut[y11];
    });

    static readonly byte[] EnhanceLut = BuildLut(t => 0.5f + (t - 0.5f) * 1.18f + 0.02f);
    static void Enhance(C c, int r0, int r1) => Blocks(c, r0, r1, (int y00, int y01, int y10, int y11, int u, int v, int x, int y, out int n00, out int n01, out int n10, out int n11, out int nu, out int nv) =>
    {
        n00 = EnhanceLut[y00]; n01 = EnhanceLut[y01]; n10 = EnhanceLut[y10]; n11 = EnhanceLut[y11];
        nu = 128 + (u - 128) * 13 / 10; nv = 128 + (v - 128) * 13 / 10;
    });

    static readonly byte[] ThermalY = new byte[256], ThermalU = new byte[256], ThermalV = new byte[256];
    static FrameFilter()
    {
        (float t, float r, float g, float b)[] stops = [(0, 0, 0, 20), (0.2f, 10, 0, 130), (0.4f, 130, 0, 160), (0.6f, 225, 30, 30), (0.8f, 255, 150, 0), (0.92f, 255, 255, 60), (1, 255, 255, 255)];
        for (int i = 0; i < 256; i++)
        {
            float t = Math.Clamp((i - 16) / 219f, 0, 1);
            int k = 0; while (k < stops.Length - 2 && t > stops[k + 1].t) k++;
            var (t0, r0, g0, b0) = stops[k]; var (t1, r1, g1, b1) = stops[k + 1];
            float f = (t - t0) / (t1 - t0);
            float r = r0 + (r1 - r0) * f, g = g0 + (g1 - g0) * f, b = b0 + (b1 - b0) * f;
            ThermalY[i] = ClY((int)(16 + 0.257f * r + 0.504f * g + 0.098f * b));
            ThermalU[i] = ClC((int)(128 - 0.148f * r - 0.291f * g + 0.439f * b));
            ThermalV[i] = ClC((int)(128 + 0.439f * r - 0.368f * g - 0.071f * b));
        }
    }
    static void Thermal(C c, int r0, int r1) => Blocks(c, r0, r1, (int y00, int y01, int y10, int y11, int u, int v, int x, int y, out int n00, out int n01, out int n10, out int n11, out int nu, out int nv) =>
    {
        int avg = (y00 + y01 + y10 + y11) >> 2;
        n00 = ThermalY[y00]; n01 = ThermalY[y01]; n10 = ThermalY[y10]; n11 = ThermalY[y11];
        nu = ThermalU[avg]; nv = ThermalV[avg];
    });

    // ------------------------------------------------------------------ luma-radial / noise filters (still pointwise)

    static void Vignette(C c, int r0, int r1)
    {
        var D = c.D; int w = c.W, h = c.H, s = c.S256; var cu2 = c.ColU2;
        for (int y = 2 * r0; y < 2 * r1; y++)
        {
            float v = (y + 0.5f) / h * 2 - 1, v2 = v * v; int o = y * c.St;
            for (int x = 0; x < w; x++)
            {
                int y0 = D[o + x];
                int n = 16 + (int)((y0 - 16) * Math.Max(0f, Vig(cu2[x], v2, 1.0f)));
                D[o + x] = ClY(Mx(y0, n, s));
            }
        }
    }

    static void NightVision(C c, int r0, int r1)
    {
        var D = c.D; int w = c.W, h = c.H, s = c.S256, seed = c.Seed; var cu2 = c.ColU2;
        for (int r = r0; r < r1; r++)
        {
            var (a, b, uo) = Rows(c, r);
            for (int x = 0; x < w; x += 2)
            {
                for (int dy = 0; dy < 2; dy++)
                    for (int dx = 0; dx < 2; dx++)
                    {
                        int o = (dy == 0 ? a : b) + x + dx, yy = 2 * r + dy, xx = x + dx;
                        float v = (yy + 0.5f) / h * 2 - 1;
                        float vig = Math.Max(0.05f, Vig(cu2[xx], v * v, 1.4f));
                        int y0 = D[o];
                        int n = 16 + (int)(((y0 - 16) * 1.6f + 30 + Noise(xx, yy, seed) * 0.16f) * vig);
                        D[o] = ClY(Mx(y0, n, s));
                    }
                int u = D[uo + x], vv = D[uo + x + 1];
                D[uo + x] = ClC(Mx(u, 78, s)); D[uo + x + 1] = ClC(Mx(vv, 66, s));
            }
        }
    }

    static void BwTv(C c, int r0, int r1)
    {
        var D = c.D; int w = c.W, h = c.H, s = c.S256, seed = c.Seed; var cu2 = c.ColU2;
        int period = Math.Max(3, h / 240);
        for (int r = r0; r < r1; r++)
        {
            var (a, b, uo) = Rows(c, r);
            for (int x = 0; x < w; x += 2)
            {
                for (int dy = 0; dy < 2; dy++)
                    for (int dx = 0; dx < 2; dx++)
                    {
                        int yy = 2 * r + dy, xx = x + dx, o = (dy == 0 ? a : b) + xx;
                        float scan = 0.82f + 0.18f * MathF.Cos(6.2832f * yy / period);
                        float v = (yy + 0.5f) / h * 2 - 1;
                        float vig = Math.Max(0.1f, Vig(cu2[xx], v * v, 0.9f));
                        int y0 = D[o];
                        int n = 16 + (int)(((y0 - 16) * 1.12f + Noise(xx, yy, seed) * 0.11f) * scan * vig);
                        D[o] = ClY(Mx(y0, n, s));
                    }
                D[uo + x] = ClC(Mx(D[uo + x], 128, s)); D[uo + x + 1] = ClC(Mx(D[uo + x + 1], 128, s));
            }
        }
    }

    static void Film(C c, int r0, int r1)
    {
        var D = c.D; int w = c.W, h = c.H, s = c.S256, seed = c.Seed; var cu2 = c.ColU2;
        for (int r = r0; r < r1; r++)
        {
            var (a, b, uo) = Rows(c, r);
            for (int x = 0; x < w; x += 2)
            {
                for (int dy = 0; dy < 2; dy++)
                    for (int dx = 0; dx < 2; dx++)
                    {
                        int yy = 2 * r + dy, xx = x + dx, o = (dy == 0 ? a : b) + xx;
                        float v = (yy + 0.5f) / h * 2 - 1;
                        float vig = Math.Max(0.3f, Vig(cu2[xx], v * v, 0.55f));
                        int y0 = D[o];
                        // faded blacks, soft contrast, grain
                        int n = 16 + (int)(((y0 - 16) * 0.88f + 14 + Noise(xx, yy, seed) * 0.10f) * vig);
                        D[o] = ClY(Mx(y0, n, s));
                    }
                int u = D[uo + x], vv = D[uo + x + 1];
                D[uo + x] = ClC(Mx(u, 128 + (u - 128) * 9 / 10 - 7, s)); D[uo + x + 1] = ClC(Mx(vv, 128 + (vv - 128) * 9 / 10 + 8, s));
            }
        }
    }

    /// <summary>A few dust specks and a hair, different every few frames. Drawn after the bands, serial and tiny.</summary>
    static void Dust(C c)
    {
        if (c.W < 16 || c.H < 16) return;
        int slot = c.Seed / 4;
        for (int i = 0; i < 4; i++)
        {
            if ((Hash(slot, i, 77) & 0xFF) > 90) continue;
            int x = (int)((uint)Hash(slot, i, 1) % (uint)(c.W - 6)) + 2, y = (int)((uint)Hash(slot, i, 2) % (uint)(c.H - 6)) + 2;
            int len = 1 + (Hash(slot, i, 3) & 3);
            for (int dy = 0; dy < len; dy++)
                for (int dx = 0; dx < 2; dx++)
                {
                    int o = (y + dy) * c.St + x + dx;
                    c.D[o] = ClY(Mx(c.D[o], 225, c.S256));
                }
        }
    }

    // ------------------------------------------------------------------ neighbourhood filters

    static void Sharpen(C c, int r0, int r1)
    {
        var D = c.D; var S = c.S; int w = c.W, h = c.H, st = c.St, s = c.S256;
        for (int y = Math.Max(1, 2 * r0); y < Math.Min(h - 1, 2 * r1); y++)
        {
            int o = y * st;
            for (int x = 1; x < w - 1; x++)
            {
                int y0 = S[o + x];
                int blur = (S[o + x - 1] + S[o + x + 1] + S[o + x - st] + S[o + x + st] + 4 * y0) >> 3;
                D[o + x] = ClY(Mx(y0, y0 + (y0 - blur) * 7 / 4, s));
            }
        }
    }

    static readonly byte[] SkinW = BuildSkinWeights();
    static byte[] BuildSkinWeights()
    {
        var t = new byte[256];
        for (int d = 0; d < 256; d++) t[d] = (byte)Math.Max(0, 16 - d * 16 / 28); // weight 16 at no difference, 0 at 28 and beyond
        return t;
    }
    static void SoftSkin(C c, int r0, int r1)
    {
        var D = c.D; var S = c.S; int w = c.W, h = c.H, st = c.St, s = c.S256;
        for (int y = Math.Max(2, 2 * r0); y < Math.Min(h - 2, 2 * r1); y++)
        {
            int o = y * st;
            for (int x = 2; x < w - 2; x++)
            {
                int p = S[o + x], sum = p * 24, wsum = 24;
                // eight neighbours (distance 1 and 2 along both axes), weighted by how close they are in brightness
                int q = S[o + x - 1], wt = SkinW[Math.Abs(q - p)]; sum += q * wt; wsum += wt;
                q = S[o + x + 1]; wt = SkinW[Math.Abs(q - p)]; sum += q * wt; wsum += wt;
                q = S[o + x - st]; wt = SkinW[Math.Abs(q - p)]; sum += q * wt; wsum += wt;
                q = S[o + x + st]; wt = SkinW[Math.Abs(q - p)]; sum += q * wt; wsum += wt;
                q = S[o + x - 2]; wt = SkinW[Math.Abs(q - p)]; sum += q * wt; wsum += wt;
                q = S[o + x + 2]; wt = SkinW[Math.Abs(q - p)]; sum += q * wt; wsum += wt;
                q = S[o + x - 2 * st]; wt = SkinW[Math.Abs(q - p)]; sum += q * wt; wsum += wt;
                q = S[o + x + 2 * st]; wt = SkinW[Math.Abs(q - p)]; sum += q * wt; wsum += wt;
                D[o + x] = ClY(Mx(p, sum / wsum, s));
            }
        }
    }

    static readonly byte[] ComicLut = BuildLut(t => MathF.Round(t * 4.2f) / 4.2f);
    static void Comic(C c, int r0, int r1)
    {
        var D = c.D; var S = c.S; int w = c.W, h = c.H, st = c.St, s = c.S256;
        for (int r = r0; r < r1; r++)
        {
            var (a, b, uo) = Rows(c, r);
            for (int dy = 0; dy < 2; dy++)
            {
                int yy = 2 * r + dy, o = yy * st;
                for (int x = 0; x < w; x++)
                {
                    int y0 = S[o + x], n = ComicLut[y0];
                    if (yy > 0 && yy < h - 1 && x > 0 && x < w - 1)
                    {
                        int gx = S[o + x + 1 + st] + 2 * S[o + x + 1] + S[o + x + 1 - st] - S[o + x - 1 + st] - 2 * S[o + x - 1] - S[o + x - 1 - st];
                        int gy = S[o + x - 1 + st] + 2 * S[o + x + st] + S[o + x + 1 + st] - S[o + x - 1 - st] - 2 * S[o + x - st] - S[o + x + 1 - st];
                        if (Math.Abs(gx) + Math.Abs(gy) > 110) n = 16;
                    }
                    D[o + x] = ClY(Mx(y0, n, s));
                }
            }
            for (int x = 0; x < w; x += 2)
            {
                int u = S[uo + x], v = S[uo + x + 1];
                D[uo + x] = ClC(Mx(u, 128 + (u - 128) * 14 / 10, s)); D[uo + x + 1] = ClC(Mx(v, 128 + (v - 128) * 14 / 10, s));
            }
        }
    }

    static void Pixel(C c, int r0, int r1)
    {
        var D = c.D; var S = c.S; int w = c.W, h = c.H, st = c.St, s = c.S256;
        int bs = Math.Max(4, (h / 90) & ~1);
        for (int r = r0; r < r1; r++)
        {
            var (a, b, uo) = Rows(c, r);
            for (int dy = 0; dy < 2; dy++)
            {
                int yy = 2 * r + dy, o = yy * st, cy = Math.Min(h - 1, yy / bs * bs + bs / 2);
                for (int x = 0; x < w; x++)
                {
                    int cx = Math.Min(w - 1, x / bs * bs + bs / 2);
                    int q = (S[cy * st + cx] - 16) * 5 + 110; q = Math.Clamp(q, 0, 1094) / 219;
                    D[o + x] = ClY(Mx(S[o + x], 16 + q * 219 / 5, s));
                }
            }
            int ucy = Math.Min(h - 1, 2 * r / bs * bs + bs / 2) / 2;
            for (int x = 0; x < w; x += 2)
            {
                int cx = Math.Min(w - 1, x / bs * bs + bs / 2) & ~1;
                int u = S[c.UvO + ucy * st + cx], v = S[c.UvO + ucy * st + cx + 1];
                // Chroma in steps of 12 around neutral, slightly boosted: keeps hues (5 coarse bins over 0-255 turned skin grey).
                int uq = 128 + ((u - 128) * 13 / 10 + 1206) / 12 * 12 - 1200, vq = 128 + ((v - 128) * 13 / 10 + 1206) / 12 * 12 - 1200;
                D[uo + x] = ClC(Mx(S[uo + x], uq, s)); D[uo + x + 1] = ClC(Mx(S[uo + x + 1], vq, s));
            }
        }
    }

    // ------------------------------------------------------------------ moving / geometry filters

    void PrepVhs(C c)
    {
        if (_rowShift.Length < c.H) { _rowShift = new int[c.H]; _rowFlag = new byte[c.H]; }
        float sc = Math.Max(1f, c.W / 640f);
        for (int y = 0; y < c.H; y++)
        {
            float wob = MathF.Sin(y * 0.031f + c.T * 7f) * 1.3f + MathF.Sin(y * 0.173f + c.T * 23f) * 0.8f;
            _rowShift[y] = (int)(wob * sc);
            _rowFlag[y] = 0;
        }
        for (int i = 0; i < 2; i++)                                    // tracking bands drifting up the picture
        {
            float centre = ((c.T * 0.17f + 0.41f * i) % 1f) * c.H; int half = Math.Max(3, c.H / 45);
            for (int y = Math.Max(0, (int)centre - half); y < Math.Min(c.H, (int)centre + half); y++)
            { _rowShift[y] += (int)(c.W / 28f * MathF.Sin(y * 0.9f + c.T * 40f)); _rowFlag[y] = 1; }
        }
        for (int y = c.H - Math.Max(2, c.H / 40); y < c.H; y++) { _rowShift[y] += c.W / 14; _rowFlag[y] = 1; } // head-switching noise
    }

    static void Vhs(C c, int r0, int r1)
    {
        var D = c.D; var S = c.S; int w = c.W, st = c.St, s = c.S256, seed = c.Seed;
        int delay = Math.Max(2, w / 110);
        for (int r = r0; r < r1; r++)
        {
            var (_, _, uo) = Rows(c, r);
            for (int dy = 0; dy < 2; dy++)
            {
                int yy = 2 * r + dy, o = yy * st, sh = c.RowShift[yy];
                bool noisy = c.RowFlag[yy] != 0;
                for (int x = 0; x < w; x++)
                {
                    int y0 = S[o + x], n = S[o + Cl(x - sh, 0, w - 1)];
                    if (noisy) n += Noise(x, yy, seed) / 2;
                    D[o + x] = ClY(Mx(y0, n, s));
                }
            }
            int csh = c.RowShift[2 * r] / 2 + delay / 2;
            for (int x = 0; x < w; x += 2)
            {
                int cc = x / 2 - csh, last = w / 2 - 1;
                int u = 0, v = 0;
                for (int k = -1; k <= 1; k++) { int ci = Cl(cc + k * 2, 0, last) * 2; u += S[uo + ci]; v += S[uo + ci + 1]; }
                u /= 3; v /= 3;
                int u0 = S[uo + x], v0 = S[uo + x + 1];
                D[uo + x] = ClC(Mx(u0, 128 + (u - 128) * 82 / 100, s)); D[uo + x + 1] = ClC(Mx(v0, 128 + (v - 128) * 82 / 100, s));
            }
        }
    }

    void PrepGlitch(C c)
    {
        if (_rowShift.Length < c.H) { _rowShift = new int[c.H]; _rowFlag = new byte[c.H]; }
        Array.Clear(_rowShift, 0, c.H); Array.Clear(_rowFlag, 0, c.H);
        int slot = (int)(c.T * 10);                                   // the picture changes ten times a second
        if ((Hash(slot, 5, 9) & 0xFF) > 95) return;                    // about 37 % of the slots carry a glitch
        int n = 3 + (Hash(slot, 6, 9) & 3);
        for (int i = 0; i < n; i++)
        {
            int y0 = (int)((uint)Hash(slot, i, 10) % (uint)c.H), hh = Math.Max(2, c.H / (8 + (Hash(slot, i, 11) & 15)));
            int sh = (Hash(slot, i, 12) % (c.W / 6 + 1));
            for (int y = y0; y < Math.Min(c.H, y0 + hh); y++) { _rowShift[y] = sh; _rowFlag[y] = 1; }
        }
    }

    static void Glitch(C c, int r0, int r1)
    {
        var D = c.D; var S = c.S; int w = c.W, st = c.St, s = c.S256;
        bool burst = false;
        for (int y = 0; y < c.H && !burst; y++) burst = c.RowFlag[y] != 0;
        int split = burst ? Math.Max(2, w / 60) & ~1 : 0;
        if (!burst) return;
        for (int r = r0; r < r1; r++)
        {
            var (_, _, uo) = Rows(c, r);
            for (int dy = 0; dy < 2; dy++)
            {
                int yy = 2 * r + dy, o = yy * st, sh = c.RowShift[yy];
                for (int x = 0; x < w; x++)
                    D[o + x] = ClY(Mx(S[o + x], S[o + Cl(x - sh, 0, w - 1)], s));
            }
            int csh = c.RowShift[2 * r] / 2;
            for (int x = 0; x < w; x += 2)
            {
                int last = w / 2 - 1, cc = x / 2 - csh;
                int uSrc = Cl(cc - split / 2, 0, last) * 2, vSrc = Cl(cc + split / 2, 0, last) * 2 + 1;
                D[uo + x] = ClC(Mx(S[uo + x], S[uo + uSrc], s)); D[uo + x + 1] = ClC(Mx(S[uo + x + 1], S[uo + vSrc], s));
            }
        }
    }

    static void Crt(C c, int r0, int r1)
    {
        var D = c.D; var S = c.S; int w = c.W, h = c.H, st = c.St, s = c.S256, seed = c.Seed;
        var cu = c.ColU; var cu2 = c.ColU2;
        float t = c.T;
        int period = Math.Max(3, h / 240);
        float flick = 1f + 0.035f * MathF.Sin(t * 47f) + 0.015f * MathF.Sin(t * 13f);
        float bar = (t * 0.11f) % 1f;                                   // slow rolling bar, 0..1 down the screen
        for (int r = r0; r < r1; r++)
        {
            var (_, _, uo) = Rows(c, r);
            for (int dy = 0; dy < 2; dy++)
            {
                int yy = 2 * r + dy, o = yy * st;
                float v = (yy + 0.5f) / h * 2 - 1, v2 = v * v;
                float scan = 0.78f + 0.22f * MathF.Cos(6.2832f * yy / period);
                float db = ((yy + 0.5f) / h - bar) * 14f, rolling = 1f + 0.16f * MathF.Exp(-db * db);
                float rowGain = scan * flick * rolling;
                for (int x = 0; x < w; x++)
                {
                    float k = 1f + 0.11f * (cu2[x] + v2);
                    float su = cu[x] * k, sv = v * k;
                    int y0 = S[o + x], n;
                    if (su <= -1f || su >= 1f || sv <= -1f || sv >= 1f) n = 16;
                    else
                    {
                        int sx = Math.Min(w - 1, (int)((su + 1f) * 0.5f * w)), sy = Math.Min(h - 1, (int)((sv + 1f) * 0.5f * h));
                        float vig = Math.Max(0.05f, Vig(cu2[x], v2, 0.9f));
                        n = 16 + (int)(((S[sy * st + sx] - 16) * rowGain + Noise(x, yy, seed) * 0.07f) * vig);
                    }
                    D[o + x] = ClY(Mx(y0, n, s));
                }
            }
            float vc = (2 * r + 1f) / h * 2 - 1;
            for (int x = 0; x < w; x += 2)
            {
                float uc = cu[x + 1], k = 1f + 0.11f * (uc * uc + vc * vc);
                float su = uc * k, sv = vc * k;
                int nu = 128, nv = 128;
                if (su > -1f && su < 1f && sv > -1f && sv < 1f)
                {
                    int sx = Math.Min(w - 1, (int)((su + 1f) * 0.5f * w)), sy = Math.Min(h - 1, (int)((sv + 1f) * 0.5f * h));
                    int cr = sy / 2, cc = sx / 2, last = w / 2 - 1, fringe = Math.Max(1, w / 500);
                    nu = S[c.UvO + cr * st + Cl(cc - fringe, 0, last) * 2];       // red and blue misconverge: chroma planes sit apart
                    nv = S[c.UvO + cr * st + Cl(cc + fringe, 0, last) * 2 + 1];
                    nu = 128 + (nu - 128) * 11 / 10; nv = 128 + (nv - 128) * 11 / 10;
                }
                D[uo + x] = ClC(Mx(S[uo + x], nu, s)); D[uo + x + 1] = ClC(Mx(S[uo + x + 1], nv, s));
            }
        }
    }
}
