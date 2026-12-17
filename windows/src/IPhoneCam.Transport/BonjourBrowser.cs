using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace IPhoneCam.Transport;

public sealed record DiscoveredPhone(string PhoneId, string Name, IPEndPoint EndPoint);

/// <summary>
/// Finds <c>_iphonecam._tcp</c> phones on the LAN with the native Windows DNS-SD API (dnsapi.dll: DnsServiceBrowse and
/// DnsServiceResolve, Windows 10 1903+), no packages. <see cref="BrowseAsync"/> yields a phone when it is found and again
/// every few seconds while it keeps answering, so a consumer can age out phones that stopped.
/// </summary>
public sealed class BonjourBrowser
{
    public const string ServiceType = "_iphonecam._tcp.local";
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(3);

    /// <summary>Diagnostics: every native callback and error is reported here when set.</summary>
    public Action<string>? Log { get; set; }

    /// <summary>
    /// The native browse is cancelled and started again this often. A browse that lives for hours can go stale (sleep/resume,
    /// Wi-Fi roaming, an interface change) without any error, and each restart makes Windows send a fresh query burst.
    /// </summary>
    public TimeSpan BrowseRestart { get; set; } = TimeSpan.FromSeconds(20);

    public async IAsyncEnumerable<DiscoveredPhone> BrowseAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var state = new BrowseState { Log = Log };
        using var reg = ct.Register(() => state.Out.Writer.TryComplete());
        var refresh = Task.Run(() => state.RefreshLoop(ct), CancellationToken.None);
        var cycles = Task.Run(() => RunCycles(state, ct), CancellationToken.None);
        try
        {
            await foreach (var phone in state.Out.Reader.ReadAllAsync(CancellationToken.None))
                yield return phone;
        }
        finally
        {
            state.Dead = true;
            state.Out.Writer.TryComplete();
            try { await Task.WhenAll(refresh, cycles).WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
        }
    }

    async Task RunCycles(BrowseState state, CancellationToken ct)
    {
        bool first = true;
        while (!ct.IsCancellationRequested)
        {
            var cycle = new Cycle(state);
            uint rc;
            try { rc = cycle.Start(); }
            catch (Exception e) { rc = 0; Log?.Invoke($"browse start threw {e.Message}"); }
            Log?.Invoke($"DnsServiceBrowse rc={rc} (9506 = pending/ok){(first ? "" : " [restart]")}");
            if (rc != Native.RequestPending)
            {
                cycle.Stop();
                if (first) { state.Out.Writer.TryComplete(new InvalidOperationException($"DnsServiceBrowse failed with {rc} (needs Windows 10 1903 or later)")); return; }
            }
            first = false;
            try { await Task.Delay(BrowseRestart, ct); } catch (OperationCanceledException) { }
            cycle.Stop();
        }
    }

    /// <summary>One native DnsServiceBrowse request and the memory it needs until Windows has stopped calling back.</summary>
    sealed class Cycle(BrowseState state)
    {
        GCHandle _handle;
        IntPtr _queryName, _request, _cancel;
        bool _started;

        public uint Start()
        {
            _handle = GCHandle.Alloc(state);
            _queryName = Marshal.StringToHGlobalUni(ServiceType);
            _request = Marshal.AllocHGlobal(Marshal.SizeOf<BrowseRequest>());
            _cancel = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(_cancel, IntPtr.Zero);
            Marshal.StructureToPtr(new BrowseRequest
            {
                Version = 1, InterfaceIndex = 0, QueryName = _queryName,
                Callback = Native.BrowseCallbackPtr, Context = GCHandle.ToIntPtr(_handle),
            }, _request, false);
            var rc = Native.DnsServiceBrowse(_request, _cancel);
            _started = rc == Native.RequestPending;
            return rc;
        }

        public void Stop()
        {
            if (_started) Native.DnsServiceBrowseCancel(_cancel);
            // Windows documents no "no more callbacks" signal, so the memory is freed a little later, not now.
            var (h, q, r, c) = (_handle, _queryName, _request, _cancel);
            _ = Task.Delay(TimeSpan.FromSeconds(5)).ContinueWith(_ =>
            {
                if (h.IsAllocated) h.Free();
                Marshal.FreeHGlobal(q); Marshal.FreeHGlobal(r); Marshal.FreeHGlobal(c);
            });
        }
    }

    sealed class BrowseState
    {
        public readonly Channel<DiscoveredPhone> Out = Channel.CreateUnbounded<DiscoveredPhone>();
        public readonly ConcurrentDictionary<string, byte> Instances = new();
        public volatile bool Dead;
        public Action<string>? Log;

        public void OnBrowse(IntPtr records)
        {
            Log?.Invoke("browse callback with records");
            for (var p = records; p != IntPtr.Zero; p = Marshal.ReadIntPtr(p))
            {
                var type = (ushort)Marshal.ReadInt16(p, Native.RecordTypeOffset);
                if (type != Native.TypePtr) continue;
                var ttl = (uint)Marshal.ReadInt32(p, Native.RecordTtlOffset);
                var host = Marshal.PtrToStringUni(Marshal.ReadIntPtr(p, Native.RecordDataOffset));
                Log?.Invoke($"  PTR {host} ttl={ttl}");
                if (string.IsNullOrEmpty(host)) continue;
                if (ttl == 0) { Instances.TryRemove(host, out _); continue; }
                if (Instances.TryAdd(host, 0)) Resolve(host);
            }
        }

        public async Task RefreshLoop(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await Task.Delay(RefreshInterval, ct);
                    foreach (var name in Instances.Keys) Resolve(name);
                }
            }
            catch (OperationCanceledException) { }
            finally { Out.Writer.TryComplete(); }
        }

        void Resolve(string instance)
        {
            var ctx = new ResolveContext(this, instance);
            var handle = GCHandle.Alloc(ctx);
            ctx.Handle = handle;
            ctx.QueryName = Marshal.StringToHGlobalUni(instance);
            ctx.Request = Marshal.AllocHGlobal(Marshal.SizeOf<ResolveRequest>());
            ctx.Cancel = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(ctx.Cancel, IntPtr.Zero);
            Marshal.StructureToPtr(new ResolveRequest
            {
                Version = 1, InterfaceIndex = 0, QueryName = ctx.QueryName,
                Callback = Native.ResolveCallbackPtr, Context = GCHandle.ToIntPtr(handle),
            }, ctx.Request, false);
            var rc = Native.DnsServiceResolve(ctx.Request, ctx.Cancel);
            Log?.Invoke($"resolve {instance} -> rc={rc}");
            if (rc != Native.RequestPending) ctx.Free();
        }

        public void OnResolved(IntPtr instance, string name)
        {
            Log?.Invoke($"resolve callback {name} instance={(instance == IntPtr.Zero ? "null" : "ok")}");
            if (Dead || instance == IntPtr.Zero) return;
            var host = Marshal.ReadIntPtr(instance, 8);
            var ip4 = Marshal.ReadIntPtr(instance, 16);
            var ip6 = Marshal.ReadIntPtr(instance, 24);
            int port = (ushort)Marshal.ReadInt16(instance, 32);
            int count = Marshal.ReadInt32(instance, 40);
            var keys = Marshal.ReadIntPtr(instance, 48);
            var values = Marshal.ReadIntPtr(instance, 56);
            var txt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < count && keys != IntPtr.Zero && values != IntPtr.Zero; i++)
            {
                var k = Marshal.PtrToStringUni(Marshal.ReadIntPtr(keys, i * IntPtr.Size));
                var v = Marshal.PtrToStringUni(Marshal.ReadIntPtr(values, i * IntPtr.Size));
                if (k is not null) txt[k] = v ?? "";
            }
            IPAddress? address = null;
            if (ip4 != IntPtr.Zero) address = new IPAddress(BitConverter.GetBytes(Marshal.ReadInt32(ip4)));
            else if (ip6 != IntPtr.Zero)
            {
                var b = new byte[16];
                Marshal.Copy(ip6, b, 0, 16);
                address = new IPAddress(b);
            }
            Log?.Invoke($"  host ip4={(ip4 != IntPtr.Zero)} ip6={(ip6 != IntPtr.Zero)} port={port} addr={address} txt={string.Join(",", txt.Select(kv => kv.Key + "=" + kv.Value))}");
            if (address is null || port == 0) return;
            var label = name.Split("._iphonecam", 2)[0];
            Out.Writer.TryWrite(new DiscoveredPhone(txt.GetValueOrDefault("id") ?? label, txt.GetValueOrDefault("name") ?? label,
                new IPEndPoint(address, port)));
        }
    }

    sealed class ResolveContext(BrowseState owner, string instance)
    {
        public GCHandle Handle;
        public IntPtr QueryName, Request, Cancel;
        public BrowseState Owner => owner;
        public string Instance => instance;

        public void Free()
        {
            Marshal.FreeHGlobal(QueryName); Marshal.FreeHGlobal(Request); Marshal.FreeHGlobal(Cancel);
            if (Handle.IsAllocated) Handle.Free();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BrowseRequest { public uint Version, InterfaceIndex; public IntPtr QueryName, Callback, Context; }

    [StructLayout(LayoutKind.Sequential)]
    struct ResolveRequest { public uint Version, InterfaceIndex; public IntPtr QueryName, Callback, Context; }

    static class Native
    {
        public const uint RequestPending = 9506;
        public const ushort TypePtr = 12;
        // DNS_RECORD (x64): pNext 0, pName 8, wType 16, wDataLength 18, flags 20, dwTtl 24, reserved 28, Data 32.
        public const int RecordTypeOffset = 16, RecordTtlOffset = 24, RecordDataOffset = 32;

        delegate void BrowseCallback(uint status, IntPtr context, IntPtr records);
        delegate void ResolveCallback(uint status, IntPtr context, IntPtr instance);

        // Kept in static fields so the native side never calls a collected delegate.
        static readonly BrowseCallback BrowseDelegate = OnBrowse;
        static readonly ResolveCallback ResolveDelegate = OnResolve;
        public static readonly IntPtr BrowseCallbackPtr = Marshal.GetFunctionPointerForDelegate(BrowseDelegate);
        public static readonly IntPtr ResolveCallbackPtr = Marshal.GetFunctionPointerForDelegate(ResolveDelegate);

        static void OnBrowse(uint status, IntPtr context, IntPtr records)
        {
            try
            {
                if (records == IntPtr.Zero) { (GCHandle.FromIntPtr(context).Target as BrowseState)?.Log?.Invoke($"browse callback status={status} no records"); return; }
                try
                {
                    if (status != 0) (GCHandle.FromIntPtr(context).Target as BrowseState)?.Log?.Invoke($"browse callback status={status}");
                    if (status == 0 && GCHandle.FromIntPtr(context).Target is BrowseState s && !s.Dead) s.OnBrowse(records);
                }
                finally { DnsRecordListFree(records, 1); }
            }
            catch { /* never let an exception cross into native code */ }
        }

        static void OnResolve(uint status, IntPtr context, IntPtr instance)
        {
            ResolveContext? ctx = null;
            try
            {
                ctx = GCHandle.FromIntPtr(context).Target as ResolveContext;
                if (status != 0) ctx?.Owner.Log?.Invoke($"resolve callback status={status} for {ctx.Instance}");
                if (ctx is not null && status == 0) ctx.Owner.OnResolved(instance, ctx.Instance);
            }
            catch { }
            finally
            {
                if (instance != IntPtr.Zero) DnsServiceFreeInstance(instance);
                ctx?.Free();
            }
        }

        [DllImport("dnsapi.dll")] public static extern uint DnsServiceBrowse(IntPtr request, IntPtr cancel);
        [DllImport("dnsapi.dll")] public static extern uint DnsServiceBrowseCancel(IntPtr cancel);
        [DllImport("dnsapi.dll")] public static extern uint DnsServiceResolve(IntPtr request, IntPtr cancel);
        [DllImport("dnsapi.dll")] static extern void DnsServiceFreeInstance(IntPtr instance);
        [DllImport("dnsapi.dll", EntryPoint = "DnsFree")] static extern void DnsRecordListFree(IntPtr list, int freeType);
    }
}
