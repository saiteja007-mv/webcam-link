using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using IPhoneCam.Protocol;

namespace IPhoneCam.Transport;

public sealed record PairedPhone(string PhoneId, string PhoneName, DateTimeOffset PairedAt);

/// <summary>The PC's identity and the pair keys it holds (docs/PROTOCOL.md §4).</summary>
public interface IPairingStore
{
    bool TryGet(string phoneId, out byte[] pairKey);
    void Save(string phoneId, string phoneName, byte[] pairKey);
    void Forget(string phoneId);
    IReadOnlyList<PairedPhone> List();
    Identity PcIdentity { get; }
    string PcName { get; }
}

/// <summary>For tests and the simulator: nothing touches disk.</summary>
public sealed class MemoryPairingStore(string pcName = "Test PC", Identity? identity = null) : IPairingStore
{
    readonly Dictionary<string, (string Name, byte[] Key, DateTimeOffset At)> _keys = [];
    readonly object _lock = new();

    public Identity PcIdentity { get; } = identity ?? Identity.Create();
    public string PcName { get; } = pcName;

    public bool TryGet(string phoneId, out byte[] pairKey)
    {
        lock (_lock)
        {
            if (_keys.TryGetValue(phoneId, out var e)) { pairKey = e.Key; return true; }
            pairKey = [];
            return false;
        }
    }

    public void Save(string phoneId, string phoneName, byte[] pairKey)
    {
        lock (_lock) _keys[phoneId] = (phoneName, pairKey, DateTimeOffset.UtcNow);
    }

    public void Forget(string phoneId) { lock (_lock) _keys.Remove(phoneId); }

    public IReadOnlyList<PairedPhone> List()
    {
        lock (_lock) return [.. _keys.Select(kv => new PairedPhone(kv.Key, kv.Value.Name, kv.Value.At))];
    }
}

/// <summary>
/// Identity key and pair keys under <c>%LOCALAPPDATA%\IPhoneCam</c>, each secret DPAPI-protected for the current user.
/// Files: <c>identity.bin</c> (protected PKCS#8) and <c>pairs.json</c> (public data plus protected key per phone).
/// </summary>
public sealed class DpapiPairingStore : IPairingStore
{
    sealed record Entry(string PhoneId, string PhoneName, DateTimeOffset PairedAt, string Key);

    static readonly byte[] Entropy = "iphonecam-store-v1"u8.ToArray();
    readonly string _dir;
    readonly object _lock = new();
    readonly Dictionary<string, Entry> _entries = [];

    public Identity PcIdentity { get; }
    public string PcName { get; }

    public static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IPhoneCam");

    public DpapiPairingStore(string? dir = null, string? pcName = null)
    {
        _dir = dir ?? DefaultDirectory;
        PcName = pcName ?? Environment.MachineName;
        Directory.CreateDirectory(_dir);
        PcIdentity = LoadOrCreateIdentity();
        LoadPairs();
    }

    string IdentityPath => Path.Combine(_dir, "identity.bin");
    string PairsPath => Path.Combine(_dir, "pairs.json");

    Identity LoadOrCreateIdentity()
    {
        if (File.Exists(IdentityPath))
        {
            try { return Identity.ImportPkcs8(Dpapi.Unprotect(File.ReadAllBytes(IdentityPath), Entropy)); }
            catch (Exception e) when (e is CryptographicException) { /* unreadable: make a new identity, phones re-pair */ }
        }
        var id = Identity.Create();
        WriteAtomic(IdentityPath, Dpapi.Protect(id.ExportPkcs8(), Entropy));
        return id;
    }

    void LoadPairs()
    {
        if (!File.Exists(PairsPath)) return;
        try
        {
            var list = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(PairsPath), Json.Options) ?? [];
            foreach (var e in list) _entries[e.PhoneId] = e;
        }
        catch (JsonException) { /* corrupt: start empty, phones re-pair */ }
    }

    void Persist() =>
        WriteAtomic(PairsPath, JsonSerializer.SerializeToUtf8Bytes(_entries.Values.ToList(), Json.Options));

    static void WriteAtomic(string path, byte[] data)
    {
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, data);
        File.Move(tmp, path, overwrite: true);
    }

    public bool TryGet(string phoneId, out byte[] pairKey)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(phoneId, out var e))
            {
                try { pairKey = Dpapi.Unprotect(Convert.FromBase64String(e.Key), Entropy); return true; }
                catch (Exception ex) when (ex is CryptographicException or FormatException) { }
            }
            pairKey = [];
            return false;
        }
    }

    public void Save(string phoneId, string phoneName, byte[] pairKey)
    {
        lock (_lock)
        {
            _entries[phoneId] = new(phoneId, phoneName, DateTimeOffset.UtcNow, Convert.ToBase64String(Dpapi.Protect(pairKey, Entropy)));
            Persist();
        }
    }

    public void Forget(string phoneId)
    {
        lock (_lock) { if (_entries.Remove(phoneId)) Persist(); }
    }

    public IReadOnlyList<PairedPhone> List()
    {
        lock (_lock) return [.. _entries.Values.Select(e => new PairedPhone(e.PhoneId, e.PhoneName, e.PairedAt))];
    }
}

/// <summary>DPAPI via crypt32 (current user scope); the managed ProtectedData type needs a NuGet package.</summary>
static class Dpapi
{
    [StructLayout(LayoutKind.Sequential)]
    struct DataBlob { public int cbData; public IntPtr pbData; }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CryptProtectData(ref DataBlob dataIn, string? description, ref DataBlob entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CryptUnprotectData(ref DataBlob dataIn, IntPtr description, ref DataBlob entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

    [DllImport("kernel32.dll")]
    static extern IntPtr LocalFree(IntPtr p);

    const int UiForbidden = 0x1;

    public static byte[] Protect(byte[] data, byte[] entropy) => Run(data, entropy, protect: true);
    public static byte[] Unprotect(byte[] data, byte[] entropy) => Run(data, entropy, protect: false);

    static byte[] Run(byte[] data, byte[] entropy, bool protect)
    {
        var inH = GCHandle.Alloc(data, GCHandleType.Pinned);
        var enH = GCHandle.Alloc(entropy, GCHandleType.Pinned);
        try
        {
            var input = new DataBlob { cbData = data.Length, pbData = inH.AddrOfPinnedObject() };
            var ent = new DataBlob { cbData = entropy.Length, pbData = enH.AddrOfPinnedObject() };
            DataBlob output;
            bool ok = protect
                ? CryptProtectData(ref input, null, ref ent, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output)
                : CryptUnprotectData(ref input, IntPtr.Zero, ref ent, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output);
            if (!ok) throw new CryptographicException($"DPAPI failed (error {Marshal.GetLastWin32Error()})");
            var copy = new byte[output.cbData];
            Marshal.Copy(output.pbData, copy, 0, output.cbData);
            LocalFree(output.pbData);
            return copy;
        }
        finally { inH.Free(); enH.Free(); }
    }
}
