using System.Runtime.InteropServices;

namespace IPhoneCam.Media;

/// <summary>
/// In-process Media Foundation decoder MFT (H.265 or H.264 Annex-B access unit in, tightly packed NV12 out, system memory).
/// One input produces its picture immediately (low-latency mode, no B-frames). Not thread-safe.
/// COM is driven through raw vtable calls so no interop package is needed.
/// </summary>
public sealed unsafe class VideoDecoder : IDisposable
{
    // ---- MF / COM constants ----
    private const int S_OK = 0;
    private const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);
    private const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xC00D6D61);
    private const int MF_E_TRANSFORM_TYPE_NOT_SET = unchecked((int)0xC00D6D60);
    private const int MF_E_NOTACCEPTING = unchecked((int)0xC00D36B5);

    private static readonly Guid CLSID_H265Decoder = new("420A51A3-D605-430C-B4FC-45274FA6C562");
    private static readonly Guid CLSID_H264Decoder = new("62CE7E72-4C71-4D20-B15D-452831A87D9D");
    private static readonly Guid IID_IMFTransform = new("bf94c121-5b05-4e6f-8000-ba598961414d");
    private static readonly Guid IID_ICodecAPI = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");
    private static readonly Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid MF_MT_FRAME_SIZE = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid MF_MT_DEFAULT_STRIDE = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    private static readonly Guid MF_MT_MINIMUM_DISPLAY_APERTURE = new("d7388766-18fe-48c6-a177-ee894867c8c4");
    private static readonly Guid MF_MT_INTERLACE_MODE = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    private static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFVideoFormat_NV12 = new("3231564E-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFVideoFormat_HEVC = new("43564548-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFVideoFormat_H264 = new("34363248-0000-0010-8000-00AA00389B71");
    private static readonly Guid CODECAPI_AVLowLatencyMode = new("9c27891a-ed7a-40e1-88e8-b22727a024ee"); // == MF_LOW_LATENCY

    [DllImport("mfplat.dll")] private static extern int MFStartup(uint version, uint flags);
    [DllImport("mfplat.dll")] private static extern int MFCreateMediaType(out nint type);
    [DllImport("mfplat.dll")] private static extern int MFCreateSample(out nint sample);
    [DllImport("mfplat.dll")] private static extern int MFCreateMemoryBuffer(uint maxLength, out nint buffer);
    [DllImport("ole32.dll")] private static extern int CoInitializeEx(nint reserved, uint flags);
    [DllImport("ole32.dll")] private static extern int CoCreateInstance(in Guid clsid, nint outer, uint ctx, in Guid iid, out nint obj);

    private static readonly object s_initLock = new();
    private static bool s_started;

    [ThreadStatic] private static bool t_comInit;

    /// <summary>Every thread that touches MF needs a COM apartment: init MTA once per thread (S_FALSE / RPC_E_CHANGED_MODE are fine).</summary>
    private static void EnsureCom()
    {
        if (t_comInit) return;
        CoInitializeEx(0, 0);
        t_comInit = true;
    }

    private static void EnsureMf()
    {
        EnsureCom();
        lock (s_initLock)
        {
            if (s_started) return;
            Marshal.ThrowExceptionForHR(MFStartup(0x00020070, 0));
            s_started = true;
        }
    }

    // ---- raw vtable helpers ----
    private static nint Fn(nint obj, int slot) => ((nint*)*(nint*)obj)[slot];
    private static void Release(ref nint obj)
    {
        if (obj == 0) return;
        ((delegate* unmanaged[Stdcall]<nint, uint>)Fn(obj, 2))(obj);
        obj = 0;
    }
    private static int QueryInterface(nint obj, in Guid iid, out nint result)
    {
        nint r;
        int hr;
        fixed (Guid* g = &iid) hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Fn(obj, 0))(obj, g, &r);
        result = hr == 0 ? r : 0;
        return hr;
    }
    // IMFAttributes
    private static int GetUInt32(nint a, in Guid key, out uint v) { uint x; int hr; fixed (Guid* k = &key) hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, uint*, int>)Fn(a, 7))(a, k, &x); v = x; return hr; }
    private static int GetUInt64(nint a, in Guid key, out ulong v) { ulong x; int hr; fixed (Guid* k = &key) hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, ulong*, int>)Fn(a, 8))(a, k, &x); v = x; return hr; }
    private static int GetGuid(nint a, in Guid key, out Guid v) { Guid x; int hr; fixed (Guid* k = &key) hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)Fn(a, 10))(a, k, &x); v = x; return hr; }
    private static int GetBlob(nint a, in Guid key, byte* buf, uint size, out uint written) { uint w; int hr; fixed (Guid* k = &key) hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, byte*, uint, uint*, int>)Fn(a, 15))(a, k, buf, size, &w); written = w; return hr; }
    private static int SetUInt32(nint a, in Guid key, uint v) { fixed (Guid* k = &key) return ((delegate* unmanaged[Stdcall]<nint, Guid*, uint, int>)Fn(a, 21))(a, k, v); }
    private static int SetUInt64(nint a, in Guid key, ulong v) { fixed (Guid* k = &key) return ((delegate* unmanaged[Stdcall]<nint, Guid*, ulong, int>)Fn(a, 22))(a, k, v); }
    private static int SetGuid(nint a, in Guid key, in Guid v) { fixed (Guid* k = &key) fixed (Guid* g = &v) return ((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)Fn(a, 24))(a, k, g); }
    // IMFTransform
    private int ProcessMessage(int msg, nuint param) => ((delegate* unmanaged[Stdcall]<nint, int, nuint, int>)Fn(_mft, 23))(_mft, msg, param);
    private int ProcessInput(nint sample) => ((delegate* unmanaged[Stdcall]<nint, uint, nint, uint, int>)Fn(_mft, 24))(_mft, 0, sample, 0);
    private int GetOutputAvailableType(uint index, out nint type) { nint t; int hr = ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, int>)Fn(_mft, 14))(_mft, 0, index, &t); type = hr == 0 ? t : 0; return hr; }
    private int SetInputType(nint type) => ((delegate* unmanaged[Stdcall]<nint, uint, nint, uint, int>)Fn(_mft, 15))(_mft, 0, type, 0);
    private int SetOutputType(nint type) => ((delegate* unmanaged[Stdcall]<nint, uint, nint, uint, int>)Fn(_mft, 16))(_mft, 0, type, 0);
    private int GetOutputCurrentType(out nint type) { nint t; int hr = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Fn(_mft, 18))(_mft, 0, &t); type = hr == 0 ? t : 0; return hr; }

    [StructLayout(LayoutKind.Sequential)]
    private struct OutputStreamInfo { public uint Flags, Size, Alignment; }

    [StructLayout(LayoutKind.Sequential)]
    private struct OutputDataBuffer { public uint StreamId; public nint Sample; public uint Status; public nint Events; }

    [DllImport("mfplat.dll")] private static extern int MFTEnumEx(in Guid category, uint flags, in MftRegisterTypeInfo input, nint output, out nint activates, out uint count);
    [DllImport("ole32.dll")] private static extern void CoTaskMemFree(nint p);
    private static readonly Guid MFT_CATEGORY_VIDEO_DECODER = new("d6c02d4b-6833-45b4-971a-05a4b04bab91");

    [StructLayout(LayoutKind.Sequential)]
    private struct MftRegisterTypeInfo { public Guid Major, Sub; }

    /// <summary>The H.264 MFT has a fixed CLSID; the HEVC one comes from the Store "HEVC Video Extensions" and must be found via MFTEnumEx.</summary>
    private static nint CreateMft(bool hevc)
    {
        if (CoCreateInstance(hevc ? CLSID_H265Decoder : CLSID_H264Decoder, 0, 1 /*INPROC*/, IID_IMFTransform, out nint direct) == S_OK) return direct;

        var input = new MftRegisterTypeInfo { Major = MFMediaType_Video, Sub = hevc ? MFVideoFormat_HEVC : MFVideoFormat_H264 };
        int hr = MFTEnumEx(MFT_CATEGORY_VIDEO_DECODER, 0x41 /*SYNCMFT | SORTANDFILTER*/, input, 0, out nint list, out uint n);
        Marshal.ThrowExceptionForHR(hr);
        try
        {
            for (uint i = 0; i < n; i++)
            {
                nint act = ((nint*)list)[i];
                nint obj;
                // IMFActivate::ActivateObject (slot 33)
                int ahr;
                fixed (Guid* iid = &IID_IMFTransform)
                    ahr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Fn(act, 33))(act, iid, &obj);
                if (ahr == S_OK && obj != 0) return obj;
            }
        }
        finally
        {
            for (uint i = 0; i < n; i++) { nint act = ((nint*)list)[i]; Release(ref act); }
            CoTaskMemFree(list);
        }
        throw new NotSupportedException(hevc ? "No H.265 decoder MFT (install 'HEVC Video Extensions')" : "No H.264 decoder MFT");
    }

    private static readonly byte[] HevcAud = [0, 0, 0, 1, 0x46, 0x01, 0x50];

    // ---- state ----
    private nint _mft, _codecApi;
    private nint _outSample;       // our own output sample when the MFT does not allocate
    private bool _providesSamples;
    private uint _outSize;
    private bool _disposed;
    private bool _eosStarted;

    // current output geometry
    private int _frameW, _frameH, _stride;
    private int _cropX, _cropY, _cropW, _cropH;
    private bool _haveOutputType;

    public bool Hevc { get; }
    public int LastHr, LowLatAttrHr = -1, LowLatApiHr = -1; // last MFT HRESULT, diagnostics only

    /// <summary>Why the last failed <see cref="Decode"/> failed: the exception, or a COMException carrying the MFT HRESULT. Null until one fails.</summary>
    public Exception? LastError { get; private set; }
    /// <summary>Decode calls that failed (bad input or an MFT error), not ones that simply produced no picture yet.</summary>
    public long FailureCount { get; private set; }
    private Exception? _error; // first failure inside the current Decode call
    private void Fail(string what, int hr) => _error ??= new COMException($"{what} failed (0x{hr:X8})", hr);

    public VideoDecoder(bool hevc)
    {
        Hevc = hevc;
        EnsureMf();
        _mft = CreateMft(hevc);

        // low latency: both via the transform attributes and ICodecAPI
        nint attrs;
        if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)Fn(_mft, 8))(_mft, &attrs) == S_OK && attrs != 0)
        {
            LowLatAttrHr = SetUInt32(attrs, CODECAPI_AVLowLatencyMode, 1);
            Release(ref attrs);
        }
        if (QueryInterface(_mft, IID_ICodecAPI, out _codecApi) == S_OK)
        {
            byte* variant = stackalloc byte[24];
            new Span<byte>(variant, 24).Clear();
            *(ushort*)variant = 19; // VT_UI4
            *(uint*)(variant + 8) = 1;
            fixed (Guid* g = &CODECAPI_AVLowLatencyMode)
                LowLatApiHr = ((delegate* unmanaged[Stdcall]<nint, Guid*, byte*, int>)Fn(_codecApi, 9))(_codecApi, g, variant);
        }

        nint inType;
        Marshal.ThrowExceptionForHR(MFCreateMediaType(out inType));
        try
        {
            SetGuid(inType, MF_MT_MAJOR_TYPE, MFMediaType_Video);
            SetGuid(inType, MF_MT_SUBTYPE, hevc ? MFVideoFormat_HEVC : MFVideoFormat_H264);
            SetUInt32(inType, MF_MT_INTERLACE_MODE, 2); // progressive
            // The HEVC MFT lists no output types until it knows a frame size; the real size arrives via STREAM_CHANGE.
            SetUInt64(inType, MF_MT_FRAME_SIZE, (1920UL << 32) | 1080);
            Marshal.ThrowExceptionForHR(SetInputType(inType));
        }
        finally { Release(ref inType); }

        TryNegotiateOutput();
        ProcessMessage(0x10000000, 0); // NOTIFY_BEGIN_STREAMING
        ProcessMessage(0x10000003, 0); // NOTIFY_START_OF_STREAM
    }

    /// <summary>
    /// Decode one Annex-B access unit. Returns true and fills <paramref name="output"/> (cropped to the display aperture,
    /// stride = width) when a picture came out; false for "no picture" or undecodable input. Never throws:
    /// a failure is recorded in <see cref="LastError"/> and <see cref="FailureCount"/>.
    /// </summary>
    public bool Decode(ReadOnlySpan<byte> annexBAccessUnit, long ptsUs, Nv12Image output)
    {
        _error = null;
        bool got = false;
        if (_disposed) _error = new ObjectDisposedException(nameof(VideoDecoder));
        else if (annexBAccessUnit.Length < 5) _error = new ArgumentException($"access unit of {annexBAccessUnit.Length} bytes is too short");
        else if (!StartsWithStartCode(annexBAccessUnit)) // the MFT silently swallows such bytes, so catch them here
            _error = new ArgumentException($"not Annex-B: no start code (first bytes {Convert.ToHexString(annexBAccessUnit[..4])})");
        else
        {
            try { EnsureCom(); got = DecodeCore(annexBAccessUnit, ptsUs, output); }
            catch (Exception e) { _error ??= e; }
        }
        if (!got && _error is not null) { LastError = _error; FailureCount++; }
        return got;
    }

    /// <summary>Annex-B: optional leading zero bytes, then 00 00 01.</summary>
    private static bool StartsWithStartCode(ReadOnlySpan<byte> au)
    {
        int i = 0;
        while (i < au.Length && au[i] == 0) i++;
        return i >= 2 && i < au.Length && au[i] == 1;
    }

    private bool DecodeCore(ReadOnlySpan<byte> au, long ptsUs, Nv12Image output)
    {
        if (!Feed(au, ptsUs)) return false;
        bool got = false;
        for (int guard = 0; guard < 8; guard++)
        {
            int r = PullOne(output, ptsUs);
            if (r == 1) got = true;
            else if (r == 0) break;      // need more input
            else if (r == 2) continue;   // stream change handled, retry
            else break;
        }
        return got;
    }

    private bool Feed(ReadOnlySpan<byte> au, long ptsUs)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            nint sample = 0, buffer = 0;
            try
            {
                int hr0;
                if ((hr0 = MFCreateSample(out sample)) != S_OK) { Fail("MFCreateSample", hr0); return false; }
                // The HEVC MFT only releases a picture once it sees the start of the next AU, which costs a frame of delay.
                // A trailing access-unit delimiter announces that boundary right away.
                int total = au.Length + (Hevc ? HevcAud.Length : 0);
                if ((hr0 = MFCreateMemoryBuffer((uint)total, out buffer)) != S_OK) { Fail("MFCreateMemoryBuffer", hr0); return false; }
                byte* p; uint max, cur;
                if ((hr0 = ((delegate* unmanaged[Stdcall]<nint, byte**, uint*, uint*, int>)Fn(buffer, 3))(buffer, &p, &max, &cur)) != S_OK) { Fail("input buffer Lock", hr0); return false; }
                au.CopyTo(new Span<byte>(p, au.Length));
                if (Hevc) HevcAud.CopyTo(new Span<byte>(p + au.Length, HevcAud.Length));
                ((delegate* unmanaged[Stdcall]<nint, int>)Fn(buffer, 4))(buffer);
                ((delegate* unmanaged[Stdcall]<nint, uint, int>)Fn(buffer, 6))(buffer, (uint)total);
                ((delegate* unmanaged[Stdcall]<nint, nint, int>)Fn(sample, 42))(sample, buffer);          // AddBuffer
                ((delegate* unmanaged[Stdcall]<nint, long, int>)Fn(sample, 36))(sample, ptsUs * 10);      // SetSampleTime (100 ns)

                int hr = ProcessInput(sample);
                LastHr = hr;
                if (hr == S_OK) return true;
                if (hr == MF_E_NOTACCEPTING && attempt == 0)
                {
                    // MFT still holds pictures: throw them away and retry once
                    var scratch = new Nv12Image();
                    for (int i = 0; i < 8 && PullOne(scratch, 0) is 1 or 2; i++) { }
                    continue;
                }
                Fail("ProcessInput", hr);
                return false;
            }
            finally { Release(ref buffer); Release(ref sample); }
        }
        return false;
    }

    /// <summary>0 = need more input, 1 = picture copied to output, 2 = output type changed (retry), -1 = error.</summary>
    private int PullOne(Nv12Image output, long ptsUs)
    {
        if (!_haveOutputType && !TryNegotiateOutput()) return 0;
        EnsureOutSample();

        if (!_providesSamples && _outSample != 0)
        {
            nint ob;
            if (((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Fn(_outSample, 40))(_outSample, 0, &ob) == S_OK)
            {
                ((delegate* unmanaged[Stdcall]<nint, uint, int>)Fn(ob, 6))(ob, 0);
                Release(ref ob);
            }
        }
        var buf = new OutputDataBuffer { StreamId = 0, Sample = _providesSamples ? 0 : _outSample };
        uint status;
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint, uint, OutputDataBuffer*, uint*, int>)Fn(_mft, 25))(_mft, 0, 1, &buf, &status);
        if (buf.Events != 0) { nint ev = buf.Events; Release(ref ev); }

        LastHr = hr;
        if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT) return 0;
        if (hr == MF_E_TRANSFORM_STREAM_CHANGE || hr == MF_E_TRANSFORM_TYPE_NOT_SET)
        {
            return TryNegotiateOutput() ? 2 : 0;
        }
        if (hr != S_OK) { Fail("ProcessOutput", hr); return -1; }

        nint sample = buf.Sample;
        bool ok = false;
        try
        {
            if ((buf.Status & 0x100) != 0) ReadOutputType(); // format change flagged alongside a picture
            ok = sample != 0 && CopyPicture(sample, output, ptsUs);
        }
        finally
        {
            if (_providesSamples) Release(ref sample);
        }
        if (!ok) Fail("output picture copy", hr);
        return ok ? 1 : -1;
    }

    private bool CopyPicture(nint sample, Nv12Image output, long ptsUs)
    {
        nint buffer;
        if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)Fn(sample, 41))(sample, &buffer) != S_OK) return false;
        try
        {
            byte* p; uint max, cur;
            if (((delegate* unmanaged[Stdcall]<nint, byte**, uint*, uint*, int>)Fn(buffer, 3))(buffer, &p, &max, &cur) != S_OK) return false;
            try
            {
                int stride = _stride > 0 ? _stride : _frameW;
                // rows actually present in the buffer (decoders pad the height, e.g. 1088 for 1080)
                int rows = (int)((long)cur * 2 / (3L * stride));
                if (rows < _cropY + _cropH) return false;
                int cw = _cropW, ch = _cropH;
                output.EnsureSize(cw, ch);
                long st;
                output.PtsUs = ((delegate* unmanaged[Stdcall]<nint, long*, int>)Fn(sample, 35))(sample, &st) == S_OK ? st / 10 : ptsUs;
                byte[] dst = output.Data;
                for (int y = 0; y < ch; y++)
                    new ReadOnlySpan<byte>(p + (long)(_cropY + y) * stride + _cropX, cw).CopyTo(dst.AsSpan(y * cw, cw));
                byte* uv = p + (long)stride * rows;
                int uvDst = cw * ch;
                for (int y = 0; y < ch / 2; y++)
                    new ReadOnlySpan<byte>(uv + (long)(_cropY / 2 + y) * stride + _cropX, cw).CopyTo(dst.AsSpan(uvDst + y * cw, cw));
                return true;
            }
            finally { ((delegate* unmanaged[Stdcall]<nint, int>)Fn(buffer, 4))(buffer); }
        }
        finally { Release(ref buffer); }
    }

    /// <summary>Pick NV12 as the output type and read its geometry.</summary>
    private bool TryNegotiateOutput()
    {
        _haveOutputType = false;
        for (uint i = 0; i < 32; i++)
        {
            int ghr = GetOutputAvailableType(i, out nint t);
            if (ghr != S_OK) { LastHr = ghr; break; }
            bool done = false;
            try
            {
                if (GetGuid(t, MF_MT_SUBTYPE, out Guid sub) == S_OK && sub == MFVideoFormat_NV12 && SetOutputType(t) == S_OK)
                    done = true;
            }
            finally { Release(ref t); }
            if (done)
            {
                _haveOutputType = ReadOutputType();
                ReleaseOutSample();
                return _haveOutputType;
            }
        }
        return false;
    }

    private bool ReadOutputType()
    {
        if (GetOutputCurrentType(out nint t) != S_OK) return false;
        try
        {
            if (GetUInt64(t, MF_MT_FRAME_SIZE, out ulong fs) != S_OK) return false;
            _frameW = (int)(fs >> 32);
            _frameH = (int)(fs & 0xFFFFFFFF);
            _stride = _frameW;
            if (GetUInt32(t, MF_MT_DEFAULT_STRIDE, out uint st) == S_OK && (int)st > 0) _stride = (int)st;
            _cropX = 0; _cropY = 0; _cropW = _frameW; _cropH = _frameH;
            byte* area = stackalloc byte[16];
            if (GetBlob(t, MF_MT_MINIMUM_DISPLAY_APERTURE, area, 16, out uint n) == S_OK && n >= 16)
            {
                // MFVideoArea { MFOffset OffsetX{WORD fract; short value}; MFOffset OffsetY; SIZE Area{cx, cy} }
                int ox = *(short*)(area + 2), oy = *(short*)(area + 6);
                int cx = *(int*)(area + 8), cy = *(int*)(area + 12);
                if (cx > 0 && cy > 0 && ox >= 0 && oy >= 0 && ox + cx <= _frameW && oy + cy <= _frameH)
                {
                    _cropX = ox & ~1; _cropY = oy & ~1;
                    _cropW = cx & ~1; _cropH = cy & ~1;
                }
            }
            return _frameW > 0 && _frameH > 0;
        }
        finally { Release(ref t); }
    }

    private void EnsureOutSample()
    {
        if (_outSample != 0 || _providesSamples && _outSize != 0) return;
        OutputStreamInfo info;
        if (((delegate* unmanaged[Stdcall]<nint, uint, OutputStreamInfo*, int>)Fn(_mft, 7))(_mft, 0, &info) != S_OK) return;
        _providesSamples = (info.Flags & 0x300) != 0;
        _outSize = info.Size;
        if (_providesSamples) return;
        if (MFCreateSample(out _outSample) != S_OK) { _outSample = 0; return; }
        if (MFCreateMemoryBuffer(Math.Max(info.Size, 16u), out nint b) == S_OK)
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, int>)Fn(_outSample, 42))(_outSample, b);
            Release(ref b);
        }
    }

    private void ReleaseOutSample() { Release(ref _outSample); _outSize = 0; _providesSamples = false; }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseOutSample();
        Release(ref _codecApi);
        Release(ref _mft);
        GC.SuppressFinalize(this);
    }

    ~VideoDecoder() { Dispose(); }
}
