using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using IPhoneCam.Protocol;

namespace IPhoneCam.Transport.Tests;

public class SessionTests
{
    static async Task<Stream> Dial(FakePhone p)
    {
        var c = new TcpClient { NoDelay = true };
        await c.ConnectAsync(p.EndPoint);
        return c.GetStream();
    }

    static Task<PhoneSession> Connect(FakePhone p, IPairingStore store, Func<string, string, CancellationToken, Task<bool>>? confirm = null) =>
        Dial(p).ContinueWith(t => PhoneSession.ConnectAsync(t.Result, store,
            confirm ?? ((_, _, _) => Task.FromResult(true)), "wifi", CancellationToken.None)).Unwrap();

    internal static async Task Eventually(Func<bool> cond, int ms = 4000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (!cond()) { if (DateTime.UtcNow > until) throw new TimeoutException("condition not met"); await Task.Delay(20); }
    }

    static Task<string> ClosedReason(PhoneSession s)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        s.Closed += r => tcs.TrySetResult(r);
        return tcs.Task;
    }

    [Fact]
    public async Task First_connection_pairs_after_both_confirm_and_persists_key()
    {
        await using var phone = new FakePhone(name: "Sai's iPhone");
        var store = new MemoryPairingStore();
        string? seenName = null, seenCode = null; int prompts = 0;
        await using var s = await Connect(phone, store, (n, c, _) => { prompts++; seenName = n; seenCode = c; return Task.FromResult(true); });

        Assert.Equal(1, prompts);
        Assert.Equal("Sai's iPhone", seenName);
        Assert.Matches(@"^\d{6}$", seenCode!);
        Assert.Equal(phone.LastCode, seenCode);
        Assert.Equal(phone.PhoneId, s.PhoneId);
        Assert.Equal("Sai's iPhone", s.PhoneName);
        Assert.Equal("wifi", s.RouteKind);
        Assert.True(store.TryGet(phone.PhoneId, out var key));
        Assert.Equal(32, key.Length);
        Assert.True(phone.HasPairKey(store.PcIdentity.Id));
        Assert.Equal(1, phone.PairingsCompleted);
        Assert.Single(store.List());
    }

    [Fact]
    public async Task Second_connection_uses_stored_key_without_prompt()
    {
        await using var phone = new FakePhone();
        var store = new MemoryPairingStore();
        await using (await Connect(phone, store)) { }
        await Eventually(() => !phone.IsConnected);

        await using var s = await Connect(phone, store, (_, _, _) => throw new Xunit.Sdk.XunitException("must not prompt"));
        Assert.Equal(1, phone.PairingsCompleted);
        Assert.Equal(2, phone.SessionsStarted);
        var first = await s.ReadAllAsync(CancellationToken.None).FirstAsync();
        Assert.Equal(MsgType.State, first.Type);
    }

    [Fact]
    public async Task User_rejecting_code_closes_with_pair_rejected()
    {
        await using var phone = new FakePhone();
        var store = new MemoryPairingStore();
        await Assert.ThrowsAsync<PairingRejectedException>(() => Connect(phone, store, (_, _, _) => Task.FromResult(false)));
        await Eventually(() => phone.ErrorsFromPc.Contains("pair_rejected"));
        Assert.False(store.TryGet(phone.PhoneId, out _));
        Assert.False(phone.HasPairKey(store.PcIdentity.Id));
    }

    [Fact]
    public async Task Phone_rejecting_code_throws_pair_rejected_and_stores_nothing()
    {
        await using var phone = new FakePhone { AutoConfirm = false };
        var store = new MemoryPairingStore();
        await Assert.ThrowsAsync<PairingRejectedException>(() => Connect(phone, store));
        Assert.False(store.TryGet(phone.PhoneId, out _));
    }

    [Fact]
    public async Task Wrong_stored_key_fails_closed_deletes_key_and_next_connection_pairs_again()
    {
        await using var phone = new FakePhone();
        var store = new MemoryPairingStore();
        await using (await Connect(phone, store)) { }
        await Eventually(() => !phone.IsConnected);

        phone.SetPairKey(store.PcIdentity.Id, RandomNumberGenerator.GetBytes(32)); // phone now holds a different key
        await Assert.ThrowsAsync<PairingInvalidException>(() => Connect(phone, store));
        Assert.False(store.TryGet(phone.PhoneId, out _));
        await Eventually(() => !phone.IsConnected);

        int prompts = 0;
        await using var s = await Connect(phone, store, (_, _, _) => { prompts++; return Task.FromResult(true); });
        Assert.Equal(1, prompts);
        Assert.True(store.TryGet(phone.PhoneId, out _));
    }

    [Fact]
    public async Task Busy_phone_throws_PhoneBusyException()
    {
        await using var phone = new FakePhone { ForceBusy = true };
        await Assert.ThrowsAsync<PhoneBusyException>(() => Connect(phone, new MemoryPairingStore()));
    }

    [Fact]
    public async Task Second_pc_while_a_session_is_active_gets_busy()
    {
        await using var phone = new FakePhone();
        await using var first = await Connect(phone, new MemoryPairingStore());
        await Assert.ThrowsAsync<PhoneBusyException>(() => Connect(phone, new MemoryPairingStore()));
        Assert.False(first.IsClosed);
    }

    [Fact]
    public async Task Silence_for_3s_closes_session_with_reason_timeout()
    {
        await using var phone = new FakePhone();
        await using var s = await Connect(phone, new MemoryPairingStore());
        var closed = ClosedReason(s);
        phone.Silent = true;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal("timeout", await closed.WaitAsync(TimeSpan.FromSeconds(7)));
        Assert.InRange(sw.Elapsed.TotalSeconds, 2.0, 5.0);
        Assert.True(s.IsClosed);
        await Assert.ThrowsAsync<TransportException>(() => s.SendControlAsync(new { cmd = "keyframe" }, CancellationToken.None));
    }

    [Fact]
    public async Task Phone_dropping_the_connection_closes_session()
    {
        await using var phone = new FakePhone();
        await using var s = await Connect(phone, new MemoryPairingStore());
        var closed = ClosedReason(s);
        phone.DropConnection();
        Assert.Equal("closed by phone", await closed.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Frames_arrive_in_order_with_payloads_intact()
    {
        await using var phone = new FakePhone();
        await using var s = await Connect(phone, new MemoryPairingStore());

        var rnd = new Random(7);
        var sent = new List<(MsgType, byte[])>();
        for (int i = 0; i < 300; i++)
        {
            if (i % 3 == 2)
            {
                var pcm = new byte[960]; rnd.NextBytes(pcm);
                await phone.SendAudioAsync(i * 10_000, 1, pcm);
                sent.Add((MsgType.Audio, AudioPayload.Build(i * 10_000, 1, pcm)));
            }
            else
            {
                var au = new byte[rnd.Next(10, 70_000)]; rnd.NextBytes(au);
                await phone.SendVideoAsync(i * 16_667L, i % 30 == 0, true, au);
                sent.Add((MsgType.Video, VideoPayload.Build(i * 16_667L, i % 30 == 0, true, au)));
            }
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var got = new List<(MsgType Type, byte[] Payload)>();
        await foreach (var item in s.ReadAllAsync(cts.Token))
        {
            if (item.Type == MsgType.State) continue;
            got.Add(item);
            if (got.Count == sent.Count) break;
        }
        Assert.Equal(sent.Count, got.Count);
        for (int i = 0; i < sent.Count; i++)
        {
            Assert.Equal(sent[i].Item1, got[i].Type);
            Assert.True(sent[i].Item2.AsSpan().SequenceEqual(got[i].Payload), $"frame {i} differs");
        }
    }

    [Fact]
    public async Task Ping_pong_produces_clock_offset_and_rtt()
    {
        await using var phone = new FakePhone { ClockSkewUs = 7_000_000 };
        await using var s = await Connect(phone, new MemoryPairingStore());
        await Eventually(() => s.RttUs > 0, 3500);
        Assert.InRange(s.RttUs, 1, 200_000);
        Assert.InRange(Math.Abs(s.ClockOffsetUs - 7_000_000), 0, 50_000);
    }

    [Fact]
    public async Task Control_commands_reach_the_phone_as_json()
    {
        await using var phone = new FakePhone();
        await using var s = await Connect(phone, new MemoryPairingStore());
        await s.SendControlAsync(new { cmd = "format", w = 1920, h = 1080, fps = 60 }, CancellationToken.None);
        await s.SendControlAsync(new { cmd = "demand", on = true }, CancellationToken.None);
        await Eventually(() => phone.Demand);
        var cmds = phone.Commands.ToArray();
        Assert.Equal("format", cmds[0].GetProperty("cmd").GetString());
        Assert.Equal(60, cmds[0].GetProperty("fps").GetInt32());
        Assert.Equal("demand", cmds[1].GetProperty("cmd").GetString());
    }

    [Fact]
    public async Task Concurrent_sends_keep_counters_in_step()
    {
        await using var phone = new FakePhone();
        await using var s = await Connect(phone, new MemoryPairingStore());
        await Task.WhenAll(Enumerable.Range(0, 200).Select(i =>
            Task.Run(() => s.SendControlAsync(new { cmd = "zoom", factor = i }, CancellationToken.None))));
        await Eventually(() => phone.Commands.Count == 200);
        Assert.False(s.IsClosed);
        Assert.False(phone.SawUnopenableFrame);
    }

    [Fact]
    public async Task Pc_lost_its_key_but_phone_still_has_one_pairs_again_and_both_end_with_same_new_key()
    {
        await using var phone = new FakePhone();
        var store = new MemoryPairingStore();
        await using (await Connect(phone, store)) { }
        await Eventually(() => !phone.IsConnected);
        Assert.True(store.TryGet(phone.PhoneId, out var oldKey));

        var fresh = new MemoryPairingStore(identity: store.PcIdentity); // same PC identity, key lost
        int prompts = 0;
        await using var s = await Connect(phone, fresh, (_, _, _) => { prompts++; return Task.FromResult(true); });
        Assert.Equal(1, prompts);
        Assert.Equal(2, phone.PairingsCompleted);
        Assert.True(fresh.TryGet(phone.PhoneId, out var newKey));
        Assert.Equal(MsgType.State, (await s.ReadAllAsync(CancellationToken.None).FirstAsync()).Type);
        // the phone really holds the new key: a following resume works without a prompt
        await s.DisposeAsync();
        await Eventually(() => !phone.IsConnected);
        await using var again = await Connect(phone, fresh, (_, _, _) => throw new Xunit.Sdk.XunitException("must not prompt"));
        Assert.False(again.IsClosed);
    }

    [Fact]
    public async Task Stale_key_is_deleted_when_phone_says_it_is_not_paired()
    {
        await using var phone = new FakePhone();
        var store = new MemoryPairingStore();
        store.Save(phone.PhoneId, "old", RandomNumberGenerator.GetBytes(32));
        int prompts = 0;
        await using var s = await Connect(phone, store, (_, _, _) => { prompts++; return Task.FromResult(true); });
        Assert.Equal(1, prompts);
        Assert.True(store.TryGet(phone.PhoneId, out var k));
        Assert.True(phone.HasPairKey(store.PcIdentity.Id));
    }

    [Fact]
    public async Task Resume_when_the_phone_has_no_key_gets_identity_error()
    {
        await using var phone = new FakePhone();
        var pc = Identity.Create();
        using var c = new TcpClient();
        await c.ConnectAsync(phone.EndPoint);
        var net = c.GetStream();
        var hello = new HelloPc(1, pc.Id, "raw", Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)), Convert.ToBase64String(pc.PublicX963));
        await net.WriteAsync(Frame.EncodePlain(MsgType.HelloPc, Json.Bytes(hello)));
        var reader = new FrameReader(net);
        var (t, p) = Frame.DecodePlain(await reader.ReadFrameAsync(CancellationToken.None));
        Assert.Equal(MsgType.HelloPhone, t);
        Assert.False(Json.Parse<HelloPhone>(p).Paired);
        await net.WriteAsync(Frame.EncodePlain(MsgType.Begin, Json.Bytes(new Begin(Begin.Resume))));
        (t, p) = Frame.DecodePlain(await reader.ReadFrameAsync(CancellationToken.None));
        Assert.Equal(MsgType.Error, t);
        Assert.Equal("identity", Json.Parse<ErrorMsg>(p).Code);
    }

    [Fact]
    public async Task Phone_closing_before_first_frame_keeps_the_stored_key()
    {
        await using var phone = new FakePhone();
        var store = new MemoryPairingStore();
        await using (await Connect(phone, store)) { }
        await Eventually(() => !phone.IsConnected);

        phone.DropBeforeFirstFrame = true;
        var ex = await Assert.ThrowsAnyAsync<TransportException>(() => Connect(phone, store));
        Assert.IsNotType<PairingInvalidException>(ex);
        Assert.True(store.TryGet(phone.PhoneId, out _));
    }
}
