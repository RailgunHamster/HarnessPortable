using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using HarnessPortable.Windows.Models;
using HarnessPortable.Windows.Services;

namespace HarnessPortable.Windows.Tests;

public class LocalNssmAuthTests
{
    [Fact]
    public void GraftToken_KeepsDestinationAndAddsToken()
    {
        var result = LocalNssmAuth.GraftToken(
            "http://localhost:3080", "http://127.0.0.1:3080/?token=abc");

        Assert.NotNull(result);
        Assert.StartsWith("http://localhost:3080", result);
        Assert.Contains("token=abc", result);
        Assert.DoesNotContain("127.0.0.1", result);
    }

    [Fact]
    public void GraftToken_PreservesPathAndOtherParameters()
    {
        var result = LocalNssmAuth.GraftToken(
            "http://localhost:3080/s/abc?dsh_sidebar=1", "http://127.0.0.1:3080/?token=abc");

        Assert.NotNull(result);
        Assert.Contains("/s/abc", result);
        Assert.Contains("dsh_sidebar=1", result);
        Assert.Contains("token=abc", result);
    }

    [Fact]
    public void GraftToken_ReplacesStaleTokenItem()
    {
        var result = LocalNssmAuth.GraftToken(
            "http://localhost:3080/?token=old", "http://127.0.0.1:3080/?token=new");

        Assert.NotNull(result);
        Assert.DoesNotContain("token=old", result);
        Assert.Contains("token=new", result);
    }

    [Fact]
    public void GraftToken_RejectsPortMismatch()
    {
        // The log belongs to a different instance listening elsewhere.
        Assert.Null(LocalNssmAuth.GraftToken(
            "http://localhost:3080", "http://127.0.0.1:4096/?token=abc"));
    }

    [Fact]
    public void GraftToken_RejectsAuthUrlWithoutToken()
    {
        Assert.Null(LocalNssmAuth.GraftToken(
            "http://localhost:3080", "http://127.0.0.1:3080/"));
    }

    [Fact]
    public void GraftToken_RejectsInvalidInput()
    {
        Assert.Null(LocalNssmAuth.GraftToken(null!, "http://127.0.0.1:3080/?token=abc"));
        Assert.Null(LocalNssmAuth.GraftToken("http://localhost:3080", ""));
        Assert.Null(LocalNssmAuth.GraftToken("not a url", "http://127.0.0.1:3080/?token=abc"));
        Assert.Null(LocalNssmAuth.GraftToken("http://localhost:3080", "not a url"));
    }

    [Fact]
    public void ResolveLogPath_DefaultsAndExpandsHomeAndEnvVars()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Equal(LocalNssmAuth.DefaultLogPath, LocalNssmAuth.ResolveLogPath(null));
        Assert.Equal(LocalNssmAuth.DefaultLogPath, LocalNssmAuth.ResolveLogPath("   "));
        Assert.Equal(Path.Combine(home, ".dsh", "logs", "custom.log"),
            LocalNssmAuth.ResolveLogPath(@"  ~\.dsh\logs\custom.log  "));
        Assert.Equal(Path.Combine(home, "custom.log"),
            LocalNssmAuth.ResolveLogPath("%USERPROFILE%\\custom.log"));
    }

    [Fact]
    public void CompactLogPath_ReplacesCurrentUserProfileAndPreservesOtherPaths()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\', '/');
        Assert.Equal(LocalNssmAuth.DefaultLogPathTemplate, LocalNssmAuth.CompactLogPath(null));
        Assert.Equal(LocalNssmAuth.DefaultLogPathTemplate, LocalNssmAuth.CompactLogPath("   "));
        Assert.Equal(@"%USERPROFILE%\.dsh\logs\service.log",
            LocalNssmAuth.CompactLogPath(Path.Combine(home, ".dsh", "logs", "service.log")));
        Assert.Equal(home + @"2\file.log", LocalNssmAuth.CompactLogPath(home + @"2\file.log"));
        Assert.Equal(@"D:\logs\dsh.log", LocalNssmAuth.CompactLogPath(@"D:\logs\dsh.log"));
        Assert.Equal(@"~\.dsh\logs\service.log", LocalNssmAuth.CompactLogPath(@"~\.dsh\logs\service.log"));
        Assert.Equal(@"%DSH_HOME%\logs\service.log", LocalNssmAuth.CompactLogPath(@"%DSH_HOME%\logs\service.log"));
    }

    [Fact]
    public void ExtractLatestAuthUrlFromLog_ReadsLatestEvenWhileFileOpenForWrite()
    {
        var directory = Path.Combine(Path.GetTempPath(), "hp-tests", Guid.NewGuid().ToString());
        Directory.CreateDirectory(directory);
        var logFile = Path.Combine(directory, "service.log");

        try
        {
            using (var writer = new StreamWriter(new FileStream(logFile, FileMode.Create, FileAccess.Write, FileShare.ReadWrite)))
            {
                writer.WriteLine("startup noise");
                writer.WriteLine("dsh web: http://127.0.0.1:3080/?token=first");
                writer.WriteLine("[plugin] loaded");
                writer.WriteLine("dsh web: http://127.0.0.1:3080/?token=second");
                writer.Flush();

                Assert.Equal("http://127.0.0.1:3080/?token=second",
                    LocalNssmAuth.ExtractLatestAuthUrlFromLog(logFile));
            }

            var emptyLog = Path.Combine(directory, "empty.log");
            File.WriteAllText(emptyLog, "no url here\n");
            Assert.Null(LocalNssmAuth.ExtractLatestAuthUrlFromLog(emptyLog));
            Assert.Null(LocalNssmAuth.ExtractLatestAuthUrlFromLog(Path.Combine(directory, "missing.log")));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task TryBuildLogAuthTargetAsync_VerifiesWithLoopbackHttp303AndHandlesRejections()
    {
        var directory = Path.Combine(Path.GetTempPath(), "hp-tests", Guid.NewGuid().ToString());
        Directory.CreateDirectory(directory);
        var logFile = Path.Combine(directory, "service.log");

        var port = GetFreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        var statusToReturn = 303;
        var serverTask = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                try
                {
                    var context = await listener.GetContextAsync();
                    context.Response.StatusCode = statusToReturn;
                    context.Response.Close();
                }
                catch (HttpListenerException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        });

        try
        {
            File.WriteAllText(logFile, $"dsh web: http://127.0.0.1:{port}/?token=loopback-tok\n");

            var grafted = await LocalNssmAuth.TryBuildLogAuthTargetAsync(
                $"http://localhost:{port}/s/abc", logFile, CancellationToken.None);
            Assert.NotNull(grafted);
            Assert.StartsWith($"http://localhost:{port}/s/abc", grafted);
            Assert.Contains("token=loopback-tok", grafted);

            statusToReturn = 401;
            Assert.Null(await LocalNssmAuth.TryBuildLogAuthTargetAsync(
                $"http://localhost:{port}", logFile, CancellationToken.None));

            var verifyCalled = false;
            Assert.Null(await LocalNssmAuth.TryBuildLogAuthTargetAsync(
                $"http://unrelated.invalid:{port}/", logFile, CancellationToken.None,
                (_, _) => { verifyCalled = true; return Task.FromResult(true); }));
            Assert.False(verifyCalled);

            Assert.Null(await LocalNssmAuth.TryBuildLogAuthTargetAsync(
                $"http://localhost:{port + 1}", logFile, CancellationToken.None,
                (_, _) => { verifyCalled = true; return Task.FromResult(true); }));
            Assert.False(verifyCalled);

            Assert.Null(await LocalNssmAuth.TryBuildLogAuthTargetAsync(
                $"http://localhost:{port}", Path.Combine(directory, "missing.log"), CancellationToken.None));
        }
        finally
        {
            listener.Stop();
            await serverTask;
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Settings_PersistDirectAuthModesAndLogPathsPerUrl()
    {
        var directory = Path.Combine(Path.GetTempPath(), "hp-tests", Guid.NewGuid().ToString());
        Directory.CreateDirectory(directory);

        try
        {
            var store = new AppSettingsStore(Path.Combine(directory, "settings.json"));

            var settings = new AppSettings();
            settings.DirectAuthModes["http://localhost:3080"] = LocalNssmAuth.ModeLog;
            settings.DirectAuthLogPaths["http://localhost:3080"] = @"C:\custom\dsh.log";
            store.Save(settings);

            var loaded = store.Load();
            Assert.Equal(LocalNssmAuth.ModeLog, loaded.DirectAuthModes["http://localhost:3080"]);
            Assert.Equal(@"C:\custom\dsh.log", loaded.DirectAuthLogPaths["http://localhost:3080"]);
            Assert.False(loaded.DirectAuthModes.TryGetValue("http://other:3080", out _));
            Assert.False(loaded.DirectAuthLogPaths.TryGetValue("http://other:3080", out _));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void DirectConnectionWindow_SupportsLogModeAndExposesAutomationIds()
    {
        RunSta(() =>
        {
            var window = new DirectConnectionWindow();
            try
            {
                var authBox = (ComboBox)window.FindName("AuthBox");
                var logPathPanel = (StackPanel)window.FindName("LogPathPanel");
                var logPathBox = (TextBox)window.FindName("LogPathBox");

                Assert.Equal(3, authBox.Items.Count);
                Assert.Equal(Visibility.Collapsed, logPathPanel.Visibility);
                Assert.Equal(LocalNssmAuth.DefaultLogPathTemplate, logPathBox.Text);
                Assert.Equal("DirectConnectionWindow.LogPathBox", AutomationProperties.GetAutomationId(logPathBox));

                var logItem = Assert.IsType<ComboBoxItem>(authBox.Items[2]);
                Assert.Equal(LocalNssmAuth.ModeLog, logItem.Tag);
                Assert.Equal("DirectConnectionWindow.ComboBoxItem.log.1", AutomationProperties.GetAutomationId(logItem));

                authBox.SelectedIndex = 2;
                Assert.Equal(Visibility.Visible, logPathPanel.Visibility);

                authBox.SelectedIndex = 1;
                Assert.Equal(Visibility.Collapsed, logPathPanel.Visibility);
            }
            finally
            {
                window.Close();
            }

            var customWindow = new DirectConnectionWindow(
                "http://localhost:3080",
                null,
                LocalNssmAuth.ModeLog,
                @"D:\logs\dsh.log");
            try
            {
                Assert.Equal(2, ((ComboBox)customWindow.FindName("AuthBox")).SelectedIndex);
                Assert.Equal(Visibility.Visible, ((StackPanel)customWindow.FindName("LogPathPanel")).Visibility);
                Assert.Equal(@"D:\logs\dsh.log", ((TextBox)customWindow.FindName("LogPathBox")).Text);
            }
            finally
            {
                customWindow.Close();
            }

            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var compactedWindow = new DirectConnectionWindow(
                "http://localhost:3080",
                null,
                LocalNssmAuth.ModeLog,
                Path.Combine(home, ".dsh", "logs", "custom.log"));
            try
            {
                Assert.Equal(@"%USERPROFILE%\.dsh\logs\custom.log",
                    ((TextBox)compactedWindow.FindName("LogPathBox")).Text);
            }
            finally
            {
                compactedWindow.Close();
            }
        });
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static void RunSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() => { try { action(); } catch (Exception ex) { error = ex; } }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)), "WPF verification timed out");
        if (error is not null) ExceptionDispatchInfo.Capture(error).Throw();
    }
}
