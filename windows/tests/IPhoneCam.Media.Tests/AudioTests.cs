using IPhoneCam.Media;

namespace IPhoneCam.Media.Tests;

public class AudioTests
{
    private static short[] Tone(int frames, int channels, ref double phase)
    {
        var d = new short[frames * channels];
        for (int i = 0; i < frames; i++)
        {
            short s = (short)(8000 * Math.Sin(phase));
            phase += 2 * Math.PI * 440 / 48000;
            for (int c = 0; c < channels; c++) d[i * channels + c] = s;
        }
        return d;
    }

    [Fact]
    public void UnderrunIsSilence()
    {
        var jb = new AudioJitterBuffer(60);
        var dst = new short[480 * 2];
        Array.Fill(dst, (short)1234);
        Assert.Equal(480, jb.Read(dst, 2));
        Assert.All(dst, s => Assert.Equal(0, s));

        // below target: still silence (priming)
        double ph = 0;
        jb.Push(0, Tone(480 * 3, 2, ref ph), 2);
        Array.Fill(dst, (short)1234);
        jb.Read(dst, 2);
        Assert.All(dst, s => Assert.Equal(0, s));

        // fill past target, play, then run dry: tail of the last read must be silence, not stale data
        jb.Push(0, Tone(480 * 5, 2, ref ph), 2); // total 8*10ms = 80 ms
        int dryReads = 0;
        short[] last = new short[480 * 2];
        for (int i = 0; i < 12; i++)
        {
            Array.Fill(last, (short)1234);
            jb.Read(last, 2);
            if (last.All(s => s == 0)) dryReads++;
        }
        Assert.True(dryReads >= 3);
        Assert.Equal(0, jb.BufferedMs);
    }

    [Fact]
    public void MonoIsDuplicatedToStereo()
    {
        var jb = new AudioJitterBuffer(20);
        var mono = new short[960];
        for (int i = 0; i < mono.Length; i++) mono[i] = (short)(i + 1);
        jb.Push(0, mono, 1);
        var dst = new short[100 * 2];
        jb.Read(dst, 2);
        for (int i = 0; i < 100; i++) { Assert.Equal(i + 1, dst[2 * i]); Assert.Equal(i + 1, dst[2 * i + 1]); }
    }

    [Fact]
    public void SteadyStateStaysNearTarget()
    {
        var jb = new AudioJitterBuffer(60);
        double ph = 0;
        int worst = 0;
        var dst = new short[480 * 2];
        for (int i = 0; i < 3000; i++)
        {
            jb.Push(i * 10000L, Tone(480, 2, ref ph), 2);
            jb.Read(dst, 2);
            if (i > 20) worst = Math.Max(worst, Math.Abs(jb.BufferedMs - 60));
        }
        Assert.InRange(worst, 0, 11);
    }

    [Fact]
    public void ClockDriftOfTenthPercentOverTenMinutesStaysWithin20Ms()
    {
        foreach (double drift in new[] { 1.001, 0.999 })
        {
            var jb = new AudioJitterBuffer(60);
            double ph = 0;
            var dst = new short[480 * 2];
            double nextPush = 0; // microseconds; producer clock is `drift` times faster/slower
            double pushInterval = 10000.0 / drift;
            int worst = 0;
            int reads = 60 * 100 * 10; // 10 min of 10 ms reads
            for (int r = 0; r < reads; r++)
            {
                double now = r * 10000.0;
                while (nextPush <= now) { jb.Push((long)nextPush, Tone(480, 2, ref ph), 2); nextPush += pushInterval; }
                // level the listener is about to hear behind = what is buffered when the audio thread reads
                if (r > 500) worst = Math.Max(worst, Math.Abs(jb.BufferedMs - 60));
                jb.Read(dst, 2);
            }
            Assert.InRange(worst, 0, 20);
        }
    }

    [Fact]
    public void ThreadSafePushAndRead()
    {
        var jb = new AudioJitterBuffer(60);
        var cts = new CancellationTokenSource(500);
        var t1 = Task.Run(() => { double ph = 0; while (!cts.IsCancellationRequested) { jb.Push(0, Tone(480, 2, ref ph), 2); Thread.Sleep(1); } });
        var t2 = Task.Run(() => { var d = new short[480 * 2]; while (!cts.IsCancellationRequested) { jb.Read(d, 2); Thread.Sleep(1); } });
        Task.WaitAll(t1, t2);
    }

    [Fact]
    public void RenderDevicesEnumerates()
    {
        var devs = AudioRenderer.RenderDevices();
        Assert.NotNull(devs);
        Assert.Null(AudioRenderer.FindDevice("definitely-not-a-device-xyz"));
    }
}
