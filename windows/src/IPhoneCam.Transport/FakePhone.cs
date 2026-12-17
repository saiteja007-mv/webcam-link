using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using IPhoneCam.Protocol;

namespace IPhoneCam.Transport;

/// <summary>
/// The phone side of docs/PROTOCOL.md for tests and the simulator: listens on loopback, owns an <see cref="Identity"/>
/// and its own pair-key memory, answers Ping with Pong, sends State, records Control commands, streams what it is told to.
/// One active session at a time; a second connection gets Error busy.
/// </summary>
public sealed class FakePhone : IAsyncDisposable
{
    readonly TcpListener _listener;
    readonly CancellationTokenSource _cts = new();
    readonly ConcurrentDictionary<string, byte[]> _pairKeys = new();
    readonly ConcurrentQueue<JsonElement> _commands = new();
    readonly ConcurrentQueue<string> _errorsFromPc = new();
    readonly object _stateLock = new();
    readonly Task _acceptTask;
    Session? _active;
    object _state = new { appVersion = "0.1.0" };

    public Identity Identity { get; }
    public string Name { get; }
    public string Model { get; set; } = "iPhone17,1";
    public string AppVersion { get; set; } = "0.1.0";
    public IPEndPoint EndPoint { get; }
    public int Port => EndPoint.Port;
    public string PhoneId => Identity.Id;

    /// <summary>Answer to the pairing prompt when <see cref="ConfirmPairing"/> is null.</summary>
    public bool AutoConfirm { get; set; } = true;
    /// <summary>Optional pairing prompt (pcName, code): lets the simulator ask on the console.</summary>
    public Func<string, string, CancellationToken, Task<bool>>? ConfirmPairing { get; set; }
    /// <summary>Answer Error busy to every connection.</summary>
    public bool ForceBusy { get; set; }
    /// <summary>Close the socket right after the handshake, before the first encrypted frame.</summary>
    public bool DropBeforeFirstFrame { get; set; }
    /// <summary>Send nothing at all (no Pong, no State): lets tests exercise the 3 s timeout.</summary>
    public bool Silent { get; set; }
    /// <summary>Added to the phone clock in Pong.phoneT, so tests can check the offset estimate.</summary>
    public long ClockSkewUs { get; set; }
    /// <summary>When set, builds the State that is sent every <see cref="StateInterval"/> and at session start.</summary>
    public Func<object>? StateProvider { get; set; }
    public TimeSpan StateInterval { get; set; } = TimeSpan.FromSeconds(2);

    public int PairingsCompleted { get; private set; }
    public int SessionsStarted { get; private set; }
    public string? LastCode { get; private set; }
    /// <summary>The last session ended because a frame from the PC failed to open.</summary>
    public bool SawUnopenableFrame { get; private set; }
    /// <summary>Camera demand (Control demand on/off); the simulator streams only while true.</summary>
    public bool Demand { get; private set; }
    public bool MicOn { get; private set; }
    public event Action<JsonElement>? ControlReceived;
    public event Action<bool>? DemandChanged;
    public event Action? SessionEnded;
    /// <summary>A pair key was created or replaced (the simulator persists it).</summary>
    public event Action<string, byte[]>? PairKeySaved;

    public IReadOnlyCollection<JsonElement> Commands => _commands.ToArray();
    public IReadOnlyCollection<string> ErrorsFromPc => _errorsFromPc.ToArray();
    public bool IsConnected => _active is not null;

    public FakePhone(Identity? identity = null, string name = "Fake iPhone", int port = 0, IPAddress? bind = null)
    {
        Identity = identity ?? Identity.Create();
        Name = name;
        _listener = new TcpListener(bind ?? IPAddress.Loopback, port);
        _listener.Start();
        EndPoint = (IPEndPoint)_listener.LocalEndpoint;
        _acceptTask = Task.Run(AcceptLoop);
    }

    public bool HasPairKey(string pcId) => _pairKeys.ContainsKey(pcId);
    public void SetPairKey(string pcId, byte[] key) => _pairKeys[pcId] = key;
    public void ForgetPairKey(string pcId) => _pairKeys.TryRemove(pcId, out _);
    public void ForgetAllPairKeys() => _pairKeys.Clear();

    /// <summary>Replaces the State sent every <see cref="StateInterval"/> and sends it now if a session is up.</summary>
    public Task SetStateAsync(object state, CancellationToken ct = default)
    {
        lock (_stateLock) _state = state;
        return SendStateAsync(ct);
    }

    public Task SendStateAsync(CancellationToken ct = default)
    {
        object s; lock (_stateLock) s = StateProvider?.Invoke() ?? _state;
        return SendAsync(MsgType.State, Json.Bytes(s), ct);
    }

    public Task SendVideoAsync(long ptsUs, bool key, bool hevc, byte[] annexB, CancellationToken ct = default) =>
        SendAsync(MsgType.Video, VideoPayload.Build(ptsUs, key, hevc, annexB), ct);

    public Task SendAudioAsync(long ptsUs, int channels, byte[] pcm, CancellationToken ct = default) =>
        SendAsync(MsgType.Audio, AudioPayload.Build(ptsUs, channels, pcm), ct);

    public Task SendAsync(MsgType t, byte[] payload, CancellationToken ct = default)
    {
        var s = _active;
        return s?.Writer is { } w ? w.SendAsync(t, payload, ct) : Task.CompletedTask;
    }

    /// <summary>Drops the current connection without a word (cable pulled).</summary>
    public void DropConnection() => _active?.Close();

    async Task AcceptLoop()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                client.NoDelay = true;
                _ = Task.Run(() => Serve(client));
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Serves one connection on any stream (also used to run FakePhone over a tunnel).</summary>
    public Task ServeAsync(Stream stream) => Serve(stream);

    async Task Serve(TcpClient client)
    {
        using (client) await Serve(client.GetStream());
    }

    async Task Serve(Stream stream)
    {
        Session? mine = null;
        try
        {
            var reader = new FrameReader(stream);
            var (type, payload) = Frame.DecodePlain(await reader.ReadFrameAsync(_cts.Token));
            if (type != MsgType.HelloPc) return;
            var hello = Json.Parse<HelloPc>(payload);
            if (hello.V != 1) { await WritePlain(stream, MsgType.Error, Json.Bytes(new ErrorMsg("version", "unsupported version"))); return; }
            var pcPub = Convert.FromBase64String(hello.Pub);
            if (Identity.DeviceId(pcPub) != hello.PcId) { await WritePlain(stream, MsgType.Error, Json.Bytes(new ErrorMsg("identity", "pcId does not match pub"))); return; }

            mine = new Session(stream);
            if (ForceBusy || Interlocked.CompareExchange(ref _active, mine, null) is not null)
            {
                await WritePlain(stream, MsgType.Error, Json.Bytes(new ErrorMsg("busy", "another PC is connected")));
                mine = null;
                return;
            }

            var nonceP = RandomNumberGenerator.GetBytes(16);
            var nonceC = Convert.FromBase64String(hello.Nonce);
            bool paired = _pairKeys.TryGetValue(hello.PcId, out var pairKey);
            await WritePlain(stream, MsgType.HelloPhone, Json.Bytes(new HelloPhone(1, "ios", Identity.Id, Name, Model, AppVersion,
                Convert.ToBase64String(nonceP), Convert.ToBase64String(Identity.PublicX963), paired)));

            // The PC decides (PROTOCOL.md §4 step 3): nothing is sent until Begin arrives.
            var (bt, bp) = Frame.DecodePlain(await reader.ReadFrameAsync(_cts.Token));
            if (bt != MsgType.Begin) { await WritePlain(stream, MsgType.Error, Json.Bytes(new ErrorMsg("protocol", "expected Begin"))); return; }
            var mode = Json.Parse<Begin>(bp).Mode;
            SessionCrypto crypto;
            if (mode == Begin.Resume)
            {
                if (!paired) { await WritePlain(stream, MsgType.Error, Json.Bytes(new ErrorMsg("identity", "no pair key for this PC"))); return; }
                crypto = new SessionCrypto(pairKey!, nonceC, nonceP, isPc: false);
            }
            else if (mode == Begin.Pair)
            {
                pairKey = await PairAsync(stream, reader, hello, pcPub);
                if (pairKey is null) return;
                _pairKeys[hello.PcId] = pairKey;
                PairKeySaved?.Invoke(hello.PcId, pairKey);
                PairingsCompleted++;
                crypto = new SessionCrypto(pairKey, nonceC, nonceP, isPc: false);
            }
            else { await WritePlain(stream, MsgType.Error, Json.Bytes(new ErrorMsg("protocol", "bad Begin mode"))); return; }

            if (DropBeforeFirstFrame) return;
            mine.Writer = new SealedWriter(stream, crypto);
            SessionsStarted++;
            SawUnopenableFrame = false;
            if (!Silent) await SendStateAsync(_cts.Token);
            using var stateLoop = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            _ = Task.Run(() => StateLoop(mine, stateLoop.Token));
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    MsgType t; byte[] p;
                    try { (t, p) = crypto.Open(await reader.ReadFrameAsync(_cts.Token)); }
                    catch (ProtocolException) { SawUnopenableFrame = true; return; }
                    if (Silent) continue;
                    switch (t)
                    {
                        case MsgType.Ping:
                            var ping = Json.Parse<Ping>(p);
                            await mine.Writer!.SendAsync(MsgType.Pong, Json.Bytes(new Pong(ping.T, PcClock.NowUs + ClockSkewUs)), _cts.Token);
                            break;
                        case MsgType.Control: OnControl(p); break;
                        case MsgType.Error: _errorsFromPc.Enqueue(Json.Parse<ErrorMsg>(p).Code); return;
                    }
                }
            }
            finally { stateLoop.Cancel(); }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException or ProtocolException or SocketException) { }
        finally
        {
            if (mine is not null && ReferenceEquals(_active, mine))
            {
                _active = null;
                Demand = false; MicOn = false;
                SessionEnded?.Invoke();
            }
            try { await stream.DisposeAsync(); } catch { }
        }
    }

    async Task<byte[]?> PairAsync(Stream stream, FrameReader reader, HelloPc hello, byte[] pcPub)
    {
        var code = Pairing.Code(Identity.PublicX963, pcPub);
        LastCode = code;
        var z = Identity.Agree(pcPub);

        var pcAnswer = ReadPairAnswer(reader, _cts.Token);
        bool ok = ConfirmPairing is { } f ? await f(hello.PcName, code, _cts.Token) : AutoConfirm;
        await WritePlain(stream, MsgType.PairConfirm, Json.Bytes(new PairConfirm(ok)));
        if (!ok)
        {
            await WritePlain(stream, MsgType.Error, Json.Bytes(new ErrorMsg("pair_rejected", "rejected on the phone")));
            return null;
        }
        if (!await pcAnswer)
        {
            _errorsFromPc.Enqueue("pair_rejected");
            return null;
        }
        return Pairing.PairKey(z, Identity.PublicX963, pcPub);
    }

    async Task<bool> ReadPairAnswer(FrameReader reader, CancellationToken ct)
    {
        var (type, payload) = Frame.DecodePlain(await reader.ReadFrameAsync(ct));
        if (type == MsgType.PairConfirm) return Json.Parse<PairConfirm>(payload).Ok;
        if (type == MsgType.Error) _errorsFromPc.Enqueue(Json.Parse<ErrorMsg>(payload).Code);
        return false;
    }

    void OnControl(byte[] payload)
    {
        using var doc = JsonDocument.Parse(payload);
        var root = doc.RootElement.Clone();
        _commands.Enqueue(root);
        if (root.TryGetProperty("cmd", out var cmd) && root.TryGetProperty("on", out var on) && on.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            if (cmd.GetString() == "demand") { Demand = on.GetBoolean(); DemandChanged?.Invoke(Demand); }
            else if (cmd.GetString() == "mic") MicOn = on.GetBoolean();
        }
        ControlReceived?.Invoke(root);
    }

    async Task StateLoop(Session s, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(StateInterval, ct);
                if (!Silent) await SendStateAsync(ct);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException) { }
    }

    static async Task WritePlain(Stream s, MsgType t, byte[] payload)
    {
        await s.WriteAsync(Frame.EncodePlain(t, payload));
        await s.FlushAsync();
    }

    sealed class Session(Stream stream)
    {
        public SealedWriter? Writer { get; set; }
        public void Close() { try { stream.Dispose(); } catch { } }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        _active?.Close();
        try { await _acceptTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        _cts.Dispose();
    }
}
