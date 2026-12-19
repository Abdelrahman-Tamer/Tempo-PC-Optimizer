using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Linq;
using System.Management;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Xml;
using Microsoft.Win32;
using Tempo.Models;
using Tempo.Services;
using Tempo.Services.Elevation;

namespace Tempo
{
    public partial class App : System.Windows.Application
    {
        private static readonly object _logLock = new();
        private const long MaxLogSizeBytes = 5 * 1024 * 1024; // 5 MB rotation threshold
        private static DateTime _lastUnhandledUiNoticeUtc = DateTime.MinValue;

        public static string GetOwnExePath()
        {
            string? path = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
                return path;

            try
            {
                path = Process.GetCurrentProcess().MainModule?.FileName;
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    return path;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }

            path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Tempo.exe");
            return path;
        }

        public static bool IsAdministrator()
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                var principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return false;
            }
        }

        private static void LogError(string level, string message)
        {
            try
            {
                lock (_logLock)
                {
                    string dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Tempo");
                    if (!System.IO.Directory.Exists(dir)) System.IO.Directory.CreateDirectory(dir);
                    string logFile = System.IO.Path.Combine(dir, "error.log");

                    var fi = new System.IO.FileInfo(logFile);
                    if (fi.Exists && fi.Length > MaxLogSizeBytes)
                    {
                        string oldLog = logFile + ".old";
                        System.IO.File.Move(logFile, oldLog, overwrite: true);
                    }

                    string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] {message}";
                    System.IO.File.AppendAllText(logFile, line + Environment.NewLine);
                }
            }
            catch (Exception logEx) when (logEx is System.IO.IOException or UnauthorizedAccessException or SecurityException)
            {
                // Defensive fallback: logging failure swallowed silently to avoid crash loop
            }
        }

        private static void HandleElevatedChildCommand(string[] args)
        {
            if (!IsAdministrator())
            {
                Environment.Exit(10); // Distinct exit code: Not Administrator
            }

            // Strict argument counts for every helper command (P1 #8):
            // extra arguments are rejected, never ignored.
            if (!ElevatedHelperValidation.HasValidArgumentCount(args))
            {
                Environment.Exit(11); // Invalid argument count
            }

            string command = args[0];
            if (command.Equals("--run-batch", StringComparison.OrdinalIgnoreCase))
            {
                // GUID + plan hash only (validated above); all batch
                // logic and the action allowlist live in
                // Services/Elevation, not in this God class.
                if (!ElevatedIpcChannel.TryParseCorrelationId(args[1], out Guid planId))
                {
                    Environment.Exit(12);
                }
                Environment.Exit(BatchElevatedRunner.Run(planId, args[2]));
            }
            else if (command.Equals("--init-batch-channel", StringComparison.OrdinalIgnoreCase))
            {
                Environment.Exit(BatchElevatedRunner.RunInitChannel());
            }
            Environment.Exit(1);
        }

        private static void RunSmartCareScanReminder()
        {
            try
            {
                var executor =
                    new Tempo.Services.Optimization.SmartCare
                        .SmartCareExecutor();
                var scan = executor.ScanAsync()
                    .GetAwaiter().GetResult();
                var keys = executor.DefaultCleanerKeys()
                    .Concat(executor.DefaultProfileKeys(scan.Profile))
                    .ToList();
                var preview = executor.PreviewAsync(scan, keys)
                    .GetAwaiter().GetResult();
                string dir = Path.Combine(
                    Environment.GetFolderPath(
                        Environment.SpecialFolder.LocalApplicationData),
                    "Tempo");
                Directory.CreateDirectory(dir);
                string line = DateTimeOffset.Now.ToString("o")
                    + " Smart Care scan: " + preview.Lines.Count
                    + " applicable item(s). Open Tempo > Optimize "
                    + "> Smart Care to preview and apply.";
                File.AppendAllText(Path.Combine(dir,
                    "smart-care-scan.log"), line + Environment.NewLine);
                MessageBox.Show(line, "Tempo Smart Care",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("SmartCareScan", ex.ToString());
            }
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            if (e.Args.Length == 1 && e.Args[0].Equals(
                    "--smart-care-scan",
                    StringComparison.OrdinalIgnoreCase))
            {
                // Weekly maintenance: scan + reminder only. This
                // path has no apply/delete capability at all.
                RunSmartCareScanReminder();
                Environment.Exit(0);
                return;
            }
            if (e.Args.Length > 0)
            {
                string firstArg = e.Args[0];
                if (firstArg.Equals("--run-batch", StringComparison.OrdinalIgnoreCase) ||
                    firstArg.Equals("--init-batch-channel", StringComparison.OrdinalIgnoreCase))
                {
                    HandleElevatedChildCommand(e.Args);
                    return;
                }
                if (firstArg.StartsWith("--", StringComparison.Ordinal))
                {
                    // Slice 11: legacy elevated commands retired.
                    // Unknown switches never fall through to the UI.
                    Environment.Exit(11);
                    return;
                }
            }

            this.DispatcherUnhandledException += (s, args) =>
            {
                var ex = args.Exception;
                if (ex is OutOfMemoryException or StackOverflowException or AccessViolationException)
                {
                    return; // Fatal: let runtime terminate cleanly
                }

                // Log AND tell the user, instead of silently swallowing
                // (P1 #10): the app recovers, but the failure is visible
                // and understandable. Throttled so a repeating fault
                // cannot spam modal dialogs.
                LogError("ERROR", $"UI Exception ({ex.GetType().Name}): {ex.Message}\n{ex.StackTrace}");
                args.Handled = true;

                var now = DateTime.UtcNow;
                if (!this.Dispatcher.HasShutdownStarted &&
                    now - _lastUnhandledUiNoticeUtc >= TimeSpan.FromSeconds(30))
                {
                    _lastUnhandledUiNoticeUtc = now;
                    try
                    {
                        bool isAr = LocalizationManager.CurrentLanguage == "ar";
                        MessageBox.Show(
                            isAr
                                ? $"حدث خطأ غير متوقع وتمت استعادة التطبيق.\n{ex.Message}\nتم تسجيل التفاصيل في سجل الأخطاء."
                                : $"Tempo hit an unexpected error and recovered.\n{ex.Message}\nDetails were written to the error log.",
                            "Tempo",
                            MessageBoxButton.OK,
                            MessageBoxImage.Warning);
                    }
                    catch (Exception noticeEx) when (noticeEx is not OutOfMemoryException)
                    {
                        LogError("ERROR", $"Failed to show unhandled-exception notice: {noticeEx.Message}");
                    }
                }
            };

            AppDomain.CurrentDomain.UnhandledException += (s, args) =>
            {
                LogError("FATAL", $"Domain Exception: {args.ExceptionObject}");
            };

            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (s, args) =>
            {
                LogError("ERROR", $"Unobserved task exception: {args.Exception.GetType().Name}: {args.Exception.Message}");
                args.SetObserved();
            };

            base.OnStartup(e);
            // Least privilege: runs normally for standard user; elevation requested only per-action
        }
    }
}
