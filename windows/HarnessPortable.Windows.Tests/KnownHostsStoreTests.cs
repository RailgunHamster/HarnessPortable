using HarnessPortable.Windows.Models;
using HarnessPortable.Windows.Services;

namespace HarnessPortable.Windows.Tests;

public sealed class KnownHostsStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hp-tests", Guid.NewGuid().ToString());
    private readonly KnownHostsStore _store;

    public KnownHostsStoreTests()
    {
        Directory.CreateDirectory(_dir);
        _store = new KnownHostsStore(Path.Combine(_dir, "known_hosts.json"));
    }

    [Fact]
    public void FirstKey_IsTrustedAndRemembered()
    {
        var key = new byte[] { 1, 2, 3, 4 };

        var first = _store.Check("host", 22, "ssh-ed25519", key);
        var second = _store.Check("host", 22, "ssh-ed25519", key);

        Assert.Equal(HostKeyDecision.TrustedNew, first);
        Assert.Equal(HostKeyDecision.TrustedMatch, second);
    }

    [Fact]
    public void ChangedKey_IsRejected()
    {
        var firstKey = new byte[] { 1, 2, 3, 4 };
        var changedKey = new byte[] { 9, 9, 9, 9 };

        _store.Check("host", 22, "ssh-ed25519", firstKey);
        var result = _store.Check("host", 22, "ssh-ed25519", changedKey);

        Assert.Equal(HostKeyDecision.Changed, result);
    }

    [Fact]
    public void KeyTypeChange_IsRejected()
    {
        var key = new byte[] { 1, 2, 3, 4 };

        _store.Check("host", 22, "ssh-ed25519", key);
        var result = _store.Check("host", 22, "ssh-rsa", key);

        Assert.Equal(HostKeyDecision.Changed, result);
    }

    [Fact]
    public void DifferentPorts_AreIndependent()
    {
        var key = new byte[] { 1, 2, 3 };

        var first = _store.Check("host", 22, "ssh-ed25519", key);
        var second = _store.Check("host", 2222, "ssh-ed25519", key);

        Assert.Equal(HostKeyDecision.TrustedNew, first);
        Assert.Equal(HostKeyDecision.TrustedNew, second);
    }

    [Fact]
    public void Fingerprint_MatchesOpenSshSha256Format()
    {
        var key = new byte[] { 1, 2, 3, 4 };
        Assert.Equal("SHA256:n2SnR+G5fxMfq7a0Rylsm28CAeefs8U1bmx36JtqgGo", KnownHostsStore.Fingerprint(key));
        Assert.Equal("SHA256:n2SnR+G5fxMfq7a0Rylsm28CAeefs8U1bmx36JtqgGo", KnownHostsStore.FingerprintFromBase64("AQIDBA=="));
        Assert.Null(KnownHostsStore.FingerprintFromBase64("not-base64!!!"));
    }

    [Fact]
    public void Verify_ChangedKeyAndType_ReturnMismatchDetails()
    {
        var firstKey = new byte[] { 1, 2, 3, 4 };
        var changedKey = new byte[] { 9, 9, 9, 9 };

        Assert.Equal(HostKeyDecision.TrustedNew, _store.Verify("nuc.ts.net", 4322, "ssh-ed25519", firstKey).Decision);
        var changed = _store.Verify("nuc.ts.net", 4322, "ssh-rsa", changedKey);

        Assert.Equal(HostKeyDecision.Changed, changed.Decision);
        var mismatch = Assert.IsType<HostKeyMismatch>(changed.Mismatch);
        Assert.Equal("nuc.ts.net", mismatch.Host);
        Assert.Equal(4322, mismatch.Port);
        Assert.Equal("ssh-ed25519", mismatch.ExpectedType);
        Assert.Equal(KnownHostsStore.Fingerprint(firstKey), mismatch.ExpectedFingerprint);
        Assert.Equal("ssh-rsa", mismatch.PresentedType);
        Assert.Equal(KnownHostsStore.Fingerprint(changedKey), mismatch.PresentedFingerprint);
    }

    [Fact]
    public void RemoveIfUnused_RemovesOnlyWhenNoRemainingProfileUsesHostAndPort()
    {
        var key = new byte[] { 1, 2, 3, 4 };
        var replacement = new byte[] { 5, 6, 7, 8 };
        _store.Check("nuc.ts.net", 4322, "ssh-ed25519", key);
        _store.Check("nuc.ts.net", 22, "ssh-ed25519", key);

        var sharedOther = new TunnelProfile { Id = "other", SshHost = "NUC.TS.NET", SshPort = 4322 };
        Assert.False(_store.RemoveIfUnused("nuc.ts.net", 4322, [sharedOther]));
        Assert.Equal(HostKeyDecision.Changed, _store.Check("nuc.ts.net", 4322, "ssh-ed25519", replacement));

        var differentPort = new TunnelProfile { Id = "p22", SshHost = "nuc.ts.net", SshPort = 22 };
        Assert.True(_store.RemoveIfUnused("nuc.ts.net", 4322, [differentPort]));
        Assert.Equal(HostKeyDecision.TrustedNew, _store.Check("nuc.ts.net", 4322, "ssh-ed25519", replacement));
        Assert.Equal(HostKeyDecision.TrustedMatch, _store.Check("nuc.ts.net", 22, "ssh-ed25519", key));
    }

    [Fact]
    public void RemoveIfUnused_DoesNotThrowWhenStoreIsCorrupt()
    {
        var path = Path.Combine(_dir, "corrupt.json");
        File.WriteAllText(path, "{truncated");
        var store = new KnownHostsStore(path);

        Assert.False(store.RemoveIfUnused("nuc.ts.net", 4322, []));
        Assert.Throws<InvalidDataException>(() => store.Verify("nuc.ts.net", 4322, "ssh-ed25519", [1]));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch
        {
            // Ignore cleanup failures.
        }
    }
}
