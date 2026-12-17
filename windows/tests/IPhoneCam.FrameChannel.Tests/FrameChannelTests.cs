using System.Buffers.Binary;
using System.Security.Principal;
using IPhoneCam.FrameChannel;

namespace IPhoneCam.FrameChannel.Tests;

// One class so the tests run one after another: they share the section name of slot 3
// (slot 3 because a registered, running "iPhone Cam" uses slot 0).
public class FrameChannelTests
{
    private const int Slot = 3;

    private static byte[] Pattern(int stride, int height, int seed)
    {
        var buf = new byte[stride * height * 3 / 2];
        for (var i = 0; i < buf.Length; i++) buf[i] = (byte)(i * 7 + seed);
        return buf;
    }

    [Fact]
    public void Writer_finds_nothing_without_a_source() => Assert.Null(FrameChannelWriter.TryOpen(Slot));

    [Fact]
    public void Reader_gets_latest_frame_written()
    {
        using var reader = FrameChannelReader.CreateOrOpen(Slot);
        using var writer = FrameChannelWriter.TryOpen(Slot);
        Assert.NotNull(writer);
        Assert.Equal(reader.Name, writer.Name);

        var dst = new byte[FrameChannelLayout.MaxImageBytes];
        Assert.False(reader.TryReadLatest(dst, out _)); // nothing written yet

        var first = Pattern(1280, 720, 1);
        writer.WriteFrame(first, 1280, 720, 1280, 111);
        var second = Pattern(1344, 720, 2); // stride wider than the image
        writer.WriteFrame(second, 1280, 720, 1344, 222);

        Assert.True(reader.TryReadLatest(dst, out var info));
        Assert.Equal((1280, 720, 1344, 222L), (info.Width, info.Height, info.Stride, info.PtsUs));
        Assert.Equal(0ul, info.Seq % 2);
        Assert.True(dst.AsSpan(0, second.Length).SequenceEqual(second));
        Assert.False(reader.TryReadLatest(dst, out _)); // no newer frame

        writer.SetDeviceName("Saiteja's iPhone");
        writer.SetState(ChannelState.Paused, "paused for a call");
        var now = FrameChannelLayout.NowUs();
        Assert.Equal(ChannelState.Paused, reader.WriterState(now));
        Assert.Equal("paused for a call", reader.StatusText);
        Assert.Equal("Saiteja's iPhone", reader.DeviceName);
        writer.SetState(ChannelState.Live);
        Assert.Equal("", reader.StatusText);
        Assert.Equal(ChannelState.Live, reader.WriterState(now));

        Assert.False(writer.ReadDemand().Active);
        reader.PublishDemand(1920, 1080, 60, 1);
        Assert.Equal(new Demand(true, 1920, 1080, 60, 1), writer.ReadDemand());
        reader.ClearDemand();
        Assert.False(writer.ReadDemand().Active);
    }

    [Fact]
    public void A_new_writer_continues_after_the_old_one()
    {
        using var reader = FrameChannelReader.CreateOrOpen(Slot);
        var dst = new byte[FrameChannelLayout.MaxImageBytes];
        using (var w1 = FrameChannelWriter.TryOpen(Slot)!) w1.WriteFrame(Pattern(64, 64, 1), 64, 64, 64, 1);
        Assert.True(reader.TryReadLatest(dst, out var a));
        using (var w2 = FrameChannelWriter.TryOpen(Slot)!) w2.WriteFrame(Pattern(64, 64, 2), 64, 64, 64, 2);
        Assert.True(reader.TryReadLatest(dst, out var b));
        Assert.True(b.Seq > a.Seq);
        Assert.Equal(2, b.PtsUs);
    }

    [Fact]
    public void Reader_never_sees_a_torn_frame()
    {
        const int W = 640, H = 480, Frames = 2000;
        using var reader = FrameChannelReader.CreateOrOpen(Slot);
        using var writer = FrameChannelWriter.TryOpen(Slot)!;

        var done = false;
        var producer = new Thread(() =>
        {
            var buf = new byte[W * H * 3 / 2];
            for (ulong n = 1; n <= Frames; n++)
            {
                buf.AsSpan().Fill((byte)n);
                BinaryPrimitives.WriteUInt64LittleEndian(buf, n);
                BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(buf.Length - 8), n);
                writer.WriteFrame(buf, W, H, W, (long)n);
            }
            Volatile.Write(ref done, true);
        });

        var dst = new byte[FrameChannelLayout.MaxImageBytes];
        int got = 0, bad = 0;
        ulong lastN = 0, lastSeq = 0;
        producer.Start();
        while (true)
        {
            var finished = Volatile.Read(ref done);
            if (reader.TryReadLatest(dst, out var info))
            {
                var frame = dst.AsSpan(0, W * H * 3 / 2);
                var n = BinaryPrimitives.ReadUInt64LittleEndian(frame);
                var consistent = n == BinaryPrimitives.ReadUInt64LittleEndian(frame[^8..])
                    && frame[8..^8].IndexOfAnyExcept((byte)n) < 0
                    && (ulong)info.PtsUs == n && n > lastN && info.Seq > lastSeq;
                if (!consistent) bad++;
                got++;
                lastN = n;
                lastSeq = info.Seq;
            }
            else if (finished) break;
        }
        producer.Join();

        Assert.Equal(0, bad);
        Assert.True(got >= 20, $"reader only got {got} frames");
        Assert.Equal((ulong)Frames, lastN); // the final frame is always readable
    }

    [Fact]
    public void Stale_writer_heartbeat_reads_as_disconnected_after_1s()
    {
        using var reader = FrameChannelReader.CreateOrOpen(Slot);
        var now = FrameChannelLayout.NowUs();
        Assert.Equal(ChannelState.Disconnected, reader.WriterState(now)); // no writer ever

        using var writer = FrameChannelWriter.TryOpen(Slot)!;
        writer.SetState(ChannelState.Connecting);
        now = FrameChannelLayout.NowUs();
        Assert.Equal(ChannelState.Connecting, reader.WriterState(now));
        Assert.Equal(ChannelState.Connecting, reader.WriterState(now + 900_000));
        Assert.Equal(ChannelState.Disconnected, reader.WriterState(now + 1_100_000));
        writer.Heartbeat();
        Assert.Equal(ChannelState.Connecting, reader.WriterState(FrameChannelLayout.NowUs()));
    }

    [Fact]
    public void Demand_is_inactive_after_2s()
    {
        using var reader = FrameChannelReader.CreateOrOpen(Slot);
        using var writer = FrameChannelWriter.TryOpen(Slot)!;
        reader.PublishDemand(1280, 720, 30, 1);
        var now = FrameChannelLayout.NowUs();
        Assert.True(writer.ReadDemand(now + 1_900_000).Active);
        Assert.False(writer.ReadDemand(now + 2_100_000).Active);
    }

    [Fact]
    public void Two_readers_share_one_channel()
    {
        using var first = FrameChannelReader.CreateOrOpen(Slot);
        using var second = FrameChannelReader.CreateOrOpen(Slot);
        Assert.Equal(first.Name, second.Name);
        using var writer = FrameChannelWriter.TryOpen(Slot)!;
        writer.WriteFrame(Pattern(64, 64, 9), 64, 64, 64, 9);
        var dst = new byte[FrameChannelLayout.MaxImageBytes];
        Assert.True(first.TryReadLatest(dst, out var a));
        Assert.True(second.TryReadLatest(dst, out var b));
        Assert.Equal(a, b);
    }

    [Fact]
    public void Local_fallback_works_non_elevated()
    {
        using var reader = FrameChannelReader.CreateOrOpen(Slot);
        using var writer = FrameChannelWriter.TryOpen(Slot);
        Assert.NotNull(writer);
        Assert.Equal(reader.Name, writer.Name);
        var elevated = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
        Assert.Equal(elevated ? FrameChannelLayout.GlobalName(Slot) : FrameChannelLayout.LocalName(Slot), reader.Name);
    }
}
