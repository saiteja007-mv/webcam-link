namespace IPhoneCam.Media;

// Art and lens: pencil sketch, oil paint, duotone, pop-art, tilt-shift, fisheye, kaleidoscope.
public sealed partial class FrameFilter
{
    // ------------------------------------------------------------------ pencil sketch

    void Sketch(C c, Nv12Image img)
    {
        var S = Scratch(c, img);
        int w = c.W, h = c.H, st = c.St, s = c.S256, k = Math.Max(1, h / 540), hk = Math.Max(2, h / 270);
        var paper = Yuv(236, 232, 220); var D = c.D;
        ForBands(c, (r0, r1) =>
        {
            for (int r = r0; r < r1; r++)
            {
                for (int dy = 0; dy < 2; dy++)
                {
                    int yy = 2 * r + dy, o = yy * st;
                    int per = 4 * hk, ph1 = (yy % per), ph2 = ((4 * w - yy) % per + per) % per;       // hatch phases, stepped per pixel
                    for (int x = 0; x < w; x++, ph1 = ph1 + 1 == per ? 0 : ph1 + 1, ph2 = ph2 + 1 == per ? 0 : ph2 + 1)
                    {
                        int y0 = S[o + x], n = paper.y;
                        if (yy >= k && yy < h - k && x >= k && x < w - k)
                        {
                            int gx = S[o - st * k + x + k] + 2 * S[o + x + k] + S[o + st * k + x + k] - S[o - st * k + x - k] - 2 * S[o + x - k] - S[o + st * k + x - k];
                            int gy = S[o + st * k + x - k] + 2 * S[o + st * k + x] + S[o + st * k + x + k] - S[o - st * k + x - k] - 2 * S[o - st * k + x] - S[o - st * k + x + k];
                            n -= Math.Min(190, (Math.Abs(gx) + Math.Abs(gy)) * 3 / 4);
                        }
                        if (y0 < 120 && ph1 < hk) n -= 34;                           // hatching in the shadows
                        if (y0 < 70 && ph2 < hk) n -= 34;
                        n += Noise(x, yy, 0) / 40;                                     // paper grain (fixed, the page does not move)
                        D[o + x] = ClY(Mx(y0, n, s));
                    }
                }
                int uo = c.UvO + r * st;
                for (int x = 0; x < w; x += 2) { D[uo + x] = ClC(Mx(S[uo + x], paper.u, s)); D[uo + x + 1] = ClC(Mx(S[uo + x + 1], paper.v, s)); }
            }
        });
    }

    // ------------------------------------------------------------------ oil paint (Kuwahara)

    void Oil(C c, Nv12Image img)
    {
        var S = Scratch(c, img);
        int w = c.W, h = c.H, st = c.St, s = c.S256, k = Math.Max(1, h / 540);
        int blk = h > 1700 ? 4 : h > 800 ? 2 : 1;                         // one decision per blk x blk pixels (the strokes are wider than that anyway)
        var D = c.D;
        Parallel.For(0, (h + blk - 1) / blk, by =>
        {
            int y0 = by * blk, y1 = Math.Min(h, y0 + blk);
            for (int x0 = 0; x0 < w; x0 += blk)
            {
                int x1 = Math.Min(w, x0 + blk);
                int px = Math.Min(w - 1, x0 + blk / 2), py = Math.Min(h - 1, y0 + blk / 2);
                Kuwahara(S, st, w, h, px, py, k, out int mean, out int qx, out int qy);
                for (int y = y0; y < y1; y++)
                    for (int x = x0, o = y * st + x0; x < x1; x++, o++) D[o] = ClY(Mx(S[o], mean, s));
                int su = 0, sv = 0;                                       // chroma from the same quadrant
                for (int j = 0; j < 3; j++)
                    for (int i = 0; i < 3; i++)
                    {
                        int sx = Cl(px + qx * i * k, 0, w - 1), sy = Cl(py + qy * j * k, 0, h - 1);
                        int cu = c.UvO + (sy >> 1) * st + (sx & ~1);
                        su += S[cu]; sv += S[cu + 1];
                    }
                int nu = 128 + (su / 9 - 128) * 6 / 5, nv = 128 + (sv / 9 - 128) * 6 / 5;
                if (((x0 | y0) & 1) == 0)                                 // a block owns the chroma pairs that start inside it
                    for (int y = y0; y < y1; y += 2)
                        for (int x = x0; x < x1; x += 2)
                        {
                            int uo = c.UvO + (y >> 1) * st + x;
                            D[uo] = ClC(Mx(S[uo], nu, s)); D[uo + 1] = ClC(Mx(S[uo + 1], nv, s));
                        }
            }
        });
    }

    static void Kuwahara(byte[] S, int st, int w, int h, int px, int py, int k, out int mean, out int bqx, out int bqy)
    {
        long best = long.MaxValue; mean = S[py * st + px]; bqx = 1; bqy = 1;
        bool inside = px - 2 * k >= 0 && px + 2 * k < w && py - 2 * k >= 0 && py + 2 * k < h;
        for (int q = 0; q < 4; q++)
        {
            int qx = (q & 1) == 0 ? 1 : -1, qy = (q & 2) == 0 ? 1 : -1;
            int sum = 0, sq = 0;
            if (inside)
            {
                int o = py * st + px, dx = qx * k, dy = qy * k * st;
                for (int j = 0; j < 3; j++)
                {
                    int r = o + j * dy;
                    int a = S[r], b = S[r + dx], c = S[r + 2 * dx];
                    sum += a + b + c; sq += a * a + b * b + c * c;
                }
            }
            else
                for (int j = 0; j < 3; j++)
                {
                    int sy = Cl(py + qy * j * k, 0, h - 1) * st;
                    for (int i = 0; i < 3; i++) { int v = S[sy + Cl(px + qx * i * k, 0, w - 1)]; sum += v; sq += v * v; }
                }
            long var = (long)sq * 9 - (long)sum * sum;
            if (var < best) { best = var; mean = sum / 9; bqx = qx; bqy = qy; }
        }
    }

    // ------------------------------------------------------------------ colour maps (duotone, pop-art)

    /// <summary>Luma 0..255 to a colour on a gradient through the given RGB stops.</summary>
    static (byte[] y, byte[] u, byte[] v) GradientMap(params (double r, double g, double b)[] stops)
    {
        var ty = new byte[256]; var tu = new byte[256]; var tv = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            double t = Math.Clamp((i - 16) / 219.0, 0, 1) * (stops.Length - 1);
            int k = Math.Min(stops.Length - 2, (int)t); double f = t - k;
            var a = stops[k]; var b = stops[k + 1];
            var (yy, uu, vv) = Yuv(a.r + (b.r - a.r) * f, a.g + (b.g - a.g) * f, a.b + (b.b - a.b) * f);
            ty[i] = ClY(yy); tu[i] = ClC(uu); tv[i] = ClC(vv);
        }
        return (ty, tu, tv);
    }

    static readonly (byte[] y, byte[] u, byte[] v) DuoMap = GradientMap((22, 10, 92), (214, 70, 150), (255, 196, 110));

    void Duotone(C c) => ForBands(c, (r0, r1) => Blocks(c, r0, r1, (int y00, int y01, int y10, int y11, int u, int v, int x, int y, out int n00, out int n01, out int n10, out int n11, out int nu, out int nv) =>
    {
        n00 = DuoMap.y[y00]; n01 = DuoMap.y[y01]; n10 = DuoMap.y[y10]; n11 = DuoMap.y[y11];
        int avg = (y00 + y01 + y10 + y11) >> 2;
        nu = DuoMap.u[avg]; nv = DuoMap.v[avg];
    }));

    static readonly (byte[] y, byte[] u, byte[] v)[] PopMaps =
    [
        GradientMap((16, 16, 60), (225, 30, 80), (255, 225, 60)),
        GradientMap((10, 40, 70), (0, 175, 205), (255, 245, 205)),
        GradientMap((60, 10, 80), (245, 90, 175), (125, 235, 225)),
        GradientMap((28, 28, 28), (255, 120, 0), (250, 235, 110)),
    ];

    void PopArt(C c, Nv12Image img)
    {
        var S = Scratch(c, img);
        int w = c.W, h = c.H, st = c.St, s = c.S256;
        var D = c.D;
        var colMap = new int[w]; for (int x = 0; x < w; x++) colMap[x] = (x * 2) % w;
        ForBands(c, (r0, r1) =>
        {
            for (int r = r0; r < r1; r++)
            {
                for (int dy = 0; dy < 2; dy++)
                {
                    int yy = 2 * r + dy, o = yy * st, sy = ((yy * 2) % h) * st;
                    for (int x = 0; x < w; x++)
                    {
                        var map = PopMaps[(x >= w / 2 ? 1 : 0) + (yy >= h / 2 ? 2 : 0)];
                        int y0 = S[o + x];
                        D[o + x] = ClY(Mx(y0, map.y[Posterize(S[sy + colMap[x]])], s));
                    }
                }
                int uo = c.UvO + r * st, syc = ((2 * r * 2) % h);
                for (int x = 0; x < w; x += 2)
                {
                    var map = PopMaps[(x >= w / 2 ? 1 : 0) + (2 * r >= h / 2 ? 2 : 0)];
                    int px = colMap[x];
                    int lum = Posterize(S[syc * st + px]);
                    D[uo + x] = ClC(Mx(S[uo + x], map.u[lum], s)); D[uo + x + 1] = ClC(Mx(S[uo + x + 1], map.v[lum], s));
                }
            }
        });
    }

    /// <summary>Three flat tones, the way a screen print would have it.</summary>
    static int Posterize(int y) => y < 90 ? 40 : y < 170 ? 125 : 215;

    // ------------------------------------------------------------------ tilt-shift miniature

    void TiltShift(C c)
    {
        int f = Math.Max(6, c.H / 180);
        Downscale(c, f, chroma: true, lo: 0, gain: 0);
        BoxBlur(_sY, 2, 2); BoxBlur(_sU, 2, 2); BoxBlur(_sV, 2, 2);
        PrepUpsample(c, f);
        var D = c.D; int st = c.St, s = c.S256, w = c.W, h = c.H;
        ForBands(c, (r0, r1) =>
        {
            for (int r = r0; r < r1; r++)
            {
                float mFirst = 0;
                for (int dy = 0; dy < 2; dy++)
                {
                    int yy = 2 * r + dy, o = yy * st;
                    float d = MathF.Abs((yy + 0.5f) / h - 0.55f), m = Math.Clamp((d - 0.10f) / 0.22f, 0f, 1f);
                    m = m * m * (3 - 2 * m);
                    if (dy == 0) mFirst = m;
                    UpRow(yy, f, out int a0, out int a1, out float wy);
                    for (int x = 0; x < w; x++)
                    {
                        int y0 = D[o + x];
                        float ny = y0;
                        if (m > 0) ny = y0 + (Up(_sY, x, a0, a1, wy) - y0) * m;
                        ny = 16 + (ny - 16) * 1.06f;                                       // a little contrast
                        D[o + x] = ClY(Mx(y0, (int)ny, s));
                    }
                }
                int uo = c.UvO + r * st;
                UpRow(2 * r, f, out int b0, out int b1, out float by);
                for (int x = 0; x < w; x += 2)
                {
                    int u = D[uo + x], v = D[uo + x + 1];
                    float nu = u, nv = v;
                    if (mFirst > 0) { nu = u + (Up(_sU, x, b0, b1, by) - u) * mFirst; nv = v + (Up(_sV, x, b0, b1, by) - v) * mFirst; }
                    nu = 128 + (nu - 128) * 1.35f; nv = 128 + (nv - 128) * 1.35f;         // toy-like colour
                    D[uo + x] = ClC(Mx(u, (int)nu, s)); D[uo + x + 1] = ClC(Mx(v, (int)nv, s));
                }
            }
        });
    }

    // ------------------------------------------------------------------ fisheye

    void Fisheye(C c, Nv12Image img)
    {
        var S = Scratch(c, img);
        int w = c.W, h = c.H, st = c.St, s = c.S256;
        var D = c.D;
        var u2 = new float[w]; for (int x = 0; x < w; x++) { float u = (x + 0.5f) / w * 2 - 1; u2[x] = u * u; }
        ForBands(c, (r0, r1) =>
        {
            for (int r = r0; r < r1; r++)
            {
                for (int dy = 0; dy < 2; dy++)
                {
                    int yy = 2 * r + dy, o = yy * st;
                    float v = (yy + 0.5f) / h * 2 - 1, v2 = v * v;
                    for (int x = 0; x < w; x++)
                    {
                        float fac = 0.46f + 0.54f * (u2[x] + v2) * 0.5f;               // magnified in the middle, unchanged at the corners
                        int sx = Cl((int)((((x + 0.5f) / w * 2 - 1) * fac + 1) * 0.5f * w), 0, w - 1), sy = Cl((int)((v * fac + 1) * 0.5f * h), 0, h - 1);
                        int y0 = S[o + x];
                        D[o + x] = ClY(Mx(y0, S[sy * st + sx], s));
                    }
                }
                int uo = c.UvO + r * st; float vc = (2 * r + 1f) / h * 2 - 1;
                for (int x = 0; x < w; x += 2)
                {
                    float uc = (x + 1f) / w * 2 - 1, fac = 0.46f + 0.54f * (uc * uc + vc * vc) * 0.5f;
                    int sx = Cl((int)((uc * fac + 1) * 0.5f * w), 0, w - 1), sy = Cl((int)((vc * fac + 1) * 0.5f * h), 0, h - 1);
                    int so = c.UvO + (sy >> 1) * st + (sx & ~1);
                    D[uo + x] = ClC(Mx(S[uo + x], S[so], s)); D[uo + x + 1] = ClC(Mx(S[uo + x + 1], S[so + 1], s));
                }
            }
        });
    }

    // ------------------------------------------------------------------ kaleidoscope

    int[] _kmap = [];
    int _kmW, _kmH;

    void Kaleidoscope(C c, Nv12Image img)
    {
        int w = c.W, h = c.H, st = c.St, s = c.S256;
        if (_kmW != w || _kmH != h || _kmap.Length < w * h)
        {
            // a six-way mirror around the centre; built once per picture size
            if (_kmap.Length < w * h) _kmap = new int[w * h];
            _kmW = w; _kmH = h;
            double cx = w / 2.0, cy = h / 2.0, sector = Math.PI / 3, rot = 0.35;
            var map = _kmap;
            Parallel.For(0, h, y =>
            {
                for (int x = 0; x < w; x++)
                {
                    double dx = x + 0.5 - cx, dy = y + 0.5 - cy;
                    double r = Math.Sqrt(dx * dx + dy * dy) * 0.46, a = Math.Atan2(dy, dx);
                    a = ((a % sector) + sector) % sector;
                    if (a > sector / 2) a = sector - a;
                    a += rot;
                    int sx = Cl((int)(cx + r * Math.Cos(a)), 0, w - 1), sy = Cl((int)(cy + r * Math.Sin(a)), 0, h - 1);
                    map[y * w + x] = sy * w + sx;
                }
            });
        }
        var S = Scratch(c, img); var D = c.D; var m = _kmap;
        ForBands(c, (r0, r1) =>
        {
            for (int r = r0; r < r1; r++)
            {
                for (int dy = 0; dy < 2; dy++)
                {
                    int yy = 2 * r + dy, o = yy * st;
                    for (int x = 0; x < w; x++)
                    {
                        int p = m[yy * w + x]; int y0 = S[o + x];
                        D[o + x] = ClY(Mx(y0, S[(p / w) * st + p % w], s));
                    }
                }
                int uo = c.UvO + r * st;
                for (int x = 0; x < w; x += 2)
                {
                    int p = m[2 * r * w + x], sx = p % w, sy = p / w;
                    int so = c.UvO + (sy >> 1) * st + (sx & ~1);
                    D[uo + x] = ClC(Mx(S[uo + x], S[so], s)); D[uo + x + 1] = ClC(Mx(S[uo + x + 1], S[so + 1], s));
                }
            }
        });
    }

    // ------------------------------------------------------------------ 3D LUT

    void LutApply(C c)
    {
        var lut = ActiveLut!; var tbl = lut.Table; var qy = CubeLut.QuantY; var qc = CubeLut.QuantC;
        ForBands(c, (r0, r1) => Blocks(c, r0, r1, (int y00, int y01, int y10, int y11, int u, int v, int x, int y, out int n00, out int n01, out int n10, out int n11, out int nu, out int nv) =>
        {
            int ui = qc[u], vi = qc[v], uv = ui * 64 + vi;
            n00 = y00 + tbl[((qy[y00] << 12) + uv) * 3];
            n01 = y01 + tbl[((qy[y01] << 12) + uv) * 3];
            n10 = y10 + tbl[((qy[y10] << 12) + uv) * 3];
            n11 = y11 + tbl[((qy[y11] << 12) + uv) * 3];
            int ai = (qy[(y00 + y01 + y10 + y11) >> 2] << 12) + uv;
            nu = u + tbl[ai * 3 + 1]; nv = v + tbl[ai * 3 + 2];
        }));
    }
}
