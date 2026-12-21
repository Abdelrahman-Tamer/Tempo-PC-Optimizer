using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Tempo.ViewModels;
using Xunit;

namespace Tempo.Tests
{
    public class SettingsFeedbackMiniBarTests
    {
        private sealed class FakeSettingsStore : ISettingsStore
        {
            public SettingsSnapshot Stored { get; set; } = new(true, MiniBarDockMode.Top, "en", "dark");
            public int SaveCount { get; private set; }

            public SettingsSnapshot Load() => Stored;

            public void Save(SettingsSnapshot settings)
            {
                Stored = settings;
                SaveCount++;
            }
        }

        private sealed class FakeClipboardAdapter : IDiagnosticsClipboardAdapter
        {
            public string? LastCopied { get; private set; }
            public int CopyCount { get; private set; }
            public bool ShouldSucceed { get; set; } = true;

            public bool TryCopyText(string text)
            {
                CopyCount++;
                if (!ShouldSucceed)
                {
                    return false;
                }
                LastCopied = text;
                return true;
            }
        }

        private sealed class FakeFeedbackSubmitter : IFeedbackSubmitter
        {
            public FeedbackSubmission? LastSubmission { get; private set; }
            public int SubmitCount { get; private set; }
            public bool Result { get; set; } = true;

            public Task<bool> SubmitAsync(FeedbackSubmission submission, CancellationToken cancellationToken = default)
            {
                SubmitCount++;
                LastSubmission = submission;
                return Task.FromResult(Result);
            }
        }

        [Fact]
        public void BuildDiagnosticsSummary_IncludesSafeMetadata_AndZeroPii()
        {
            var input = new DiagnosticsInput(
                AppVersion: "2.2.8",
                OsBuild: "Microsoft Windows NT 10.0.26100.0 (64-bit)",
                RuntimeMode: "Portable",
                HelperStatus: "Disabled (Portable Fail-Closed)",
                Theme: "light",
                Language: "ar",
                CpuSummary: "Intel Core i7-10750H (22%)",
                GpuSummary: "NVIDIA GeForce GTX 1650 Ti (18%)",
                RamSummary: "12.4 GB / 32.0 GB (39%)");

            string summary = SettingsAndFeedbackViewModel.BuildDiagnosticsSummary(input);

            Assert.Contains("2.2.8", summary, StringComparison.Ordinal);
            Assert.Contains("10.0.26100", summary, StringComparison.Ordinal);
            Assert.Contains("Portable", summary, StringComparison.Ordinal);
            Assert.Contains("Disabled (Portable Fail-Closed)", summary, StringComparison.Ordinal);
            Assert.Contains("light", summary, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("ar", summary, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Intel Core i7-10750H", summary, StringComparison.Ordinal);
            Assert.Contains("NVIDIA GeForce GTX 1650 Ti", summary, StringComparison.Ordinal);
            Assert.Contains("12.4 GB / 32.0 GB", summary, StringComparison.Ordinal);

            // Zero PII invariants
            Assert.DoesNotContain(Environment.UserName, summary, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Environment.MachineName, summary, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(@"C:\Users\", summary, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("/Users/", summary, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotMatch(@"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b", summary);
            Assert.DoesNotMatch(@"\b(?:\d{1,3}\.){3}\d{1,3}\b", summary);
        }

        [Fact]
        public void BuildDiagnosticsSummary_StripsLeakedPiiFromSummaries()
        {
            var dirty = new DiagnosticsInput(
                AppVersion: "2.2.8",
                OsBuild: "Windows 11 Build 26100",
                RuntimeMode: "Installed",
                HelperStatus: "Fail-Closed Verified",
                Theme: "dark",
                Language: "en",
                CpuSummary: @"CPU on C:\Users\Alice\Desktop host 192.168.1.42",
                GpuSummary: "GPU contact bob@example.com",
                RamSummary: $"{Environment.UserName} {Environment.MachineName} 8/16 GB");

            string summary = SettingsAndFeedbackViewModel.BuildDiagnosticsSummary(dirty);

            Assert.DoesNotContain(@"C:\Users\", summary, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("192.168.1.42", summary, StringComparison.Ordinal);
            Assert.DoesNotContain("bob@example.com", summary, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Environment.UserName, summary, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Environment.MachineName, summary, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void CopyDiagnostics_WritesToClipboardAdapter_AndMarksCopied()
        {
            var store = new FakeSettingsStore();
            var clipboard = new FakeClipboardAdapter();
            var submitter = new FakeFeedbackSubmitter();
            var vm = new SettingsAndFeedbackViewModel(store, clipboard, submitter);

            var input = new DiagnosticsInput(
                "2.2.8", "Windows 10.0.26100 (64-bit)", "Installed",
                "Fail-Closed Verified", "dark", "en",
                "Ryzen 7", "RTX 4060", "16 GB / 32 GB");

            bool ok = vm.CopyDiagnostics(input);

            Assert.True(ok);
            Assert.Equal(1, clipboard.CopyCount);
            Assert.NotNull(clipboard.LastCopied);
            Assert.True(vm.DiagnosticsCopied);
            Assert.Contains("Ryzen 7", clipboard.LastCopied!, StringComparison.Ordinal);
        }

        [Fact]
        public void SetThemeAndLanguage_PersistAndInvokeSyncCallbacks()
        {
            var store = new FakeSettingsStore();
            var clipboard = new FakeClipboardAdapter();
            var submitter = new FakeFeedbackSubmitter();
            string? syncedTheme = null;
            string? syncedLang = null;

            var vm = new SettingsAndFeedbackViewModel(
                store,
                clipboard,
                submitter,
                onThemeChanged: t => syncedTheme = t,
                onLanguageChanged: l => syncedLang = l);

            vm.LoadSettings();
            Assert.Equal("dark", vm.Theme);
            Assert.Equal("en", vm.Language);

            vm.SetTheme("light");
            Assert.Equal("light", vm.Theme);
            Assert.Equal("light", store.Stored.SelectedTheme);
            Assert.Equal("light", syncedTheme);

            vm.SetLanguage("ar");
            Assert.Equal("ar", vm.Language);
            Assert.Equal("ar", store.Stored.SelectedLanguage);
            Assert.Equal("ar", syncedLang);

            vm.SetMiniBarDock(MiniBarDockMode.Side);
            Assert.Equal(MiniBarDockMode.Side, vm.MiniBarDock);
            Assert.Equal(MiniBarDockMode.Side, store.Stored.ToolbarDock);

            vm.SetMiniBarEnabled(false);
            Assert.False(vm.IsMiniBarEnabled);
            Assert.False(store.Stored.IsToolbarEnabled);
            Assert.Equal(4, store.SaveCount);
        }

        [Fact]
        public async Task SubmitFeedback_ValidatesNonEmpty_AndPassesCategoryAndOptionalFields()
        {
            var store = new FakeSettingsStore();
            var clipboard = new FakeClipboardAdapter();
            var submitter = new FakeFeedbackSubmitter();
            var vm = new SettingsAndFeedbackViewModel(store, clipboard, submitter);

            // Empty message fails validation without calling submitter
            vm.FeedbackMessage = "   ";
            var emptyResult = await vm.SubmitFeedbackAsync();
            Assert.False(emptyResult.Succeeded);
            Assert.True(emptyResult.IsValidationError);
            Assert.Equal(0, submitter.SubmitCount);

            // Valid submission clears message/contact and sets success
            vm.FeedbackCategory = FeedbackCategory.FeatureRequest;
            vm.FeedbackContact = "user@example.com";
            vm.FeedbackMessage = "Please add keyboard shortcut for Mini Bar.";
            vm.IncludeHardwareSpecs = true;

            var okResult = await vm.SubmitFeedbackAsync(new DiagnosticsInput(
                "2.2.8", "Windows 10.0.26100", "Portable", "Disabled", "dark", "en",
                "Intel i5", "Intel Iris Xe", "8 / 16 GB"));

            Assert.True(okResult.Succeeded);
            Assert.Equal(1, submitter.SubmitCount);
            Assert.NotNull(submitter.LastSubmission);
            Assert.Equal("Feature Request", submitter.LastSubmission!.Category);
            Assert.Equal("user@example.com", submitter.LastSubmission.Contact);
            Assert.Contains("Intel i5", submitter.LastSubmission.HardwareSummary, StringComparison.Ordinal);
            Assert.Equal(string.Empty, vm.FeedbackMessage);
            Assert.Equal(string.Empty, vm.FeedbackContact);
            Assert.True(vm.FeedbackSucceeded);
        }

        [Fact]
        public void ClampMiniBarPosition_TopAndSide_StayInsideWorkArea()
        {
            // Top bar centered inside 1920x1040 work area
            var top = SettingsAndFeedbackViewModel.ClampMiniBarPosition(
                MiniBarDockMode.Top,
                workAreaLeft: 0, workAreaTop: 0, workAreaRight: 1920, workAreaBottom: 1040,
                barWidth: 375, barHeight: 38);
            Assert.InRange(top.Left, 0, 1920 - 375);
            Assert.InRange(top.Top, 0, 1040 - 38);
            Assert.Equal((1920 - 375) / 2.0, top.Left, 1);

            // Side bar docked right inside scaled monitor work area (e.g., 1280x680 at 150% DPI)
            var side = SettingsAndFeedbackViewModel.ClampMiniBarPosition(
                MiniBarDockMode.Side,
                workAreaLeft: 100, workAreaTop: 50, workAreaRight: 1380, workAreaBottom: 730,
                barWidth: 38, barHeight: 295);
            Assert.InRange(side.Left, 100, 1380 - 38);
            Assert.InRange(side.Top, 50, 730 - 295);

            // Extreme tiny work area still clamps safely to top-left origin
            var tiny = SettingsAndFeedbackViewModel.ClampMiniBarPosition(
                MiniBarDockMode.Top,
                workAreaLeft: 10, workAreaTop: 20, workAreaRight: 200, workAreaBottom: 50,
                barWidth: 375, barHeight: 38);
            Assert.Equal(10, tiny.Left);
            Assert.Equal(20, tiny.Top);
        }
    }
}
