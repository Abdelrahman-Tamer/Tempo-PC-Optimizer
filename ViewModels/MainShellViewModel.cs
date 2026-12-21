using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using Tempo.Services;
using Tempo.Services.Elevation;

namespace Tempo.ViewModels
{
    /// <summary>
    /// Shell-level view model coordinating active navigation section, Tune sub-tab,
    /// live theme, language/RTL direction, and Portable runtime status.
    /// </summary>
    public sealed class MainShellViewModel : INotifyPropertyChanged
    {
        private string _currentSection = "Home";
        private string _activeCleanSubTab = "Cleaner";
        private string _activeTuneSubTab = "Privacy";
        private string _activeAppsSubTab = "Running";
        private string _currentTheme = "dark";
        private string _currentLanguage = "en";
        private bool _isPortableMode;
        private string _runtimeModeText = "Installed";
        private string _helperStatusText = "Fail-Closed Verified";
        private string _portableBadgeText = "Portable • Admin Off";
        private string _versionText = "v2.2.8";

        public event PropertyChangedEventHandler? PropertyChanged;

        public string CurrentSection
        {
            get => _currentSection;
            private set => SetField(ref _currentSection, value);
        }

        public string ActiveCleanSubTab
        {
            get => _activeCleanSubTab;
            private set => SetField(ref _activeCleanSubTab, value);
        }

        public string ActiveTuneSubTab
        {
            get => _activeTuneSubTab;
            private set => SetField(ref _activeTuneSubTab, value);
        }

        public string ActiveAppsSubTab
        {
            get => _activeAppsSubTab;
            private set => SetField(ref _activeAppsSubTab, value);
        }

        public string CurrentTheme
        {
            get => _currentTheme;
            private set
            {
                if (SetField(ref _currentTheme, value))
                {
                    OnPropertyChanged(nameof(IsDarkTheme));
                    OnPropertyChanged(nameof(IsLightTheme));
                }
            }
        }

        public bool IsDarkTheme => string.Equals(_currentTheme, "dark", StringComparison.OrdinalIgnoreCase);
        public bool IsLightTheme => string.Equals(_currentTheme, "light", StringComparison.OrdinalIgnoreCase);

        public string CurrentLanguage
        {
            get => _currentLanguage;
            private set
            {
                if (SetField(ref _currentLanguage, value))
                {
                    OnPropertyChanged(nameof(IsRtl));
                    OnPropertyChanged(nameof(FlowDirection));
                }
            }
        }

        public bool IsRtl => string.Equals(_currentLanguage, "ar", StringComparison.OrdinalIgnoreCase);

        public FlowDirection FlowDirection => IsRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

        public bool IsPortableMode
        {
            get => _isPortableMode;
            private set
            {
                if (SetField(ref _isPortableMode, value))
                {
                    OnPropertyChanged(nameof(PortableBadgeVisibility));
                }
            }
        }

        public Visibility PortableBadgeVisibility => IsPortableMode ? Visibility.Visible : Visibility.Collapsed;

        public string RuntimeModeText
        {
            get => _runtimeModeText;
            private set => SetField(ref _runtimeModeText, value);
        }

        public string HelperStatusText
        {
            get => _helperStatusText;
            private set => SetField(ref _helperStatusText, value);
        }

        public string PortableBadgeText
        {
            get => _portableBadgeText;
            private set => SetField(ref _portableBadgeText, value);
        }

        public string VersionText
        {
            get => _versionText;
            set => SetField(ref _versionText, value);
        }

        public void SelectSection(string? sectionName)
        {
            CurrentSection = NormalizeSection(sectionName);
        }

        public void SelectCleanSubTab(string? subTab)
        {
            ActiveCleanSubTab = string.Equals(subTab, "Boot", StringComparison.OrdinalIgnoreCase)
                ? "Boot"
                : "Cleaner";
        }

        public void SelectTuneSubTab(string? subTab)
        {
            ActiveTuneSubTab = subTab switch
            {
                "Services" => "Services",
                "Profiles" => "Profiles",
                "Debloat" => "Debloat",
                "History" => "History",
                _ => "Privacy"
            };
        }

        public void SelectAppsSubTab(string? subTab)
        {
            ActiveAppsSubTab = subTab switch
            {
                "Gaming" => "Gaming",
                "WinGet" => "WinGet",
                _ => "Running"
            };
        }

        public void SyncTheme(string? theme)
        {
            CurrentTheme = string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase) ? "light" : "dark";
        }

        public void SyncLanguage(string? language)
        {
            CurrentLanguage = string.Equals(language, "ar", StringComparison.OrdinalIgnoreCase) ? "ar" : "en";
            RefreshLocalizedLabels();
        }

        public void RefreshRuntimeMode(RuntimeModeInfo? info = null)
        {
            try
            {
                RuntimeModeInfo detected = info ?? RuntimeModeDetector.Detect(App.GetOwnExePath());
                IsPortableMode = detected.IsPortable;

                if (detected.IsPortable)
                {
                    RuntimeModeText = LocalizationManager.GetString(
                        "RuntimeModePortable",
                        IsRtl ? "محمول (Portable)" : "Portable");
                    HelperStatusText = LocalizationManager.GetString(
                        "HelperStatusDisabledPortable",
                        IsRtl ? "معطّل (وضع محمول آمن)" : "Disabled (Portable Fail-Closed)");
                }
                else
                {
                    RuntimeModeText = LocalizationManager.GetString(
                        "RuntimeModeInstalled",
                        IsRtl ? "مثبّت" : "Installed");
                    HelperStatusText = detected.CanElevate
                        ? LocalizationManager.GetString(
                            "HelperStatusVerified",
                            IsRtl ? "موثّق ومفعّل" : "Fail-Closed Verified")
                        : string.Format(
                            LocalizationManager.GetString(
                                "HelperStatusBlocked",
                                IsRtl ? "محظور ({0})" : "Blocked ({0})"),
                            detected.HelperTrust.FailureReason);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                IsPortableMode = true;
                RuntimeModeText = LocalizationManager.GetString("RuntimeModePortable", "Portable");
                HelperStatusText = LocalizationManager.GetString("HelperStatusDisabledPortable", "Disabled (Portable Fail-Closed)");
            }

            PortableBadgeText = LocalizationManager.GetString(
                "PortableChipText",
                IsRtl ? "محمول • الأدمن معطّل" : "Portable • Admin Off");
        }

        public void RefreshLocalizedLabels()
        {
            RefreshRuntimeMode();
        }

        public static string NormalizeSection(string? tabName) => tabName switch
        {
            "Overview" or "Home" => "Home",
            "Optimize" or "Cleanup" or "Clean" => "Clean",
            "Tune" => "Tune",
            "Processes" or "Apps" => "Apps",
            "Diagnostic" or "Performance" or "Hardware" => "Hardware",
            "Settings" => "Settings",
            "Feedback" => "Feedback",
            _ => "Home"
        };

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
