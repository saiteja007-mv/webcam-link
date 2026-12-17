using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml;

namespace IPhoneCam.Transport.Tests;

/// <summary>A usbmuxd stand-in that speaks the binary header + XML plist protocol; written independently of the client under test.</summary>
public sealed class FakeUsbmuxd : IAsyncDisposable
{
    public sealed record Device(int Id, string Serial, string ConnectionType = "USB");

    readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    readonly CancellationTokenSource _cts = new();
    readonly object _lock = new();
    readonly List<Device> _devices = [];
    readonly Task _accept;

    public IPEndPoint EndPoint { get; }
    /// <summary>Where a Connect goes: null = echo the tunnel bytes back.</summary>
    public Func<int, int, IPEndPoint?>? Target { get; set; }
    /// <summary>Make Connect answer this Result instead of 0 (3 = connection refused).</summary>
    public int? ConnectResult { get; set; }
    public List<(string Type, string ClientVersion, string ProgName, int DeviceId, int PortNumber)> Requests { get; } = [];

    public FakeUsbmuxd()
    {
        _listener.Start();
        EndPoint = (IPEndPoint)_listener.LocalEndpoint;
        _accept = Task.Run(AcceptLoop);
    }

    public void SetDevices(params Device[] devices) { lock (_lock) { _devices.Clear(); _devices.AddRange(devices); } }

    async Task AcceptLoop()
    {
        try { while (true) { var c = await _listener.AcceptTcpClientAsync(_cts.Token); _ = Task.Run(() => Serve(c)); } }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    async Task Serve(TcpClient client)
    {
        using var _ = client;
        var s = client.GetStream();
        try
        {
            while (true)
            {
                var header = new byte[16];
                await s.ReadExactlyAsync(header, _cts.Token);
                var len = BinaryPrimitives.ReadUInt32LittleEndian(header);
                var version = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
                var message = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8));
                var tag = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12));
                var body = new byte[len - 16];
                await s.ReadExactlyAsync(body, _cts.Token);
                if (version != 1 || message != 8) { await Reply(s, tag, Result(1)); return; }
                var req = ParseFlat(body);
                string type = req.GetValueOrDefault("MessageType") ?? "";
                int dev = int.Parse(req.GetValueOrDefault("DeviceID") ?? "0");
                int portRaw = int.Parse(req.GetValueOrDefault("PortNumber") ?? "0");
                lock (_lock) Requests.Add((type, req.GetValueOrDefault("ClientVersionString") ?? "", req.GetValueOrDefault("ProgName") ?? "", dev, portRaw));

                if (type == "ListDevices") { await Reply(s, tag, DeviceList()); continue; }
                if (type != "Connect") { await Reply(s, tag, Result(1)); return; }

                Device? d; lock (_lock) d = _devices.FirstOrDefault(x => x.Id == dev);
                int port = ((portRaw & 0xff) << 8) | (portRaw >> 8); // undo network order
                if (d is null) { await Reply(s, tag, Result(2)); return; }
                if (ConnectResult is { } r && r != 0) { await Reply(s, tag, Result(r)); return; }
                var target = Target?.Invoke(dev, port);
                Stream? upstream = null;
                if (target is not null)
                {
                    var up = new TcpClient();
                    await up.ConnectAsync(target, _cts.Token);
                    upstream = up.GetStream();
                }
                await Reply(s, tag, Result(0));
                if (upstream is null) await s.CopyToAsync(s, _cts.Token); // echo
                else { try { await Task.WhenAny(s.CopyToAsync(upstream, _cts.Token), upstream.CopyToAsync(s, _cts.Token)); } finally { upstream.Dispose(); } }
                return;
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or EndOfStreamException) { }
    }

    static Dictionary<string, string> ParseFlat(byte[] xml)
    {
        var d = new Dictionary<string, string>();
        using var r = XmlReader.Create(new MemoryStream(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
        string? key = null;
        while (r.Read())
        {
            if (r.NodeType != XmlNodeType.Element) continue;
            if (r.Name == "key") key = r.ReadElementContentAsString();
            else if (key is not null && r.Name is "string" or "integer") { d[key] = r.ReadElementContentAsString(); key = null; }
        }
        return d;
    }

    string DeviceList()
    {
        var sb = new StringBuilder("<array>");
        lock (_lock)
            foreach (var d in _devices)
                sb.Append($"<dict><key>DeviceID</key><integer>{d.Id}</integer><key>MessageType</key><string>Attached</string>" +
                          $"<key>Properties</key><dict><key>ConnectionType</key><string>{d.ConnectionType}</string>" +
                          $"<key>DeviceID</key><integer>{d.Id}</integer><key>SerialNumber</key><string>{d.Serial}</string></dict></dict>");
        sb.Append("</array>");
        return $"<dict><key>DeviceList</key>{sb}</dict>";
    }

    static string Result(int n) => $"<dict><key>MessageType</key><string>Result</string><key>Number</key><integer>{n}</integer></dict>";

    static async Task Reply(Stream s, uint tag, string dict)
    {
        var xml = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" " +
            "\"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n<plist version=\"1.0\">\n" + dict + "\n</plist>\n");
        var packet = new byte[16 + xml.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(packet, (uint)packet.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(8), 8);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(12), tag);
        xml.CopyTo(packet, 16);
        await s.WriteAsync(packet);
        await s.FlushAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        try { await _accept.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
    }
}
