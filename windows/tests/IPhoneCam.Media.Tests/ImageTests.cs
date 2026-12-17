using IPhoneCam.Media;

namespace IPhoneCam.Media.Tests;

public class ImageTests
{
    private static Nv12Image Solid(int w, int h, byte y, byte u, byte v)
    {
        var img = new Nv12Image();
        img.EnsureSize(w, h);
        img.Data.AsSpan(0, w * h).Fill(y);
        for (int i = 0; i < w * h / 2; i += 2) { img.Data[w * h + i] = u; img.Data[w * h + i + 1] = v; }
        return img;
    }

    [Fact]
    public void EnsureSizeReusesBuffer()
    {
        var img = new Nv12Image();
        img.EnsureSize(1920, 1080);
        var buf = img.Data;
        Assert.Equal(1920, img.Stride);
        Assert.True(buf.Length >= 1920 * 1080 * 3 / 2);
        img.EnsureSize(1280, 720);
        Assert.Same(buf, img.Data);
    }

    [Fact]
    public void ScalerOutputSize()
    {
        var src = Solid(1920, 1080, 100, 128, 128);
        var dst = new Nv12Image();
        Scaler.Scale(src, dst, 1280, 720, false);
        Assert.Equal((1280, 720, 1280), (dst.Width, dst.Height, dst.Stride));
        Assert.All(dst.Data.AsSpan(0, 1280 * 720).ToArray(), b => Assert.Equal(100, b));
        Scaler.Scale(src, dst, 641, 361, false); // odd sizes round down to even
        Assert.Equal((640, 360), (dst.Width, dst.Height));
    }

    [Fact]
    public void LetterboxBars()
    {
        var src = Solid(1920, 1080, 180, 90, 200);
        var dst = new Nv12Image();
        Scaler.Scale(src, dst, 640, 640, true); // 16:9 into square: picture 640x360, bars 140 rows
        int ySize = 640 * 640;
        for (int x = 0; x < 640; x++)
        {
            Assert.Equal(16, dst.Data[10 * 640 + x]);
            Assert.Equal(16, dst.Data[630 * 640 + x]);
            Assert.Equal(180, dst.Data[320 * 640 + x]);
        }
        Assert.Equal(128, dst.Data[ySize + 5 * 640]);
        Assert.Equal(128, dst.Data[ySize + 5 * 640 + 1]);
        Assert.Equal(90, dst.Data[ySize + 160 * 640]);
        Assert.Equal(200, dst.Data[ySize + 160 * 640 + 1]);
        // bar/picture boundary: picture occupies rows 140..499
        Assert.Equal(16, dst.Data[139 * 640 + 100]);
        Assert.Equal(180, dst.Data[140 * 640 + 100]);
        Assert.Equal(180, dst.Data[499 * 640 + 100]);
        Assert.Equal(16, dst.Data[500 * 640 + 100]);
    }

    [Fact]
    public void GradientStaysMonotonicAndEndsMatch()
    {
        var src = new Nv12Image();
        src.EnsureSize(1920, 1080);
        for (int y = 0; y < 1080; y++)
            for (int x = 0; x < 1920; x++) src.Data[y * 1920 + x] = (byte)(16 + x * 219 / 1919);
        src.Data.AsSpan(1920 * 1080, 1920 * 540).Fill(128);
        var dst = new Nv12Image();
        Scaler.Scale(src, dst, 1280, 720, false);
        int prev = -1;
        for (int x = 0; x < 1280; x++)
        {
            int v = dst.Data[360 * 1280 + x];
            Assert.True(v >= prev, $"x={x} {v}<{prev}");
            int expect = 16 + (int)Math.Round((x + 0.5) * 1.5 * 219 / 1919);
            Assert.InRange(v, expect - 3, expect + 3);
            prev = v;
        }
        Assert.InRange((int)dst.Data[360 * 1280], 16, 18);
        Assert.InRange((int)dst.Data[360 * 1280 + 1279], 233, 235);
    }

    [Theory]
    [InlineData(235, 128, 128, 255, 255, 255)]
    [InlineData(16, 128, 128, 0, 0, 0)]
    [InlineData(63, 102, 240, 255, 0, 0)]
    public void Nv12ToBgraKnownColours(byte y, byte u, byte v, int r, int g, int b)
    {
        var img = Solid(16, 16, y, u, v);
        var bgra = new byte[16 * 16 * 4];
        Nv12ToBgra.Convert(img, bgra, 16 * 4);
        foreach (int px in new[] { 0, 8 * 16 + 8, 255 })
        {
            Assert.InRange((int)bgra[px * 4 + 0], b - 3, b + 3);
            Assert.InRange((int)bgra[px * 4 + 1], g - 3, g + 3);
            Assert.InRange((int)bgra[px * 4 + 2], r - 3, r + 3);
            Assert.Equal(255, bgra[px * 4 + 3]);
        }
    }

    [Fact]
    public void AnnexBSplitHandlesThreeAndFourByteStartCodes()
    {
        // H.264: SPS, PPS, IDR(first_mb=0) | non-IDR slice first_mb=0 | slice with first_mb!=0 (same AU as previous)
        byte[] s = [
            0,0,0,1, 0x67, 1,2,  0,0,1, 0x68, 3,  0,0,0,1, 0x65, 0x88, 9,9,
            0,0,1, 0x41, 0x9a, 5,5,
            0,0,1, 0x41, 0x40, 6,6 ];
        var aus = AnnexB.SplitAccessUnits(s, false);
        Assert.Equal(2, aus.Count);
        Assert.Equal(s.Length, aus.Sum(a => a.Length));
        Assert.Equal(0x67, aus[0].Span[4]);
        Assert.Equal(0x41, aus[1].Span[3]);
    }
}
