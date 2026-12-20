using System;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace Tempo.Tests
{
    /// <summary>
    /// Runs WPF STA test work on the single persistent Dispatcher thread that owns Application.Current.
    /// Uses a plain Application instance so Tempo.App.OnStartup command-line guards do not exit testhost.
    /// </summary>
    internal static class WpfStaRunner
    {
        private static readonly object _initLock = new();
        private static Dispatcher? _dispatcher;

        public static void Run(Action action)
        {
            EnsureStarted();
            Dispatcher dispatcher = Application.Current?.Dispatcher ?? _dispatcher!;
            Exception? captured = null;
            dispatcher.Invoke(() =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    captured = ex;
                }
            });

            if (captured != null)
            {
                throw new Exception(captured.Message, captured);
            }
        }

        private static void EnsureStarted()
        {
            if (_dispatcher != null || Application.Current != null)
            {
                return;
            }

            lock (_initLock)
            {
                if (_dispatcher != null || Application.Current != null)
                {
                    return;
                }

                using var ready = new ManualResetEventSlim(false);
                Exception? startupError = null;

                var thread = new Thread(() =>
                {
                    try
                    {
                        if (Application.Current == null)
                        {
                            if (Application.ResourceAssembly == null)
                            {
                                Application.ResourceAssembly = typeof(Tempo.App).Assembly;
                            }
                            var app = new Application
                            {
                                ShutdownMode = ShutdownMode.OnExplicitShutdown
                            };
                            app.Resources.MergedDictionaries.Add(new ResourceDictionary
                            {
                                Source = new Uri("pack://application:,,,/Tempo;component/Resources/Themes/Dark.xaml", UriKind.Absolute)
                            });
                            app.Resources.MergedDictionaries.Add(new ResourceDictionary
                            {
                                Source = new Uri("pack://application:,,,/Tempo;component/Resources/Strings.en.xaml", UriKind.Absolute)
                            });
                            app.Resources.MergedDictionaries.Add(new ResourceDictionary
                            {
                                Source = new Uri("pack://application:,,,/Tempo;component/Resources/Controls.xaml", UriKind.Absolute)
                            });
                            app.Resources["AppFont"] = new FontFamily("Segoe UI Variable Display, IBM Plex Sans, Segoe UI, sans-serif");
                            app.Resources["MonoFont"] = new FontFamily("JetBrains Mono, Consolas, Courier New, monospace");
                        }
                        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
                    }
                    catch (Exception ex)
                    {
                        startupError = ex;
                    }
                    finally
                    {
                        ready.Set();
                    }

                    if (startupError == null)
                    {
                        Dispatcher.Run();
                    }
                });

                thread.SetApartmentState(ApartmentState.STA);
                thread.IsBackground = true;
                thread.Start();
                ready.Wait();

                if (startupError != null)
                {
                    throw new InvalidOperationException("Failed to initialize WPF STA test host.", startupError);
                }
            }
        }
    }
}
