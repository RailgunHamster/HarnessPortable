using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace HarnessPortable.Windows.Services;

/// <summary>
/// Auto-login for **direct** tabs pointing at a `dsh web` that runs on this
/// very Windows machine under NSSM or an interactive session writing a stdout
/// log file. The tunnel modes reach the log over SSH, which does not exist for
/// a direct URL — in "nssm" mode a discovery script finds the NSSM-hosted dsh
/// service, reads its stdout log, and verifies the newest printed URL against
/// the live server (expecting the 303 token-redirect); in "log" mode the newest
/// printed URL is read directly from the configured (or default) log file and
/// verified for the same 303 response. The verified token query is then grafted
/// onto the direct destination, whose host/path stay untouched. Any failure
/// returns null and the caller opens the plain URL, where the 401 paste overlay
/// takes over — the same fallback chain as every other auth mode.
/// </summary>
public static partial class LocalNssmAuth
{
    public const string ModeNone = "none";
    public const string ModeNssm = "nssm";
    public const string ModeLog = "log";
    public const string DefaultLogPathTemplate = @"%USERPROFILE%\.dsh\logs\service.log";

    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan VerifyTimeout = TimeSpan.FromSeconds(3);

    [GeneratedRegex(@"dsh web:\s*(https?://\S+)")]
    private static partial Regex DshWebUrlPattern();

    public static string DefaultLogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".dsh",
        "logs",
        "service.log");

    /// <summary>
    /// Compacts a path under the current user's profile folder into the
    /// portable <c>%USERPROFILE%\...</c> form for display and persistence.
    /// Blank input returns <see cref="DefaultLogPathTemplate"/>.
    /// </summary>
    public static string CompactLogPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return DefaultLogPathTemplate;
        }

        var trimmed = path.Trim();
        if (trimmed.StartsWith('~') || trimmed.Contains('%'))
        {
            return trimmed;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            .TrimEnd('\\', '/');
        if (home.Length == 0)
        {
            return trimmed;
        }

        var normalized = trimmed.Replace('/', '\\');
        var normalizedHome = home.Replace('/', '\\');
        if (string.Equals(normalized, normalizedHome, StringComparison.OrdinalIgnoreCase))
        {
            return "%USERPROFILE%";
        }

        if (normalized.StartsWith(normalizedHome + "\\", StringComparison.OrdinalIgnoreCase))
        {
            return "%USERPROFILE%\\" + normalized[(normalizedHome.Length + 1)..];
        }

        return trimmed;
    }

    /// <summary>
    /// Resolves a configured log path (expanding leading <c>~</c> and
    /// environment variables), falling back to <see cref="DefaultLogPath"/>
    /// when blank.
    /// </summary>
    public static string ResolveLogPath(string? configuredPath)
    {
        if (string.IsNullOrWhiteSpace(configuredPath))
        {
            return DefaultLogPath;
        }

        var trimmed = configuredPath.Trim();
        if (trimmed == "~")
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        if (trimmed.StartsWith("~/", StringComparison.Ordinal) ||
            trimmed.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            trimmed = Path.Combine(home, trimmed[2..]);
        }

        return Environment.ExpandEnvironmentVariables(trimmed);
    }

    /// <summary>
    /// Reads <paramref name="logPath"/> with shared read/write access and
    /// extracts the newest <c>dsh web: http(s)://...</c> URL, or null when
    /// absent or unreadable.
    /// </summary>
    public static string? ExtractLatestAuthUrlFromLog(string logPath)
    {
        if (string.IsNullOrWhiteSpace(logPath) || !File.Exists(logPath))
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(
                logPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

            string? latest = null;
            while (reader.ReadLine() is { } line)
            {
                var match = DshWebUrlPattern().Match(line);
                if (match.Success)
                {
                    latest = match.Groups[1].Value;
                }
            }

            return latest;
        }
        catch (Exception ex)
        {
            FlickerLog.Log("webview-auth", "local log read failed (" + ex.GetType().Name + ")");
            return null;
        }
    }

    /// <summary>
    /// Reads the newest printed dsh web URL from <paramref name="logPath"/>
    /// (or <see cref="DefaultLogPath"/> when blank), validates host/port match,
    /// verifies the live server answers 303, and grafts the token onto
    /// <paramref name="destination"/>. Never throws.
    /// </summary>
    public static async Task<string?> TryBuildLogAuthTargetAsync(
        string destination,
        string? logPath,
        CancellationToken token,
        Func<string, CancellationToken, Task<bool>>? verifyAsync = null)
    {
        if (!Uri.TryCreate(destination, UriKind.Absolute, out var target)
            || !LocalServiceIdentity.IsLocalHost(target.Host))
        {
            return null;
        }

        var resolvedPath = ResolveLogPath(logPath);
        var authUrl = ExtractLatestAuthUrlFromLog(resolvedPath);
        if (authUrl is null)
        {
            return null;
        }

        var grafted = GraftToken(destination, authUrl);
        if (grafted is null)
        {
            return null;
        }

        try
        {
            var ok = verifyAsync is not null
                ? await verifyAsync(authUrl, token).ConfigureAwait(false)
                : await VerifyAuthUrlAsync(authUrl, token).ConfigureAwait(false);

            if (!ok)
            {
                FlickerLog.Log("webview-auth", "local log auth rejected or unreachable");
                return null;
            }

            return grafted;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            FlickerLog.Log("webview-auth", "local log verify failed (" + ex.GetType().Name + ")");
            return null;
        }
    }

    private static async Task<bool> VerifyAuthUrlAsync(string authUrl, CancellationToken token)
    {
        using var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
        };
        using var client = new HttpClient(handler)
        {
            Timeout = VerifyTimeout,
        };
        using var response = await client
            .GetAsync(authUrl, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        return response.StatusCode == HttpStatusCode.RedirectMethod;
    }

    /// <summary>
    /// Runs the NSSM discovery script on this machine and, on success, grafts
    /// the verified token query onto <paramref name="destination"/>. Returns
    /// null on any failure/timeout — never throws, token retrieval must not
    /// break the direct tab's navigation.
    /// </summary>
    public static async Task<string?> TryBuildAuthTargetAsync(
        string destination, CancellationToken token)
    {
        string? authUrl;

        if (!Uri.TryCreate(destination, UriKind.Absolute, out var target)
            || !LocalServiceIdentity.IsLocalHost(target.Host)) return null;

        try
        {
            authUrl = await RunDiscoveryScriptAsync(token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            FlickerLog.Log("webview-auth", "local nssm fetch failed: " + ex.Message);
            return null;
        }

        if (authUrl is null)
        {
            return null;
        }

        return GraftToken(destination, authUrl);
    }

    /// <summary>
    /// PowerShell run locally; identical to the tunnel mode's server-side
    /// script. Exit 0 with the verified URL on stdout, anything else = miss.
    /// </summary>
    private static async Task<string?> RunDiscoveryScriptAsync(CancellationToken token)
    {
        var encoded = Convert.ToBase64String(
            Encoding.Unicode.GetBytes(NssmAuthUrlFetcher.BuildScript()));

        // Full path, not "powershell": the app process is often relaunched by
        // the Velopack updater, whose PATH may differ from an interactive
        // shell's, and a resolved-but-wrong powershell surfaces as a bare
        // exit=1 with no other clue.
        var powershell = Path.Combine(
            Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = powershell,
                Arguments = "-NoProfile -NonInteractive -EncodedCommand " + encoded,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            },
        };

        if (!process.Start())
        {
            FlickerLog.Log("webview-auth", "local nssm fetch: process not started");
            return null;
        }

        using (token.Register(() =>
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Already gone.
            }
        }))
        {
            var outputTask = process.StandardOutput.ReadToEndAsync(token);
            var errorTask = process.StandardError.ReadToEndAsync(token);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeoutCts.CancelAfter(CommandTimeout);

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // Already gone.
                }

                FlickerLog.Log("webview-auth", "local nssm fetch timeout");
                return null;
            }

            if (process.ExitCode != 0)
            {
                // The script's own misses exit 3/4; anything else (typically 1)
                // is a terminating error whose stderr names the culprit —
                // e.g. a stripped PSModulePath breaking Get-CimInstance module
                // autoload in updater-relaunched processes.
                var error = (await errorTask.ConfigureAwait(false))
                    .Replace("\r", "").Replace("\n", " ").Trim();
                if (error.Length > 300)
                {
                    error = error[..300];
                }

                FlickerLog.Log("webview-auth", $"local nssm fetch exit={process.ExitCode}" +
                    (error.Length > 0 ? " stderr=" + error : ""));
                return null;
            }

            var url = NssmAuthUrlFetcher.ExtractUrl(await outputTask.ConfigureAwait(false));

            if (url is null)
            {
                FlickerLog.Log("webview-auth", "local nssm fetch produced no URL");
            }

            return url;
        }
    }

    /// <summary>
    /// Grafts the token query of a verified <paramref name="authUrl"/> onto
    /// <paramref name="destination"/>: the destination's scheme, host, port,
    /// path and any non-token parameters are preserved; a stale token item is
    /// replaced. Returns null when the auth URL carries no token, or when the
    /// two ports disagree — the log then belongs to a different instance and
    /// grafting would navigate this tab into someone else's session.
    /// </summary>
    public static string? GraftToken(string destination, string authUrl)
    {
        if (string.IsNullOrWhiteSpace(destination) || string.IsNullOrWhiteSpace(authUrl))
        {
            return null;
        }

        if (!Uri.TryCreate(authUrl.Trim(), UriKind.Absolute, out var auth) ||
            (auth.Scheme != Uri.UriSchemeHttp && auth.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        var query = auth.Query.TrimStart('?');
        if (query.Length == 0 || !query.Contains("token=", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!Uri.TryCreate(destination.Trim(), UriKind.Absolute, out var dest) ||
            (dest.Scheme != Uri.UriSchemeHttp && dest.Scheme != Uri.UriSchemeHttps) ||
            dest.Port != auth.Port || !LocalServiceIdentity.IsLocalHost(dest.Host)
            || !LocalServiceIdentity.IsLocalHost(auth.Host))
        {
            return null;
        }

        // Keep the destination's own parameters, minus any stale token: the
        // verified query carries the full set dsh printed at startup.
        var kept = dest.Query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(part => !part.StartsWith("token=", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var merged = string.Join("&", kept.Concat([query]));
        var builder = new UriBuilder(dest) { Query = merged };
        return builder.Uri.ToString();
    }
}
