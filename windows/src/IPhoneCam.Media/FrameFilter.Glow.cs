namespace IPhoneCam.Media;

// Sci-fi and glow: hologram, neon edges, dreamy bloom, ghost trails.
public sealed partial class FrameFilter
{
    // ------------------------------------------------------------------ low-resolution planes (bloom, tilt-shift)

    float[] _sY = [], _sU = [], _sV = [], _sT = [];
    int _sw, _sh;
    int[] _bx0 = [], _bx1 = [];
    float[] _bwx = [];

    /// <summary>Averages f x f cells into <see cref="_sY"/> (luma, after <paramref name="lo"/>/<paramref name="gain"/>) and, when asked, the chroma planes.</summary>
    void Downscale(C c, int f, bool chroma, float lo, float gain)
    {
        _sw = Math.Max(1, c.W / f); _sh = Math.Max(1, c.H / f);
        int n = _sw * _sh;
        if (_sY.Length < n) { _sY = new float[n]; _sU = new float[n]; _sV = new float[n]; _sT = new float[n]; }
        var D = c.D; int st = c.St, sw = _sw, step = Math.Max(1, f / 3);
        var sy = _sY; var su = _sU; var sv = _sV;
        Parallel.For(0, _sh, j =>
        {
            for (int i = 0; i < sw; i++)
            {
                int sum = 0, cnt = 0, su1 = 0, sv1 = 0, cc = 0;
                for (int yy = j * f; yy < (j + 1) * f; yy += step)
                    for (int xx = i * f; xx < (i + 1) * f; xx += step) { sum += D[yy * st + xx]; cnt++; }
                float m = (float)sum / cnt;
                sy[j * sw + i] = gain == 0 ? m : Math.Max(0, m - lo) * gain;
                if (chroma)
                {
                    for (int yy = j * f; yy < (j + 1) * f; yy += step * 2)
                        for (int xx = i * f; xx < (i + 1) * f; xx += step * 2)
                        {
                            int o = c.UvO + (yy / 2) * st + (xx & ~1);
                            su1 += D[o]; sv1 += D[o + 1]; cc++;
                        }
                    cc = Math.Max(1, cc);
                    su[j * sw + i] = (float)su1 / cc; sv[j * sw + i] = (float)sv1 / cc;
                }
            }
        });
    }

    /// <summary>Separable box blur of a low-resolution plane (rows, then columns, both in parallel), repeated.</summary>
    void BoxBlur(float[] a, int radius, int passes)
    {
        int sw = _sw, sh = _sh;
        var t = _sT;
        for (int p = 0; p < passes; p++)
        {
            Parallel.For(0, sh, y =>
            {
                int o = y * sw;
                for (int x = 0; x < sw; x++)
                {
                    float sum = 0; int cnt = 0;
                    for (int k = Math.Max(0, x - radius); k <= Math.Min(sw - 1, x + radius); k++) { sum += a[o + k]; cnt++; }
                    t[o + x] = sum / cnt;
                }
            });
            Parallel.For(0, sh, y =>
            {
                for (int x = 0; x < sw; x++)
                {
                    float sum = 0; int cnt = 0;
                    for (int k = Math.Max(0, y - radius); k <= Math.Min(sh - 1, y + radius); k++) { sum += t[k * sw + x]; cnt++; }
                    a[y * sw + x] = sum / cnt;
                }
            });
        }
    }

    /// <summary>Per-column bilinear lookups into the low-resolution planes.</summary>
    void PrepUpsample(C c, int f)
    {
        if (_bx0.Length < c.W) { _bx0 = new int[c.W]; _bx1 = new int[c.W]; _bwx = new float[c.W]; }
        for (int x = 0; x < c.W; x++)
        {
            float fx = (x + 0.5f) / f - 0.5f; int i0 = (int)MathF.Floor(fx);
            _bwx[x] = fx - i0; _bx0[x] = Cl(i0, 0, _sw - 1); _bx1[x] = Cl(i0 + 1, 0, _sw - 1);
        }
    }

    /// <summary>Row part of the lookup: the two source rows and the weight between them.</summary>
    void UpRow(int y, int f, out int r0, out int r1, out float wy)
    {
        float fy = (y + 0.5f) / f - 0.5f; int j0 = (int)MathF.Floor(fy);
        wy = fy - j0; r0 = Cl(j0, 0, _sh - 1) * _sw; r1 = Cl(j0 + 1, 0, _sh - 1) * _sw;
    }

    float Up(float[] a, int x, int r0, int r1, float wy)
    {
        float wx = _bwx[x]; int x0 = _bx0[x], x1 = _bx1[x];
        return (a[r0 + x0] * (1 - wx) + a[r0 + x1] * wx) * (1 - wy) + (a[r1 + x0] * (1 - wx) + a[r1 + x1] * wx) * wy;
    }

    // ------------------------------------------------------------------ dreamy glow

    void Dreamy(C c)
    {
        int f = Math.Max(4, c.H / 135);
        Downscale(c, f, chroma: false, lo: 110f, gain: 1.25f);
        BoxBlur(_sY, 2, 2);
        PrepUpsample(c, f);
        var D = c.D; int st = c.St, s = c.S256;
        ForBands(c, (r0b, r1b) =>
        {
            for (int r = r0b; r < r1b; r++)
            {
                for (int dy = 0; dy < 2; dy++)
                {
                    int yy = 2 * r + dy, o = yy * st;
                    UpRow(yy, f, out int a0, out int a1, out float wy);
                    for (int x = 0; x < c.W; x++)
                    {
                        float glow = Up(_sY, x, a0, a1, wy);
                        int y0 = D[o + x];
                        int n = (int)((y0 - 16) * 0.93f + 20 + glow * 0.9f) + 16;           // soft haze + bloom
                        D[o + x] = ClY(Mx(y0, n, s));
                    }
                }
                int uo = c.UvO + r * st;
                for (int x = 0; x < c.W; x += 2)
                {
                    int u = D[uo + x], v = D[uo + x + 1];
                    D[uo + x] = ClC(Mx(u, 128 + (u - 128) * 11 / 10 + 2, s)); D[uo + x + 1] = ClC(Mx(v, 128 + (v - 128) * 11 / 10 + 3, s));
                }
            }
        });
    }

    // ------------------------------------------------------------------ hologram

    void Hologram(C c, Nv12Image img)
    {
        var S = Scratch(c, img);
        int w = c.W, h = c.H, st = c.St, s = c.S256;
        double t = c.Td;
        int slot = (int)(t * 25);
        float flick = 1f + 0.06f * MathF.Sin((float)(t * 60 % 6.2832)) + 0.05f * ((Hash(slot, 1, 31) & 255) / 255f - 0.5f);
        int period = Math.Max(6, h / 45), off = Math.Max(2, (w / 360) & ~1);
        double phase = t * 3.0;
        var D = c.D;
        ForBands(c, (r0, r1) =>
        {
            for (int r = r0; r < r1; r++)
            {
                for (int dy = 0; dy < 2; dy++)
                {
                    int yy = 2 * r + dy, o = yy * st;
                    double band = 0.5 + 0.5 * Math.Sin(yy * 6.2832 / period - phase * 6.2832);
                    float glow = (float)(band * band * band) * 48f;
                    float line = (yy % 3 == 0) ? 0.78f : 1f;
                    for (int x = 0; x < w; x++)
                    {
                        int y0 = S[o + x];
                        int n = 16 + (int)(((y0 - 16) * 0.68f * flick + glow) * line);
                        D[o + x] = ClY(Mx(y0, n, s));
                    }
                }
                int uo = c.UvO + r * st; int yc = 2 * r * st;
                for (int x = 0; x < w; x += 2)
                {
                    // the tint follows the luma sampled a few pixels to the side: cyan with a slight chroma fringe
                    float ln = (S[yc + Math.Max(0, x - off)] - 16) / 219f;
                    int nu = 128 + (int)(26 * ln) + 8, nv = 128 - (int)(58 * ln) - 8;
                    D[uo + x] = ClC(Mx(S[uo + x], nu, s)); D[uo + x + 1] = ClC(Mx(S[uo + x + 1], nv, s));
                }
            }
        });
    }

    // ------------------------------------------------------------------ neon edges

    static readonly byte[] NeonLut = Enumerable.Range(0, 2048).Select(m => (byte)(16 + 175 * Math.Min(1.0, Math.Sqrt(Math.Min(1.0, m / 380.0))))).ToArray();

    void Neon(C c, Nv12Image img)
    {
        var S = Scratch(c, img);
        int w = c.W, h = c.H, st = c.St, s = c.S256, k = Math.Max(1, h / 540);
        double ph = c.Td * 0.5;
        float cr = (float)Math.Cos(ph), sr = (float)Math.Sin(ph);
        var D = c.D;
        ForBands(c, (r0, r1) =>
        {
            for (int r = r0; r < r1; r++)
            {
                for (int dy = 0; dy < 2; dy++)
                {
                    int yy = 2 * r + dy, o = yy * st;
                    for (int x = 0; x < w; x++)
                    {
                        int y0 = S[o + x], n = 16;
                        if (yy >= k && yy < h - k && x >= k && x < w - k)
                        {
                            int gx = S[o - st * k + x + k] + 2 * S[o + x + k] + S[o + st * k + x + k] - S[o - st * k + x - k] - 2 * S[o + x - k] - S[o + st * k + x - k];
                            int gy = S[o + st * k + x - k] + 2 * S[o + st * k + x] + S[o + st * k + x + k] - S[o - st * k + x - k] - 2 * S[o - st * k + x] - S[o - st * k + x + k];
                            n = NeonLut[Math.Min(2047, Math.Abs(gx) + Math.Abs(gy))];
                        }
                        n += (y0 - 16) / 18;                                                  // a ghost of the picture
                        D[o + x] = ClY(Mx(y0, n, s));
                    }
                }
                int uo = c.UvO + r * st, yc = 2 * r;
                for (int x = 0; x < w; x += 2)
                {
                    int nu = 128, nv = 128;
                    if (yc >= k && yc < h - k && x >= k && x < w - k)
                    {
                        int o = yc * st + x;
                        int gx = S[o - st * k + x + k] + 2 * S[o + x + k] + S[o + st * k + x + k] - S[o - st * k + x - k] - 2 * S[o + x - k] - S[o + st * k + x - k];
                        int gy = S[o + st * k + x - k] + 2 * S[o + st * k + x] + S[o + st * k + x + k] - S[o - st * k + x - k] - 2 * S[o - st * k + x] - S[o - st * k + x + k];
                        float len = MathF.Sqrt((float)gx * gx + (float)gy * gy) + 1f;
                        float e = Math.Min(1f, len / 330f), nx = gx / len, ny = gy / len;
                        nu = 128 + (int)(125 * e * (nx * cr - ny * sr)); nv = 128 + (int)(125 * e * (nx * sr + ny * cr));
                    }
                    D[uo + x] = ClC(Mx(S[uo + x], nu, s)); D[uo + x + 1] = ClC(Mx(S[uo + x + 1], nv, s));
                }
            }
        });
    }

    // ------------------------------------------------------------------ ghost trails

    byte[] _hist = [];
    int _histW, _histH, _histStride;
    long _histPts;

    /// <summary>
    /// Each picture is mixed with a decaying memory of the earlier ones, so moving things leave trails. The memory is per instance
    /// (one per camera), is dropped when the size changes or the stream skips, and starts as a slightly shifted copy of the
    /// first picture so the effect shows from the first frame.
    /// </summary>
    void Ghost(C c, Nv12Image img)
    {
        int w = c.W, h = c.H, st = c.St, len = st * img.Height * 3 / 2, uvo = c.UvO;
        var D = c.D;
        bool reset = _hist.Length != len || _histW != w || _histH != h || _histStride != st || c.PtsUs < _histPts || c.PtsUs - _histPts > 2_000_000;
        if (reset)
        {
            if (_hist.Length != len) _hist = new byte[len];
            _histW = w; _histH = h; _histStride = st;
            int sh = Math.Max(2, (w / 80) & ~1);
            for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) _hist[y * st + x] = D[y * st + Math.Max(0, x - sh)];
            for (int y = 0; y < h / 2; y++) for (int x = 0; x < w; x++) _hist[uvo + y * st + x] = D[uvo + y * st + Math.Max(x & 1, x - sh)];
        }
        _histPts = c.PtsUs;
        var H = _hist; int s = c.S256;
        void Row(int o)
        {
            for (int x = 0; x < w; x++)
            {
                int cur = D[o + x], mix = (cur * 100 + H[o + x] * 156) >> 8;
                H[o + x] = (byte)mix;
                D[o + x] = (byte)Mx(cur, mix, s);
            }
        }
        Parallel.For(0, h + h / 2, r => Row(r < h ? r * st : uvo + (r - h) * st));
    }
}
