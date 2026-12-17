namespace IPhoneCam.Tray;

/// <summary>One Windows virtual camera (MFCreateVirtualCamera) for one slot.</summary>
public interface IVirtualCamera : IDisposable
{
    void Start();
    void Stop();
}

public interface IVirtualCameraFactory
{
    bool IsSourceRegistered(int slot);
    IVirtualCamera Create(int slot, string friendlyName);
}

#if HAS_VCAM
/// <summary>Thin adapter over IPhoneCam.VirtualCamera.VirtualCameraHost.</summary>
public sealed class HostCameraFactory : IVirtualCameraFactory
{
    public bool IsSourceRegistered(int slot) => IPhoneCam.VirtualCamera.VirtualCameraHost.IsSourceRegistered(slot);
    public IVirtualCamera Create(int slot, string friendlyName) => new HostCamera(new IPhoneCam.VirtualCamera.VirtualCameraHost(slot, friendlyName));

    sealed class HostCamera(IPhoneCam.VirtualCamera.VirtualCameraHost host) : IVirtualCamera
    {
        public void Start() => host.Start();
        public void Stop() => host.Stop();
        public void Dispose() => host.Dispose();
    }
}
#else
/// <summary>Built without IPhoneCam.VirtualCamera: no camera is registered, preview and mic still work.</summary>
public sealed class HostCameraFactory : IVirtualCameraFactory
{
    public bool IsSourceRegistered(int slot) => false;
    public IVirtualCamera Create(int slot, string friendlyName) => throw new NotSupportedException("built without IPhoneCam.VirtualCamera");
}
#endif
