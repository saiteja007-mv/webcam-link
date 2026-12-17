namespace IPhoneCam.Media;

// Retro screens: everything here works on cells (blocks of pixels), so it needs no scratch copy.
public sealed partial class FrameFilter
{
    static readonly byte[] Bayer4 = [0, 8, 2, 10, 12, 4, 14, 6, 3, 11, 1, 9, 15, 7, 13, 5];

    /// <summary>Mean luma of a cell (five samples) and the chroma at its centre.</summary>
    static void CellColor(C c, int x0, int y0, int w, int h, out int y, out int u, out int v)
    {
        var D = c.D; int st = c.St;
        int cx = x0 + w / 2, cy = y0 + h / 2;
        int xa = x0 + w / 4, xb = x0 + w * 3 / 4, ya = y0 + h / 4, yb = y0 + h * 3 / 4;   // all inside the cell: a neighbour may be written at the same time
        y = (D[cy * st + cx] + D[ya * st + xa] + D[ya * st + xb] + D[yb * st + xa] + D[yb * st + xb]) / 5;
        int uo = c.UvO + (cy / 2) * st + (cx & ~1);
        u = D[uo]; v = D[uo + 1];
    }

    /// <summary>Paints the cell with one colour, blended with what is there by the strength.</summary>
    static void FillCell(C c, int x0, int y0, int w, int h, int Y, int U, int V)
    {
        var D = c.D; int st = c.St, s = c.S256;
        for (int y = y0; y < y0 + h; y++)
            for (int x = x0, o = y * st + x0; x < x0 + w; x++, o++) D[o] = ClY(Mx(D[o], Y, s));
        for (int y = y0; y < y0 + h; y += 2)
            for (int x = x0; x < x0 + w; x += 2)
            {
                int o = c.UvO + y / 2 * st + x;
                D[o] = ClC(Mx(D[o], U, s)); D[o + 1] = ClC(Mx(D[o + 1], V, s));
            }
    }

    // ------------------------------------------------------------------ Game Boy

    static readonly (int y, int u, int v)[] GbPalette = [Yuv(15, 56, 15), Yuv(48, 98, 48), Yuv(139, 172, 15), Yuv(155, 188, 15)];

    void GameBoy(C c)
    {
        int bs = Math.Max(2, (c.H / 144) & ~1);
        ForCells(c, bs, bs, (x0, y0, w, h) =>
        {
            CellColor(c, x0, y0, w, h, out int y, out _, out _);
            double n = (y - 16) / 219.0 * 3 + (Bayer4[((y0 / bs) & 3) * 4 + ((x0 / bs) & 3)] / 16.0 - 0.47) * 0.9;
            var p = GbPalette[Cl((int)Math.Round(n), 0, 3)];
            FillCell(c, x0, y0, w, h, p.y, p.u, p.v);
        });
    }

    // ------------------------------------------------------------------ Teletext (8 colours) and CGA (4 colours)

    static readonly (int y, int u, int v)[] TtPalette =
        Enumerable.Range(0, 8).Select(i => Yuv((i & 1) != 0 ? 255 : 0, (i & 2) != 0 ? 255 : 0, (i & 4) != 0 ? 255 : 0)).ToArray();

    void Teletext(C c)
    {
        int cw = Math.Max(2, (c.W / 80) & ~1), ch = Math.Max(2, (c.H / 72) & ~1);   // 2 x 3 "sixel" blocks of a 40 x 24 page
        ForCells(c, cw, ch, (x0, y0, w, h) =>
        {
            CellColor(c, x0, y0, w, h, out int y, out int u, out int v);
            Rgb(y, u, v, out int r, out int g, out int b);
            int t = Bayer4[((y0 / ch) & 3) * 4 + ((x0 / cw) & 3)] * 16 - 120;
            int idx = (r + t > 128 ? 1 : 0) | (g + t > 128 ? 2 : 0) | (b + t > 128 ? 4 : 0);
            var p = TtPalette[idx];
            FillCell(c, x0, y0, w, h, p.y, p.u, p.v);
        });
    }

    static readonly (int y, int u, int v)[] CgaPalette = [Yuv(0, 0, 0), Yuv(85, 255, 255), Yuv(255, 85, 255), Yuv(255, 255, 255)];

    void CgaScreen(C c)
    {
        int bs = Math.Max(2, (c.H / 200) & ~1);
        ForCells(c, bs, bs, (x0, y0, w, h) =>
        {
            CellColor(c, x0, y0, w, h, out int y, out _, out _);
            double n = (y - 16) / 219.0 * 3 + (Bayer4[((y0 / bs) & 3) * 4 + ((x0 / bs) & 3)] / 16.0 - 0.47) * 1.1;
            var p = CgaPalette[Cl((int)Math.Round(n), 0, 3)];
            FillCell(c, x0, y0, w, h, p.y, p.u, p.v);
        });
    }

    // ------------------------------------------------------------------ ASCII and Matrix

    const string AsciiRamp = " .-:=+*#%@";
    const string MatrixChars = "0123456789AEMCR:=+*#/-";

    /// <summary>Glyph cell: dots are gs x gs pixels, 6 x 8 dots including the gap. Both sizes even.</summary>
    static void GlyphCells(C c, out int gs, out int cw, out int ch)
    {
        gs = Math.Max(1, c.W / 640); cw = 6 * gs; ch = 8 * gs;
        if ((cw & 1) != 0) cw++;
        if ((ch & 1) != 0) ch++;
    }

    static void PaintGlyph(C c, int x0, int y0, int w, int h, int gs, char ch, int fgY, int fgU, int fgV, int bgY, int bgU, int bgV)
    {
        var D = c.D; int st = c.St, s = c.S256;
        for (int y = y0; y < y0 + h; y++)
        {
            int gy = (y - y0) / gs;
            for (int x = x0, o = y * st + x0; x < x0 + w; x++, o++)
            {
                int gx = (x - x0) / gs;
                bool on = gx < 5 && gy < 7 && GlyphBit(ch, gx, gy);
                D[o] = ClY(Mx(D[o], on ? fgY : bgY, s));
            }
        }
        for (int y = y0; y < y0 + h; y += 2)
        {
            int gy = (y - y0) / gs;
            for (int x = x0; x < x0 + w; x += 2)
            {
                int gx = (x - x0) / gs;
                bool on = gx < 5 && gy < 7 && GlyphBit(ch, gx, gy);
                int o = c.UvO + y / 2 * st + x;
                D[o] = ClC(Mx(D[o], on ? fgU : bgU, s)); D[o + 1] = ClC(Mx(D[o + 1], on ? fgV : bgV, s));
            }
        }
    }

    void Ascii(C c)
    {
        GlyphCells(c, out int gs, out int cw, out int ch);
        ForCells(c, cw, ch, (x0, y0, w, h) =>
        {
            CellColor(c, x0, y0, w, h, out int y, out int u, out int v);
            double n = Math.Pow(Math.Clamp((y - 16) / 219.0, 0, 1), 1.6);        // dark areas stay empty, so the picture reads
            char g = AsciiRamp[Math.Min(AsciiRamp.Length - 1, (int)(n * AsciiRamp.Length))];
            // glyphs keep the colour of what they stand for, brightened so they read on black
            int fy = 16 + (int)(Math.Min(1.0, 0.35 + n) * 219);
            PaintGlyph(c, x0, y0, w, h, gs, g, fy, 128 + (u - 128) * 3 / 2, 128 + (v - 128) * 3 / 2, 16, 128, 128);
        });
    }

    static readonly (int y, int u, int v) MatrixHead = Yuv(215, 255, 215), MatrixBg = Yuv(0, 8, 0);

    void MatrixCode(C c)
    {
        GlyphCells(c, out int gs, out int cw, out int ch);
        int cols = (c.W + cw - 1) / cw, rows = (c.H + ch - 1) / ch;
        double t = c.Td;
        int slot = (int)(t * 6);                                           // glyphs change six times a second
        ForCells(c, cw, ch, (x0, y0, w, h) =>
        {
            int col = x0 / cw, row = y0 / ch;
            CellColor(c, x0, y0, w, h, out int y, out _, out _);
            double lum = Math.Clamp((y - 16) / 219.0, 0, 1);
            // a bright head falls down every column; the cells above it fade out behind it
            double speed = 4 + (Hash(col, 3, 21) & 7), len = rows * 0.5 + (Hash(col, 4, 21) & 7);
            double span = rows + len, head = (t * speed + (Hash(col, 5, 21) & 1023) / 1023.0 * span) % span;
            double behind = head - row;                                    // 0 = at the head
            double trail = behind < 0 ? 0 : Math.Max(0, 1 - behind / len);
            double inten = Math.Clamp(0.12 + 0.55 * lum + 0.8 * trail * trail, 0, 1);
            char g = MatrixChars[(int)((uint)Hash(col, row, slot) % (uint)MatrixChars.Length)];
            bool isHead = behind >= 0 && behind < 1.2;
            int fy, fu, fv;
            if (isHead) (fy, fu, fv) = MatrixHead;
            else
            {
                var gr = Yuv(0, 255 * inten, 30 * inten);
                (fy, fu, fv) = gr;
            }
            PaintGlyph(c, x0, y0, w, h, gs, g, fy, fu, fv, MatrixBg.y, MatrixBg.u, MatrixBg.v);
        });
    }

    // ------------------------------------------------------------------ halftone newspaper

    void Halftone(C c)
    {
        int w = c.W, h = c.H, st = c.St, s = c.S256;
        double cs = Math.Max(4, h / 110.0), k = 0.70710678 / cs * 2 * Math.PI;
        // cos(u) + cos(v) of the 45-degree screen is 2 cos(a) cos(b): per column and per row tables, one multiply per pixel
        var ca = new float[w]; var sa = new float[w]; var cb = new float[h]; var sb = new float[h];
        for (int x = 0; x < w; x++) { ca[x] = (float)Math.Cos(k * x); sa[x] = (float)Math.Sin(k * x); }
        for (int y = 0; y < h; y++) { cb[y] = (float)Math.Cos(k * y); sb[y] = (float)Math.Sin(k * y); }
        var ink = Yuv(30, 26, 28); var paper = Yuv(226, 220, 200);
        var D = c.D;
        float T(int x, int y, int lum)
        {
            float screen = 0.5f + 0.5f * ca[x] * cb[y];                    // 0..1 dot profile
            float n = (lum - 16) / 219f;
            return Math.Clamp((n - screen) * 6f + 0.5f, 0, 1);              // 1 = paper, 0 = ink
        }
        ForBands(c, (r0, r1) =>
        {
            for (int r = r0; r < r1; r++)
            {
                for (int dy = 0; dy < 2; dy++)
                {
                    int yy = 2 * r + dy, o = yy * st;
                    for (int x = 0; x < w; x++)
                    {
                        int y0 = D[o + x];
                        float t = T(x, yy, y0);
                        D[o + x] = ClY(Mx(y0, (int)(ink.y + t * (paper.y - ink.y)), s));
                    }
                }
                int uo = c.UvO + r * st;
                for (int x = 0; x < w; x += 2)
                {
                    float t = T(x, 2 * r, D[(2 * r) * st + x]);             // (luma here was already replaced, so only the paper tint matters)
                    int u = D[uo + x], v = D[uo + x + 1];
                    D[uo + x] = ClC(Mx(u, paper.u + (u - 128) * 2 / 5, s)); D[uo + x + 1] = ClC(Mx(v, paper.v + (v - 128) * 2 / 5, s));
                }
            }
        });
    }

    // ------------------------------------------------------------------ LED dot wall

    void LedWall(C c)
    {
        int cs = Math.Max(6, (c.H / 72) & ~1);
        ForCells(c, cs, cs, (x0, y0, w, h) =>
        {
            CellColor(c, x0, y0, w, h, out int y, out int u, out int v);
            var D = c.D; int st = c.St, s = c.S256;
            double cx = x0 + w / 2.0, cy = y0 + h / 2.0, rad = cs * 0.43, soft = Math.Max(1.0, cs * 0.09);
            int ly = 16 + Math.Min(219, (y - 16) * 5 / 4), lu = 128 + (u - 128) * 6 / 5, lv = 128 + (v - 128) * 6 / 5;
            for (int py = y0; py < y0 + h; py++)
                for (int px = x0, o = py * st + x0; px < x0 + w; px++, o++)
                {
                    double d = Math.Sqrt((px + 0.5 - cx) * (px + 0.5 - cx) + (py + 0.5 - cy) * (py + 0.5 - cy));
                    double a = Math.Clamp((rad - d) / soft + 0.5, 0, 1);
                    D[o] = ClY(Mx(D[o], 16 + (int)((ly - 16) * a), s));
                }
            for (int py = y0; py < y0 + h; py += 2)
                for (int px = x0; px < x0 + w; px += 2)
                {
                    double d = Math.Sqrt((px + 1 - cx) * (px + 1 - cx) + (py + 1 - cy) * (py + 1 - cy));
                    double a = Math.Clamp((rad - d) / soft + 0.5, 0, 1);
                    int o = c.UvO + py / 2 * st + px;
                    D[o] = ClC(Mx(D[o], 128 + (int)((lu - 128) * a), s)); D[o + 1] = ClC(Mx(D[o + 1], 128 + (int)((lv - 128) * a), s));
                }
        });
    }
}
