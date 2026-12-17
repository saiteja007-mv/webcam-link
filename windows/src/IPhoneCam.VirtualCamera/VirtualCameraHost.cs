// MFCreateVirtualCamera usage follows VCamNetSampleAOT by Simon Mourier (MIT, see
// windows/src/IPhoneCam.Source/LICENSE-VCamNetSample.txt).
using System.ComponentModel;
using DirectN;
using DirectN.Extensions.Com;
using DirectN.Extensions.Utilities;
using IPhoneCam.FrameChannel;
using Microsoft.Win32;

namespace IPhoneCam.VirtualCamera;

/// <summary>
/// One virtual camera for a slot, alive while this process runs (session lifetime, current user).
/// Media Foundation calls run on a thread-pool (MTA) thread, so this is safe to use from a WPF (STA) thread.
/// </summary>
public sealed class VirtualCameraHost : IDisposable
{
    private readonly int _slot;
    private readonly string _friendlyName;
    private readonly Lock _lock = new();
    private ComObject<IMFVirtualCamera>? _camera;
    private bool _mfStarted;

    public VirtualCameraHost(int slot, string friendlyName)
    {
        FrameChannelLayout.SlotClsid(slot); // validates 0..3
        ArgumentException.ThrowIfNullOrWhiteSpace(friendlyName);
        _slot = slot;
        _friendlyName = friendlyName;
    }

    public bool IsStarted
    {
        get { lock (_lock) return _camera != null; }
    }

    /// <summary>True when the slot's source CLSID is registered (HKLM) and its DLL file exists.</summary>
    public static bool IsSourceRegistered(int slot)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"Software\Classes\CLSID\{FrameChannelLayout.SlotClsid(slot):B}\InprocServer32");
        return key?.GetValue(null) is string path && File.Exists(Environment.ExpandEnvironmentVariables(path));
    }

    /// <summary>Creates and starts the virtual camera. Idempotent. Throws if the source is not registered.</summary>
    public void Start()
    {
        lock (_lock)
        {
            if (_camera != null)
                return;
            if (!IsSourceRegistered(_slot))
                throw new InvalidOperationException($"The {Product.Name} source for slot {_slot} is not registered. Run scripts\\register-source.ps1 once (needs admin).");

            _camera = Task.Run(Create).GetAwaiter().GetResult();
        }
    }

    private ComObject<IMFVirtualCamera> Create()
    {
        Functions.MFStartup(Constants.MF_VERSION, 0).ThrowOnError();
        _mfStarted = true;

        using var name = new Pwstr(_friendlyName);
        using var sourceId = new Pwstr(FrameChannelLayout.SlotClsid(_slot).ToString("B"));
        var hr = Functions.MFCreateVirtualCamera(
            MFVirtualCameraType.MFVirtualCameraType_SoftwareCameraSource,
            MFVirtualCameraLifetime.MFVirtualCameraLifetime_Session,
            MFVirtualCameraAccess.MFVirtualCameraAccess_CurrentUser,
            name, sourceId, 0, 0, out var camera);
        if (hr.IsError)
            throw new Win32Exception(hr.Value, $"MFCreateVirtualCamera failed: {hr}");

        var wrapped = new ComObject<IMFVirtualCamera>(camera);
        hr = camera.Start(null!);
        if (hr.IsError)
        {
            camera.Remove();
            wrapped.Dispose();
            throw new Win32Exception(hr.Value, $"IMFVirtualCamera.Start failed: {hr}");
        }
        return wrapped;
    }

    /// <summary>Removes the virtual camera (apps stop seeing it). Idempotent.</summary>
    public void Stop()
    {
        lock (_lock)
        {
            var camera = _camera;
            _camera = null;
            var mfStarted = _mfStarted;
            _mfStarted = false;
            if (camera == null && !mfStarted)
                return;

            Task.Run(() =>
            {
                if (camera != null)
                {
                    camera.Object.Remove(); // session lifetime: Remove also stops it
                    camera.Dispose();
                }
                if (mfStarted)
                    Functions.MFShutdown();
            }).GetAwaiter().GetResult();
        }
    }

    public void Dispose() => Stop();
}
