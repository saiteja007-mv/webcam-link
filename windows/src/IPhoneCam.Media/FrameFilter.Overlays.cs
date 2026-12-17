using System.Runtime.CompilerServices;
namespace IPhoneCam.Media;

// Creator overlays: camcorder viewfinder, CCTV, Polaroid, old film projector. Text comes from a tiny 5x7 bitmap font
// built once from the table below (no font rendering per frame, nothing to load).
public sealed partial class FrameFilter
{
    /// <summary>Wall clock for the CCTV stamp. Tests set a fixed one.</summary>
    public Func<DateTime> Clock { get; set; } = () => DateTime.Now;

    // ------------------------------------------------------------------ pack plumbing

    FilterKind _lastKind;
    long _t0Us, _lastPtsUs;

    /// <summary>"Since the filter was picked": the start moves when the filter changes, time goes backwards, or frames stopped for 5 s.</summary>
    void TrackKind(FilterKind kind, long ptsUs)
    {
        if (kind != _lastKind || ptsUs < _lastPtsUs || ptsUs - _lastPtsUs > 5_000_000) _t0Us = ptsUs;
        _lastKind = kind; _lastPtsUs = ptsUs;
    }

    /// <summary>The 3D LUT applied by <see cref="FilterKind.Lut"/>.</summary>
    public CubeLut? ActiveLut { get; set; }

    void ApplyPack(FilterKind kind, C c, Nv12Image img)
    {
        switch (kind)
        {
            case FilterKind.Camcorder: Camcorder(c); break;
            case FilterKind.Cctv: Cctv(c, img); break;
            case FilterKind.Polaroid: Polaroid(c, img); break;
            case FilterKind.Projector: Projector(c, img); break;
            case FilterKind.GameBoy: GameBoy(c); break;
            case FilterKind.Ascii: Ascii(c); break;
            case FilterKind.Matrix: MatrixCode(c); break;
            case FilterKind.Halftone: Halftone(c); break;
            case FilterKind.LedWall: LedWall(c); break;
            case FilterKind.Teletext: Teletext(c); break;
            case FilterKind.Cga: CgaScreen(c); break;
            case FilterKind.Hologram: Hologram(c, img); break;
            case FilterKind.Neon: Neon(c, img); break;
            case FilterKind.Dreamy: Dreamy(c); break;
            case FilterKind.Ghost: Ghost(c, img); break;
            case FilterKind.Sketch: Sketch(c, img); break;
            case FilterKind.Oil: Oil(c, img); break;
            case FilterKind.Duotone: Duotone(c); break;
            case FilterKind.PopArt: PopArt(c, img); break;
            case FilterKind.TiltShift: TiltShift(c); break;
            case FilterKind.Fisheye: Fisheye(c, img); break;
            case FilterKind.Kaleidoscope: Kaleidoscope(c, img); break;
            case FilterKind.Lut: LutApply(c); break;
        }
    }

    /// <summary>Copies the picture into the scratch buffer (for filters that read neighbours or move pixels) and returns it.</summary>
    byte[] Scratch(C c, Nv12Image img)
    {
        int len = img.Stride * img.Height * 3 / 2;
        if (_scratch.Length < len) _scratch = new byte[len];
        Buffer.BlockCopy(img.Data, 0, _scratch, 0, len);
        c.S = _scratch;
        return _scratch;
    }

    /// <summary>Rows in parallel: body gets a range of UV rows (each is two luma rows).</summary>
    static void ForBands(C c, Action<int, int> body)
    {
        int uvRows = c.H / 2, per = 16, bands = (uvRows + per - 1) / per;
        Parallel.For(0, bands, b => body(b * per, Math.Min(uvRows, b * per + per)));
    }

    /// <summary>Cells in parallel (one task per row of cells). cw and ch are even, so a cell never splits a chroma pair.</summary>
    static void ForCells(C c, int cw, int ch, Action<int, int, int, int> cell)
    {
        int rows = (c.H + ch - 1) / ch;
        Parallel.For(0, rows, r =>
        {
            int y0 = r * ch, h = Math.Min(ch, c.H - y0);
            for (int x0 = 0; x0 < c.W; x0 += cw) cell(x0, y0, Math.Min(cw, c.W - x0), h);
        });
    }

    void Columns(C c)
    {
        PrepColumns(c);
        c.ColU = _colU; c.ColU2 = _colU2;
    }

    // ------------------------------------------------------------------ colour helpers

    /// <summary>BT.709 limited range, r g b 0..255.</summary>
    internal static (int y, int u, int v) Yuv(double r, double g, double b)
    {
        double y = 0.2126 * r + 0.7152 * g + 0.0722 * b;
        return ((int)Math.Round(16 + 219 * y / 255), (int)Math.Round(128 + 224 * 0.5 * (b - y) / (255 * (1 - 0.0722))),
                (int)Math.Round(128 + 224 * 0.5 * (r - y) / (255 * (1 - 0.2126))));
    }

    /// <summary>The same matrix the preview uses (Nv12ToBgra), result 0..255 clamped.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Rgb(int y, int u, int v, out int r, out int g, out int b)
    {
        int cc = 298 * (y - 16) + 128;
        r = Cl((cc + 459 * (v - 128)) >> 8, 0, 255);
        g = Cl((cc - 55 * (u - 128) - 136 * (v - 128)) >> 8, 0, 255);
        b = Cl((cc + 541 * (u - 128)) >> 8, 0, 255);
    }

    // ------------------------------------------------------------------ 5x7 font

    const string FontData =
        "0:01110,10001,10011,10101,11001,10001,01110;1:00100,01100,00100,00100,00100,00100,01110;" +
        "2:01110,10001,00001,00010,00100,01000,11111;3:11110,00001,00001,01110,00001,00001,11110;" +
        "4:00010,00110,01010,10010,11111,00010,00010;5:11111,10000,11110,00001,00001,10001,01110;" +
        "6:00110,01000,10000,11110,10001,10001,01110;7:11111,00001,00010,00100,01000,01000,01000;" +
        "8:01110,10001,10001,01110,10001,10001,01110;9:01110,10001,10001,01111,00001,00010,01100;" +
        "::00000,00100,00100,00000,00100,00100,00000;/:00001,00001,00010,00100,01000,10000,10000;" +
        "-:00000,00000,00000,11111,00000,00000,00000;.:00000,00000,00000,00000,00000,01100,01100;" +
        "A:01110,10001,10001,11111,10001,10001,10001;C:01110,10001,10000,10000,10000,10001,01110;" +
        "E:11111,10000,10000,11110,10000,10000,11111;M:10001,11011,10101,10101,10001,10001,10001;" +
        "R:11110,10001,10001,11110,10100,10010,10001;+:00000,00100,00100,11111,00100,00100,00000;" +
        "=:00000,00000,11111,00000,11111,00000,00000;*:00000,10101,01110,11111,01110,10101,00000;" +
        "#:01010,01010,11111,01010,11111,01010,01010;%:11001,11001,00010,00100,01000,10011,10011;" +
        "@:01110,10001,10111,10101,10111,10000,01110";

    static readonly byte[][] Glyphs = BuildGlyphs();

    static byte[][] BuildGlyphs()
    {
        var g = new byte[128][];
        foreach (var item in FontData.Split(';'))
        {
            char ch = item[0];
            var rows = item[2..].Split(',');
            var bits = new byte[7];
            for (int i = 0; i < 7; i++) bits[i] = (byte)Convert.ToInt32(rows[i], 2);
            g[ch] = bits;
        }
        g[' '] = new byte[7];
        return g;
    }

    static bool GlyphBit(char ch, int gx, int gy) => ch < 128 && Glyphs[ch] is { } g && (g[gy] >> (4 - gx) & 1) != 0;

    static readonly (int y, int u, int v) White = Yuv(240, 240, 240), Black = (16, 128, 128), RecRed = Yuv(235, 30, 30);

    /// <summary>Blends a colour over a rectangle, scaled by the filter strength (alpha 0..256 on top).</summary>
    static void FillRect(C c, int x0, int y0, int x1, int y1, (int y, int u, int v) col, int alpha = 256)
    {
        x0 = Math.Max(0, x0); y0 = Math.Max(0, y0); x1 = Math.Min(c.W, x1); y1 = Math.Min(c.H, y1);
        if (x1 <= x0 || y1 <= y0) return;
        int s = alpha * c.S256 >> 8;
        var D = c.D;
        for (int y = y0; y < y1; y++)
            for (int x = x0, o = y * c.St + x0; x < x1; x++, o++) D[o] = ClY(Mx(D[o], col.y, s));
        for (int y = (y0 + 1) & ~1; y < y1; y += 2)
            for (int x = (x0 + 1) & ~1; x < x1; x += 2)
            {
                int o = c.UvO + y / 2 * c.St + x;
                D[o] = ClC(Mx(D[o], col.u, s)); D[o + 1] = ClC(Mx(D[o + 1], col.v, s));
            }
    }

    static void FillCircle(C c, int cx, int cy, int r, (int y, int u, int v) col, int alpha = 256)
    {
        int s = alpha * c.S256 >> 8, r2 = r * r;
        var D = c.D;
        for (int y = Math.Max(0, cy - r); y <= Math.Min(c.H - 1, cy + r); y++)
            for (int x = Math.Max(0, cx - r); x <= Math.Min(c.W - 1, cx + r); x++)
            {
                int dx = x - cx, dy = y - cy;
                if (dx * dx + dy * dy > r2) continue;
                int o = y * c.St + x;
                D[o] = ClY(Mx(D[o], col.y, s));
                if (((x | y) & 1) == 0)
                {
                    int uo = c.UvO + y / 2 * c.St + x;
                    D[uo] = ClC(Mx(D[uo], col.u, s)); D[uo + 1] = ClC(Mx(D[uo + 1], col.v, s));
                }
            }
    }

    /// <summary>Text in the 5x7 font, each dot scale x scale pixels, with a soft dark shadow.</summary>
    static void DrawText(C c, string text, int x, int y, int scale, (int y, int u, int v) col, bool shadow = true)
    {
        for (int pass = shadow ? 0 : 1; pass < 2; pass++)
        {
            int ox = pass == 0 ? scale : 0, oy = pass == 0 ? scale : 0;
            var k = pass == 0 ? Black : col;
            int a = pass == 0 ? 150 : 256;
            for (int i = 0; i < text.Length; i++)
                for (int gy = 0; gy < 7; gy++)
                    for (int gx = 0; gx < 5; gx++)
                        if (GlyphBit(text[i], gx, gy))
                        {
                            int px = x + ox + (i * 6 + gx) * scale, py = y + oy + gy * scale;
                            FillRect(c, px, py, px + scale, py + scale, k, a);
                        }
        }
    }

    // ------------------------------------------------------------------ camcorder

    static void VigRows(C c, int r0, int r1, float k, float floor)
    {
        var D = c.D; int w = c.W, h = c.H, s = c.S256; var cu2 = c.ColU2;
        for (int y = 2 * r0; y < 2 * r1; y++)
        {
            float v = (y + 0.5f) / h * 2 - 1, v2 = v * v; int o = y * c.St;
            for (int x = 0; x < w; x++)
            {
                int y0 = D[o + x];
                int n = 16 + (int)((y0 - 16) * Math.Max(floor, Vig(cu2[x], v2, k)));
                D[o + x] = ClY(Mx(y0, n, s));
            }
        }
    }

    void Camcorder(C c)
    {
        Columns(c);
        ForBands(c, (r0, r1) => VigRows(c, r0, r1, 0.6f, 0.4f));
        int sc = Math.Max(1, c.H / 320), mx = c.W / 20, my = c.H / 14;
        int arm = c.W / 22, th = Math.Max(1, c.H / 400);
        int cm = Math.Max(4, c.H / 40);                                   // corner marks sit a little inside the picture
        foreach (var (cx, cy, sx, sy) in new[] { (cm, cm, 1, 1), (c.W - cm, cm, -1, 1), (cm, c.H - cm, 1, -1), (c.W - cm, c.H - cm, -1, -1) })
        {
            FillRect(c, Math.Min(cx, cx + sx * arm), cy - (sy < 0 ? th : 0), Math.Max(cx, cx + sx * arm), cy + (sy < 0 ? 0 : th), White, 210);
            FillRect(c, cx - (sx < 0 ? th : 0), Math.Min(cy, cy + sy * arm), cx + (sx < 0 ? 0 : th), Math.Max(cy, cy + sy * arm), White, 210);
        }
        // REC (blinks once a second)
        bool on = (c.PtsUs / 500_000) % 2 == 0;
        if (on) FillCircle(c, mx + 4 * sc, my + 3 * sc + sc / 2, 3 * sc + sc / 2, RecRed);
        DrawText(c, "REC", mx + 11 * sc, my, sc, White);
        // battery, top right
        int bw = 20 * sc, bh = 9 * sc, bx = c.W - mx - bw - 2 * sc, by = my - sc;
        FillRect(c, bx, by, bx + bw, by + sc, White); FillRect(c, bx, by + bh - sc, bx + bw, by + bh, White);
        FillRect(c, bx, by, bx + sc, by + bh, White); FillRect(c, bx + bw - sc, by, bx + bw, by + bh, White);
        FillRect(c, bx + bw, by + 2 * sc, bx + bw + 2 * sc, by + bh - 2 * sc, White);
        for (int i = 0; i < 3; i++) FillRect(c, bx + 2 * sc + i * 5 * sc, by + 2 * sc, bx + 2 * sc + i * 5 * sc + 4 * sc, by + bh - 2 * sc, i == 2 ? RecRed : White);
        // running time code, from when the filter was picked
        double el = Math.Max(0, (c.PtsUs - _t0Us) / 1e6);
        int total = (int)el, ff = (int)((el - total) * 30);
        DrawText(c, $"{total / 3600:00}:{total / 60 % 60:00}:{total % 60:00}:{ff:00}", mx, c.H - my - 7 * sc, sc, White);
        DrawText(c, "SP", c.W - mx - 11 * sc, c.H - my - 7 * sc, sc, White);
    }

    // ------------------------------------------------------------------ CCTV

    void Cctv(C c, Nv12Image img)
    {
        var S = Scratch(c, img); Columns(c);
        var cu = c.ColU; var cu2 = c.ColU2; var D = c.D;
        int w = c.W, h = c.H, st = c.St, s = c.S256, seed = c.Seed;
        int period = Math.Max(3, h / 240);
        ForBands(c, (r0, r1) =>
        {
            for (int r = r0; r < r1; r++)
            {
                for (int dy = 0; dy < 2; dy++)
                {
                    int yy = 2 * r + dy, o = yy * st;
                    float v = (yy + 0.5f) / h * 2 - 1, v2 = v * v;
                    float scan = 0.86f + 0.14f * MathF.Cos(6.2832f * yy / period);
                    for (int x = 0; x < w; x++)
                    {
                        float k = 1f + 0.08f * (cu2[x] + v2);
                        float su = cu[x] * k, sv = v * k;
                        int y0 = S[o + x], n;
                        if (su <= -1f || su >= 1f || sv <= -1f || sv >= 1f) n = 16;
                        else
                        {
                            int sx = Math.Min(w - 1, (int)((su + 1f) * 0.5f * w)), sy = Math.Min(h - 1, (int)((sv + 1f) * 0.5f * h));
                            float vig = Math.Max(0.1f, Vig(cu2[x], v2, 0.7f));
                            n = 16 + (int)(((S[sy * st + sx] - 16) * 1.08f * scan + Noise(x, yy, seed) * 0.10f) * vig);
                        }
                        D[o + x] = ClY(Mx(y0, n, s));
                    }
                }
                int uo = c.UvO + r * st;
                for (int x = 0; x < w; x += 2) { D[uo + x] = ClC(Mx(S[uo + x], 128, s)); D[uo + x + 1] = ClC(Mx(S[uo + x + 1], 128, s)); }
            }
        });
        int sc = Math.Max(1, h / 320), mx = w / 24, my = h / 16;
        DrawText(c, "CAM 01", mx, my, sc * 2, White);
        DrawText(c, Clock().ToString("yyyy-MM-dd HH:mm:ss"), mx, my + 17 * sc, sc, White);
    }

    // ------------------------------------------------------------------ Polaroid

    void Polaroid(C c, Nv12Image img)
    {
        var S = Scratch(c, img);
        int w = c.W, h = c.H, st = c.St, s = c.S256;
        int m = Math.Max(2, (int)(w * 0.055) & ~1), bottom = Math.Max(4, (int)(m * 3.4) & ~1);
        int iw = w - 2 * m, ih = h - m - bottom;
        if (iw < 4 || ih < 4) return;
        double scale = Math.Max((double)iw / w, (double)ih / h);          // fill the window, crop the rest
        var colMap = new int[iw]; var rowMap = new int[ih];
        for (int i = 0; i < iw; i++) colMap[i] = Cl((int)(w / 2.0 + (i + 0.5 - iw / 2.0) / scale), 0, w - 1);
        for (int j = 0; j < ih; j++) rowMap[j] = Cl((int)(h / 2.0 + (j + 0.5 - ih / 2.0) / scale), 0, h - 1);
        var paper = Yuv(238, 232, 216);
        var D = c.D;
        ForBands(c, (r0, r1) =>
        {
            for (int r = r0; r < r1; r++)
            {
                for (int dy = 0; dy < 2; dy++)
                {
                    int yy = 2 * r + dy, o = yy * st; bool rowIn = yy >= m && yy < m + ih;
                    for (int x = 0; x < w; x++)
                    {
                        int y0 = S[o + x], n;
                        if (rowIn && x >= m && x < m + iw)
                            n = 16 + (int)((S[rowMap[yy - m] * st + colMap[x - m]] - 16) * 0.86f + 16);        // faded blacks
                        else n = paper.y;
                        D[o + x] = ClY(Mx(y0, n, s));
                    }
                }
                int uo = c.UvO + r * st; int yc = 2 * r; bool rin = yc >= m && yc < m + ih;
                for (int x = 0; x < w; x += 2)
                {
                    int nu, nv;
                    if (rin && x >= m && x < m + iw)
                    {
                        int sx = colMap[x - m], sy = rowMap[yc - m];
                        int uu = S[c.UvO + sy / 2 * st + (sx & ~1)], vv = S[c.UvO + sy / 2 * st + (sx & ~1) + 1];
                        nu = 128 + (uu - 128) * 85 / 100 - 5; nv = 128 + (vv - 128) * 85 / 100 + 8;              // warm, a little washed out
                    }
                    else { nu = paper.u; nv = paper.v; }
                    D[uo + x] = ClC(Mx(S[uo + x], nu, s)); D[uo + x + 1] = ClC(Mx(S[uo + x + 1], nv, s));
                }
            }
        });
    }

    // ------------------------------------------------------------------ old film projector

    void Projector(C c, Nv12Image img)
    {
        var S = Scratch(c, img); Columns(c);
        int w = c.W, h = c.H, st = c.St, s = c.S256;
        int slot = (int)(c.Td * 18);                                      // the film advances 18 times a second
        int jx = ((Hash(slot, 1, 5) & 7) - 3) * Math.Max(1, w / 640) + (int)(Math.Sin(c.Td * 1.3) * w / 200);
        int jy = ((Hash(slot, 2, 5) & 7) - 3) * Math.Max(1, h / 360);
        float flick = 0.86f + 0.14f * (Hash(slot, 3, 7) & 255) / 255f;
        if ((Hash(slot / 6, 4, 9) & 0x3F) == 0) flick *= 1.45f;           // now and then a frame burns bright
        var cu2 = c.ColU2; var D = c.D;
        ForBands(c, (r0, r1) =>
        {
            for (int r = r0; r < r1; r++)
            {
                for (int dy = 0; dy < 2; dy++)
                {
                    int yy = 2 * r + dy, o = yy * st, sy = Cl(yy - jy, 0, h - 1) * st;
                    float v = (yy + 0.5f) / h * 2 - 1, v2 = v * v;
                    for (int x = 0; x < w; x++)
                    {
                        float vig = Math.Max(0.3f, Vig(cu2[x], v2, 0.95f));
                        int y0 = S[o + x];
                        int n = 16 + (int)(((S[sy + Cl(x - jx, 0, w - 1)] - 16) * 0.95f * flick + 10) * vig);
                        D[o + x] = ClY(Mx(y0, n, s));
                    }
                }
                int uo = c.UvO + r * st;
                for (int x = 0; x < w; x += 2)
                {
                    D[uo + x] = ClC(Mx(S[uo + x], 112, s * 220 >> 8)); D[uo + x + 1] = ClC(Mx(S[uo + x + 1], 145, s * 220 >> 8));
                }
            }
        });
        Dust(c);
        for (int i = 0; i < 3; i++)                                       // vertical scratches
        {
            if ((Hash(slot, i, 11) & 0xFF) >= 150) continue;
            int x = (int)((uint)Hash(slot, i, 12) % (uint)w);
            FillRect(c, x, 0, x + Math.Max(1, w / 900), h, White, 120);
        }
    }
}
