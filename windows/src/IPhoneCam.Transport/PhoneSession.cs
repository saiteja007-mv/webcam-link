using System.Diagnostics;
using System.Security.Cryptography;
using System.Threading.Channels;
using IPhoneCam.Protocol;

namespace IPhoneCam.Transport;

public class TransportException(string message) : Exception(message);
/// <summary>The user (either side) said no to the pairing code, or 60 s passed without an answer.</summary>
public sealed class PairingRejectedException(string message) : TransportException(message);
/// <summary>The phone already has an active session with another PC.</summary>
public sealed class PhoneBusyException() : TransportException("phone is busy with another PC");
/// <summary>A known pair whose first encrypted frame did not open; the stored key was deleted, the next connect pairs again.</summary>
public sealed class PairingInvalidException() : TransportException("pairing no longer valid");
/// <summary>The phone behind the stream is not the one the caller asked for; aborted before Begin, nothing was paired.</summary>
public sealed class PhoneMismatchException(string expected, string actual)
    : TransportException($"expected phone {expected} but reached {actual}")
{
    public string Expected { get; } = expected;
    public string Actual { get; } = actual;
}

/// <summary>Monotonic microsecond clock used for Ping/Pong (the PC side of §5).</summary>
public static class PcClock
{
    public static long NowUs => (long)(Stopwatch.GetTimestamp() * 1_000_000.0 / Stopwatch.Frequency);
}

/// <summary>Seals and writes frames one at a time, so counters match write order.</summary>
internal sealed class SealedWriter(Stream stream, SessionCrypto crypto)
{
    readonly SemaphoreSlim _lock = new(1, 1);

    public async Task SendAsync(MsgType type, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var frame = crypto.Seal(type, payload.Span);
            await stream.WriteAsync(frame, ct);
            await stream.FlushAsync(ct);
        }
        finally { _lock.Release(); }
    }
}

/// <summary>The PC side of one encrypted, paired session with a phone (docs/PROTOCOL.md).</summary>
/// <summary>What a phone says about itself in HelloPhone.</summary>
public sealed record PhoneProbe(string Id, string Name);

public sealed class PhoneSession : IAsyncDisposable
{
    public static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan SilenceTimeout = TimeSpan.FromSeconds(3);
    static readonly TimeSpan PairingTimeout = TimeSpan.FromSeconds(60);
    static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);
    static readonly TimeSpan OffsetWindow = TimeSpan.FromSeconds(10);

    readonly Stream _stream;
    readonly SessionCrypto _crypto;
    readonly SealedWriter _writer;
    readonly Channel<(MsgType Type, byte[] Payload)> _inbox = Channel.CreateUnbounded<(MsgType, byte[])>();
    readonly CancellationTokenSource _cts = new();
    readonly object _clockLock = new();
    readonly List<(long AtUs, long RttUs, long OffsetUs)> _samples = [];
    Task _readTask = Task.CompletedTask, _timerTask = Task.CompletedTask;
    CountingReadStream _counted = null!;
    long _lastRxUs;
    long _offsetUs, _rttUs;
    int _closed;

    public string PhoneId { get; }
    public string PhoneName { get; }
    public string Model { get; }
    public string AppVersion { get; }
    /// <summary>"usb", "usb-wsl" or "wifi".</summary>
    public string RouteKind { get; }
    /// <summary>phone host clock minus PC clock (µs), from the Pong with the smallest rtt in the last 10 s; 0 until the first Pong.</summary>
    public long ClockOffsetUs { get { lock (_clockLock) return _offsetUs; } }
    public long RttUs { get { lock (_clockLock) return _rttUs; } }
    public bool IsClosed => Volatile.Read(ref _closed) != 0;
    /// <summary>Raised once with the reason ("timeout", "closed by phone", "disposed", "phone error: busy", ...).</summary>
    public event Action<string>? Closed;

    PhoneSession(Stream stream, SessionCrypto crypto, HelloPhone hello, string routeKind)
    {
        _stream = stream; _crypto = crypto; _writer = new(stream, crypto);
        PhoneId = hello.PhoneId; PhoneName = hello.PhoneName; Model = hello.Model; AppVersion = hello.AppVersion;
        RouteKind = routeKind;
    }

    /// <summary>
    /// Runs the handshake (and pairing if needed) on <paramref name="stream"/>, which the session then owns
    /// (disposed on failure). <paramref name="confirmPairing"/> gets (phone name, 6-digit code) and returns the user's answer.
    /// </summary>
    public static async Task<PhoneSession> ConnectAsync(Stream stream, IPairingStore store,
        Func<string, string, CancellationToken, Task<bool>> confirmPairing, string routeKind, CancellationToken ct,
        string? expectedPhoneId = null)
    {
        try { return await Handshake(stream, store, confirmPairing, routeKind, ct, expectedPhoneId); }
        catch { await stream.DisposeAsync(); throw; }
    }

    static async Task<PhoneSession> Handshake(Stream stream, IPairingStore store,
        Func<string, string, CancellationToken, Task<bool>> confirmPairing, string routeKind, CancellationToken ct,
        string? expectedPhoneId)
    {
        var counted = new CountingReadStream(stream);
        var reader = new FrameReader(counted);
        var pc = store.PcIdentity;
        var nonceC = RandomNumberGenerator.GetBytes(16);

        HelloPhone hello;
        using (var hs = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            hs.CancelAfter(HandshakeTimeout);
            try
            {
                await WritePlain(stream, MsgType.HelloPc,
                    Json.Bytes(new HelloPc(1, pc.Id, store.PcName, Convert.ToBase64String(nonceC), Convert.ToBase64String(pc.PublicX963))), hs.Token);
                hello = await ReadHelloPhone(reader, hs.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TransportException("handshake timed out"); }
        }
        var phonePub = Convert.FromBase64String(hello.Pub);
        if (expectedPhoneId is not null && Identity.DeviceId(phonePub) == hello.PhoneId && hello.PhoneId != expectedPhoneId)
            throw new PhoneMismatchException(expectedPhoneId, hello.PhoneId); // before Begin: nothing is paired or stored
        var nonceP = Convert.FromBase64String(hello.Nonce);
        if (nonceP.Length != 16) throw new ProtocolException("bad phone nonce");
        if (Identity.DeviceId(phonePub) != hello.PhoneId)
        {
            await TrySendError(stream, "identity", "phoneId does not match pub");
            throw new ProtocolException("phone id does not match its public key");
        }

        byte[]? pairKey = null;
        bool known = hello.Paired && store.TryGet(hello.PhoneId, out pairKey);
        if (!known) store.Forget(hello.PhoneId); // a stale key must not outlive a new pairing attempt
        await WritePlain(stream, MsgType.Begin, Json.Bytes(new Begin(known ? Begin.Resume : Begin.Pair)), ct);
        if (!known) pairKey = await Pair(stream, reader, store, hello, phonePub, confirmPairing, ct);

        var crypto = new SessionCrypto(pairKey!, nonceC, nonceP, isPc: true);
        var session = new PhoneSession(stream, crypto, hello, routeKind) { _counted = counted };
        try
        {
            using var st = CancellationTokenSource.CreateLinkedTokenSource(ct);
            st.CancelAfter(HandshakeTimeout);
            try { await session.Start(reader, known, store, st.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TransportException("phone did not answer after pairing"); }
        }
        catch { crypto.Dispose(); throw; }
        return session;
    }

    static async Task<HelloPhone> ReadHelloPhone(FrameReader reader, CancellationToken ct)
    {
        var (type, payload) = Frame.DecodePlain(await reader.ReadFrameAsync(ct));
        if (type == MsgType.Error)
        {
            var err = Json.Parse<ErrorMsg>(payload);
            throw err.Code == "busy" ? new PhoneBusyException() : new TransportException($"phone error: {err.Code} {err.Text}");
        }
        if (type != MsgType.HelloPhone) throw new ProtocolException($"expected HelloPhone, got {type}");
        var hello = Json.Parse<HelloPhone>(payload);
        if (hello.V != 1) throw new ProtocolException($"unsupported protocol version {hello.V}");
        return hello;
    }

    static async Task<byte[]> Pair(Stream stream, FrameReader reader, IPairingStore store, HelloPhone hello, byte[] phonePub,
        Func<string, string, CancellationToken, Task<bool>> confirmPairing, CancellationToken ct)
    {
        var pc = store.PcIdentity;
        var code = Pairing.Code(phonePub, pc.PublicX963);
        var z = pc.Agree(phonePub);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(PairingTimeout);
        var phoneAnswer = ReadPairAnswer(reader, timeout.Token);

        bool ok;
        try { ok = await confirmPairing(hello.PhoneName, code, timeout.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { ok = false; }

        await WritePlain(stream, MsgType.PairConfirm, Json.Bytes(new PairConfirm(ok)), ct);
        if (!ok)
        {
            await TrySendError(stream, "pair_rejected", "rejected on the PC");
            throw new PairingRejectedException("pairing rejected on the PC");
        }

        bool phoneOk;
        try { phoneOk = await phoneAnswer; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await TrySendError(stream, "pair_rejected", "no answer in 60 s");
            throw new PairingRejectedException("phone did not answer the pairing code in 60 s");
        }
        if (!phoneOk) throw new PairingRejectedException("pairing rejected on the phone");

        var key = Pairing.PairKey(z, phonePub, pc.PublicX963);
        store.Save(hello.PhoneId, hello.PhoneName, key);
        return key;
    }

    static async Task<bool> ReadPairAnswer(FrameReader reader, CancellationToken ct)
    {
        var (type, payload) = Frame.DecodePlain(await reader.ReadFrameAsync(ct));
        if (type == MsgType.PairConfirm) return Json.Parse<PairConfirm>(payload).Ok;
        if (type == MsgType.Error)
        {
            var err = Json.Parse<ErrorMsg>(payload);
            if (err.Code == "pair_rejected") return false;
            if (err.Code == "busy") throw new PhoneBusyException();
            throw new TransportException($"phone error: {err.Code} {err.Text}");
        }
        throw new ProtocolException($"expected PairConfirm, got {type}");
    }

    static Identity? _probeIdentity;

    /// <summary>
    /// Learns which phone is behind <paramref name="stream"/>: sends HelloPc, reads HelloPhone, then closes without Begin.
    /// Null when the phone is busy or does not answer in time.
    /// </summary>
    public static async Task<string?> ProbePhoneIdAsync(Stream stream, CancellationToken ct) => (await ProbeAsync(stream, ct))?.Id;

    /// <summary>Like <see cref="ProbePhoneIdAsync"/> but also returns the name the phone calls itself.</summary>
    public static async Task<PhoneProbe?> ProbeAsync(Stream stream, CancellationToken ct)
    {
        await using var _ = stream;
        var pc = _probeIdentity ??= Identity.Create();
        using var hs = CancellationTokenSource.CreateLinkedTokenSource(ct);
        hs.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            await WritePlain(stream, MsgType.HelloPc, Json.Bytes(new HelloPc(1, pc.Id, "probe", Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)),
                Convert.ToBase64String(pc.PublicX963))), hs.Token);
            var hello = await ReadHelloPhone(new FrameReader(stream), hs.Token);
            return Identity.DeviceId(Convert.FromBase64String(hello.Pub)) == hello.PhoneId ? new PhoneProbe(hello.PhoneId, hello.PhoneName) : null;
        }
        catch (Exception e) when (e is TransportException or ProtocolException or IOException or OperationCanceledException or FormatException) { return null; }
    }

    async Task Start(FrameReader reader, bool known, IPairingStore store, CancellationToken ct)
    {
        _lastRxUs = PcClock.NowUs;
        // PC's first encrypted frame is a Ping, the phone's first is a State (§4).
        await SendPing(ct);
        byte[] body;
        try { body = await reader.ReadFrameAsync(ct); }
        catch (Exception e) when (e is ProtocolException or IOException)
        {
            // EOF or IO error: the phone went away. That says nothing about the key, so it stays.
            throw new TransportException($"phone closed before its first frame: {e.Message}");
        }
        (MsgType Type, byte[] Payload) first;
        try { first = _crypto.Open(body); }
        catch (ProtocolException) when (known)
        {
            store.Forget(PhoneId); // authentication failure: the keys really differ
            throw new PairingInvalidException();
        }
        if (first.Type != MsgType.State) throw new ProtocolException($"first frame was {first.Type}, expected State");
        _inbox.Writer.TryWrite(first);
        _lastRxUs = PcClock.NowUs;
        _readTask = Task.Run(() => ReadLoop(reader));
        _timerTask = Task.Run(TimerLoop);
    }

    async Task ReadLoop(FrameReader reader)
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                long before = _counted.BytesRead;
                byte[] body;
                try { body = await reader.ReadFrameAsync(_cts.Token); }
                catch (ProtocolException) when (_counted.BytesRead == before) { Close("closed by phone"); return; } // EOF between frames
                var (type, payload) = _crypto.Open(body);
                Volatile.Write(ref _lastRxUs, PcClock.NowUs);
                switch (type)
                {
                    case MsgType.Pong: OnPong(Json.Parse<Pong>(payload)); break;
                    case MsgType.Error:
                        var err = Json.Parse<ErrorMsg>(payload);
                        Close($"phone error: {err.Code}");
                        return;
                    default: _inbox.Writer.TryWrite((type, payload)); break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (ProtocolException e) { Close($"protocol error: {e.Message}"); }
        catch (IOException) { Close("closed by phone"); }
        catch (ObjectDisposedException) { Close("closed"); }
    }

    async Task TimerLoop()
    {
        long nextPing = PcClock.NowUs + (long)PingInterval.TotalMicroseconds;
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await Task.Delay(100, _cts.Token);
                var now = PcClock.NowUs;
                if (now - Volatile.Read(ref _lastRxUs) > SilenceTimeout.TotalMicroseconds) { Close("timeout"); return; }
                if (now >= nextPing)
                {
                    nextPing = now + (long)PingInterval.TotalMicroseconds;
                    await SendPing(_cts.Token);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { Close("closed by phone"); }
        catch (ObjectDisposedException) { }
    }

    Task SendPing(CancellationToken ct) => _writer.SendAsync(MsgType.Ping, Json.Bytes(new Ping(PcClock.NowUs)), ct);

    void OnPong(Pong p)
    {
        var now = PcClock.NowUs;
        var rtt = Math.Max(0, now - p.T);
        var offset = p.PhoneT - (p.T + rtt / 2);
        lock (_clockLock)
        {
            _samples.Add((now, rtt, offset));
            _samples.RemoveAll(s => now - s.AtUs > OffsetWindow.TotalMicroseconds);
            var best = _samples.MinBy(s => s.RttUs);
            _offsetUs = best.OffsetUs;
            _rttUs = best.RttUs;
        }
    }

    /// <summary>Everything the phone sends after the handshake except Pong and Error; the first item is the phone's first State.</summary>
    public async IAsyncEnumerable<(MsgType Type, byte[] Payload)> ReadAllAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var item in _inbox.Reader.ReadAllAsync(ct)) yield return item;
    }

    public Task SendAsync(MsgType t, byte[] payload, CancellationToken ct) =>
        IsClosed ? Task.FromException(new TransportException("session closed")) : _writer.SendAsync(t, payload, ct);

    /// <summary>Sends a Control command (§8): <c>new { cmd = "demand", on = true }</c>.</summary>
    public Task SendControlAsync(object command, CancellationToken ct) => SendAsync(MsgType.Control, Json.Bytes(command), ct);

    void Close(string reason)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _inbox.Writer.TryComplete();
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        try { _stream.Dispose(); } catch { }
        Closed?.Invoke(reason);
    }

    public async ValueTask DisposeAsync()
    {
        Close("disposed");
        try { await Task.WhenAll(_readTask, _timerTask).WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        _crypto.Dispose();
        _cts.Dispose();
    }

    // ---- plaintext helpers ----

    static async Task WritePlain(Stream s, MsgType t, byte[] payload, CancellationToken ct)
    {
        await s.WriteAsync(Frame.EncodePlain(t, payload), ct);
        await s.FlushAsync(ct);
    }

    static async Task TrySendError(Stream s, string code, string text)
    {
        try
        {
            using var c = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await WritePlain(s, MsgType.Error, Json.Bytes(new ErrorMsg(code, text)), c.Token);
        }
        catch { }
    }
}

/// <summary>Counts bytes read, so a closed connection between frames can be told from a cut-off frame.</summary>
internal sealed class CountingReadStream(Stream inner) : Stream
{
    long _bytes;
    public long BytesRead => Interlocked.Read(ref _bytes);
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] b, int o, int c) { int n = inner.Read(b, o, c); Interlocked.Add(ref _bytes, n); return n; }
    public override async ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default)
    {
        int n = await inner.ReadAsync(b, ct);
        Interlocked.Add(ref _bytes, n);
        return n;
    }
    public override long Seek(long o, SeekOrigin so) => throw new NotSupportedException();
    public override void SetLength(long v) => throw new NotSupportedException();
    public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
}
