using System.Security.Cryptography;

namespace IPhoneCam.Transport.Tests;

public class StoreAndReconnectTests
{
    [Fact]
    public void Reconnect_backoff_sequence_is_1_2_5_5()
    {
        Assert.Equal([1.0, 2.0, 5.0, 5.0, 5.0, 5.0], Enumerable.Range(0, 6).Select(i => Reconnect.Delay(i).TotalSeconds));
        Assert.Equal(5.0, Reconnect.Delay(10_000).TotalSeconds);
        Assert.Equal(1.0, Reconnect.Delay(-3).TotalSeconds);
    }

    [Fact]
    public void Dpapi_store_roundtrip_in_a_temp_dir_and_keys_are_not_stored_in_clear()
    {
        var dir = Path.Combine(Path.GetTempPath(), "iphonecam-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var key = RandomNumberGenerator.GetBytes(32);
            var pkcs8Probe = new byte[0];
            string pcId, phoneId = "0123456789abcdef";
            {
                var a = new DpapiPairingStore(dir, "Bobby");
                pcId = a.PcIdentity.Id;
                Assert.Equal("Bobby", a.PcName);
                Assert.False(a.TryGet(phoneId, out _));
                a.Save(phoneId, "Sai's iPhone", key);
            }
            {
                var b = new DpapiPairingStore(dir, "Bobby");
                Assert.Equal(pcId, b.PcIdentity.Id); // identity persisted
                Assert.True(b.TryGet(phoneId, out var got));
                Assert.Equal(key, got);
                var p = Assert.Single(b.List());
                Assert.Equal(("Sai's iPhone", phoneId), (p.PhoneName, p.PhoneId));
                Assert.True((DateTimeOffset.UtcNow - p.PairedAt).Duration() < TimeSpan.FromMinutes(1));

                foreach (var f in Directory.GetFiles(dir))
                {
                    var bytes = File.ReadAllBytes(f);
                    Assert.DoesNotContain(Convert.ToBase64String(key), System.Text.Encoding.ASCII.GetString(bytes));
                    Assert.False(bytes.AsSpan().IndexOf(key) >= 0, $"{f} contains the raw key");
                }
                b.Forget(phoneId);
            }
            var c = new DpapiPairingStore(dir);
            Assert.False(c.TryGet(phoneId, out _));
            Assert.Empty(c.List());
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Memory_store_save_replaces_old_key_and_forget_removes()
    {
        var s = new MemoryPairingStore("PC");
        s.Save("p", "n", [1]); s.Save("p", "n2", [2]);
        Assert.True(s.TryGet("p", out var k)); Assert.Equal([2], k);
        Assert.Equal("n2", Assert.Single(s.List()).PhoneName);
        s.Forget("p");
        Assert.False(s.TryGet("p", out _));
    }
}
