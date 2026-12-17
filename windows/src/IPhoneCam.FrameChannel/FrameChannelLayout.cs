using System.Diagnostics;

namespace IPhoneCam.FrameChannel;

/// <summary>Writer state in the channel header (docs/FRAMECHANNEL.md).</summary>
public enum ChannelState : uint { None = 0, Live = 1, Paused = 2, Disconnected = 3, Connecting = 4 }

/// <summary>What the consumer side wants: Active while a Windows app streams from the camera.</summary>
public readonly record struct Demand(bool Active, int Width, int Height, int FpsNum, int FpsDen);

/// <summary>Geometry and identity of a frame read from the channel.</summary>
public readonly record struct FrameInfo(int Width, int Height, int Stride, ulong Seq, long PtsUs);

/// <summary>Frame channel v1 layout. docs/FRAMECHANNEL.md is the contract; keep both in sync.</summary>
public static class FrameChannelLayout
{
    public const uint Magic = 0x46435049; // "IPCF"
    public const uint LayoutVersion = 1;
    public const int CameraSlots = 4;
    public const int MaxWidth = 3840;
    public const int MaxHeight = 2160;
    public const int MaxImageBytes = MaxWidth * MaxHeight * 3 / 2;

    public const int HeaderSize = 4096;
    public const int FrameSlotCount = 3;
    public const int FrameSlotHeaderSize = 64;
    public const int FrameSlotSize = FrameSlotHeaderSize + MaxImageBytes;
    public const long TotalSize = HeaderSize + (long)FrameSlotCount * FrameSlotSize;

    // header
    public const int OffMagic = 0;
    public const int OffVersion = 4;
    public const int OffMaxWidth = 8;
    public const int OffMaxHeight = 12;
    public const int OffWriterHeartbeatUs = 16;
    public const int OffWriterState = 24;
    public const int OffLatestSlot = 28;
    public const int OffLatestSeq = 32;
    public const int OffDemandWidth = 40;
    public const int OffDemandHeight = 44;
    public const int OffDemandFpsNum = 48;
    public const int OffDemandFpsDen = 52;
    public const int OffDemandHeartbeatUs = 56;
    public const int OffStatusText = 64;
    public const int StatusTextChars = 128;
    public const int OffDeviceName = 320;
    public const int DeviceNameChars = 64;

    // frame slot header
    public const int SlotOffSeq = 0;
    public const int SlotOffWidth = 8;
    public const int SlotOffHeight = 12;
    public const int SlotOffStride = 16;
    public const int SlotOffFormat = 20;
    public const int SlotOffPtsUs = 24;
    public const int SlotOffFrameNumber = 32;
    public const uint FormatNv12 = 1;

    public const long WriterTimeoutUs = 1_000_000;
    public const long DemandTimeoutUs = 2_000_000;

    /// <summary>SDDL of the section: SYSTEM, LOCAL SERVICE, Administrators full; interactive and authenticated users read/write.</summary>
    public const string Sddl = "D:(A;;GA;;;SY)(A;;GA;;;LS)(A;;GA;;;BA)(A;;GRGW;;;IU)(A;;GRGW;;;AU)";

    public static long FrameSlotOffset(int frameSlot) => HeaderSize + (long)frameSlot * FrameSlotSize;

    public static string GlobalName(int slot) => $@"Global\IPhoneCam.Slot{Check(slot)}.v1";
    public static string LocalName(int slot) => $@"Local\IPhoneCam.Slot{Check(slot)}.v1";
    public static Guid SlotClsid(int slot) => new($"6E1B3A10-6C1F-4E5B-9A61-1C0A5B7E2D0{Check(slot)}");

    /// <summary>
    /// QPC microseconds, same value in every process. Equal to
    /// <c>Stopwatch.GetTimestamp() * 1_000_000 / Stopwatch.Frequency</c> but split so it cannot overflow
    /// (the plain product overflows after ~10.7 days of uptime at a 10 MHz QPC).
    /// </summary>
    public static long NowUs()
    {
        long ts = Stopwatch.GetTimestamp(), f = Stopwatch.Frequency;
        return ts / f * 1_000_000 + ts % f * 1_000_000 / f;
    }

    /// <summary>The slot (0..3) whose class id this is, or -1.</summary>
    public static int SlotOf(Guid clsid)
    {
        for (var i = 0; i < CameraSlots; i++)
            if (SlotClsid(i) == clsid) return i;
        return -1;
    }

    private static int Check(int slot) =>
        (uint)slot < CameraSlots ? slot : throw new ArgumentOutOfRangeException(nameof(slot), slot, "slot must be 0..3");
}
