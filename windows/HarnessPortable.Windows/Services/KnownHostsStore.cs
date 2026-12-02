using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using HarnessPortable.Windows.Models;

namespace HarnessPortable.Windows.Services;

public enum HostKeyDecision
{
    /// <summary>No key was on file for this host; the presented key was recorded.</summary>
    TrustedNew,

    /// <summary>The presented key matches the key on file.</summary>
    TrustedMatch,

    /// <summary>The presented key differs from the key on file. The caller must abort.</summary>
    Changed,
}

public sealed record HostKeyMismatch(
    string Host,
    int Port,
    string? ExpectedType,
    string? ExpectedFingerprint,
    string PresentedType,
    string PresentedFingerprint);

public readonly record struct HostKeyCheckResult(HostKeyDecision Decision, HostKeyMismatch? Mismatch = null);

/// <summary>
/// Trust-on-first-use host key store persisted in <c>known_hosts.json</c>.
/// The first connection to a host remembers its raw key; a changed key is
/// reported as <see cref="HostKeyDecision.Changed"/> so the caller can refuse
/// the connection (MITM protection).
/// </summary>
public sealed class KnownHostsStore
{
    private sealed class FileFormat
    {
        public int Version { get; set; } = 1;
        public Dictionary<string, Entry> Hosts { get; set; } = [];
    }

    private sealed class Entry
    {
        public string Type { get; set; } = "";
        public string KeyBase64 { get; set; } = "";
    }

    private readonly string _path;
    private readonly object _lock = new();

    public KnownHostsStore(string? path = null)
    {
        _path = path ?? AppPaths.KnownHostsFile;
    }

    public static string HostKeyId(string host, int port) => $"{host}:{port}";

    public static string Fingerprint(byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return "SHA256:" + Convert.ToBase64String(SHA256.HashData(key)).TrimEnd('=');
    }

    public static string? FingerprintFromBase64(string? keyBase64)
    {
        if (string.IsNullOrWhiteSpace(keyBase64))
        {
            return null;
        }

        try
        {
            return Fingerprint(Convert.FromBase64String(keyBase64.Trim()));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public static string FormatMismatchDetails(HostKeyMismatch mismatch) =>
        $"主机：{mismatch.Host}:{mismatch.Port}\n" +
        $"已记录指纹（{mismatch.ExpectedType ?? "未知"}）：{mismatch.ExpectedFingerprint ?? "无法解析"}\n" +
        $"当前新指纹（{mismatch.PresentedType}）：{mismatch.PresentedFingerprint}";

    public static string FormatResetPrompt(string displayName, string host, int port, HostKeyMismatch? mismatch)
    {
        if (mismatch is not null)
        {
            return "确认清除旧的主机密钥并重新信任当前服务器？\n\n" +
                   FormatMismatchDetails(mismatch) +
                   "\n\n仅在确认服务器已重装或手动更换过 SSH 密钥，且已核对上方新指纹后继续。";
        }

        return $"清除“{displayName}”（{host}:{port}）已保存的 SSH 主机密钥？\n\n" +
               "下次连接时将自动记录服务器当前提供的主机密钥。若有其他连接共用同一主机和端口，也会一同清除。";
    }

    public HostKeyCheckResult Verify(string host, int port, string keyType, byte[] key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        ArgumentNullException.ThrowIfNull(key);

        var id = HostKeyId(host, port);
        var presented = Convert.ToBase64String(key);

        lock (_lock)
        {
            var file = LoadFile();
            if (file.Hosts.TryGetValue(id, out var stored))
            {
                if (!string.Equals(stored.Type, keyType, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(stored.KeyBase64, presented, StringComparison.Ordinal))
                {
                    return new HostKeyCheckResult(
                        HostKeyDecision.Changed,
                        new HostKeyMismatch(
                            host,
                            port,
                            stored.Type,
                            FingerprintFromBase64(stored.KeyBase64),
                            keyType,
                            Fingerprint(key)));
                }

                return new HostKeyCheckResult(HostKeyDecision.TrustedMatch);
            }

            file.Hosts[id] = new Entry { Type = keyType, KeyBase64 = presented };
            SaveFile(file);
            return new HostKeyCheckResult(HostKeyDecision.TrustedNew);
        }
    }

    public HostKeyDecision Check(string host, int port, string keyType, byte[] key) =>
        Verify(host, port, keyType, key).Decision;

    public void Remove(string host, int port)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return;
        }

        lock (_lock)
        {
            var file = LoadFile();
            if (RemoveMatchingEntries(file, host, port))
            {
                SaveFile(file);
            }
        }
    }

    public bool RemoveIfUnused(string host, int port, IEnumerable<TunnelProfile> remainingProfiles)
    {
        ArgumentNullException.ThrowIfNull(remainingProfiles);
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        var normalizedHost = host.Trim();
        if (remainingProfiles.Any(p =>
                string.Equals(p.SshHost.Trim(), normalizedHost, StringComparison.OrdinalIgnoreCase) &&
                p.SshPort == port))
        {
            return false;
        }

        try
        {
            lock (_lock)
            {
                var file = LoadFile();
                if (!RemoveMatchingEntries(file, host, port))
                {
                    return false;
                }

                SaveFile(file);
                return true;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool RemoveMatchingEntries(FileFormat file, string host, int port)
    {
        var rawId = HostKeyId(host, port);
        var trimmedId = HostKeyId(host.Trim(), port);
        var matches = file.Hosts.Keys
            .Where(k =>
                string.Equals(k, rawId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(k, trimmedId, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var removed = false;
        foreach (var key in matches)
        {
            removed |= file.Hosts.Remove(key);
        }

        return removed;
    }

    private FileFormat LoadFile()
    {
        var file = JsonFile.Read(_path, () => new FileFormat());
        if (file.Hosts is null || file.Hosts.Values.Any(entry => entry is null || string.IsNullOrWhiteSpace(entry.Type) || string.IsNullOrWhiteSpace(entry.KeyBase64)))
            throw new InvalidDataException($"主机密钥记录已损坏，拒绝自动信任：{_path}");
        return file;
    }

    private void SaveFile(FileFormat file)
    {
        JsonFile.Write(_path, file);
    }
}
