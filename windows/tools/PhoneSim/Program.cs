using System.Diagnostics;
using System.Net;
using System.Text.Json;
using IPhoneCam.Protocol;
using IPhoneCam.Transport;
using PhoneSim;

// iPhone Cam phone simulator: pretends to be the iPhone app so the Windows side can be tested without a phone.
var opts = Options.Parse(args);
if (opts.Help) { Console.WriteLine(Options.Usage); return 0; }

var dir = opts.DataDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IPhoneCam", "phonesim");
Directory.CreateDirectory(dir);
var identityPath = Path.Combine(dir, "identity.pkcs8");
var pairsPath = Path.Combine(dir, "pairs.json");

Identity identity;
if (File.Exists(identityPath)) identity = Identity.ImportPkcs8(File.ReadAllBytes(identityPath));
else { identity = Identity.Create(); File.WriteAllBytes(identityPath, identity.ExportPkcs8()); }

List<AnnexBSplitter.AccessUnit> units = [];
bool hevc = false;
if (opts.File is not null)
{
    (units, hevc) = AnnexBSplitter.Split(File.ReadAllBytes(opts.File));
    Console.WriteLine($"video: {units.Count} access units from {opts.File} ({(hevc ? "HEVC" : "H.264")}, {units.Count(u => u.Key)} keyframes), looping at {opts.Fps} fps");
}
else Console.WriteLine("video: no --file given, streaming audio only");

var bind = opts.Lan ? IPAddress.Any : IPAddress.Loopback;
await using var phone = new FakePhone(identity, opts.Name, opts.Port, bind) { Model = "iPhone17,1 (sim)", AppVersion = "0.1.0-sim", StateInterval = TimeSpan.FromSeconds(2) };
if (File.Exists(pairsPath))
    foreach (var (pc, key) in JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(pairsPath)) ?? [])
        phone.SetPairKey(pc, Convert.FromBase64String(key));
phone.PairKeySaved += (pc, key) =>
{
    var all = File.Exists(pairsPath) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(pairsPath)) ?? [] : [];
    all[pc] = Convert.ToBase64String(key);
    File.WriteAllText(pairsPath, JsonSerializer.Serialize(all));
};
phone.AutoConfirm = opts.AutoPair;
if (!opts.AutoPair) phone.ConfirmPairing = ConsolePrompt;

var sim = new SimState(opts.Fps);
phone.ControlReceived += cmd =>
{
    Console.WriteLine($"control: {cmd.GetRawText()}");
    sim.Apply(cmd);
    _ = phone.SetStateAsync(sim.Build(phone.Demand));
};
phone.DemandChanged += on => { Console.WriteLine($"demand {(on ? "ON: streaming" : "OFF: stopped")}"); _ = phone.SetStateAsync(sim.Build(on)); };
phone.SessionEnded += () => Console.WriteLine("session ended");
await phone.SetStateAsync(sim.Build(false));
phone.StateProvider = () => sim.Build(phone.Demand);

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

Console.WriteLine($"PhoneSim '{opts.Name}' id {phone.PhoneId} listening on {(opts.Lan ? "0.0.0.0" : "127.0.0.1")}:{phone.Port}  (Ctrl+C to quit)");
Console.WriteLine($"identity and pair keys in {dir}");

var video = Task.Run(() => VideoLoop(cts.Token));
var audio = Task.Run(() => AudioLoop(cts.Token));
try { await Task.Delay(Timeout.Infinite, cts.Token); } catch (OperationCanceledException) { }
await Task.WhenAll(video, audio).WaitAsync(TimeSpan.FromSeconds(2)).ContinueWith(_ => { });
return 0;

async Task VideoLoop(CancellationToken ct)
{
    if (units.Count == 0) return;
    var keyIdx = units.Select((u, i) => (u, i)).Where(x => x.u.Key).Select(x => x.i).ToArray();
    int pos = 0;
    long next = PcClock.NowUs;
    long sent = 0;
    while (!ct.IsCancellationRequested)
    {
        if (!phone.Demand || !phone.IsConnected) { await Task.Delay(50, ct).ContinueWith(_ => { }); next = PcClock.NowUs; continue; }
        if (sim.TakeKeyframeRequest() && keyIdx.Length > 0) pos = keyIdx.FirstOrDefault(i => i >= pos, keyIdx[0]);
        long frameUs = (long)(1_000_000.0 / Math.Max(1, sim.Fps));
        var u = units[pos];
        try { await phone.SendVideoAsync(PcClock.NowUs, u.Key, hevc, u.Data, ct); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { }
        pos = (pos + 1) % units.Count;
        if (++sent % 300 == 0) Console.WriteLine($"video: {sent} frames sent");
        next += frameUs;
        var wait = next - PcClock.NowUs;
        if (wait > 0) await Task.Delay(TimeSpan.FromMicroseconds(wait), ct).ContinueWith(_ => { });
        else if (wait < -500_000) next = PcClock.NowUs; // fell behind: do not burst
    }
}

async Task AudioLoop(CancellationToken ct)
{
    const int Samples = 480; // 10 ms at 48 kHz
    double phase = 0, step = 2 * Math.PI * 440 / 48000;
    long next = PcClock.NowUs;
    while (!ct.IsCancellationRequested)
    {
        if (!(phone.Demand || phone.MicOn) || !phone.IsConnected) { await Task.Delay(50, ct).ContinueWith(_ => { }); next = PcClock.NowUs; continue; }
        var pcm = new byte[Samples * 2];
        for (int i = 0; i < Samples; i++)
        {
            short v = (short)(Math.Sin(phase) * 0.3 * short.MaxValue);
            phase += step; if (phase > 2 * Math.PI) phase -= 2 * Math.PI;
            pcm[2 * i] = (byte)(v & 0xff); pcm[2 * i + 1] = (byte)((v >> 8) & 0xff);
        }
        try { await phone.SendAudioAsync(PcClock.NowUs, 1, pcm, ct); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { }
        next += 10_000;
        var wait = next - PcClock.NowUs;
        if (wait > 1000) await Task.Delay(TimeSpan.FromMicroseconds(wait), ct).ContinueWith(_ => { });
        else if (wait < -200_000) next = PcClock.NowUs;
    }
}

async Task<bool> ConsolePrompt(string pcName, string code, CancellationToken ct)
{
    Console.WriteLine($"\nPair with '{pcName}'? Code {code}   [y = Pair / anything else = Cancel] (60 s)");
    var line = Task.Run(Console.ReadLine);
    var done = await Task.WhenAny(line, Task.Delay(TimeSpan.FromSeconds(60), ct));
    if (done != line) { Console.WriteLine("no answer: cancelled"); return false; }
    return (await line)?.Trim().Equals("y", StringComparison.OrdinalIgnoreCase) == true;
}

sealed record Options(int Port, string? File, int Fps, bool AutoPair, bool Lan, string Name, bool Help, string? DataDir)
{
    public const string Usage = """
        PhoneSim: pretends to be the iPhone Cam app (listens on TCP, default 41890; connect the PC to 127.0.0.1).
          --port N        listen port (default 41890)
          --file PATH     Annex-B H.264/HEVC file streamed in a loop while the PC asks for video
          --fps N         frame rate for --file (default 30; a Control format command changes it)
          --auto-pair     accept pairing without asking on the console
          --lan           listen on all interfaces instead of loopback only
          --name TEXT     phone name shown on the PC (default "PhoneSim")
          --data-dir DIR  identity + pairings folder (default %LOCALAPPDATA%\IPhoneCam\phonesim); give each
                          simulator its own to run several phones at once
        """;

    public static Options Parse(string[] a)
    {
        int port = 41890, fps = 30; string? file = null, dataDir = null; bool auto = false, lan = false, help = false; string name = "PhoneSim";
        for (int i = 0; i < a.Length; i++)
            switch (a[i])
            {
                case "--port": port = int.Parse(a[++i]); break;
                case "--file": file = a[++i]; break;
                case "--fps": fps = int.Parse(a[++i]); break;
                case "--auto-pair": auto = true; break;
                case "--lan": lan = true; break;
                case "--name": name = a[++i]; break;
                case "--data-dir": dataDir = a[++i]; break;
                case "-h" or "--help": help = true; break;
                default: throw new ArgumentException($"unknown option {a[i]}\n{Usage}");
            }
        return new(port, file, fps, auto, lan, name, help, dataDir);
    }
}

/// <summary>Holds what a real phone would report in State and changes it when Control commands arrive (docs/PROTOCOL.md §8, §9).</summary>
sealed class SimState
{
    static readonly (int W, int H, int Fps)[] Formats =
        [(1280, 720, 30), (1920, 1080, 30), (1920, 1080, 60), (3840, 2160, 30), (3840, 2160, 60)];
    readonly object _lock = new();
    readonly Dictionary<string, object?> _cur = new();
    string _lens = "wide";
    (int W, int H, int Fps) _format;
    bool _keyframe;

    public int Fps { get { lock (_lock) return _format.Fps; } }

    public SimState(int fps)
    {
        _format = Formats.OrderBy(f => Math.Abs(f.Fps - fps) + (f.H == 1080 ? 0 : 100)).First();
        _cur["zoom"] = 1.0;
        _cur["focus"] = new Dictionary<string, object?> { ["mode"] = "auto", ["position"] = 0.5 };
        _cur["exposure"] = new Dictionary<string, object?>
        {
            ["mode"] = "auto", ["bias"] = 0.0, ["iso"] = 125, ["shutterUs"] = 8333,
            ["minIso"] = 50, ["maxIso"] = 2304, ["minShutterUs"] = 20, ["maxShutterUs"] = 33333, ["minBias"] = -8, ["maxBias"] = 8,
        };
        _cur["whiteBalance"] = new Dictionary<string, object?> { ["mode"] = "auto", ["kelvin"] = 5200 };
        _cur["stabilization"] = false;
        _cur["torch"] = new Dictionary<string, object?> { ["on"] = false, ["available"] = true };
        _cur["mirror"] = false;
        _cur["orientation"] = "landscape";
        _cur["voiceProcessing"] = false;
        _cur["mic"] = new Dictionary<string, object?> { ["channels"] = 1 };
        _cur["recording"] = new Dictionary<string, object?> { ["on"] = false, ["codec"] = "hevc", ["seconds"] = 0 };
        _cur["effect"] = new Dictionary<string, object?> { ["blur"] = 0.0 };
        _cur["bitrateMbps"] = 12;
    }

    public bool TakeKeyframeRequest() { lock (_lock) { var k = _keyframe; _keyframe = false; return k; } }

    public void Apply(JsonElement c)
    {
        lock (_lock)
        {
            string? cmd = c.TryGetProperty("cmd", out var e) ? e.GetString() : null;
            switch (cmd)
            {
                case "keyframe": _keyframe = true; break;
                case "lens" when Str(c, "id") is { } id && id is "ultra" or "wide" or "tele" or "front": _lens = id; _cur["zoom"] = 1.0; break;
                case "format" when Int(c, "w") is { } w && Int(c, "h") is { } h:
                    int fps = Int(c, "fps") ?? _format.Fps;
                    _format = Formats.OrderBy(f => Math.Abs(f.W - w) + Math.Abs(f.H - h) + Math.Abs(f.Fps - fps)).First();
                    break;
                case "zoom" when Num(c, "factor") is { } z: _cur["zoom"] = z; break;
                case "focus": Merge("focus", c, "mode", "position"); break;
                case "exposure": Merge("exposure", c, "mode", "bias", "iso", "shutterUs"); break;
                case "whiteBalance": Merge("whiteBalance", c, "mode", "kelvin"); break;
                case "stabilization" or "mirror" or "voiceProcessing" when Bool(c, "on") is { } on: _cur[cmd] = on; break;
                case "torch": Merge("torch", c, "on"); break;
                case "orientation" when Str(c, "mode") is { } m: _cur["orientation"] = m; break;
                case "bitrate" when Num(c, "mbps") is { } mb: _cur["bitrateMbps"] = mb == 0 ? 12 : mb; break;
                case "effect" when Num(c, "blur") is { } blur: _cur["effect"] = new Dictionary<string, object?> { ["blur"] = blur }; break;
                case "record":
                    _cur["recording"] = new Dictionary<string, object?> { ["on"] = Bool(c, "on") ?? false, ["codec"] = Str(c, "codec") ?? "hevc", ["seconds"] = 0 };
                    break;
            }
        }
    }

    void Merge(string key, JsonElement c, params string[] fields)
    {
        var d = _cur[key] as Dictionary<string, object?> ?? new();
        foreach (var f in fields)
            if (c.TryGetProperty(f, out var v))
                d[f] = v.ValueKind switch { JsonValueKind.String => v.GetString(), JsonValueKind.True => true, JsonValueKind.False => false, JsonValueKind.Number => v.GetDouble(), _ => null };
        _cur[key] = d;
    }

    public object Build(bool streaming)
    {
        lock (_lock)
        {
            var s = new Dictionary<string, object?>(_cur)
            {
                ["appVersion"] = "0.1.0-sim",
                ["streaming"] = streaming,
                ["codec"] = "hevc",
                ["lenses"] = new object[]
                {
                    new { id = "ultra", name = "Ultra Wide", minZoom = 1, maxZoom = 4 },
                    new { id = "wide", name = "Wide", minZoom = 1, maxZoom = 10 },
                    new { id = "tele", name = "5x Telephoto", minZoom = 1, maxZoom = 5 },
                    new { id = "front", name = "Front", minZoom = 1, maxZoom = 4 },
                },
                ["activeLens"] = _lens,
                ["formats"] = Formats.Select(f => new { w = f.W, h = f.H, fps = f.Fps }).ToArray(),
                ["activeFormat"] = new { w = _format.W, h = _format.H, fps = _format.Fps },
                ["sentSize"] = new { w = _format.W, h = _format.H },
                ["thermal"] = "nominal",
                ["battery"] = 0.8,
                ["charging"] = true,
                ["paused"] = false,
            };
            return s;
        }
    }

    static string? Str(JsonElement c, string k) => c.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    static double? Num(JsonElement c, string k) => c.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
    static int? Int(JsonElement c, string k) => c.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;
    static bool? Bool(JsonElement c, string k) => c.TryGetProperty(k, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;
}
