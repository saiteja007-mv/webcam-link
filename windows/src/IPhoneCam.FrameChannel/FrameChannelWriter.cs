using static IPhoneCam.FrameChannel.FrameChannelLayout;

namespace IPhoneCam.FrameChannel;

/// <summary>
/// Tray side of the frame channel. The virtual camera source creates the section; this only opens it,
/// so poll <see cref="TryOpen"/> (every 250 ms) until it returns non-null. Use from one thread at a time.
/// </summary>
public sealed unsafe class FrameChannelWriter : IDisposable
{
    private readonly Section _section;
    private int _latestSlot;
    private ulong _k; // seqlock counter: frame k is written with seq 2k+1, completed with 2k+2

    private FrameChannelWriter(Section section)
    {
        _section = section;
        _latestSlot = (int)(section.U32(OffLatestSlot) % FrameSlotCount);
        _k = section.U64(OffLatestSeq) / 2; // continue after the frames of a previous writer
    }

    /// <summary>Section name actually opened (Global\ or Local\).</summary>
    public string Name => _section.Name;

    /// <summary>Opens slot's section (Global\ first, then Local\). Null if it does not exist (yet) or is not initialised.</summary>
    public static FrameChannelWriter? TryOpen(int slot)
    {
        var section = Section.TryOpen(GlobalName(slot), out _) ?? Section.TryOpen(LocalName(slot), out _);
        if (section == null) return null;
        if (section.U32(OffMagic) != Magic || section.U32(OffVersion) != LayoutVersion)
        {
            section.Dispose(); // source still initialising, or an incompatible version
            return null;
        }
        return new FrameChannelWriter(section);
    }

    /// <summary>Publishes one NV12 frame (Y plane of stride × height, UV plane right after it). Also beats the heartbeat.</summary>
    public void WriteFrame(ReadOnlySpan<byte> nv12, int width, int height, int stride, long ptsUs)
    {
        if (width < 2 || height < 2 || width > MaxWidth || height > MaxHeight || (width | height) % 2 != 0)
            throw new ArgumentException($"bad NV12 size {width}x{height}");
        if (stride < width || (long)stride * height * 3 / 2 > MaxImageBytes)
            throw new ArgumentException($"bad stride {stride} for {width}x{height}");
        var bytes = stride * height * 3 / 2;
        if (nv12.Length < bytes)
            throw new ArgumentException($"need {bytes} bytes, got {nv12.Length}", nameof(nv12));

        var slot = (_latestSlot + 1) % FrameSlotCount;
        var p = _section.Base + FrameSlotOffset(slot);
        var k = _k++;
        var done = 2 * k + 2;

        Interlocked.Exchange(ref *(long*)(p + SlotOffSeq), (long)(2 * k + 1)); // full fence: odd before the copy
        nv12[..bytes].CopyTo(new Span<byte>(p + FrameSlotHeaderSize, bytes));
        *(uint*)(p + SlotOffWidth) = (uint)width;
        *(uint*)(p + SlotOffHeight) = (uint)height;
        *(uint*)(p + SlotOffStride) = (uint)stride;
        *(uint*)(p + SlotOffFormat) = FormatNv12;
        *(long*)(p + SlotOffPtsUs) = ptsUs;
        *(ulong*)(p + SlotOffFrameNumber) = k;
        Volatile.Write(ref *(ulong*)(p + SlotOffSeq), done); // release: frame visible before seq is even

        _section.U32(OffLatestSlot, (uint)slot);
        _section.U64(OffLatestSeq, done);
        _latestSlot = slot;
        Heartbeat();
    }

    /// <summary>Sets the writer state and the card text (null clears it, so the source uses its default text).</summary>
    public void SetState(ChannelState state, string? statusText = null)
    {
        _section.WriteText(OffStatusText, StatusTextChars, statusText);
        _section.U32(OffWriterState, (uint)state);
        Heartbeat();
    }

    public void SetDeviceName(string name) => _section.WriteText(OffDeviceName, DeviceNameChars, name);

    /// <summary>Call at least every 250 ms; older than 1 s means "tray app gone" to the source.</summary>
    public void Heartbeat() => _section.U64(OffWriterHeartbeatUs, (ulong)NowUs());

    public Demand ReadDemand() => ReadDemand(NowUs());

    public Demand ReadDemand(long nowUs)
    {
        var hb = (long)_section.U64(OffDemandHeartbeatUs);
        return new Demand(hb != 0 && nowUs - hb < DemandTimeoutUs,
            (int)_section.U32(OffDemandWidth), (int)_section.U32(OffDemandHeight),
            (int)_section.U32(OffDemandFpsNum), (int)_section.U32(OffDemandFpsDen));
    }

    public void Dispose() => _section.Dispose();
}
