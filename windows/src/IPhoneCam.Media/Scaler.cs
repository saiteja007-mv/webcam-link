using System.Buffers;

namespace IPhoneCam.Media;

public static class Scaler
{
    /// <summary>
    /// Bilinear NV12 scale (1:1/2:1 ratios act as exact area average). letterbox = keep aspect, black bars (Y 16, UV 128);
    /// otherwise stretch. dst is resized to dstWidth x dstHeight (rounded down to even).
    /// </summary>
    public static void Scale(Nv12Image src, Nv12Image dst, int dstWidth, int dstHeight, bool letterbox)
    {
        dstWidth &= ~1; dstHeight &= ~1;
        if (dstWidth < 2 || dstHeight < 2 || src.Width < 2 || src.Height < 2) throw new ArgumentOutOfRangeException(nameof(dstWidth));
        dst.EnsureSize(dstWidth, dstHeight);
        dst.PtsUs = src.PtsUs;

        int rx = 0, ry = 0, rw = dstWidth, rh = dstHeight;
        if (letterbox)
        {
            double s = Math.Min((double)dstWidth / src.Width, (double)dstHeight / src.Height);
            rw = Math.Clamp((int)Math.Round(src.Width * s) & ~1, 2, dstWidth);
            rh = Math.Clamp((int)Math.Round(src.Height * s) & ~1, 2, dstHeight);
            rx = ((dstWidth - rw) / 2) & ~1;
            ry = ((dstHeight - rh) / 2) & ~1;
            if (rw != dstWidth || rh != dstHeight)
            {
                int ySize = dstWidth * dstHeight;
                dst.Data.AsSpan(0, ySize).Fill(16);
                dst.Data.AsSpan(ySize, ySize / 2).Fill(128);
            }
        }

        ScalePlane(src.Data, 0, src.Stride, src.Width, src.Height, dst.Data, 0, dst.Stride, rx, ry, rw, rh, 1);
        ScalePlane(src.Data, src.Stride * src.Height, src.Stride, src.Width / 2, src.Height / 2,
                   dst.Data, dst.Stride * dst.Height, dst.Stride, rx / 2, ry / 2, rw / 2, rh / 2, 2);
    }

    // channels = 1 for Y (bytes), 2 for UV (interleaved pairs; sw/dw count pairs)
    private static void ScalePlane(byte[] src, int srcOff, int srcStride, int sw, int sh,
                                   byte[] dst, int dstOff, int dstStride, int rx, int ry, int rw, int rh, int ch)
    {
        var pool = ArrayPool<int>.Shared;
        int[] x0 = pool.Rent(rw), x1 = pool.Rent(rw), fx = pool.Rent(rw);
        try
        {
            double sx = (double)sw / rw;
            for (int x = 0; x < rw; x++)
            {
                double p = Math.Max(0, (x + 0.5) * sx - 0.5);
                int i = (int)p;
                if (i >= sw - 1) { x0[x] = x1[x] = (sw - 1) * ch; fx[x] = 0; }
                else { x0[x] = i * ch; x1[x] = (i + 1) * ch; fx[x] = (int)((p - i) * 256); }
            }
            double sy = (double)sh / rh;
            int blocks = Math.Max(1, Math.Min(Environment.ProcessorCount, rh / 8));
            int rowsPer = (rh + blocks - 1) / blocks;
            Parallel.For(0, blocks, b =>
            {
                int yStart = b * rowsPer, yEnd = Math.Min(rh, yStart + rowsPer);
                for (int y = yStart; y < yEnd; y++)
                {
                    double p = Math.Max(0, (y + 0.5) * sy - 0.5);
                    int j = (int)p;
                    int j1 = j >= sh - 1 ? sh - 1 : j + 1;
                    if (j >= sh - 1) j = sh - 1;
                    int fy = j == j1 ? 0 : (int)((p - j) * 256);
                    var r0 = src.AsSpan(srcOff + j * srcStride, sw * ch);
                    var r1 = src.AsSpan(srcOff + j1 * srcStride, sw * ch);
                    var d = dst.AsSpan(dstOff + (ry + y) * dstStride + rx * ch, rw * ch);
                    if (ch == 1)
                    {
                        for (int x = 0; x < rw; x++)
                        {
                            int a = x0[x], c = x1[x], f = fx[x];
                            int top = (r0[a] << 8) + (r0[c] - r0[a]) * f;
                            int bot = (r1[a] << 8) + (r1[c] - r1[a]) * f;
                            d[x] = (byte)(((top << 8) + (bot - top) * fy + 32768) >> 16);
                        }
                    }
                    else
                    {
                        for (int x = 0; x < rw; x++)
                        {
                            int a = x0[x], c = x1[x], f = fx[x];
                            int topU = (r0[a] << 8) + (r0[c] - r0[a]) * f, botU = (r1[a] << 8) + (r1[c] - r1[a]) * f;
                            int topV = (r0[a + 1] << 8) + (r0[c + 1] - r0[a + 1]) * f, botV = (r1[a + 1] << 8) + (r1[c + 1] - r1[a + 1]) * f;
                            d[2 * x] = (byte)(((topU << 8) + (botU - topU) * fy + 32768) >> 16);
                            d[2 * x + 1] = (byte)(((topV << 8) + (botV - topV) * fy + 32768) >> 16);
                        }
                    }
                }
            });
        }
        finally { pool.Return(x0); pool.Return(x1); pool.Return(fx); }
    }
}
