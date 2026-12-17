// Forked from VCamNetSampleSourceAOT/MediaStream.cs by Simon Mourier (MIT, see LICENSE-VCamNetSample.txt).
// Changes for the Frame Server (behaviour learned from CatCam's notes, no code taken):
// NV12 only, at the 4 sizes/rates of DESIGN.md; frames come from the frame channel (FrameComposer);
// each sample is a fresh CPU 2D buffer (no allocator); RequestSample paces itself at the selected frame
// rate and delivers synchronously before it returns (no work items or threads: they never run in the
// Frame Server, and completing instantly free-runs the pump); never MEStreamTick.
namespace IPhoneCam.Source;

[GeneratedComClass]
public partial class MediaStream : IMFAttributes, IMFMediaStream2, IMFMediaStream, IMFMediaEventGenerator, IKsControl, IDisposable
{
    private const uint FourCCNv12 = 0x3231564E; // 'NV12'

    // width, height, fps (/1): DESIGN.md's fixed list. The first is the default.
    private static readonly (uint Width, uint Height, uint Fps)[] Formats =
        [(1920, 1080, 30), (1280, 720, 30), (1920, 1080, 60), (3840, 2160, 30)];

    internal readonly MFAttributes _attributes; // if we derive from it, C#/WinRT doesn't see it for some reason
    private readonly Lock _lock = new();
    private readonly MediaSource _source;
    private readonly FrameComposer _composer;
    private ComObject<IMFMediaEventQueue>? _queue;
    private ComObject<IMFStreamDescriptor>? _descriptor;
    private MF_STREAM_STATE _state = MF_STREAM_STATE.MF_STREAM_STATE_STOPPED;
    private int _width, _height, _fpsNum, _fpsDen;
    private long _interval;  // 100 ns
    private long _nextDue;   // MF system time (100 ns) of the next frame slot; 0 = deliver now

    public MediaStream(MediaSource source, uint index, int slot)
    {
        _source = source;
        _composer = new FrameComposer(slot);
        _attributes = new MFAttributes(nameof(MediaStream));
        _attributes.Set(Constants.MF_DEVICESTREAM_STREAM_CATEGORY, Constants.PINNAME_VIDEO_CAPTURE);
        _attributes.Set(Constants.MF_DEVICESTREAM_STREAM_ID, index);
        _attributes.Set(Constants.MF_DEVICESTREAM_FRAMESERVER_SHARED, 1u);
        _attributes.Set(Constants.MF_DEVICESTREAM_ATTRIBUTE_FRAMESOURCE_TYPES, (uint)MFFrameSourceTypes.MFFrameSourceTypes_Color);
        _attributes.Set(Constants.MF_SA_D3D_AWARE, 0u);
        _attributes.Set(Constants.MF_SA_D3D11_AWARE, 0u);

        Functions.MFCreateEventQueue(out var queue).ThrowOnError();
        _queue = new ComObject<IMFMediaEventQueue>(queue);

        var types = new IMFMediaType[Formats.Length];
        for (var i = 0; i < types.Length; i++)
            types[i] = CreateNv12Type(Formats[i].Width, Formats[i].Height, Formats[i].Fps);

        Functions.MFCreateStreamDescriptor(index, (uint)types.Length, types, out var descriptor).ThrowOnError();
        descriptor.GetMediaTypeHandler(out var handlerObj).ThrowOnError();
        using (var handler = new ComObject<IMFMediaTypeHandler>(handlerObj))
            handler.Object.SetCurrentMediaType(types[0]).ThrowOnError();
        _descriptor = new ComObject<IMFStreamDescriptor>(descriptor);
        foreach (var type in types)
            new ComObject<IMFMediaType>(type).Dispose();
    }

    private static IMFMediaType CreateNv12Type(uint width, uint height, uint fps)
    {
        Functions.MFCreateMediaType(out var type).ThrowOnError();
        type.SetGUID(Constants.MF_MT_MAJOR_TYPE, Constants.MFMediaType_Video).ThrowOnError();
        type.SetGUID(Constants.MF_MT_SUBTYPE, Constants.MFVideoFormat_NV12).ThrowOnError();
        type.SetUINT64(Constants.MF_MT_FRAME_SIZE, Pack(width, height)).ThrowOnError();
        type.SetUINT64(Constants.MF_MT_FRAME_RATE, Pack(fps, 1)).ThrowOnError();
        type.SetUINT64(Constants.MF_MT_PIXEL_ASPECT_RATIO, Pack(1, 1)).ThrowOnError();
        type.SetUINT32(Constants.MF_MT_DEFAULT_STRIDE, width).ThrowOnError();
        type.SetUINT32(Constants.MF_MT_SAMPLE_SIZE, width * height * 3 / 2).ThrowOnError();
        type.SetUINT32(Constants.MF_MT_FIXED_SIZE_SAMPLES, 1).ThrowOnError();
        type.SetUINT32(Constants.MF_MT_ALL_SAMPLES_INDEPENDENT, 1).ThrowOnError();
        type.SetUINT32(Constants.MF_MT_INTERLACE_MODE, (uint)MFVideoInterlaceMode.MFVideoInterlace_Progressive).ThrowOnError();
        type.SetUINT32(Constants.MF_MT_AVG_BITRATE, width * height * 12 * fps).ThrowOnError();
        type.SetUINT32(Constants.MF_MT_VIDEO_NOMINAL_RANGE, (uint)MFNominalRange.MFNominalRange_16_235).ThrowOnError();
        type.SetUINT32(Constants.MF_MT_YUV_MATRIX, (uint)MFVideoTransferMatrix.MFVideoTransferMatrix_BT709).ThrowOnError();
        type.SetUINT32(Constants.MF_MT_VIDEO_PRIMARIES, (uint)MFVideoPrimaries.MFVideoPrimaries_BT709).ThrowOnError();
        type.SetUINT32(Constants.MF_MT_TRANSFER_FUNCTION, (uint)MFVideoTransferFunction.MFVideoTransFunc_709).ThrowOnError();
        return type;
    }

    private static ulong Pack(uint high, uint low) => (ulong)high << 32 | low;

    internal bool IsActive => _state != MF_STREAM_STATE.MF_STREAM_STATE_STOPPED;

    /// <summary>Starts (or restarts) streaming with type; null keeps the descriptor's current type.</summary>
    internal HRESULT Start(IMFMediaType? type)
    {
        try
        {
            lock (_lock)
            {
                var queue = _queue;
                if (queue == null)
                    return Constants.MF_E_SHUTDOWN;

                if (type == null)
                {
                    _descriptor!.Object.GetMediaTypeHandler(out var handlerObj).ThrowOnError();
                    using var handler = new ComObject<IMFMediaTypeHandler>(handlerObj);
                    handler.Object.GetCurrentMediaType(out var current).ThrowOnError();
                    using var currentType = new ComObject<IMFMediaType>(current);
                    ReadFormat(current);
                }
                else
                {
                    ReadFormat(type);
                }

                _interval = 10_000_000L * _fpsDen / _fpsNum;
                _nextDue = 0;
                _composer.Begin(_width, _height, _fpsNum, _fpsDen);
                _state = MF_STREAM_STATE.MF_STREAM_STATE_RUNNING;
                ComHosting.Trace($"{_width}x{_height}@{_fpsNum}/{_fpsDen}");
                return queue.Object.QueueEventParamVar((uint)MF_EVENT_TYPE.MEStreamStarted, Guid.Empty, Constants.S_OK, 0);
            }
        }
        catch (Exception e)
        {
            return ComHosting.Fail(e);
        }
    }

    private void ReadFormat(IMFMediaType type)
    {
        type.GetUINT64(Constants.MF_MT_FRAME_SIZE, out var size).ThrowOnError();
        type.GetUINT64(Constants.MF_MT_FRAME_RATE, out var rate).ThrowOnError();
        _width = (int)(size >> 32);
        _height = (int)(uint)size;
        _fpsNum = (int)(rate >> 32);
        _fpsDen = (int)(uint)rate;
        if (_fpsNum <= 0 || _fpsDen <= 0)
            (_fpsNum, _fpsDen) = (30, 1);
    }

    internal HRESULT Stop()
    {
        try
        {
            lock (_lock)
            {
                var queue = _queue;
                if (queue == null)
                    return Constants.MF_E_SHUTDOWN;

                _state = MF_STREAM_STATE.MF_STREAM_STATE_STOPPED;
                _composer.End();
                return queue.Object.QueueEventParamVar((uint)MF_EVENT_TYPE.MEStreamStopped, Guid.Empty, Constants.S_OK, 0);
            }
        }
        catch (Exception e)
        {
            return ComHosting.Fail(e);
        }
    }

    internal void Shutdown()
    {
        lock (_lock)
        {
            _state = MF_STREAM_STATE.MF_STREAM_STATE_STOPPED;
            var queue = Interlocked.Exchange(ref _queue, null);
            if (queue == null)
                return;

            _composer.Dispose();
            queue.Object.Shutdown();
            queue.Dispose();
        }
    }

    public HRESULT RequestSample(nint token)
    {
        try
        {
            long now, due;
            lock (_lock)
            {
                if (_queue == null)
                    return Constants.MF_E_SHUTDOWN;
                if (_state != MF_STREAM_STATE.MF_STREAM_STATE_RUNNING)
                    return Constants.MF_E_MEDIA_SOURCE_WRONGSTATE;

                // Reserve the next frame slot. First request, or a consumer that fell behind: restart the clock.
                now = Functions.MFGetSystemTime();
                if (_nextDue == 0 || now - _nextDue > 2 * _interval)
                    _nextDue = now;
                due = _nextDue;
                _nextDue += _interval;
            }

            // Pace synchronously, outside the lock, so Stop/Shutdown are never held up.
            if (due > now)
                Pacer.Wait(Math.Min(due - now, 10_000_000));

            lock (_lock)
            {
                var queue = _queue;
                if (queue == null)
                    return Constants.MF_E_SHUTDOWN;
                if (_state != MF_STREAM_STATE.MF_STREAM_STATE_RUNNING)
                    return Constants.MF_E_MEDIA_SOURCE_WRONGSTATE;

                Functions.MFCreateSample(out var sampleObj).ThrowOnError();
                using var sample = new ComObject<IMFSample>(sampleObj);
                Functions.MFCreate2DMediaBuffer((uint)_width, (uint)_height, FourCCNv12, false, out var bufferObj).ThrowOnError();
                using var buffer = new ComObject<IMFMediaBuffer>(bufferObj);

                var buffer2d = (IMF2DBuffer2)bufferObj;
                buffer2d.Lock2DSize(MF2DBuffer_LockFlags.MF2DBuffer_LockFlags_Write, out var scan0, out var pitch, out _, out _).ThrowOnError();
                try
                {
                    _composer.Render(scan0, pitch, _width, _height);
                }
                finally
                {
                    buffer2d.Unlock2D();
                }
                buffer2d.GetContiguousLength(out var length).ThrowOnError();
                bufferObj.SetCurrentLength(length).ThrowOnError();

                sampleObj.AddBuffer(bufferObj).ThrowOnError();
                sampleObj.SetSampleTime(Functions.MFGetSystemTime()).ThrowOnError();
                sampleObj.SetSampleDuration(_interval).ThrowOnError();
                if (token != 0)
                    sampleObj.SetUnknown(Constants.MFSampleExtension_Token, token).ThrowOnError();

                ComObject.WithComInstance(sample, unk =>
                    queue.Object.QueueEventParamUnk((uint)MF_EVENT_TYPE.MEMediaSample, Guid.Empty, Constants.S_OK, unk).ThrowOnError());
                return Constants.S_OK;
            }
        }
        catch (Exception e)
        {
            return ComHosting.Fail(e);
        }
    }

    public HRESULT GetStreamState(out MF_STREAM_STATE value)
    {
        value = _state;
        return Constants.S_OK;
    }

    public HRESULT SetStreamState(MF_STREAM_STATE value)
    {
        try
        {
            ComHosting.Trace($"{_state} -> {value}");
            if (_state == value)
                return Constants.S_OK;

            switch (value)
            {
                case MF_STREAM_STATE.MF_STREAM_STATE_STOPPED:
                    return Stop();

                case MF_STREAM_STATE.MF_STREAM_STATE_RUNNING:
                    return Start(null);

                case MF_STREAM_STATE.MF_STREAM_STATE_PAUSED when _state == MF_STREAM_STATE.MF_STREAM_STATE_RUNNING:
                    _state = value;
                    return Constants.S_OK;

                default:
                    return Constants.MF_E_INVALID_STATE_TRANSITION;
            }
        }
        catch (Exception e)
        {
            return ComHosting.Fail(e);
        }
    }

    public HRESULT GetMediaSource(out IMFMediaSource mediaSource)
    {
        mediaSource = _source;
        return _queue == null ? Constants.MF_E_SHUTDOWN : Constants.S_OK;
    }

    public HRESULT GetStreamDescriptor(out IMFStreamDescriptor streamDescriptor)
    {
        var descriptor = _descriptor;
        if (descriptor == null)
        {
            streamDescriptor = null!;
            return Constants.MF_E_SHUTDOWN;
        }
        streamDescriptor = descriptor.Object;
        return Constants.S_OK;
    }

    public HRESULT BeginGetEvent(IMFAsyncCallback callback, nint state)
    {
        lock (_lock)
            return _queue?.Object.BeginGetEvent(callback, state) ?? Constants.MF_E_SHUTDOWN;
    }

    public HRESULT EndGetEvent(IMFAsyncResult result, out IMFMediaEvent evt)
    {
        lock (_lock)
        {
            if (_queue == null)
            {
                evt = null!;
                return Constants.MF_E_SHUTDOWN;
            }
            return _queue.Object.EndGetEvent(result, out evt);
        }
    }

    public HRESULT GetEvent(MEDIA_EVENT_GENERATOR_GET_EVENT_FLAGS flags, out IMFMediaEvent evt)
    {
        evt = null!;
        try
        {
            var queue = _queue; // no lock: a blocking GetEvent must not hold up QueueEvent
            return queue == null ? Constants.MF_E_SHUTDOWN : queue.Object.GetEvent((uint)flags, out evt);
        }
        catch (Exception e)
        {
            return ComHosting.Fail(e);
        }
    }

    public HRESULT QueueEvent(uint type, in Guid extendedType, HRESULT hrStatus, nint value)
    {
        lock (_lock)
            return _queue?.Object.QueueEventParamVar(type, extendedType, hrStatus, value) ?? Constants.MF_E_SHUTDOWN;
    }

    public HRESULT KsEvent(in KSIDENTIFIER Event, uint EventLength, nint EventData, uint DataLength, out uint BytesReturned)
    {
        BytesReturned = 0;
        return HRESULT.FromWin32(WIN32_ERROR.ERROR_SET_NOT_FOUND);
    }

    public HRESULT KsMethod(in KSIDENTIFIER Method, uint MethodLength, nint MethodData, uint DataLength, out uint BytesReturned)
    {
        BytesReturned = 0;
        return HRESULT.FromWin32(WIN32_ERROR.ERROR_SET_NOT_FOUND);
    }

    public HRESULT KsProperty(in KSIDENTIFIER Property, uint PropertyLength, nint PropertyData, uint DataLength, out uint BytesReturned)
    {
        BytesReturned = 0;
        return HRESULT.FromWin32(WIN32_ERROR.ERROR_SET_NOT_FOUND);
    }

    public void Dispose()
    {
        Shutdown();
        Interlocked.Exchange(ref _descriptor, null)?.Dispose();
        _attributes.Dispose();
        GC.SuppressFinalize(this);
    }

    HRESULT IMFAttributes.Compare(IMFAttributes? pTheirs, MF_ATTRIBUTES_MATCH_TYPE MatchType, out BOOL pbResult) => ((IMFAttributes)_attributes).Compare(pTheirs, MatchType, out pbResult);
    HRESULT IMFAttributes.CompareItem(in Guid guidKey, in PROPVARIANT Value, out BOOL pbResult) => ((IMFAttributes)_attributes).CompareItem(guidKey, Value, out pbResult);
    HRESULT IMFAttributes.CopyAllItems(IMFAttributes? pDest) => ((IMFAttributes)_attributes).CopyAllItems(pDest);
    HRESULT IMFAttributes.DeleteAllItems() => ((IMFAttributes)_attributes).DeleteAllItems();
    HRESULT IMFAttributes.DeleteItem(in Guid guidKey) => ((IMFAttributes)_attributes).DeleteItem(guidKey);
    HRESULT IMFAttributes.GetAllocatedBlob(in Guid guidKey, out nint ppBuf, out uint pcbSize) => ((IMFAttributes)_attributes).GetAllocatedBlob(guidKey, out ppBuf, out pcbSize);
    HRESULT IMFAttributes.GetAllocatedString(in Guid guidKey, out PWSTR ppwszValue, out uint pcchLength) => ((IMFAttributes)_attributes).GetAllocatedString(guidKey, out ppwszValue, out pcchLength);
    HRESULT IMFAttributes.GetBlob(in Guid guidKey, nint pBuf, uint cbBufSize, nint pcbBlobSize) => ((IMFAttributes)_attributes).GetBlob(guidKey, pBuf, cbBufSize, pcbBlobSize);
    HRESULT IMFAttributes.GetBlobSize(in Guid guidKey, out uint pcbBlobSize) => ((IMFAttributes)_attributes).GetBlobSize(guidKey, out pcbBlobSize);
    HRESULT IMFAttributes.GetCount(out uint pcItems) => ((IMFAttributes)_attributes).GetCount(out pcItems);
    HRESULT IMFAttributes.GetDouble(in Guid guidKey, out double pfValue) => ((IMFAttributes)_attributes).GetDouble(guidKey, out pfValue);
    HRESULT IMFAttributes.GetGUID(in Guid guidKey, out Guid pguidValue) => ((IMFAttributes)_attributes).GetGUID(guidKey, out pguidValue);
    HRESULT IMFAttributes.GetItem(in Guid guidKey, nint pValue) => ((IMFAttributes)_attributes).GetItem(guidKey, pValue);
    HRESULT IMFAttributes.GetItemByIndex(uint unIndex, out Guid pguidKey, nint pValue) => ((IMFAttributes)_attributes).GetItemByIndex(unIndex, out pguidKey, pValue);
    HRESULT IMFAttributes.GetItemType(in Guid guidKey, out MF_ATTRIBUTE_TYPE pType) => ((IMFAttributes)_attributes).GetItemType(guidKey, out pType);
    HRESULT IMFAttributes.GetString(in Guid guidKey, PWSTR pwszValue, uint cchBufSize, nint pcchLength) => ((IMFAttributes)_attributes).GetString(guidKey, pwszValue, cchBufSize, pcchLength);
    HRESULT IMFAttributes.GetStringLength(in Guid guidKey, out uint pcchLength) => ((IMFAttributes)_attributes).GetStringLength(guidKey, out pcchLength);
    HRESULT IMFAttributes.GetUINT32(in Guid guidKey, out uint punValue) => ((IMFAttributes)_attributes).GetUINT32(guidKey, out punValue);
    HRESULT IMFAttributes.GetUINT64(in Guid guidKey, out ulong punValue) => ((IMFAttributes)_attributes).GetUINT64(guidKey, out punValue);
    HRESULT IMFAttributes.GetUnknown(in Guid guidKey, in Guid riid, out nint ppv) => ((IMFAttributes)_attributes).GetUnknown(guidKey, riid, out ppv);
    HRESULT IMFAttributes.LockStore() => ((IMFAttributes)_attributes).LockStore();
    HRESULT IMFAttributes.SetBlob(in Guid guidKey, nint pBuf, uint cbBufSize) => ((IMFAttributes)_attributes).SetBlob(guidKey, pBuf, cbBufSize);
    HRESULT IMFAttributes.SetDouble(in Guid guidKey, double fValue) => ((IMFAttributes)_attributes).SetDouble(guidKey, fValue);
    HRESULT IMFAttributes.SetGUID(in Guid guidKey, in Guid guidValue) => ((IMFAttributes)_attributes).SetGUID(guidKey, guidValue);
    HRESULT IMFAttributes.SetItem(in Guid guidKey, in PROPVARIANT Value) => ((IMFAttributes)_attributes).SetItem(guidKey, Value);
    HRESULT IMFAttributes.SetString(in Guid guidKey, PWSTR wszValue) => ((IMFAttributes)_attributes).SetString(guidKey, wszValue);
    HRESULT IMFAttributes.SetUINT32(in Guid guidKey, uint unValue) => ((IMFAttributes)_attributes).SetUINT32(guidKey, unValue);
    HRESULT IMFAttributes.SetUINT64(in Guid guidKey, ulong unValue) => ((IMFAttributes)_attributes).SetUINT64(guidKey, unValue);
    HRESULT IMFAttributes.SetUnknown(in Guid guidKey, nint pUnknown) => ((IMFAttributes)_attributes).SetUnknown(guidKey, pUnknown);
    HRESULT IMFAttributes.UnlockStore() => ((IMFAttributes)_attributes).UnlockStore();
}
