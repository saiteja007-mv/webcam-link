// In-process self-test of IPhoneCam.Source.dll: loads the published DLL, gets a free slot's class factory through
// DllGetClassObject (no registration), wraps the media source in a Source Reader and checks what it delivers.
// Exit code 0 = all checks passed.
using System.Diagnostics;
using System.Runtime.InteropServices;
using DirectN;
using DirectN.Extensions;
using DirectN.Extensions.Com;
using IPhoneCam.FrameChannel;
using ComObject = DirectN.Extensions.Com.ComObject;
using MF_EVENT_TYPE = DirectN.__MIDL___MIDL_itf_mfobjects_0000_0013_0001;

namespace SourceHarness;

internal static unsafe class Program
{
    // A live iPhone Cam (Frame Server + tray) owns Global\ for its slot, and FrameChannelWriter.TryOpen prefers
    // Global\ while this unelevated in-process source falls back to Local\: test on a slot with no channel yet.
    private static readonly int Slot = FreeSlot();

    private static int FreeSlot()
    {
        for (var slot = 0; slot < FrameChannelLayout.CameraSlots; slot++)
        {
            using var live = FrameChannelWriter.TryOpen(slot);
            if (live == null)
                return slot;
        }
        return 0;
    }
    private static int _failures;
    private static bool _formatsChecked;

    private static int Main(string[] args)
    {
        try
        {
            var dllPath = args.Length > 0 ? Path.GetFullPath(args[0]) : FindDll();
            Console.WriteLine($"source: {dllPath}");
            Functions.CoInitializeEx(0, 0 /* COINIT_MULTITHREADED */);
            Functions.MFStartup(Constants.MF_VERSION, 0).ThrowOnError();
            var startBytes = PrivateBytes();

            using var activator = LoadActivator(dllPath);
            Run(activator);

            var grownMb = (PrivateBytes() - startBytes) / 1048576;
            Check(grownMb < 400, $"private bytes grew {grownMb} MB over the run (< 400 MB, no per-frame leak)");
        }
        catch (Exception e)
        {
            Console.WriteLine($"FAIL: {e}");
            return 2;
        }

        Console.WriteLine(_failures == 0 ? "ALL PASS" : $"{_failures} CHECK(S) FAILED");
        return _failures == 0 ? 0 : 1;
    }

    private static void Run(IComObject<IMFActivate> activator)
    {
        // (a) no writer: card, not black
        using (var source = Activate(activator))
        using (var reader = OpenReader(source, 1920, 1080, 30))
        {
            var frame = ReadFrame(reader, 1920, 1080);
            Check(LooksLikeCard(frame, 1920, 1080, out var why), $"(a) no writer -> card frame ({why})");
            Dump("a-connect-1080p", frame, 1920, 1080);

            // (b) writer + known pattern + Live -> exact pattern
            using var writer = FrameChannelWriter.TryOpen(Slot);
            if (writer == null)
            {
                Check(false, "(b) FrameChannelWriter.TryOpen found the source's channel");
                return;
            }
            Console.WriteLine($"     writer opened {writer.Name}");
            if (writer.Name.StartsWith(@"Global\", StringComparison.Ordinal) && !IsElevated())
                Console.WriteLine($"     note: a registered iPhone Cam owns Global\\ for slot {Slot}; results may come from it");

            var pattern = Pattern(1920, 1080);
            writer.SetDeviceName("Harness iPhone");

            // (f) Live before the first frame -> "Starting camera" card (compared with the Paused card in (c))
            writer.SetState(ChannelState.Live);
            byte[]? starting = null;
            var matched = ReadUntil(reader, 1920, 1080, writer, null, f =>
                LooksLikeCard(starting = f, 1920, 1080, out _) && !f.AsSpan().SequenceEqual(frame), out var tries);
            Check(matched, $"(f) Live, no frame yet -> a card other than Connect (after {tries} samples)");
            Dump("f-starting-1080p", starting, 1920, 1080);

            writer.WriteFrame(pattern, 1920, 1080, 1920, FrameChannelLayout.NowUs());
            matched = ReadUntil(reader, 1920, 1080, writer, pattern, f => f.AsSpan().SequenceEqual(pattern), out tries);
            Check(matched, $"(b) Live -> sample equals the written NV12 pattern (after {tries} samples)");

            var demand = writer.ReadDemand();
            Check(demand == new Demand(true, 1920, 1080, 30, 1), $"(b) demand published: {demand}");

            // pacing: the source paces RequestSample itself at the selected rate
            var sw = Stopwatch.StartNew();
            const int n = 60;
            for (var i = 0; i < n; i++)
            {
                writer.WriteFrame(pattern, 1920, 1080, 1920, FrameChannelLayout.NowUs());
                ReadFrame(reader, 1920, 1080);
            }
            var fps = n / sw.Elapsed.TotalSeconds;
            Check(fps is > 24 and < 36, $"(pacing) {n} samples at {fps:F1} fps (selected 30)");

            // (f) video has shown: a 1.5 s old frame stays on screen, a 3 s old one gives the Starting card
            var older = new byte[pattern.Length];
            for (var i = 0; i < older.Length; i++)
                older[i] = (byte)~pattern[i];
            matched = ReadUntil(reader, 1920, 1080, writer, older, f => f.AsSpan().SequenceEqual(older), out tries, ageUs: 1_500_000);
            Check(matched, $"(f) Live, frame 1.5 s old after video showed -> that frame, no card (after {tries} samples)");
            matched = ReadUntil(reader, 1920, 1080, writer, older, f => f.AsSpan().SequenceEqual(starting), out tries, ageUs: 3_000_000);
            Check(matched, $"(f) Live, frame 3 s old -> Starting card (after {tries} samples)");

            // (c) Paused -> card again
            writer.SetState(ChannelState.Paused);
            byte[]? pausedCard = null;
            matched = ReadUntil(reader, 1920, 1080, writer, null, f =>
            {
                pausedCard = f;
                return !f.AsSpan().SequenceEqual(pattern) && LooksLikeCard(f, 1920, 1080, out _);
            }, out tries);
            LooksLikeCard(pausedCard!, 1920, 1080, out why);
            Check(matched, $"(c) Paused -> card frame (after {tries} samples; {why})");
            Dump("c-paused-1080p", pausedCard, 1920, 1080);
            Check(starting != null && !starting.AsSpan().SequenceEqual(pausedCard),
                "(f) the Live-without-frame card is not the Paused card");

            writer.SetState(ChannelState.Connecting);
            byte[]? connecting = null;
            matched = ReadUntil(reader, 1920, 1080, writer, null, f =>
                LooksLikeCard(connecting = f, 1920, 1080, out _) && !f.AsSpan().SequenceEqual(pausedCard), out tries);
            Check(matched, $"(c) Connecting -> a different card (after {tries} samples)");
            Dump("c-connecting-1080p", connecting, 1920, 1080);

            // (d) output 1280x720 while the writer keeps writing 1920x1080 -> scaled output
            writer.SetState(ChannelState.Live);
            using var source2 = Activate(activator);
            using var reader2 = OpenReader(source2, 1280, 720, 30);
            var expected = NearestScaled(pattern, 1920, 1080, 1280, 720);
            byte[]? last = null;
            matched = ReadUntil(reader2, 1280, 720, writer, pattern, f => (last = f).AsSpan().SequenceEqual(expected), out tries);
            Check(matched, $"(d) 1280x720 output from 1920x1080 frames -> correctly sized, scaled pattern (after {tries} samples)");
            if (!matched && last != null)
            {
                var at = last.AsSpan().CommonPrefixLength(expected);
                LooksLikeCard(last, 1280, 720, out why);
                Console.WriteLine($"     first difference at byte {at} (got {last[at]}, want {expected[at]}); card? {why}");
            }
            Dump("d-scaled-720p", last, 1280, 720);
        }

        DirectProtocol(activator);
    }

    // (e) drive the source the way the Frame Server does: Start / RequestSample / Stop / new type / Start / Shutdown
    private static void DirectProtocol(IComObject<IMFActivate> activator)
    {
        using var source = Activate(activator);
        var src = source.Object;
        src.CreatePresentationDescriptor(out var pdObj).ThrowOnError();
        using var pd = new ComObject<IMFPresentationDescriptor>(pdObj);
        pdObj.GetStreamDescriptorByIndex(0, out _, out var sdObj).ThrowOnError();
        using var sd = new ComObject<IMFStreamDescriptor>(sdObj);
        sdObj.GetMediaTypeHandler(out var handlerObj).ThrowOnError();
        using var handler = new ComObject<IMFMediaTypeHandler>(handlerObj);

        SelectType(handlerObj, 2); // 1920x1080@60
        pdObj.SelectStream(0).ThrowOnError();
        src.Start(pdObj, 0, 0).ThrowOnError();
        var (e1, streamPtr) = NextEvent(src);
        var (e2, _) = NextEvent(src);
        using var stream = Wrap<IMFMediaStream>(streamPtr);
        var (e3, _) = NextEvent(stream.Object);
        Check(e1 == MF_EVENT_TYPE.MENewStream && e2 == MF_EVENT_TYPE.MESourceStarted && e3 == MF_EVENT_TYPE.MEStreamStarted,
            $"(e) Start -> {e1}, {e2}; stream {e3}");

        // every RequestSample has its sample queued when it returns, paced at 60 fps
        var sw = Stopwatch.StartNew();
        var synchronous = true;
        long bytes = 0, duration = 0;
        for (var i = 0; i < 30; i++)
        {
            stream.Object.RequestSample(0).ThrowOnError();
            var (type, samplePtr) = NextEvent(stream.Object, noWait: true);
            synchronous &= type == MF_EVENT_TYPE.MEMediaSample;
            if (samplePtr != 0)
                (bytes, duration) = SampleFacts(samplePtr);
        }
        var fps = 30 / sw.Elapsed.TotalSeconds;
        Check(synchronous && bytes == 1920 * 1080 * 3 / 2 && duration == 166_666 && fps is > 50 and < 70,
            $"(e) 1080p60: samples delivered before RequestSample returns, {bytes} bytes, duration {duration}, {fps:F1} fps");

        src.Stop().ThrowOnError();
        var (s1, _) = NextEvent(src);
        var (s2, _) = NextEvent(stream.Object);
        var wrongState = stream.Object.RequestSample(0) == Constants.MF_E_MEDIA_SOURCE_WRONGSTATE;
        Check(s1 == MF_EVENT_TYPE.MESourceStopped && s2 == MF_EVENT_TYPE.MEStreamStopped && wrongState,
            $"(e) Stop -> {s1}; stream {s2}; RequestSample when stopped -> MF_E_MEDIA_SOURCE_WRONGSTATE: {wrongState}");

        SelectType(handlerObj, 1); // 1280x720@30
        src.Start(pdObj, 0, 0).ThrowOnError();
        var (r1, again) = NextEvent(src);
        if (again != 0) Marshal.Release(again);
        var (r2, _) = NextEvent(src);
        var (r3, _) = NextEvent(stream.Object);
        stream.Object.RequestSample(0).ThrowOnError();
        var (r4, samplePtr2) = NextEvent(stream.Object, noWait: true);
        (bytes, _) = samplePtr2 != 0 ? SampleFacts(samplePtr2) : (0, 0);
        Check(r2 == MF_EVENT_TYPE.MESourceStarted && r3 == MF_EVENT_TYPE.MEStreamStarted && r4 == MF_EVENT_TYPE.MEMediaSample && bytes == 1280 * 720 * 3 / 2,
            $"(e) restart with 1280x720 -> {r1}, {r2}; stream {r3}, {r4} of {bytes} bytes");

        var pause = src.Pause() == Constants.MF_E_INVALID_STATE_TRANSITION;
        var service = ((IMFGetService)src).GetService(Guid.Empty, typeof(IUnknown).GUID, out _) == Constants.MF_E_UNSUPPORTED_SERVICE;
        src.Shutdown().ThrowOnError();
        var shut = stream.Object.RequestSample(0) == Constants.MF_E_SHUTDOWN && src.Start(pdObj, 0, 0) == Constants.MF_E_SHUTDOWN;
        Check(pause && service && shut, $"(e) Pause -> MF_E_INVALID_STATE_TRANSITION: {pause}; GetService -> MF_E_UNSUPPORTED_SERVICE: {service}; after Shutdown -> MF_E_SHUTDOWN: {shut}");
    }

    private static void SelectType(IMFMediaTypeHandler handler, uint index)
    {
        handler.GetMediaTypeByIndex(index, out var type).ThrowOnError();
        using var t = new ComObject<IMFMediaType>(type);
        handler.SetCurrentMediaType(type).ThrowOnError();
    }

    // Next event of a generator; the IUnknown value (if any) is returned AddRef'd, caller releases.
    private static (MF_EVENT_TYPE Type, nint Unknown) NextEvent(IMFMediaEventGenerator generator, bool noWait = false)
    {
        var hr = generator.GetEvent(noWait ? MEDIA_EVENT_GENERATOR_GET_EVENT_FLAGS.MF_EVENT_FLAG_NO_WAIT : 0, out var evtObj);
        if (hr.IsError)
            return (MF_EVENT_TYPE.MEError, 0);
        using var evt = new ComObject<IMFMediaEvent>(evtObj);
        evtObj.GetType(out var type).ThrowOnError();
        evtObj.GetValue(out var value).ThrowOnError();
        var pv = &value;
        nint unk = *(ushort*)pv == 13 /* VT_UNKNOWN */ ? *(nint*)((byte*)pv + 8) : 0; // PropVariant copy owns one reference
        return ((MF_EVENT_TYPE)type, unk);
    }

    private static (long Bytes, long Duration) SampleFacts(nint samplePtr)
    {
        using var sample = Wrap<IMFSample>(samplePtr);
        sample.Object.GetTotalLength(out var length).ThrowOnError();
        sample.Object.GetSampleDuration(out var duration).ThrowOnError();
        return (length, duration);
    }

    // ---- optional frame dumps (set IPHONECAM_HARNESS_DUMP to a folder) -------------------------------------

    private static void Dump(string name, byte[]? nv12, int w, int h)
    {
        var dir = Environment.GetEnvironmentVariable("IPHONECAM_HARNESS_DUMP");
        if (string.IsNullOrEmpty(dir) || nv12 == null)
            return;
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name + ".bmp");
        var rowBytes = (w * 3 + 3) & ~3;
        using var file = new BinaryWriter(File.Create(path));
        file.Write((ushort)0x4D42); file.Write(54 + rowBytes * h); file.Write(0); file.Write(54);
        file.Write(40); file.Write(w); file.Write(-h); file.Write((ushort)1); file.Write((ushort)24);
        file.Write(0); file.Write(rowBytes * h); file.Write(2835); file.Write(2835); file.Write(0); file.Write(0);
        var row = new byte[rowBytes];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var c = 1.164 * (nv12[y * w + x] - 16);
                var uv = w * h + (y / 2) * w + (x & ~1);
                double u = nv12[uv] - 128, v = nv12[uv + 1] - 128;
                row[x * 3] = (byte)Math.Clamp(c + 2.112 * u, 0, 255);
                row[x * 3 + 1] = (byte)Math.Clamp(c - 0.213 * u - 0.533 * v, 0, 255);
                row[x * 3 + 2] = (byte)Math.Clamp(c + 1.793 * v, 0, 255);
            }
            file.Write(row);
        }
        Console.WriteLine($"     dumped {path}");
    }

    // ---- source + reader plumbing -------------------------------------------------------------------------

    private static IComObject<IMFActivate> LoadActivator(string dllPath)
    {
        var module = NativeLibrary.Load(dllPath);
        var getClassObject = (delegate* unmanaged<Guid*, Guid*, nint*, int>)NativeLibrary.GetExport(module, "DllGetClassObject");
        var clsid = FrameChannelLayout.SlotClsid(Slot);
        var iid = typeof(IClassFactory).GUID;
        nint pFactory;
        Marshal.ThrowExceptionForHR(getClassObject(&clsid, &iid, &pFactory));
        Console.WriteLine($"     DllGetClassObject({clsid:B}) -> IClassFactory");

        var others = true;
        for (var slot = 0; slot < FrameChannelLayout.CameraSlots; slot++)
        {
            if (slot == Slot) continue;
            var id = FrameChannelLayout.SlotClsid(slot);
            nint p;
            if (getClassObject(&id, &iid, &p) < 0) others = false;
            else Marshal.Release(p);
        }
        var bogus = Guid.NewGuid();
        nint none;
        Check(others && getClassObject(&bogus, &iid, &none) == unchecked((int)0x80040111),
            $"class factories for the other slots (testing slot {Slot}); unknown CLSID -> CLASS_E_CLASSNOTAVAILABLE");

        using var factory = Wrap<IClassFactory>(pFactory);
        factory.Object.CreateInstance(0, typeof(IMFActivate).GUID, out var pActivate).ThrowOnError();
        return Wrap<IMFActivate>(pActivate);
    }

    private static IComObject<IMFMediaSource> Activate(IComObject<IMFActivate> activator)
    {
        activator.Object.ActivateObject(typeof(IMFMediaSource).GUID, out var pSource).ThrowOnError();
        return Wrap<IMFMediaSource>(pSource);
    }

    private static IComObject<IMFSourceReader> OpenReader(IComObject<IMFMediaSource> source, uint width, uint height, uint fps)
    {
        Functions.MFCreateAttributes(out var attributes, 1).ThrowOnError();
        using var attrs = new ComObject<IMFAttributes>(attributes);
        attributes.SetUINT32(Constants.MF_READWRITE_DISABLE_CONVERTERS, 1).ThrowOnError();
        Functions.MFCreateSourceReaderFromMediaSource(source.Object, attributes, out var readerObj).ThrowOnError();
        var reader = new ComObject<IMFSourceReader>(readerObj);

        var offered = new List<string>();
        var selected = false;
        for (uint i = 0; readerObj.GetNativeMediaType(0, i, out var type).IsSuccess; i++)
        {
            using var t = new ComObject<IMFMediaType>(type);
            type.GetUINT64(Constants.MF_MT_FRAME_SIZE, out var size).ThrowOnError();
            type.GetUINT64(Constants.MF_MT_FRAME_RATE, out var rate).ThrowOnError();
            type.GetGUID(Constants.MF_MT_SUBTYPE, out var subtype).ThrowOnError();
            var nv12 = subtype == Constants.MFVideoFormat_NV12;
            offered.Add($"{(nv12 ? "NV12" : subtype.ToString())} {size >> 32}x{(uint)size}@{rate >> 32}/{(uint)rate}");
            if (!selected && nv12 && size == ((ulong)width << 32 | height) && rate == ((ulong)fps << 32 | 1))
            {
                readerObj.SetCurrentMediaType(0, 0, type).ThrowOnError();
                selected = true;
            }
        }
        if (!_formatsChecked)
        {
            _formatsChecked = true;
            var want = "NV12 1920x1080@30/1, NV12 1280x720@30/1, NV12 1920x1080@60/1, NV12 3840x2160@30/1";
            Check(string.Join(", ", offered) == want, $"formats offered: {string.Join(", ", offered)}");
        }
        if (!selected)
            throw new InvalidOperationException($"source offers no NV12 {width}x{height}@{fps}");
        readerObj.SetStreamSelection(0, true).ThrowOnError();
        return reader;
    }

    private static byte[] ReadFrame(IComObject<IMFSourceReader> reader, int width, int height)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            uint index, flags;
            long time;
            nint pSample;
            reader.Object.ReadSample(0, 0, (nint)(&index), (nint)(&flags), (nint)(&time), (nint)(&pSample)).ThrowOnError();
            if ((flags & 0x2 /* MF_SOURCE_READERF_ENDOFSTREAM */) != 0 || (flags & 0x1 /* ERROR */) != 0)
                throw new InvalidOperationException($"source reader flags 0x{flags:X}");
            if (pSample == 0)
                continue; // gap/tick: we never send them, but tolerate

            using var sample = Wrap<IMFSample>(pSample);
            sample.Object.ConvertToContiguousBuffer(out var bufferObj).ThrowOnError();
            using var buffer = new ComObject<IMFMediaBuffer>(bufferObj);
            var data = buffer.Lock(out _, out var length);
            try
            {
                var expected = width * height * 3 / 2;
                if (length != expected)
                    throw new InvalidOperationException($"sample is {length} bytes, expected {expected} ({width}x{height} NV12)");
                return new ReadOnlySpan<byte>((void*)data, (int)length).ToArray();
            }
            finally
            {
                buffer.Unlock();
            }
        }
        throw new InvalidOperationException("no sample after 10 reads");
    }

    /// <summary>Reads up to 90 samples (~3 s), re-writing pattern (timestamped ageUs ago) each time if given, until accept() is true.</summary>
    private static bool ReadUntil(IComObject<IMFSourceReader> reader, int width, int height, FrameChannelWriter writer, byte[]? pattern, Func<byte[], bool> accept, out int tries, long ageUs = 0)
    {
        for (tries = 1; tries <= 90; tries++)
        {
            if (pattern != null)
                writer.WriteFrame(pattern, 1920, 1080, 1920, FrameChannelLayout.NowUs() - ageUs);
            else
                writer.Heartbeat();
            if (accept(ReadFrame(reader, width, height)))
                return true;
        }
        return false;
    }

    private static IComObject<T> Wrap<T>(nint pointer)
    {
        var obj = ComObject.FromPointer<T>(pointer)!; // the wrapper takes its own reference
        Marshal.Release(pointer);
        return obj;
    }

    // ---- frames -------------------------------------------------------------------------------------------

    private static byte[] Pattern(int w, int h)
    {
        var f = new byte[w * h * 3 / 2];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                f[y * w + x] = (byte)(x + 3 * y);
        for (var y = 0; y < h / 2; y++)
            for (var x = 0; x < w / 2; x++)
            {
                f[w * h + y * w + 2 * x] = (byte)(5 * x + y);
                f[w * h + y * w + 2 * x + 1] = (byte)(7 * y + x);
            }
        return f;
    }

    // Same nearest-neighbour rule as the source (src = dst * srcSize / dstSize), same aspect so no bars.
    private static byte[] NearestScaled(byte[] src, int sw, int sh, int dw, int dh)
    {
        var d = new byte[dw * dh * 3 / 2];
        for (var y = 0; y < dh; y++)
            for (var x = 0; x < dw; x++)
                d[y * dw + x] = src[(y * sh / dh) * sw + x * sw / dw];
        for (var y = 0; y < dh / 2; y++)
            for (var x = 0; x < dw / 2; x++)
            {
                var s = sw * sh + (y * (sh / 2) / (dh / 2)) * sw + 2 * (x * (sw / 2) / (dw / 2));
                d[dw * dh + y * dw + 2 * x] = src[s];
                d[dw * dh + y * dw + 2 * x + 1] = src[s + 1];
            }
        return d;
    }

    // A card: dark background, some near-white text pixels, neutral chroma; certainly not a black frame.
    private static bool LooksLikeCard(byte[] f, int w, int h, out string why)
    {
        long sum = 0;
        int bright = 0, max = 0;
        for (var i = 0; i < w * h; i++)
        {
            int v = f[i];
            sum += v;
            if (v > max) max = v;
            if (v > 200) bright++;
        }
        var mean = (double)sum / (w * h);
        var brightPct = 100.0 * bright / (w * h);
        why = $"Y mean {mean:F1}, max {max}, {brightPct:F2}% text pixels";
        return mean is > 20 and < 120 && max > 200 && brightPct is > 0.05 and < 30;
    }

    // ---- misc ---------------------------------------------------------------------------------------------

    private static void Check(bool ok, string what)
    {
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {what}");
        if (!ok) _failures++;
    }

    private static string FindDll()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            foreach (var candidate in new[] { Path.Combine(dir.FullName, "publish", "Source", "IPhoneCam.Source.dll"), Path.Combine(dir.FullName, "Source", "IPhoneCam.Source.dll") })
                if (File.Exists(candidate))
                    return candidate;
        }
        throw new FileNotFoundException("IPhoneCam.Source.dll not found; publish it to windows\\publish\\Source or pass its path");
    }

    private static long PrivateBytes()
    {
        using var p = Process.GetCurrentProcess();
        return p.PrivateMemorySize64;
    }

    private static bool IsElevated() =>
        new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent())
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
}
