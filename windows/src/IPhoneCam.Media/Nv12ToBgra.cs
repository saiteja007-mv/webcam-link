namespace IPhoneCam.Media;

public static class Nv12ToBgra
{
    /// <summary>NV12 (BT.709, limited range) to BGRA8888 (alpha 255). bgra needs dstStride*Height bytes.</summary>
    public static void Convert(Nv12Image src, Span<byte> bgra, int dstStride)
    {
        int w = src.Width, h = src.Height, stride = src.Stride;
        byte[] data = src.Data;
        // Span can't be captured by Parallel.For; pin through a local copy of the pointer.
        unsafe
        {
            fixed (byte* pd = bgra)
            fixed (byte* ps = data)
            {
                nint dBase = (nint)pd, sBase = (nint)ps;
                int pairs = h / 2;
                int blocks = Math.Max(1, Math.Min(Environment.ProcessorCount, pairs / 4));
                int per = (pairs + blocks - 1) / blocks;
                Parallel.For(0, blocks, b =>
                {
                    byte* d0 = (byte*)dBase; byte* s0 = (byte*)sBase;
                    byte* uvPlane = s0 + (long)stride * h;
                    int end = Math.Min(pairs, (b + 1) * per);
                    for (int py = b * per; py < end; py++)
                    {
                        byte* uvRow = uvPlane + (long)py * stride;
                        for (int k = 0; k < 2; k++)
                        {
                            int y = py * 2 + k;
                            byte* yRow = s0 + (long)y * stride;
                            byte* o = d0 + (long)y * dstStride;
                            for (int x = 0; x < w; x++)
                            {
                                int u = uvRow[(x & ~1)] - 128, v = uvRow[(x & ~1) + 1] - 128;
                                int c = 298 * (yRow[x] - 16) + 128;
                                int r = (c + 459 * v) >> 8;
                                int g = (c - 55 * u - 136 * v) >> 8;
                                int bl = (c + 541 * u) >> 8;
                                o[0] = (byte)(bl < 0 ? 0 : bl > 255 ? 255 : bl);
                                o[1] = (byte)(g < 0 ? 0 : g > 255 ? 255 : g);
                                o[2] = (byte)(r < 0 ? 0 : r > 255 ? 255 : r);
                                o[3] = 255;
                                o += 4;
                            }
                        }
                    }
                });
            }
        }
    }
}
