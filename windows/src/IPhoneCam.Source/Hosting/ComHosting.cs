// In-process COM server exports for the NativeAOT DLL.
// Forked from VCamNetSampleSourceAOT/Hosting/ComHosting.cs by Simon Mourier (MIT, see LICENSE-VCamNetSample.txt).
// Changes: serves the 4 slot class ids of docs/FRAMECHANNEL.md, own ETW provider, AOT-only module path.
namespace IPhoneCam.Source.Hosting;

public static partial class ComHosting
{
    /// <summary>ETW provider of the source. Capture: logman start ipc -p {f03ece63-4e70-4a59-8a02-c47978903681} -o ipc.etl -ets</summary>
    public static readonly Guid TraceProviderId = new("f03ece63-4e70-4a59-8a02-c47978903681");
    private static readonly EventProvider _trace = new(TraceProviderId);

    private const string ClsidKey = @"Software\Classes\CLSID";

    [UnmanagedCallersOnly(EntryPoint = nameof(DllRegisterServer))]
    public static uint DllRegisterServer() => WrapErrors(() =>
    {
        var path = DllPath;
        for (var slot = 0; slot < FrameChannelLayout.CameraSlots; slot++)
        {
            using var key = Registry.LocalMachine.CreateSubKey($@"{ClsidKey}\{FrameChannelLayout.SlotClsid(slot):B}");
            key.SetValue(null, $"{Product.Name} (slot {slot})");
            using var server = key.CreateSubKey("InprocServer32");
            server.SetValue(null, path);
            server.SetValue("ThreadingModel", "Both");
        }
        Trace($"registered {path}");
        return Constants.S_OK;
    });

    [UnmanagedCallersOnly(EntryPoint = nameof(DllUnregisterServer))]
    public static uint DllUnregisterServer() => WrapErrors(() =>
    {
        using var clsid = Registry.LocalMachine.OpenSubKey(ClsidKey, true);
        for (var slot = 0; slot < FrameChannelLayout.CameraSlots; slot++)
            clsid?.DeleteSubKeyTree(FrameChannelLayout.SlotClsid(slot).ToString("B"), false);
        Trace("unregistered");
        return Constants.S_OK;
    });

    // NativeAOT cannot unload.
    [UnmanagedCallersOnly(EntryPoint = nameof(DllCanUnloadNow))]
    public static uint DllCanUnloadNow() => (uint)Constants.S_FALSE;

    [UnmanagedCallersOnly(EntryPoint = nameof(DllGetClassObject))]
    public static unsafe uint DllGetClassObject(nint rclsid, nint riid, nint ppv) => WrapErrors(() =>
    {
        *(nint*)ppv = 0;
        var clsid = *(Guid*)rclsid;
        var slot = FrameChannelLayout.SlotOf(clsid);
        Trace($"clsid:{clsid} slot:{slot}");
        if (slot < 0)
            return Constants.CLASS_E_CLASSNOTAVAILABLE;

        var unk = ComObject.GetOrCreateComInstance(new ClassFactory(slot), *(Guid*)riid);
        *(nint*)ppv = unk;
        return unk == 0 ? Constants.E_NOINTERFACE : Constants.S_OK;
    });

    private static uint WrapErrors(Func<HRESULT> action)
    {
        try
        {
            return (uint)action();
        }
        catch (System.Security.SecurityException se)
        {
            Trace($"Ex:{se}");
            return (uint)Constants.E_ACCESSDENIED;
        }
        catch (UnauthorizedAccessException ue)
        {
            Trace($"Ex:{ue}");
            return (uint)Constants.E_ACCESSDENIED;
        }
        catch (Exception ex)
        {
            return (uint)Fail(ex);
        }
    }

    /// <summary>
    /// For COM entry points: an exception must never cross the COM boundary (it takes the Frame Server host down).
    /// Logs it and returns its HRESULT, or E_FAIL when that is not a failure code.
    /// </summary>
    public static HRESULT Fail(Exception e, [CallerMemberName] string? methodName = null, [CallerFilePath] string? filePath = null)
    {
        Trace($"Ex:{e}", methodName, filePath);
        return e.HResult < 0 ? e.HResult : Constants.E_FAIL;
    }

    public static void Trace(string? text = null, [CallerMemberName] string? methodName = null, [CallerFilePath] string? filePath = null)
    {
        try
        {
            var name = filePath != null ? Path.GetFileNameWithoutExtension(filePath) : null;
            _trace.WriteMessageEvent($"[{Environment.CurrentManagedThreadId}]{name}::{methodName}:{text}");
        }
        catch
        {
            // tracing must never be the thing that fails
        }
    }

    /// <summary>Full path of this DLL (NativeAOT publish only).</summary>
    public static string DllPath => _dllPath ??= BuildPath();
    private static string? _dllPath;

    private static unsafe string BuildPath()
    {
        delegate* unmanaged<uint> anyExport = &DllUnregisterServer;
        const int GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS = 4;
        const int GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT = 2;
        if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, (nint)anyExport, out var module))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());

        var name = stackalloc char[1024];
        var length = GetModuleFileNameW(module, name, 1024);
        if (length == 0)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        return new string(name, 0, length);
    }

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetModuleHandleExW(uint flags, nint moduleName, out nint module);

    [LibraryImport("kernel32", SetLastError = true)]
    private static unsafe partial int GetModuleFileNameW(nint module, char* fileName, uint size);
}
