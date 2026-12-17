using static IPhoneCam.FrameChannel.FrameChannelLayout;

namespace IPhoneCam.FrameChannel;

/// <summary>Virtual camera source side of the frame channel: creates the section. Use from one thread at a time.</summary>
public sealed unsafe class FrameChannelReader : IDisposable
{
    private readonly Section _section;
    private ulong _lastSeq;

    private FrameChannelReader(Section section)
    {
        _section = section;
        // Idempotent: another source instance (Frame Server Monitor, a second consumer process) may share the section.
        section.U32(OffVersion, LayoutVersion);
        section.U32(OffMaxWidth, MaxWidth);
        section.U32(OffMaxHeight, MaxHeight);
        section.U32(OffMagic, Magic); // last: a writer that sees the magic sees the rest
    }

    /// <summary>Section name actually created or opened (Global\ or Local\).</summary>
    public string Name => _section.Name;

    /// <summary>
    /// Creates (or opens) Global\IPhoneCam.Slot{n}.v1 with the contract's DACL; if that is denied (a normal user
    /// process lacks SeCreateGlobalPrivilege) uses Local\ instead. Throws Win32Exception if both fail.
    /// </summary>
    public static FrameChannelReader CreateOrOpen(int slot)
    {
        var section = Section.TryCreate(GlobalName(slot), out var error);
        if (section == null && error == Section.ErrorAccessDenied)
        {
            section = Section.TryCreate(LocalName(slot), out error);
            // CreateFileMapping on an existing section asks for full access, which the DACL gives only to
            // SYSTEM, LOCAL SERVICE and Administrators: a second non-elevated source opens it read/write instead.
            if (section == null && error == Section.ErrorAccessDenied)
                section = Section.TryOpen(LocalName(slot), out error);
        }
        return section != null
            ? new FrameChannelReader(section)
            : throw new System.ComponentModel.Win32Exception(error, $"cannot create frame channel for slot {slot}");
    }

    /// <summary>
    /// Copies the newest complete frame into dst if it is newer than the last one this reader returned.
    /// False when there is none, when the copy was torn (dst is then garbage: keep the previous frame elsewhere),
    /// or when the frame does not fit dst (size dst to <see cref="FrameChannelLayout.MaxImageBytes"/>).
    /// </summary>
    public bool TryReadLatest(Span<byte> dst, out FrameInfo info)
    {
        info = default;
        for (var attempt = 0; attempt < 3; attempt++) // a retry only happens if the writer lapped us mid-copy
        {
            var latest = _section.U64(OffLatestSeq);
            if (latest == 0 || latest == _lastSeq) return false;
            var slot = (int)_section.U32(OffLatestSlot);
            if ((uint)slot >= FrameSlotCount) return false;

            var p = _section.Base + FrameSlotOffset(slot);
            var s1 = Volatile.Read(ref *(ulong*)(p + SlotOffSeq));
            if (s1 == 0 || (s1 & 1) != 0) continue;

            var w = (int)*(uint*)(p + SlotOffWidth);
            var h = (int)*(uint*)(p + SlotOffHeight);
            var stride = (int)*(uint*)(p + SlotOffStride);
            var format = *(uint*)(p + SlotOffFormat);
            var pts = *(long*)(p + SlotOffPtsUs);
            var valid = format == FormatNv12 && w >= 2 && h >= 2 && w <= MaxWidth && h <= MaxHeight
                && (w | h) % 2 == 0 && stride >= w && (long)stride * h * 3 / 2 <= MaxImageBytes;
            var bytes = valid ? stride * h * 3 / 2 : 0;
            if (valid && bytes <= dst.Length)
                new ReadOnlySpan<byte>(p + FrameSlotHeaderSize, bytes).CopyTo(dst);

            Interlocked.MemoryBarrier(); // the copy's loads complete before seq is re-read
            if (Volatile.Read(ref *(ulong*)(p + SlotOffSeq)) != s1) continue; // torn

            _lastSeq = s1;
            if (!valid || bytes > dst.Length) return false;
            info = new FrameInfo(w, h, stride, s1, pts);
            return true;
        }
        return false;
    }

    /// <summary>Writer state; Disconnected when the writer heartbeat is missing or older than 1 s.</summary>
    public ChannelState WriterState(long nowUs)
    {
        var hb = (long)_section.U64(OffWriterHeartbeatUs);
        if (hb == 0 || nowUs - hb > WriterTimeoutUs) return ChannelState.Disconnected;
        var state = (ChannelState)_section.U32(OffWriterState);
        return state <= ChannelState.Connecting ? state : ChannelState.None;
    }

    public string StatusText => _section.ReadText(OffStatusText, StatusTextChars);
    public string DeviceName => _section.ReadText(OffDeviceName, DeviceNameChars);

    /// <summary>Call on every RequestSample while a consumer streams.</summary>
    public void PublishDemand(int width, int height, int fpsNum, int fpsDen)
    {
        _section.U32(OffDemandWidth, (uint)width);
        _section.U32(OffDemandHeight, (uint)height);
        _section.U32(OffDemandFpsNum, (uint)fpsNum);
        _section.U32(OffDemandFpsDen, (uint)fpsDen);
        _section.U64(OffDemandHeartbeatUs, (ulong)NowUs());
    }

    public void ClearDemand() => _section.U64(OffDemandHeartbeatUs, 0);

    public void Dispose() => _section.Dispose();
}
