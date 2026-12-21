using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Tempo.ViewModels
{
    public enum MiniBarDockMode
    {
        Top,
        Side
    }

    public enum FeedbackCategory
    {
        BugReport,
        FeatureRequest,
        GeneralFeedback
    }

    public sealed record SettingsSnapshot(
        bool IsToolbarEnabled,
        MiniBarDockMode ToolbarDock,
        string SelectedLanguage,
        string SelectedTheme);

    public sealed record DiagnosticsInput(
        string AppVersion,
        string OsBuild,
        string RuntimeMode,
        string HelperStatus,
        string Theme,
        string Language,
        string CpuSummary,
        string GpuSummary,
        string RamSummary);

    public sealed record FeedbackSubmission(
        string Category,
        string Contact,
        string Message,
        string HardwareSummary);

    public sealed record FeedbackSubmitResult(
        bool Succeeded,
        bool IsValidationError,
        string ErrorMessage = "");

    public sealed record MiniBarPosition(double Left, double Top);

    public interface ISettingsStore
    {
        SettingsSnapshot Load();
        void Save(SettingsSnapshot settings);
    }

    public interface IDiagnosticsClipboardAdapter
    {
        bool TryCopyText(string text);
    }

    public interface IFeedbackSubmitter
    {
        Task<bool> SubmitAsync(FeedbackSubmission submission, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Coordinates Settings persistence/sync, PII-free diagnostics export,
    /// feedback validation/submission, and DPI-safe Mini Bar work-area clamping.
    /// </summary>
    public sealed class SettingsAndFeedbackViewModel : INotifyPropertyChanged
    {
        private static readonly Regex EmailPattern = new(
            @"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b",
            RegexOptions.Compiled);

        private static readonly Regex Ipv4Pattern = new(
            @"\b(?:\d{1,3}\.){3}\d{1,3}\b",
            RegexOptions.Compiled);

        private static readonly Regex WindowsUserPathPattern = new(
            @"[A-Za-z]:\\Users\\[^\\\s,;""]+(?:\\[^\s,;""]*)*",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex UnixUserPathPattern = new(
            @"/(?:Users|home)/[^/\s,;""]+(?:/[^\s,;""]*)*",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private readonly ISettingsStore _settingsStore;
        private readonly IDiagnosticsClipboardAdapter _clipboard;
        private readonly IFeedbackSubmitter _feedbackSubmitter;
        private readonly Action<string>? _onThemeChanged;
        private readonly Action<string>? _onLanguageChanged;

        private string _theme = "dark";
        private string _language = "en";
        private bool _isMiniBarEnabled = true;
        private MiniBarDockMode _miniBarDock = MiniBarDockMode.Top;
        private FeedbackCategory _feedbackCategory = FeedbackCategory.BugReport;
        private string _feedbackContact = string.Empty;
        private string _feedbackMessage = string.Empty;
        private bool _includeHardwareSpecs = true;
        private bool _isSubmittingFeedback;
        private bool _feedbackSucceeded;
        private bool _diagnosticsCopied;

        public event PropertyChangedEventHandler? PropertyChanged;

        public SettingsAndFeedbackViewModel(
            ISettingsStore settingsStore,
            IDiagnosticsClipboardAdapter clipboard,
            IFeedbackSubmitter feedbackSubmitter,
            Action<string>? onThemeChanged = null,
            Action<string>? onLanguageChanged = null)
        {
            _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
            _clipboard = clipboard ?? throw new ArgumentNullException(nameof(clipboard));
            _feedbackSubmitter = feedbackSubmitter ?? throw new ArgumentNullException(nameof(feedbackSubmitter));
            _onThemeChanged = onThemeChanged;
            _onLanguageChanged = onLanguageChanged;
        }

        public string Theme
        {
            get => _theme;
            private set => SetField(ref _theme, value);
        }

        public string Language
        {
            get => _language;
            private set => SetField(ref _language, value);
        }

        public bool IsMiniBarEnabled
        {
            get => _isMiniBarEnabled;
            private set => SetField(ref _isMiniBarEnabled, value);
        }

        public MiniBarDockMode MiniBarDock
        {
            get => _miniBarDock;
            private set => SetField(ref _miniBarDock, value);
        }

        public FeedbackCategory FeedbackCategory
        {
            get => _feedbackCategory;
            set => SetField(ref _feedbackCategory, value);
        }

        public string FeedbackContact
        {
            get => _feedbackContact;
            set => SetField(ref _feedbackContact, value ?? string.Empty);
        }

        public string FeedbackMessage
        {
            get => _feedbackMessage;
            set => SetField(ref _feedbackMessage, value ?? string.Empty);
        }

        public bool IncludeHardwareSpecs
        {
            get => _includeHardwareSpecs;
            set => SetField(ref _includeHardwareSpecs, value);
        }

        public bool IsSubmittingFeedback
        {
            get => _isSubmittingFeedback;
            private set => SetField(ref _isSubmittingFeedback, value);
        }

        public bool FeedbackSucceeded
        {
            get => _feedbackSucceeded;
            private set => SetField(ref _feedbackSucceeded, value);
        }

        public bool DiagnosticsCopied
        {
            get => _diagnosticsCopied;
            private set => SetField(ref _diagnosticsCopied, value);
        }

        public void LoadSettings()
        {
            SettingsSnapshot loaded = _settingsStore.Load();
            IsMiniBarEnabled = loaded.IsToolbarEnabled;
            MiniBarDock = loaded.ToolbarDock;
            Language = NormalizeLanguage(loaded.SelectedLanguage);
            Theme = NormalizeTheme(loaded.SelectedTheme);
        }

        public void SetTheme(string? theme)
        {
            string normalized = NormalizeTheme(theme);
            Theme = normalized;
            Persist();
            _onThemeChanged?.Invoke(normalized);
        }

        public void SetLanguage(string? language)
        {
            string normalized = NormalizeLanguage(language);
            Language = normalized;
            Persist();
            _onLanguageChanged?.Invoke(normalized);
        }

        public void SetMiniBarEnabled(bool enabled)
        {
            IsMiniBarEnabled = enabled;
            Persist();
        }

        public void SetMiniBarDock(MiniBarDockMode dock)
        {
            MiniBarDock = dock;
            Persist();
        }

        public bool CopyDiagnostics(DiagnosticsInput input)
        {
            string summary = BuildDiagnosticsSummary(input);
            bool ok = _clipboard.TryCopyText(summary);
            DiagnosticsCopied = ok;
            return ok;
        }

        public void ResetDiagnosticsCopied()
        {
            DiagnosticsCopied = false;
        }

        public void ResetFeedbackSucceeded()
        {
            FeedbackSucceeded = false;
        }

        public async Task<FeedbackSubmitResult> SubmitFeedbackAsync(
            DiagnosticsInput? diagnostics = null,
            CancellationToken cancellationToken = default)
        {
            string message = (_feedbackMessage ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(message))
            {
                FeedbackSucceeded = false;
                return new FeedbackSubmitResult(
                    Succeeded: false,
                    IsValidationError: true,
                    ErrorMessage: "Please enter a feedback message.");
            }

            string category = GetCategoryLabel(_feedbackCategory);
            string contact = (_feedbackContact ?? string.Empty).Trim();
            string hardwareSummary = _includeHardwareSpecs && diagnostics != null
                ? BuildDiagnosticsSummary(diagnostics)
                : "None";

            IsSubmittingFeedback = true;
            FeedbackSucceeded = false;
            try
            {
                var submission = new FeedbackSubmission(category, contact, message, hardwareSummary);
                bool ok = await _feedbackSubmitter.SubmitAsync(submission, cancellationToken);
                if (ok)
                {
                    FeedbackSucceeded = true;
                    FeedbackMessage = string.Empty;
                    FeedbackContact = string.Empty;
                    return new FeedbackSubmitResult(Succeeded: true, IsValidationError: false);
                }

                return new FeedbackSubmitResult(
                    Succeeded: false,
                    IsValidationError: false,
                    ErrorMessage: "Feedback submission failed.");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return new FeedbackSubmitResult(
                    Succeeded: false,
                    IsValidationError: false,
                    ErrorMessage: ex.Message);
            }
            finally
            {
                IsSubmittingFeedback = false;
            }
        }

        public static string GetCategoryLabel(FeedbackCategory category) => category switch
        {
            FeedbackCategory.BugReport => "Bug Report",
            FeedbackCategory.FeatureRequest => "Feature Request",
            _ => "General Feedback"
        };

        /// <summary>
        /// Builds a strictly PII-free diagnostics summary containing only app version,
        /// OS build, runtime mode, helper status, theme, language, and sanitized hardware summaries.
        /// </summary>
        public static string BuildDiagnosticsSummary(DiagnosticsInput input)
        {
            ArgumentNullException.ThrowIfNull(input);

            var sb = new StringBuilder(256);
            sb.Append("Tempo Diagnostics").AppendLine();
            sb.Append("App Version: ").AppendLine(SanitizeDiagnosticsField(input.AppVersion));
            sb.Append("OS Build: ").AppendLine(SanitizeDiagnosticsField(input.OsBuild));
            sb.Append("Runtime Mode: ").AppendLine(SanitizeDiagnosticsField(input.RuntimeMode));
            sb.Append("Elevated Helper: ").AppendLine(SanitizeDiagnosticsField(input.HelperStatus));
            sb.Append("Theme: ").AppendLine(NormalizeTheme(input.Theme));
            sb.Append("Language: ").AppendLine(NormalizeLanguage(input.Language));
            sb.Append("CPU: ").AppendLine(SanitizeDiagnosticsField(input.CpuSummary));
            sb.Append("GPU: ").AppendLine(SanitizeDiagnosticsField(input.GpuSummary));
            sb.Append("RAM: ").Append(SanitizeDiagnosticsField(input.RamSummary));
            return sb.ToString();
        }

        /// <summary>
        /// Computes a DPI-safe, work-area-clamped Top or Side Mini Bar position.
        /// </summary>
        public static MiniBarPosition ClampMiniBarPosition(
            MiniBarDockMode dock,
            double workAreaLeft,
            double workAreaTop,
            double workAreaRight,
            double workAreaBottom,
            double barWidth,
            double barHeight,
            double topMargin = 8.0,
            double sideMargin = 4.0)
        {
            double width = Math.Max(0.0, workAreaRight - workAreaLeft);
            double height = Math.Max(0.0, workAreaBottom - workAreaTop);
            double maxLeft = Math.Max(workAreaLeft, workAreaRight - barWidth);
            double maxTop = Math.Max(workAreaTop, workAreaBottom - barHeight);

            double rawLeft;
            double rawTop;

            if (dock == MiniBarDockMode.Side)
            {
                rawLeft = workAreaRight - barWidth - sideMargin;
                rawTop = workAreaTop + (height - barHeight) / 2.0;
            }
            else
            {
                rawLeft = workAreaLeft + (width - barWidth) / 2.0;
                rawTop = workAreaTop + topMargin;
            }

            double clampedLeft = Math.Clamp(rawLeft, workAreaLeft, maxLeft);
            double clampedTop = Math.Clamp(rawTop, workAreaTop, maxTop);
            return new MiniBarPosition(clampedLeft, clampedTop);
        }

        private void Persist()
        {
            _settingsStore.Save(new SettingsSnapshot(
                IsToolbarEnabled: _isMiniBarEnabled,
                ToolbarDock: _miniBarDock,
                SelectedLanguage: _language,
                SelectedTheme: _theme));
        }

        private static string NormalizeTheme(string? theme)
            => string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase) ? "light" : "dark";

        private static string NormalizeLanguage(string? language)
            => string.Equals(language, "ar", StringComparison.OrdinalIgnoreCase) ? "ar" : "en";

        private static string SanitizeDiagnosticsField(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return "N/A";
            }

            string value = raw.Trim();
            value = WindowsUserPathPattern.Replace(value, "[redacted-path]");
            value = UnixUserPathPattern.Replace(value, "[redacted-path]");
            value = EmailPattern.Replace(value, "[redacted-email]");
            value = Ipv4Pattern.Replace(value, "[redacted-ip]");

            string userName = Environment.UserName;
            if (!string.IsNullOrWhiteSpace(userName) && userName.Length >= 2)
            {
                value = value.Replace(userName, "[redacted-user]", StringComparison.OrdinalIgnoreCase);
            }

            string machineName = Environment.MachineName;
            if (!string.IsNullOrWhiteSpace(machineName) && machineName.Length >= 2)
            {
                value = value.Replace(machineName, "[redacted-host]", StringComparison.OrdinalIgnoreCase);
            }

            return string.IsNullOrWhiteSpace(value) ? "N/A" : value;
        }

        private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (Equals(field, value))
            {
                return false;
            }

            field = value;
            OnPropertyChanged(propertyName);
            return true;
        }

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
