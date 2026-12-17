using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Threading;

namespace HarnessPortable.Windows.Tests;

internal static class WpfTestApplication
{
    private const string ModernThemeUriString =
        "pack://application:,,,/HarnessPortable.Ui.Wpf;component/Themes/Modern.xaml";

    private static readonly object Sync = new();
    private static Dispatcher? _dispatcher;

    private static Dispatcher EnsureDispatcher()
    {
        lock (Sync)
        {
            if (_dispatcher is not null && !_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
            {
                return _dispatcher;
            }

            using var ready = new ManualResetEventSlim(false);
            Exception? startupError = null;
            Dispatcher? created = null;

            var thread = new Thread(() =>
            {
                try
                {
                    var app = System.Windows.Application.Current
                        ?? new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };

                    var modernThemeUri = new Uri(ModernThemeUriString, UriKind.Absolute);
                    var hasTheme = app.Resources.MergedDictionaries.Any(d =>
                        d.Source is not null && Uri.Compare(
                            d.Source,
                            modernThemeUri,
                            UriComponents.AbsoluteUri,
                            UriFormat.SafeUnescaped,
                            StringComparison.OrdinalIgnoreCase) == 0);

                    if (!hasTheme)
                    {
                        app.Resources.MergedDictionaries.Add(new ResourceDictionary
                        {
                            Source = modernThemeUri
                        });
                    }

                    created = Dispatcher.CurrentDispatcher;
                }
                catch (Exception ex)
                {
                    startupError = ex;
                }
                finally
                {
                    ready.Set();
                }

                if (startupError is null)
                {
                    Dispatcher.Run();
                }
            })
            {
                IsBackground = true,
                Name = "HarnessPortable.WpfTestDispatcher"
            };

            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();

            if (!ready.Wait(TimeSpan.FromSeconds(15)))
            {
                throw new TimeoutException("Timed out initializing WPF test dispatcher.");
            }

            if (startupError is not null)
            {
                ExceptionDispatchInfo.Capture(startupError).Throw();
            }

            _dispatcher = created ?? throw new InvalidOperationException("WPF test dispatcher was not created.");
            return _dispatcher;
        }
    }

    public static void Run(Action action, TimeSpan? timeout = null)
    {
        var dispatcher = EnsureDispatcher();
        Exception? failure = null;
        var op = dispatcher.BeginInvoke(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });

        var waitTimeout = timeout ?? TimeSpan.FromSeconds(25);
        if (op.Wait(waitTimeout) != DispatcherOperationStatus.Completed)
        {
            throw new TimeoutException($"WPF verification timed out after {waitTimeout.TotalSeconds:0.#}s.");
        }

        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}
