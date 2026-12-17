using System.ComponentModel;
using System.Runtime.InteropServices;
using static IPhoneCam.FrameChannel.FrameChannelLayout;

namespace IPhoneCam.FrameChannel;

/// <summary>A mapped view of the whole channel section, plus the small field helpers both sides use.</summary>
internal sealed unsafe partial class Section : IDisposable
{
    public const int ErrorAccessDenied = 5;
    private nint _handle;

    private Section(nint handle, byte* view, string name) { _handle = handle; Base = view; Name = name; }

    public byte* Base { get; private set; }
    public string Name { get; }

    /// <summary>Creates (or opens, if it exists) the section with the contract's DACL. Null + error code on failure.</summary>
    public static Section? TryCreate(string name, out int error)
    {
        if (ConvertStringSecurityDescriptorToSecurityDescriptorW(Sddl, 1, out var sd, 0) == 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "SDDL");
        try
        {
            var sa = new SECURITY_ATTRIBUTES { nLength = sizeof(SECURITY_ATTRIBUTES), lpSecurityDescriptor = sd };
            var h = CreateFileMappingW(-1, &sa, PAGE_READWRITE, (uint)(TotalSize >> 32), (uint)TotalSize, name);
            error = h == 0 ? Marshal.GetLastPInvokeError() : 0;
            return h == 0 ? null : Map(h, name, out error);
        }
        finally { LocalFree(sd); }
    }

    /// <summary>Opens an existing section read+write. Null + error code if absent or not accessible.</summary>
    public static Section? TryOpen(string name, out int error)
    {
        var h = OpenFileMappingW(FILE_MAP_READ | FILE_MAP_WRITE, 0, name);
        error = h == 0 ? Marshal.GetLastPInvokeError() : 0;
        return h == 0 ? null : Map(h, name, out error);
    }

    private static Section? Map(nint handle, string name, out int error)
    {
        var view = MapViewOfFile(handle, FILE_MAP_READ | FILE_MAP_WRITE, 0, 0, (nuint)TotalSize);
        error = view == 0 ? Marshal.GetLastPInvokeError() : 0;
        if (view != 0) return new Section(handle, (byte*)view, name);
        CloseHandle(handle);
        return null;
    }

    public uint U32(int offset) => Volatile.Read(ref *(uint*)(Base + offset));
    public ulong U64(int offset) => Volatile.Read(ref *(ulong*)(Base + offset));
    public void U32(int offset, uint value) => Volatile.Write(ref *(uint*)(Base + offset), value);
    public void U64(int offset, ulong value) => Volatile.Write(ref *(ulong*)(Base + offset), value);

    public string ReadText(int offset, int maxChars)
    {
        var span = new ReadOnlySpan<char>(Base + offset, maxChars);
        var end = span.IndexOf('\0');
        return new string(end < 0 ? span : span[..end]);
    }

    public void WriteText(int offset, int maxChars, string? text)
    {
        var dst = new Span<char>(Base + offset, maxChars);
        var src = (text ?? "").AsSpan();
        if (src.Length > maxChars - 1) src = src[..(maxChars - 1)];
        src.CopyTo(dst);
        dst[src.Length..].Clear();
    }

    public void Dispose()
    {
        if (Base != null) { UnmapViewOfFile((nint)Base); Base = null; }
        if (_handle != 0) { CloseHandle(_handle); _handle = 0; }
    }

    private const uint PAGE_READWRITE = 0x04;
    private const uint FILE_MAP_WRITE = 0x02;
    private const uint FILE_MAP_READ = 0x04;

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES { public int nLength; public nint lpSecurityDescriptor; public int bInheritHandle; }

    [LibraryImport("kernel32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateFileMappingW(nint hFile, SECURITY_ATTRIBUTES* attributes, uint protect, uint maxSizeHigh, uint maxSizeLow, string name);

    [LibraryImport("kernel32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint OpenFileMappingW(uint desiredAccess, int inheritHandle, string name);

    [LibraryImport("kernel32", SetLastError = true)]
    private static partial nint MapViewOfFile(nint mapping, uint desiredAccess, uint offsetHigh, uint offsetLow, nuint bytes);

    [LibraryImport("kernel32")]
    private static partial int UnmapViewOfFile(nint baseAddress);

    [LibraryImport("kernel32")]
    private static partial int CloseHandle(nint handle);

    [LibraryImport("kernel32")]
    private static partial nint LocalFree(nint mem);

    [LibraryImport("advapi32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial int ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, uint revision, out nint descriptor, nint size);
}
