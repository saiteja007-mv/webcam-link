using IPhoneCam.Media;

namespace IPhoneCam.Media.Tests;

/// <summary>A deterministic picture that looks a little like a camera shot: sky, sun, hills, a house with windows, a face, colour bars.</summary>
public static class TestScene
{
    public static Nv12Image Make(int w, int h, long pts = 0)
    {
        var img = new Nv12Image { PtsUs = pts };
        img.EnsureSize(w, h);
        var d = img.Data;
        int uvo = img.UvOffset;
        Parallel.For(0, h, y =>
        {
            for (int x = 0; x < w; x++)
            {
                var (r, g, b) = Pixel(x, y, w, h);
                d[y * w + x] = (byte)Math.Clamp(16 + (0.257 * r + 0.504 * g + 0.098 * b), 16, 235);
                if ((x & 1) == 0 && (y & 1) == 0 && x + 1 < w && y / 2 < h / 2)
                {
                    int o = uvo + (y / 2) * w + x;
                    d[o] = (byte)Math.Clamp(128 + (-0.148 * r - 0.291 * g + 0.439 * b), 16, 240);
                    d[o + 1] = (byte)Math.Clamp(128 + (0.439 * r - 0.368 * g - 0.071 * b), 16, 240);
                }
            }
        });
        return img;
    }

    static (double r, double g, double b) Pixel(int x, int y, int w, int h)
    {
        double u = (double)x / w, v = (double)y / h, a = (double)w / h;
        double r, g, b;
        if (v < 0.60) { double t = v / 0.6; r = 90 + 120 * t; g = 150 + 80 * t; b = 235 - 20 * t; }   // sky
        else { double hill = 0.60 + 0.06 * Math.Sin(u * 9) + 0.04 * Math.Sin(u * 23); double k = Math.Clamp((v - hill) * 6, 0, 1); r = 70 - 30 * k; g = 140 - 40 * k; b = 60 - 20 * k; }
        double dx = (u - 0.82) * a, dy = v - 0.2;                                                  // sun
        if (dx * dx + dy * dy < 0.0064) { r = 255; g = 235; b = 120; }
        if (u > 0.55 && u < 0.78 && v > 0.32 && v < 0.62)                                          // house
        {
            r = 180; g = 70; b = 55;
            double wx = (u - 0.55) / 0.23 * 4, wy = (v - 0.32) / 0.30 * 3;
            if (wx % 1 > 0.25 && wx % 1 < 0.75 && wy % 1 > 0.25 && wy % 1 < 0.7) { r = 240; g = 220; b = 140; }
        }
        double fx = (u - 0.28) * a, fy = v - 0.50;                                                 // face
        double fr = fx * fx + fy * fy;
        if (fr < 0.045)
        {
            double sh = 1 - fr * 6; r = 226 * sh; g = 176 * sh; b = 146 * sh;
            if (Math.Abs(fx + 0.06) < 0.025 && Math.Abs(fy + 0.04) < 0.012) { r = g = b = 30; }
            if (Math.Abs(fx - 0.06) < 0.025 && Math.Abs(fy + 0.04) < 0.012) { r = g = b = 30; }
            if (Math.Abs(fx) < 0.06 && Math.Abs(fy - 0.07) < 0.008) { r = 170; g = 50; b = 60; }
        }
        if (u > 0.04 && u < 0.46 && v > 0.08 && v < 0.27)                                          // a sign with lines of "text"
        {
            r = 240; g = 236; b = 220;
            double ty = (v - 0.08) / 0.19 * 3, tx = (u - 0.04) / 0.42 * 40;
            int line = (int)ty; double fl = ty - line;
            if (fl > 0.25 && fl < 0.75 && (int)tx % 6 != 5 && ((int)tx * 7 + line * 3) % 5 != 0) { r = 30; g = 30; b = 40; }
        }
        if (v > 0.88)                                                                              // colour bars
        {
            int bar = (int)(u * 8);
            (r, g, b) = bar switch { 0 => (235, 235, 235), 1 => (235, 235, 16), 2 => (16, 235, 235), 3 => (16, 235, 16), 4 => (235, 16, 235), 5 => (235, 16, 16), 6 => (16, 16, 235), _ => (20, 20, 20) };
        }
        return (Math.Clamp(r, 0, 255), Math.Clamp(g, 0, 255), Math.Clamp(b, 0, 255));
    }
}
