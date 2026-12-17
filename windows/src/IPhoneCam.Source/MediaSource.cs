// Forked from VCamNetSampleSourceAOT/MediaSource.cs by Simon Mourier (MIT, see LICENSE-VCamNetSample.txt).
// Changes for the Frame Server (behaviour learned from CatCam's notes, no code taken):
// CPU samples only (no allocator control, not D3D aware), GetService returns MF_E_UNSUPPORTED_SERVICE,
// Start queues MENewStream/MEUpdatedStream, then MESourceStarted (the sample queued MESourceStopped), then
// MEStreamStarted; Shutdown also shuts the stream down.
namespace IPhoneCam.Source;

[GeneratedComClass]
public partial class MediaSource :
    IMFAttributes,
    IMFMediaSourceEx,
    IMFMediaSource,
    IMFMediaEventGenerator,
    IMFGetService,
    IKsControl,
    IDisposable
{
    private readonly Lock _lock = new();
    private readonly MFAttributes _attributes; // if we derive from it, C#/WinRT doesn't see it for some reason
    private readonly MediaStream _stream;
    private ComObject<IMFMediaEventQueue>? _queue;
    private ComObject<IMFPresentationDescriptor>? _presentationDescriptor;

    public MediaSource(int slot)
    {
        ComHosting.Trace($"slot:{slot}");
        _attributes = new MFAttributes(nameof(MediaSource));
        _stream = new MediaStream(this, 0, slot);

        Functions.MFCreateSensorProfile(Constants.KSCAMERAPROFILE_Legacy, 0, PWSTR.Null, out var legacy).ThrowOnError();
        legacy.AddProfileFilter(0, PWSTR.From("((RES==;FRT<=30,1;SUT==))")).ThrowOnError();
        Functions.MFCreateSensorProfile(Constants.KSCAMERAPROFILE_HighFrameRate, 0, PWSTR.Null, out var high).ThrowOnError();
        high.AddProfileFilter(0, PWSTR.From("((RES==;FRT>=60,1;SUT==))")).ThrowOnError();
        Functions.MFCreateSensorProfileCollection(out var obj).ThrowOnError();
        using var collection = new ComObject<IMFSensorProfileCollection>(obj);
        collection.Object.AddProfile(legacy).ThrowOnError();
        collection.Object.AddProfile(high).ThrowOnError();
        _attributes.Set(Constants.MF_DEVICEMFT_SENSORPROFILE_COLLECTION, collection);

        // CPU memory samples only: keep the Frame Server from handing us a D3D manager or allocator.
        _attributes.Set(Constants.MF_SA_D3D_AWARE, 0u);
        _attributes.Set(Constants.MF_SA_D3D11_AWARE, 0u);

        using var descriptors = new ComObjectArray<IMFStreamDescriptor>(1, false);
        _stream.GetStreamDescriptor(out var sd).ThrowOnError();
        descriptors[0] = new ComObject<IMFStreamDescriptor>(sd, false);
        using var pinned = descriptors.Pin();
        Functions.MFCreatePresentationDescriptor(1, pinned.Pointer, out var pd).ThrowOnError();
        _presentationDescriptor = new ComObject<IMFPresentationDescriptor>(pd);

        Functions.MFCreateEventQueue(out var queue).ThrowOnError();
        _queue = new ComObject<IMFMediaEventQueue>(queue);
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
            // no lock: a blocking GetEvent must not hold up QueueEvent
            var queue = _queue;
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

    public HRESULT CreatePresentationDescriptor(out IMFPresentationDescriptor presentationDescriptor)
    {
        lock (_lock)
        {
            if (_presentationDescriptor == null)
            {
                presentationDescriptor = null!;
                return Constants.MF_E_SHUTDOWN;
            }
            return _presentationDescriptor.Object.Clone(out presentationDescriptor);
        }
    }

    public HRESULT GetCharacteristics(out uint characteristics)
    {
        characteristics = (uint)MFMEDIASOURCE_CHARACTERISTICS.MFMEDIASOURCE_IS_LIVE;
        return _queue == null ? Constants.MF_E_SHUTDOWN : Constants.S_OK;
    }

    public HRESULT GetSourceAttributes(out IMFAttributes attributes)
    {
        attributes = _attributes;
        return Constants.S_OK;
    }

    public HRESULT GetStreamAttributes(uint streamIdentifier, out IMFAttributes attributes)
    {
        if (streamIdentifier != 0)
        {
            attributes = null!;
            return Constants.MF_E_INVALIDSTREAMNUMBER;
        }
        attributes = _stream._attributes;
        return Constants.S_OK;
    }

    // CPU only: nothing to do with a D3D manager.
    public HRESULT SetD3DManager(nint manager) => Constants.S_OK;

    // A live camera cannot pause.
    public HRESULT Pause() => Constants.MF_E_INVALID_STATE_TRANSITION;

    public unsafe HRESULT Start(IMFPresentationDescriptor? presentationDescriptor, nint guidTimeFormat, nint startPosition)
    {
        try
        {
            ComHosting.Trace();
            if (presentationDescriptor == null)
                return Constants.E_INVALIDARG;
            if (guidTimeFormat != 0 && *(Guid*)guidTimeFormat != Guid.Empty)
                return Constants.MF_E_UNSUPPORTED_TIME_FORMAT;

            lock (_lock)
            {
                var queue = _queue;
                var pd = _presentationDescriptor;
                if (queue == null || pd == null)
                    return Constants.MF_E_SHUTDOWN;

                presentationDescriptor.GetStreamDescriptorCount(out var count).ThrowOnError();
                if (count != 1)
                    return Constants.E_INVALIDARG;

                presentationDescriptor.GetStreamDescriptorByIndex(0, out var selected, out var sdObj).ThrowOnError();
                using var sd = new ComObject<IMFStreamDescriptor>(sdObj);
                sd.Object.GetStreamIdentifier(out var id).ThrowOnError();
                if (id != 0)
                    return Constants.E_INVALIDARG;

                IComObject<IMFMediaType>? type = null;
                try
                {
                    if (selected)
                    {
                        pd.Object.SelectStream(0).ThrowOnError();
                        sd.Object.GetMediaTypeHandler(out var handlerObj).ThrowOnError();
                        using var handler = new ComObject<IMFMediaTypeHandler>(handlerObj);
                        handler.Object.GetCurrentMediaType(out var typeObj).ThrowOnError();
                        type = new ComObject<IMFMediaType>(typeObj);

                        var eventType = _stream.IsActive ? MF_EVENT_TYPE.MEUpdatedStream : MF_EVENT_TYPE.MENewStream;
                        ComObject.WithComInstanceOfType<IMFMediaStream>(_stream, unk =>
                            queue.Object.QueueEventParamUnk((uint)eventType, Guid.Empty, Constants.S_OK, unk).ThrowOnError(), createIfNeeded: true);
                    }
                    else
                    {
                        pd.Object.DeselectStream(0).ThrowOnError();
                    }

                    using (var pv = new PropVariant(Functions.MFGetSystemTime()))
                    {
                        var detached = pv.Detached;
                        queue.Object.QueueEventParamVar((uint)MF_EVENT_TYPE.MESourceStarted, Guid.Empty, Constants.S_OK, (nint)(&detached)).ThrowOnError();
                    }

                    if (type != null)
                        _stream.Start(type.Object).ThrowOnError();
                    else if (_stream.IsActive)
                        _stream.Stop().ThrowOnError();
                    return Constants.S_OK;
                }
                finally
                {
                    type?.Dispose();
                }
            }
        }
        catch (Exception e)
        {
            return ComHosting.Fail(e);
        }
    }

    public unsafe HRESULT Stop()
    {
        try
        {
            ComHosting.Trace();
            lock (_lock)
            {
                var queue = _queue;
                var pd = _presentationDescriptor;
                if (queue == null || pd == null)
                    return Constants.MF_E_SHUTDOWN;

                if (_stream.IsActive)
                    _stream.Stop().ThrowOnError();
                pd.Object.DeselectStream(0).ThrowOnError();

                using var pv = new PropVariant(Functions.MFGetSystemTime());
                var detached = pv.Detached;
                queue.Object.QueueEventParamVar((uint)MF_EVENT_TYPE.MESourceStopped, Guid.Empty, Constants.S_OK, (nint)(&detached)).ThrowOnError();
                return Constants.S_OK;
            }
        }
        catch (Exception e)
        {
            return ComHosting.Fail(e);
        }
    }

    public HRESULT Shutdown()
    {
        try
        {
            ComHosting.Trace();
            lock (_lock)
            {
                var queue = Interlocked.Exchange(ref _queue, null);
                if (queue == null)
                    return Constants.MF_E_SHUTDOWN;

                _stream.Shutdown();
                queue.Object.Shutdown();
                queue.Dispose();
                Interlocked.Exchange(ref _presentationDescriptor, null)?.Dispose();
                return Constants.S_OK;
            }
        }
        catch (Exception e)
        {
            return ComHosting.Fail(e);
        }
    }

    // The Frame Server probes services; E_NOINTERFACE here makes it give up on the source.
    public HRESULT GetService(in Guid guidService, in Guid riid, out nint ppvObject)
    {
        ppvObject = 0;
        return Constants.MF_E_UNSUPPORTED_SERVICE;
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

    public void Dispose()
    {
        Shutdown();
        _stream.Dispose();
        _attributes.Dispose();
        GC.SuppressFinalize(this);
    }
}
