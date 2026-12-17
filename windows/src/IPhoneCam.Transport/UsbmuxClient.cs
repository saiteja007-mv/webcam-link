using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace IPhoneCam.Transport;

public sealed record UsbDevice(int DeviceId, string SerialNumber, string ConnectionType);

/// <summary>usbmuxd refused a request; <see cref="Result"/> is its Number (3 = connection refused, 2 = no such device).</summary>
public sealed class UsbmuxException(int result, string message) : Exception(message)
{
    public int Result { get; } = result;
}

/// <summary>
/// usbmux protocol v1 over TCP: Apple Mobile Device Service listens on 127.0.0.1:27015, the WSL forwarder on 27016.
/// Each call opens its own connection; after a successful Connect that socket is the raw tunnel to the phone.
/// </summary>
public sealed class UsbmuxClient(IPEndPoint endpoint)
{
    public static readonly IPEndPoint AppleService = new(IPAddress.Loopback, 27015);
    public static readonly IPEndPoint WslForwarder = new(IPAddress.Loopback, 27016);
    const string ClientName = "iphonecam";
    const int PlistMessage = 8;
    const int MaxPacket = 1 << 20;

    public IPEndPoint Endpoint { get; } = endpoint;
    int _tag;

    public async Task<IReadOnlyList<UsbDevice>> ListDevicesAsync(CancellationToken ct)
    {
        using var client = await OpenAsync(ct);
        var stream = client.GetStream();
        await SendAsync(stream, Request("ListDevices"), ct);
        var reply = await ReceiveAsync(stream, ct);
        var devices = new List<UsbDevice>();
        if (reply.GetValueOrDefault("DeviceList") is List<object?> list)
            foreach (var item in list.OfType<Dictionary<string, object?>>())
            {
                var props = item.GetValueOrDefault("Properties") as Dictionary<string, object?> ?? item;
                var id = ToInt(item.GetValueOrDefault("DeviceID") ?? props.GetValueOrDefault("DeviceID"));
                devices.Add(new UsbDevice(id, props.GetValueOrDefault("SerialNumber") as string ?? "",
                    props.GetValueOrDefault("ConnectionType") as string ?? "USB"));
            }
        return devices;
    }

    /// <summary>Opens a tunnel to <paramref name="port"/> on the device; disposing the stream closes it.</summary>
    public async Task<Stream> ConnectAsync(int deviceId, int port, CancellationToken ct)
    {
        var client = await OpenAsync(ct);
        try
        {
            var stream = client.GetStream();
            var req = Request("Connect", new("DeviceID", deviceId), new("PortNumber", NetworkOrder(port)));
            await SendAsync(stream, req, ct);
            var reply = await ReceiveAsync(stream, ct);
            int result = ToInt(reply.GetValueOrDefault("Number"));
            if (result != 0) throw new UsbmuxException(result, $"usbmuxd refused Connect to device {deviceId} port {port}: result {result}");
            return new OwnedNetworkStream(client);
        }
        catch { client.Dispose(); throw; }
    }

    /// <summary>usbmux wants the port as a 16-bit network-order value held in an integer.</summary>
    public static int NetworkOrder(int port) => ((port & 0xff) << 8) | ((port >> 8) & 0xff);

    static List<KeyValuePair<string, object>> Request(string type, params KeyValuePair<string, object>[] extra) =>
    [
        new("MessageType", type), new("ClientVersionString", ClientName), new("ProgName", ClientName), .. extra,
    ];

    async Task<TcpClient> OpenAsync(CancellationToken ct)
    {
        var c = new TcpClient { NoDelay = true };
        try { await c.ConnectAsync(Endpoint, ct); }
        catch { c.Dispose(); throw; }
        return c;
    }

    async Task SendAsync(Stream s, List<KeyValuePair<string, object>> items, CancellationToken ct)
    {
        var body = Plist.WriteDict(items);
        var packet = new byte[16 + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(packet, (uint)packet.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(8), PlistMessage);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(12), (uint)Interlocked.Increment(ref _tag));
        body.CopyTo(packet, 16);
        await s.WriteAsync(packet, ct);
        await s.FlushAsync(ct);
    }

    static async Task<Dictionary<string, object?>> ReceiveAsync(Stream s, CancellationToken ct)
    {
        var header = new byte[16];
        await s.ReadExactlyAsync(header, ct);
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (length < 16 || length > MaxPacket) throw new IOException($"bad usbmux packet length {length}");
        var body = new byte[length - 16];
        await s.ReadExactlyAsync(body, ct);
        return Plist.Parse(body) as Dictionary<string, object?> ?? throw new IOException("usbmux reply is not a dict");
    }

    static int ToInt(object? v) => v switch { long l => (int)l, int i => i, _ => throw new IOException("usbmux reply is missing a number") };

    /// <summary>NetworkStream that closes its socket when disposed.</summary>
    sealed class OwnedNetworkStream(TcpClient client) : Stream
    {
        readonly NetworkStream _inner = client.GetStream();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => _inner.Flush();
        public override Task FlushAsync(CancellationToken ct) => _inner.FlushAsync(ct);
        public override int Read(byte[] b, int o, int c) => _inner.Read(b, o, c);
        public override ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default) => _inner.ReadAsync(b, ct);
        public override void Write(byte[] b, int o, int c) => _inner.Write(b, o, c);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> b, CancellationToken ct = default) => _inner.WriteAsync(b, ct);
        public override long Seek(long o, SeekOrigin so) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) client.Dispose(); base.Dispose(disposing); }
    }
}
