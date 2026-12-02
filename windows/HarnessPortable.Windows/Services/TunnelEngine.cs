using System.IO;
using HarnessPortable.Windows.Models;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace HarnessPortable.Windows.Services;

/// <summary>
/// Background engine that maintains an SSH local port forward
/// (the desktop equivalent of `ssh -N -L local:remoteHost:remotePort user@host`).
///
/// Host keys: trust-on-first-use via <see cref="KnownHostsStore"/> — the first
/// connection to a host remembers its key; a changed key is rejected.
/// </summary>
public sealed partial class TunnelEngine
{
    private readonly ProfileStore _profiles;
    private readonly SecureStore _secrets;
    private readonly KnownHostsStore _knownHosts;

    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private TunnelResources? _resources;
    private int _generation;

    private TunnelProfile? _activeProfile;

    /// <summary>First rung of the reconnect escalation (3s → 6s → … → 30s).</summary>
    private static readonly TimeSpan InitialBackoff = TimeSpan.FromSeconds(3);

    /// <summary>Ceiling of the reconnect escalation.</summary>
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long one connect attempt may stay in CONNECTING before it counts as
    /// wedged rather than merely slow. Waiting out a backoff (RETRYING) is
    /// normal and is never touched by the watchdog.
    /// </summary>
    private static readonly TimeSpan StallBudget = TimeSpan.FromSeconds(45);

    // Reconnect bookkeeping, guarded by _gate. Both survive a watchdog restart
    // — a stalled attempt must not reset the escalation — and are cleared only
    // by a Start() the user (or a layout restore) asked for.
    private TimeSpan _backoff = InitialBackoff;
    private bool _connectedOnce;

    public TunnelEngine(ProfileStore profiles, SecureStore secrets, KnownHostsStore knownHosts)
    {
        _profiles = profiles;
        _secrets = secrets;
        _knownHosts = knownHosts;
    }

    public TunnelStateHub State { get; } = new();

    public TunnelProfile? ActiveProfile
    {
        get
        {
            lock (_gate)
            {
                return _activeProfile;
            }
        }
    }

    public void Start(string profileId)
    {
        var profile = _profiles.FindTunnel(profileId);
        if (profile is null)
        {
            State.Set(new TunnelInfo(profileId, Status: TunnelStatus.Failed, Message: "隧道配置不存在"));
            return;
        }

        StartCore(profile, resetBackoff: true);
    }

    /// <summary>
    /// Starts (or restarts) the worker for <paramref name="profile"/>.
    /// <paramref name="resetBackoff"/> is true for a start the user asked for
    /// (connect button, reconnect button, layout restore): the escalation and
    /// the "have we ever been connected" flag both start over. The watchdog
    /// restarts a stalled reconnect attempt with false, so a wedged attempt can
    /// never push the retry loop back to a 3 second cadence.
    /// </summary>
    private void StartCore(TunnelProfile profile, bool resetBackoff)
    {
        CancellationTokenSource cts;
        CancellationTokenSource? previousCts;
        TunnelResources? previousResources;
        int generation;
        lock (_gate)
        {
            if (resetBackoff)
            {
                _backoff = InitialBackoff;
                _connectedOnce = false;
            }

            generation = ++_generation;
            _activeProfile = profile;
            previousCts = _cts;
            previousResources = _resources;
            _resources = null;
            _cts = new CancellationTokenSource();
            cts = _cts;
            // Several restored tabs must share the attempt before its worker runs.
            State.Set(new TunnelInfo(profile.Id, profile.DisplayName, TunnelStatus.Connecting, "正在连接 SSH…"));
        }

        _ = RequestCancellationAsync(previousCts);
        if (previousResources is not null) _ = Task.Run(previousResources.Dispose);
        _ = Task.Run(() => RunAsync(profile, generation, cts.Token));
    }

    public void Stop(bool announce = true)
    {
        DetachCurrentForTeardown(publishStopped: true);
    }

    /// <summary>
    /// Drops the current client/forwarder and tears them down on a background
    /// thread. SSH.NET's <see cref="ForwardedPortLocal.Stop"/> and
    /// <see cref="SshClient.Disconnect"/> can block for a long time — or
    /// forever — when the TCP connection is half-dead (sleep/resume, network
    /// switch, NAT timeout) or while forwarded channels are still open.
    /// Callers reach this from the UI thread (stop buttons, tray exit, window
    /// close), so the teardown must never run there.
    /// </summary>
    private void DetachCurrentForTeardown(bool publishStopped = false)
    {
        CancellationTokenSource? cts;
        TunnelResources? resources;

        lock (_gate)
        {
            _generation++;
            var previous = State.Current;
            var id = _activeProfile?.Id ?? previous.ProfileId;
            var name = _activeProfile?.DisplayName ?? previous.ProfileName;
            _activeProfile = null;
            cts = _cts;
            _cts = null;
            resources = _resources;
            _resources = null;
            // Publish with identity under the generation lock, before a new start.
            if (publishStopped) State.Set(new TunnelInfo(id, name, TunnelStatus.Stopped, "隧道已停止"));
        }

        _ = RequestCancellationAsync(cts);
        if (resources is not null) _ = Task.Run(resources.Dispose);
    }

    private static async Task RequestCancellationAsync(CancellationTokenSource? cts)
    {
        if (cts is null) return;
        try { await cts.CancelAsync().ConfigureAwait(false); }
        catch (Exception ex) { FlickerLog.Log("tunnel-stop", "cancel failed: " + ex.GetType().Name); }
    }

    private static void ConfigureTeardownTimeouts(SshClient? client)
    {
        if (client is null) return;
        // Open pages can keep many forwarded channels alive. Disconnect is an
        // explicit stop, so do not wait serially for remote channel-close ACKs.
        try
        {
            client.ConnectionInfo.ChannelCloseTimeout = TimeSpan.Zero;
            client.ConnectionInfo.Timeout = TimeSpan.FromSeconds(2);
        }
        catch (ObjectDisposedException) { }
    }

    private static void TearDown(SshClient? client, ForwardedPortLocal? forward)
    {
        ConfigureTeardownTimeouts(client);
        try
        {
            forward?.Stop();
        }
        catch
        {
            // Ignore: the session is going away anyway.
        }

        try
        {
            forward?.Dispose();
        }
        catch
        {
            // Ignore.
        }

        try
        {
            client?.Disconnect();
        }
        catch
        {
            // Ignore.
        }

        try
        {
            client?.Dispose();
        }
        catch
        {
            // Ignore.
        }
    }

    private async Task RunAsync(TunnelProfile profile, int generation, CancellationToken token)
    {
        var watchdog = StartWatchdog(profile, generation, token);

        try
        {
            while (generation == Volatile.Read(ref _generation) && !token.IsCancellationRequested)
            {
                var resources = new TunnelResources();
                lock (_gate)
                {
                    if (generation != _generation) return;
                    _resources = resources;
                }
                SshClient? client = null;
                var hostKeyProblem = (string?)null;
                HostKeyMismatch? hostKeyMismatch = null;

                List<PrivateKeyFile> keyFiles = [];
                try
                {
                    var password = _secrets.GetPassword(profile.Id);
                    foreach (var path in SshIdentity.CandidateFiles(profile.IdentityFile))
                    {
                        if (TryLoadPrivateKey(path, password) is { } key)
                        {
                            keyFiles.Add(key);
                        }
                    }

                    if (keyFiles.Count == 0 && string.IsNullOrEmpty(password))
                    {
                        Publish(generation, new TunnelInfo(
                            profile.Id, profile.DisplayName, TunnelStatus.Failed,
                            SshIdentity.MissingCredentialsMessage(profile.IdentityFile)));
                        MarkTerminated(generation);
                        return;
                    }

                    Publish(generation, new TunnelInfo(profile.Id, profile.DisplayName, TunnelStatus.Connecting, "正在连接…"));

                    var resolution = await HostResolver.ResolveAsync(profile.SshHost, token).ConfigureAwait(false);
                    if (resolution is null)
                    {
                        Publish(generation, new TunnelInfo(
                            profile.Id, profile.DisplayName, TunnelStatus.Failed,
                            HostResolver.FailureMessage(profile.SshHost)));
                        MarkTerminated(generation);
                        return;
                    }

                    var viaLabel = resolution.Source switch
                    {
                        "tailscale" => $" · Tailscale {resolution.Ip}",
                        "ip" => "",
                        _ => $" · {resolution.Ip}",
                    };

                    var methods = new List<AuthenticationMethod>();
                    if (keyFiles.Count > 0)
                    {
                        methods.Add(new PrivateKeyAuthenticationMethod(profile.User, [.. keyFiles]));
                    }

                    if (!string.IsNullOrEmpty(password))
                    {
                        var passwordSent = 0;
                        var keyboardInteractive = new KeyboardInteractiveAuthenticationMethod(profile.User);
                        keyboardInteractive.AuthenticationPrompt += (_, e) =>
                        {
                            // One shot: never feed the same wrong password to
                            // another keyboard-interactive round.
                            if (Interlocked.Exchange(ref passwordSent, 1) != 0)
                            {
                                return;
                            }

                            foreach (var prompt in e.Prompts)
                            {
                                prompt.Response = password;
                            }
                        };
                        methods.Add(keyboardInteractive);
                        methods.Add(new PasswordAuthenticationMethod(profile.User, password));
                    }

                    var connectionInfo = new ConnectionInfo(
                        resolution.Ip,
                        profile.SshPort,
                        profile.User,
                        [.. methods]);

                    connectionInfo.Timeout = TimeSpan.FromSeconds(20);

                    client = new SshClient(connectionInfo);
                    var ownedClient = client;
                    resources.OwnClient(() => TearDown(ownedClient, null));
                    client.HostKeyReceived += (_, e) =>
                    {
                        try
                        {
                            var verification = _knownHosts.Verify(profile.SshHost, profile.SshPort, e.HostKeyName, e.HostKey);
                            e.CanTrust = verification.Decision != HostKeyDecision.Changed;
                            if (!e.CanTrust)
                            {
                                hostKeyMismatch = verification.Mismatch;
                                hostKeyProblem = hostKeyMismatch is null
                                    ? "服务器主机密钥已改变，拒绝连接（可能存在中间人攻击）"
                                    : "服务器主机密钥已改变，拒绝连接（可能存在中间人攻击）\n" +
                                      KnownHostsStore.FormatMismatchDetails(hostKeyMismatch);
                            }
                        }
                        catch (Exception ex)
                        {
                            e.CanTrust = false;
                            hostKeyProblem = "无法验证服务器主机密钥，已拒绝连接：" + ex.Message;
                        }
                    };
                    client.KeepAliveInterval = TimeSpan.FromSeconds(15);

                    lock (_gate)
                    {
                        if (generation != _generation)
                        {
                            return;
                        }
                    }

                    await Task.Run(() => client.Connect(), token).ConfigureAwait(false);

                    // Bind the local listener, walking +0..+9 like the Android app.
                    int bound = -1;
                    Exception? lastBindError = null;
                    for (var delta = 0; delta < 10; delta++)
                    {
                        var candidate = profile.LocalPort + delta;
                        if (candidate > 65535)
                        {
                            break;
                        }

                        var candidateForward = new ForwardedPortLocal(
                            "127.0.0.1", (uint)candidate, profile.RemoteHost, (uint)profile.RemotePort);
                        try
                        {
                            client.AddForwardedPort(candidateForward);
                            candidateForward.Start();
                            resources.OwnForward(() =>
                            {
                                ConfigureTeardownTimeouts(ownedClient);
                                TearDown(null, candidateForward);
                            });
                            bound = candidate;
                            break;
                        }
                        catch (Exception ex)
                        {
                            lastBindError = ex;
                            try
                            {
                                client.RemoveForwardedPort(candidateForward);
                            }
                            catch
                            {
                                // It may not have been registered.
                            }

                            try
                            {
                                candidateForward.Dispose();
                            }
                            catch
                            {
                                // Ignore.
                            }
                        }
                    }

                    if (bound < 0)
                    {
                        throw lastBindError ?? new InvalidOperationException("无法绑定本地端口");
                    }

                    lock (_gate)
                    {
                        if (generation != _generation)
                        {
                            return;
                        }
                    }

                    // A session exists: from here on a drop is a transient
                    // network event and may be retried, and the escalation
                    // starts over.
                    if (!MarkConnected(generation)) return;

                    // dsh-web style services gate the browser behind a
                    // launch token printed on the server. In NSSM mode grab
                    // it on every connect (cheap); in manual mode — or when
                    // the fetch misses — use the value stored from the
                    // profile editor. With neither, the session opens the
                    // bare URL, whose 401 page opens the paste overlay.
                    string? authUrl = null;
                    if (profile.AuthMode == TunnelProfile.AuthModeNssm)
                    {
                        authUrl = await NssmAuthUrlFetcher
                            .TryFetchAsync(client, profile.RemotePort, token)
                            .ConfigureAwait(false);
                    }
                    else if (profile.AuthMode == TunnelProfile.AuthModeSystemd)
                    {
                        authUrl = await SystemdAuthUrlFetcher.TryFetchAsync(client, profile, token)
                            .ConfigureAwait(false);
                    }

                    authUrl ??= WebAuthInput.Normalize(
                        _secrets.GetAuthInput(profile.Id), profile.RemoteHost, profile.RemotePort);

                    Publish(generation, new TunnelInfo(
                        profile.Id,
                        profile.DisplayName,
                        TunnelStatus.Connected,
                        $"127.0.0.1:{bound} → {profile.RemoteHost}:{profile.RemotePort}{viaLabel}",
                        bound,
                        authUrl));

                    // Monitor: leave the connected state as soon as the session dies.
                    while (generation == Volatile.Read(ref _generation) && client.IsConnected)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
                    }

                    if (generation != Volatile.Read(ref _generation) || token.IsCancellationRequested)
                    {
                        return;
                    }

                    Publish(generation, new TunnelInfo(
                        profile.Id, profile.DisplayName, TunnelStatus.Retrying, "连接中断，正在重连…"));
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    if (generation != Volatile.Read(ref _generation) || token.IsCancellationRequested)
                    {
                        return;
                    }

                    var message = ex.Message ?? ex.GetType().Name;
                    if (!string.IsNullOrEmpty(hostKeyProblem))
                    {
                        Publish(generation, new TunnelInfo(
                            profile.Id, profile.DisplayName, TunnelStatus.Failed, hostKeyProblem,
                            HostKeyMismatch: hostKeyMismatch));
                        MarkTerminated(generation);
                        return;
                    }

                    if (ex is SshAuthenticationException ||
                        SshIdentity.LooksLikeAuthenticationFailure(message))
                    {
                        Publish(generation, new TunnelInfo(
                            profile.Id, profile.DisplayName, TunnelStatus.Failed, $"认证失败：{message}"));
                        MarkTerminated(generation);
                        return;
                    }

                    // Contract (spec/config-schema.md): the reconnect loop only
                    // covers a network drop *after* a session was established.
                    // An attempt that never connected must fail terminally —
                    // hammering a wrong port, a down host or an address the
                    // server already blocked is what gets this app banned by
                    // sshd / fail2ban / pam_faillock.
                    if (!ConnectedOnce)
                    {
                        Publish(generation, new TunnelInfo(
                            profile.Id, profile.DisplayName, TunnelStatus.Failed, $"连接失败：{message}"));
                        MarkTerminated(generation);
                        return;
                    }

                    Publish(generation, new TunnelInfo(
                        profile.Id, profile.DisplayName, TunnelStatus.Retrying, message));
                }
                finally
                {
                    resources.Dispose();
                    lock (_gate)
                    {
                        if (ReferenceEquals(_resources, resources)) _resources = null;
                    }

                    foreach (var key in keyFiles)
                    {
                        try
                        {
                            key.Dispose();
                        }
                        catch
                        {
                            // Ignore.
                        }
                    }
                }

                // Interruptible backoff before the next attempt. The escalation
                // lives on the engine, so a watchdog restart of a wedged
                // reconnect resumes it instead of dropping back to 3 seconds.
                try
                {
                    await Task.Delay(CurrentBackoff(), token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                GrowBackoff();
            }
        }
        finally
        {
            await watchdog.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Publishes a state update only when this run is still the current
    /// generation. After <see cref="Stop"/> bumps the generation, stale
    /// workers can no longer overwrite the terminal STOPPED state.
    /// </summary>
    private void Publish(int generation, TunnelInfo info)
    {
        lock (_gate)
        {
            if (generation == _generation)
            {
                State.Set(info);
                FlickerLog.Log(
                    "tunnel-publish",
                    "gen=" + generation + " " + info.Status +
                    " port=" + info.LocalPort + " " + (info.Message ?? ""));
            }
        }
    }

    /// <summary>
    /// Marks a run as terminal (resolve failure, auth failure, changed host
    /// key, or a first attempt that never connected). Increments the generation
    /// so the watchdog does not resurrect it.
    /// </summary>
    private void MarkTerminated(int generation)
    {
        lock (_gate)
        {
            if (generation == _generation)
            {
                _generation++;
                _activeProfile = null;
            }
        }
    }

    /// <summary>True once this engine established a session since the last user start.</summary>
    private bool ConnectedOnce
    {
        get
        {
            lock (_gate)
            {
                return _connectedOnce;
            }
        }
    }

    /// <summary>
    /// Records that a session is up: drops from here on are transient network
    /// events that may be retried, and the escalation restarts at 3 seconds.
    /// </summary>
    private bool MarkConnected(int generation)
    {
        lock (_gate)
        {
            if (generation != _generation) return false;
            _connectedOnce = true;
            _backoff = InitialBackoff;
            return true;
        }
    }

    private TimeSpan CurrentBackoff()
    {
        lock (_gate)
        {
            return _backoff;
        }
    }

    private void GrowBackoff()
    {
        lock (_gate)
        {
            _backoff = TimeSpan.FromSeconds(
                Math.Min(_backoff.TotalSeconds * 2, MaxBackoff.TotalSeconds));
        }
    }

    private async Task StartWatchdog(TunnelProfile profile, int generation, CancellationToken token)
    {
        try
        {
            await Task.Delay(StallBudget, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (generation != Volatile.Read(ref _generation) || token.IsCancellationRequested)
        {
            return;
        }

        var current = State.Current;
        if (current.ProfileId != profile.Id)
        {
            return;
        }

        // Only an attempt that is still CONNECTING past its own timeout is a
        // stall. RETRYING is the backoff wait: restarting the worker there is
        // what used to reset the escalation and leave a failing tunnel
        // retrying every few seconds forever (and get the host blocked).
        if (current.Status != TunnelStatus.Connecting)
        {
            return;
        }

        if (!ConnectedOnce)
        {
            // Nothing was ever established, so this is not a reconnect: give up
            // instead of hammering a server that is dropping our SYNs.
            Publish(generation, new TunnelInfo(
                profile.Id, profile.DisplayName, TunnelStatus.Failed,
                "连接超时：服务器无响应"));
            MarkTerminated(generation);
            return;
        }

        // A reconnect attempt wedged (half-dead TCP, vendor power management,
        // wedged network stack): tear it down and start over, keeping the
        // backoff we already earned.
        DetachCurrentForTeardown();
        StartCore(profile, resetBackoff: false);
    }

    private static PrivateKeyFile? TryLoadPrivateKey(string path, string? passphrase)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return new PrivateKeyFile(path);
        }
        catch
        {
            if (string.IsNullOrEmpty(passphrase))
            {
                return null;
            }

            try
            {
                return new PrivateKeyFile(path, passphrase);
            }
            catch
            {
                return null;
            }
        }
    }
}
