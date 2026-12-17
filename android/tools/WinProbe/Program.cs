using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Net.Sockets;
using System.Text;
using IPhoneCam.Media;
using IPhoneCam.Protocol;
using IPhoneCam.Transport;

// Usage: WinProbe [host] [port] [seconds] [out.png] [WxH@fps]
// Connects like the tray app, auto-confirms pairing, asks for video, decodes it, saves the last decoded frame.
var host = args.ElementAtOrDefault(0) ?? "127.0.0.1";
var port = int.Parse(args.ElementAtOrDefault(1) ?? "41899");
var seconds = double.Parse(args.ElementAtOrDefault(2) ?? "5");
var png = Path.GetFullPath(args.ElementAtOrDefault(3) ?? "probe.png");
var fmt = (args.ElementAtOrDefault(4) ?? "1280x720@30").Split('x', '@').Select(int.Parse).ToArray();

using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds + 75)); // + time to pair
var tcp = new TcpClient { NoDelay = true };
await tcp.ConnectAsync(host, port, cts.Token);
var store = new MemoryPairingStore("WinProbe");
var session = await PhoneSession.ConnectAsync(tcp.GetStream(), store, (phone, code, _) =>
{
    Console.WriteLine($"pairing with {phone}: code {code} (auto-confirmed)");
    return Task.FromResult(true);
}, "usb", cts.Token);
Console.WriteLine($"connected: {session.PhoneName}");

await session.SendControlAsync(new { cmd = "format", w = fmt[0], h = fmt[1], fps = fmt[2] }, cts.Token);
await session.SendControlAsync(new { cmd = "demand", on = true }, cts.Token);
await session.SendControlAsync(new { cmd = "mic", on = true }, cts.Token);

VideoDecoder? decoder = null;
var image = new Nv12Image();
Nv12Image? last = null;
int frames = 0, keys = 0, decoded = 0, audio = 0, states = 0;
long videoBytes = 0;
string lastState = "";
Stopwatch? clock = null;
await foreach (var (type, payload) in session.ReadAllAsync(cts.Token))
{
    if (type == MsgType.State) { states++; lastState = Encoding.UTF8.GetString(payload); continue; }
    if (type == MsgType.Audio) { audio++; continue; }
    if (type != MsgType.Video) continue;
    clock ??= Stopwatch.StartNew();
    var v = VideoPayload.Parse(payload);
    frames++; videoBytes += payload.Length; if (v.Key) keys++;
    if (decoder is null)
    {
        if (!v.Key) continue;
        decoder = new VideoDecoder(v.Hevc);
        Console.WriteLine($"codec: {(v.Hevc ? "HEVC" : "H.264")}");
    }
    if (decoder.Decode(v.AnnexB.Span, v.PtsUs, image))
    {
        decoded++;
        last = image;
    }
    if (clock.Elapsed.TotalSeconds >= seconds) break;
}
var secs = clock?.Elapsed.TotalSeconds ?? 0;
Console.WriteLine($"video: {frames} frames ({keys} key), {decoded} decoded, {videoBytes} bytes in {secs:F1} s = {frames / Math.Max(secs, 0.001):F1} fps, {videoBytes * 8 / Math.Max(secs, 0.001) / 1e6:F2} Mbit/s");
Console.WriteLine($"audio packets: {audio} ({audio / Math.Max(secs, 0.001):F0}/s), states: {states}");
Console.WriteLine($"last state: {lastState}");
if (last is null) { Console.WriteLine("no decoded frame"); return 1; }
Console.WriteLine($"frame: {last.Width}x{last.Height}");
var bgra = new byte[last.Width * last.Height * 4];
Nv12ToBgra.Convert(last, bgra, last.Width * 4);
WritePng(png, last.Width, last.Height, bgra);
Console.WriteLine($"png: {png}");
await session.DisposeAsync();

// Reconnect with the same PC identity: must resume (Begin "resume", no pairing prompt) and stream again.
await Task.Delay(500);
using var rcts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
var tcp2 = new TcpClient { NoDelay = true };
await tcp2.ConnectAsync(host, port, rcts.Token);
await using var resumed = await PhoneSession.ConnectAsync(tcp2.GetStream(), store,
    (_, _, _) => throw new InvalidOperationException("resume asked to pair again"), "usb", rcts.Token);
await resumed.SendControlAsync(new { cmd = "demand", on = true }, rcts.Token);
int rStates = 0, rVideo = 0;
await foreach (var (type, _) in resumed.ReadAllAsync(rcts.Token))
{
    if (type == MsgType.State) rStates++;
    if (type == MsgType.Video && ++rVideo >= 30) break;
}
Console.WriteLine($"resume: ok, no pairing, {rStates} states, {rVideo} video frames");
return 0;

static void WritePng(string path, int w, int h, byte[] bgra)
{
    var raw = new byte[(w * 3 + 1) * h];
    for (int y = 0, o = 0; y < h; y++)
    {
        raw[o++] = 0;
        for (int x = 0; x < w; x++)
        {
            int i = (y * w + x) * 4;
            raw[o++] = bgra[i + 2]; raw[o++] = bgra[i + 1]; raw[o++] = bgra[i];
        }
    }
    using var z = new MemoryStream();
    using (var zs = new ZLibStream(z, CompressionLevel.Fastest, true)) zs.Write(raw);
    using var f = File.Create(path);
    f.Write([137, 80, 78, 71, 13, 10, 26, 10]);
    var ihdr = new byte[13];
    BinaryPrimitives.WriteInt32BigEndian(ihdr, w); BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), h);
    ihdr[8] = 8; ihdr[9] = 2; // 8-bit RGB
    Chunk(f, "IHDR", ihdr); Chunk(f, "IDAT", z.ToArray()); Chunk(f, "IEND", []);
}

static void Chunk(Stream s, string type, byte[] data)
{
    var len = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(len, data.Length); s.Write(len);
    var td = Encoding.ASCII.GetBytes(type).Concat(data).ToArray(); s.Write(td);
    var crc = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32(td)); s.Write(crc);
}

static uint Crc32(byte[] data)
{
    uint c = 0xFFFFFFFF;
    foreach (var b in data)
    {
        c ^= b;
        for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
    }
    return ~c;
}
