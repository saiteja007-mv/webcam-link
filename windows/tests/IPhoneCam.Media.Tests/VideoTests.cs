using System.Diagnostics;
using System.Globalization;
using IPhoneCam.Media;
using Xunit.Abstractions;

namespace IPhoneCam.Media.Tests;

public class VideoTests(ITestOutputHelper log)
{
    private static string Fx(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", name);
    private static byte[] Load(string name) => File.ReadAllBytes(Fx(name));
    private static double YMean(string name) =>
        double.Parse(File.ReadAllText(Fx(name + ".ymean.txt")).Trim(), CultureInfo.InvariantCulture);

    public static TheoryData<string, bool, int, int, int> Clips => new()
    {
        { "hevc_1080p60.h265", true, 1920, 1080, 120 },
        { "h264_720p30.h264", false, 1280, 720, 60 },
        { "h264_360p30.h264", false, 640, 360, 30 },
        { "hevc_2160p30.h265", true, 3840, 2160, 30 },
    };

    [Theory, MemberData(nameof(Clips))]
    public void SplitCountEqualsFrameCount(string file, bool hevc, int w, int h, int frames)
    {
        var aus = AnnexB.SplitAccessUnits(Load(file), hevc);
        Assert.Equal(frames, aus.Count);
        Assert.Equal(Load(file).Length, aus.Sum(a => a.Length)); // lossless split
    }

    [Theory, MemberData(nameof(Clips))]
    public void EveryFrameDecodesWithRightSizeAndLuma(string file, bool hevc, int w, int h, int frames)
    {
        var aus = AnnexB.SplitAccessUnits(Load(file), hevc);
        using var dec = new VideoDecoder(hevc);
        var img = new Nv12Image();
        int ok = 0;
        double firstMean = -1;
        for (int i = 0; i < aus.Count; i++)
        {
            if (!dec.Decode(aus[i].Span, i * 16667L, img)) continue;
            ok++;
            Assert.Equal(w, img.Width);
            Assert.Equal(h, img.Height);
            Assert.Equal(w, img.Stride);
            Assert.Equal(i * 16667L, img.PtsUs);
            double m = Mean(img.Data.AsSpan(0, w * h));
            if (firstMean < 0) firstMean = m;
            else Assert.InRange(m, firstMean - 8, firstMean + 8); // broken references would wreck the picture
        }
        Assert.Equal(frames, ok);
        Assert.InRange(firstMean, YMean(file) - 8, YMean(file) + 8);
    }

    [Fact]
    public void DecodesOnFreshDedicatedThread()
    {
        int ok = 0;
        Exception? err = null;
        var th = new Thread(() =>
        {
            try
            {
                var aus = AnnexB.SplitAccessUnits(Load("hevc_1080p60.h265"), true);
                using var dec = new VideoDecoder(true);
                var img = new Nv12Image();
                for (int i = 0; i < 20; i++) if (dec.Decode(aus[i].Span, i, img)) ok++;
            }
            catch (Exception e) { err = e; }
        });
        th.Start();
        th.Join();
        Assert.Null(err);
        Assert.Equal(20, ok);
    }

    [Fact]
    public void GarbageGivesNoFramesAndNoException()
    {
        var rnd = new Random(1);
        foreach (bool hevc in new[] { true, false })
        {
            using var dec = new VideoDecoder(hevc);
            var img = new Nv12Image();
            var junk = new byte[5000];
            for (int n = 0; n < 20; n++)
            {
                rnd.NextBytes(junk);
                Assert.False(dec.Decode(junk, n, img));
            }
            // junk that looks like Annex-B
            var fake = new byte[] { 0, 0, 0, 1, 0x65, 0x88, 0x84, 0, 1, 2, 3, 4, 5, 6, 7, 8 };
            Assert.False(dec.Decode(fake, 0, img));
            Assert.False(dec.Decode(ReadOnlySpan<byte>.Empty, 0, img));
        }
    }

    [Fact]
    public void GarbageIsRecordedAsFailure()
    {
        foreach (bool hevc in new[] { true, false })
        {
            using var dec = new VideoDecoder(hevc);
            var img = new Nv12Image();
            Assert.Null(dec.LastError);
            Assert.Equal(0, dec.FailureCount);
            var junk = new byte[5000];
            var rnd = new Random(3);
            for (int n = 1; n <= 5; n++)
            {
                rnd.NextBytes(junk);
                junk[0] = 0xAB; // never a start code
                Assert.False(dec.Decode(junk, n, img));
                Assert.Equal(n, dec.FailureCount);
            }
            Assert.Contains("Annex-B", dec.LastError?.Message);
        }
    }

    [Fact]
    public void ValidStreamRecordsNoFailure()
    {
        var aus = AnnexB.SplitAccessUnits(Load("h264_720p30.h264"), false);
        using var dec = new VideoDecoder(false);
        var img = new Nv12Image();
        foreach (var au in aus.Take(30)) dec.Decode(au.Span, 0, img);
        Assert.Equal(0, dec.FailureCount);
        Assert.Null(dec.LastError);
    }

    [Fact]
    public void RecoversWithValidStreamAfterGarbage()
    {
        var aus = AnnexB.SplitAccessUnits(Load("h264_720p30.h264"), false);
        using var dec = new VideoDecoder(false);
        var img = new Nv12Image();
        var junk = new byte[3000];
        new Random(2).NextBytes(junk);
        dec.Decode(junk, 0, img);
        int ok = 0;
        for (int i = 0; i < aus.Count; i++) if (dec.Decode(aus[i].Span, i, img)) ok++;
        Assert.Equal(aus.Count, ok);
    }

    [Fact]
    public void ResolutionChangeMidStream()
    {
        var a = Load("h264_360p30.h264");
        var b = Load("h264_720p30.h264");
        var all = a.Concat(b).ToArray();
        var aus = AnnexB.SplitAccessUnits(all, false);
        Assert.Equal(90, aus.Count);
        using var dec = new VideoDecoder(false);
        var img = new Nv12Image();
        int small = 0, big = 0;
        for (int i = 0; i < aus.Count; i++)
        {
            Assert.True(dec.Decode(aus[i].Span, i, img), $"frame {i}");
            if (img.Width == 640 && img.Height == 360) { small++; Assert.Equal(0, big); }
            else if (img.Width == 1280 && img.Height == 720) big++;
            else Assert.Fail($"unexpected size {img.Width}x{img.Height}");
        }
        Assert.Equal(30, small);
        Assert.Equal(60, big);
    }

    [Fact]
    public void MeasureDecodeAndScaleTimes()
    {
        foreach (var (file, w, h) in new[] { ("hevc_1080p60.h265", 1920, 1080), ("hevc_2160p30.h265", 3840, 2160) })
        {
            var aus = AnnexB.SplitAccessUnits(Load(file), true);
            using var dec = new VideoDecoder(true);
            var img = new Nv12Image();
            var times = new List<double>();
            for (int i = 0; i < aus.Count; i++)
            {
                long t0 = Stopwatch.GetTimestamp();
                Assert.True(dec.Decode(aus[i].Span, i, img));
                if (i >= 2) times.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
            }
            times.Sort();
            log.WriteLine($"decode {w}x{h} HEVC: mean {times.Average():F2} ms, median {times[times.Count / 2]:F2} ms, max {times[^1]:F2} ms over {times.Count} frames");
        }

        var src = new Nv12Image();
        src.EnsureSize(1920, 1080);
        for (int i = 0; i < src.Width * src.Height; i++) src.Data[i] = (byte)(16 + i * 7 % 200);
        var dst = new Nv12Image();
        for (int i = 0; i < 20; i++) Scaler.Scale(src, dst, 1280, 720, false); // warmup
        var st = new List<double>();
        for (int i = 0; i < 100; i++)
        {
            long t0 = Stopwatch.GetTimestamp();
            Scaler.Scale(src, dst, 1280, 720, false);
            st.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
        }
        st.Sort();
        log.WriteLine($"scale 1920x1080 -> 1280x720: mean {st.Average():F2} ms, median {st[st.Count / 2]:F2} ms, p95 {st[95]:F2} ms");
        var bgra = new byte[1280 * 720 * 4];
        long b0 = Stopwatch.GetTimestamp();
        for (int i = 0; i < 20; i++) Nv12ToBgra.Convert(dst, bgra, 1280 * 4);
        log.WriteLine($"nv12->bgra 1280x720: {Stopwatch.GetElapsedTime(b0).TotalMilliseconds / 20:F2} ms");
        Assert.True(st[st.Count / 2] < 8, "scale unexpectedly slow");
    }

    private static double Mean(ReadOnlySpan<byte> s)
    {
        long sum = 0;
        foreach (var b in s) sum += b;
        return (double)sum / s.Length;
    }
}
