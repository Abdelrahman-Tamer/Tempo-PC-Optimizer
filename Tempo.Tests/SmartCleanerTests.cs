using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Win32;
using Tempo.Services.Elevation;
using Tempo.Services.Optimization.Cleaner;
using Tempo.Services.Optimization.Transactions;
using Tempo.ViewModels;
using Xunit;

namespace Tempo.Tests
{
    // Slice 4: Smart Cleaner + Privacy. Deterministic fakes at every
    // seam; temp roots only, no real browser/registry/DISM.
    public class SmartCleanerTests : IDisposable
    {
        private readonly string _root;
        private readonly string _mutexName;
        private static readonly DateTimeOffset Now =
            new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

        public SmartCleanerTests()
        {
            _root = Path.Combine(Path.GetTempPath(),
                "tempo-cleaner-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            _mutexName = "Local\\Tempo.CleanerTests."
                + Guid.NewGuid().ToString("N");
        }

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }

        private string Seed(string relative, int ageHours, string content = "x")
        {
            string path = Path.Combine(_root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
            var time = Now.AddHours(-ageHours).UtcDateTime;
            File.SetCreationTimeUtc(path, time);
            File.SetLastWriteTimeUtc(path, time);
            return path;
        }

        private sealed class FakeBrowserProbe : IBrowserProcessProbe
        {
            internal HashSet<string> Running { get; } = new();
            public bool IsRunning(string browserKey)
                => Running.Contains(browserKey);
        }

        private sealed class FakeRecycleBin : IRecycleBinAdapter
        {
            public (long, long) Query() => (3, 300);
            public (long, long) Empty() => (3, 300);
        }

        private sealed class FakeRebootProbe : IRebootPendingProbe
        {
            internal bool Pending;
            public bool IsRebootPending() => Pending;
        }

        private sealed class FakePrivacyStore : IPrivacyRegistryStore
        {
            internal Dictionary<string, string?> Values { get; } = new();
            public IReadOnlyDictionary<string, string?> ReadAll(
                IReadOnlyList<string> paths)
                => paths.ToDictionary(p => p,
                    p => Values.TryGetValue(p, out var v) ? v : null);
            public void Write(string path, string? value)
                => Values[path] = value;
        }

        private sealed class FakeDism : IDismRunner
        {
            internal List<string> Modes { get; } = new();
            public (int, string) Run(string mode)
            {
                Modes.Add(mode);
                return (0, "ok " + mode);
            }
        }

        private CleanerCatalog Catalog() => new CleanerCatalog(_root);

        private CleanerScanner Scanner(FakeBrowserProbe? probe = null,
            FakeRebootProbe? reboot = null, PrivacyTraces? privacy = null)
            => new CleanerScanner(Catalog(), probe ?? new FakeBrowserProbe(),
                new FakeRecycleBin(), reboot ?? new FakeRebootProbe(),
                privacy ?? new PrivacyTraces(new FakePrivacyStore()),
                () => Now);

        private OptimizationTransactionEngine Engine(
            PrivacyTraces privacy)
            => new OptimizationTransactionEngine(
                new[] { privacy.CreateRestorer() }, null,
                Path.Combine(_root, "ledger"), _mutexName);

        [Fact]
        public async Task DryRun_ExactCutoffAndNewFileAfterScanSurvives()
        {
            string old = Seed(@"Local\Temp\old.tmp", 25);
            string fresh = Seed(@"Local\Temp\fresh.tmp", 23);
            var scanner = Scanner();
            var preview = await scanner.ScanAsync(
                new[] { CleanerCategoryId.UserTemp });
            Assert.Equal(1, preview.TotalFiles);

            // Planted after the scan: fingerprint must protect it.
            string planted = Seed(@"Local\Temp\planted.tmp", 48);
            File.SetCreationTimeUtc(planted, Now.AddHours(1).UtcDateTime);
            File.SetLastWriteTimeUtc(planted, Now.AddHours(1).UtcDateTime);

            var privacy = new PrivacyTraces(new FakePrivacyStore());
            var executor = new CleanerExecutor(Engine(privacy),
                browserProbe: new FakeBrowserProbe(),
                recycleBin: new FakeRecycleBin(), privacy: privacy,
                clock: () => Now);
            var result = await executor.ExecuteAsync(preview);
            Assert.Equal(CleanerApplyStatus.Applied, result.Status);
            Assert.False(File.Exists(old));
            Assert.True(File.Exists(fresh));
            Assert.True(File.Exists(planted));
            Assert.Equal(1, result.Categories.Single().DeletedFiles);
        }

        [Fact]
        public async Task BrowserRunning_SkipsOnlyThatBrowser_NeverKills()
        {
            Seed(@"Local\Google\Chrome\User Data\Default\Cache\a.bin", 48);
            Seed(@"Local\Temp\b.tmp", 48);
            var probe = new FakeBrowserProbe();
            probe.Running.Add("chrome");
            var preview = await Scanner(probe).ScanAsync(new[]
            {
                CleanerCategoryId.BrowserCacheChrome,
                CleanerCategoryId.UserTemp
            });
            var chrome = preview.Categories.Single(c =>
                c.Category.Id == CleanerCategoryId.BrowserCacheChrome);
            Assert.Equal(CleanerSkipReason.BrowserRunning,
                chrome.SkipReason);
            Assert.False(chrome.CanExecute);
            Assert.Equal(1, preview.Categories.Single(c =>
                c.Category.Id == CleanerCategoryId.UserTemp).FileCount);
        }

        [Fact]
        public void BrowserExePath_FakeNameElsewhereDoesNotMatch()
        {
            Assert.False(BrowserProfileDiscovery.IsBrowserExePath(
                "chrome", @"C:\Temp\evil\chrome.exe"));
            Assert.False(BrowserProfileDiscovery.IsBrowserExePath(
                "chrome", @"C:\Program Files\Google\Chrome\notchrome.exe"));
        }

        [Fact]
        public async Task CookiesHistory_OptInOffByDefault_PasswordsNeverRooted()
        {
            Seed(@"Local\Google\Chrome\User Data\Default\Network\Cookies", 1);
            Seed(@"Local\Google\Chrome\User Data\Default\Login Data", 1);
            Seed(@"Local\Google\Chrome\User Data\Default\Bookmarks", 1);
            var catalog = Catalog();
            var cookies = catalog.Get(
                CleanerCategoryId.CookiesHistoryChrome);
            Assert.False(cookies.DefaultSelected);
            Assert.True(cookies.IsOptIn);
            Assert.DoesNotContain(cookies.Roots,
                r => r.Contains("Login Data") || r.Contains("Bookmarks"));
            var preview = await Scanner().ScanAsync(
                new[] { CleanerCategoryId.CookiesHistoryChrome });
            Assert.Equal(1, preview.TotalFiles);
        }

        [Fact]
        public async Task PrivacyRegistry_ClearAndRollbackRestoresExactly()
        {
            var store = new FakePrivacyStore();
            foreach (string path in PrivacyTraces.ValuePaths)
                store.Values[path] = "{\"a\":\"1\"}";
            var privacy = new PrivacyTraces(store);
            var engine = Engine(privacy);
            var preview = await Scanner(privacy: privacy).ScanAsync(
                new[] { CleanerCategoryId.PrivacyRegistry });
            var executor = new CleanerExecutor(engine,
                browserProbe: new FakeBrowserProbe(),
                recycleBin: new FakeRecycleBin(), privacy: privacy,
                clock: () => Now);
            var result = await executor.ExecuteAsync(preview);
            Assert.Equal(CleanerApplyStatus.Applied, result.Status);
            Assert.All(store.Values.Values, v => Assert.Null(v));

            var rollback = await engine.RollbackAsync(
                result.TransactionId!.Value);
            Assert.Equal(TransactionStatus.RolledBack, rollback.Status);
            Assert.All(store.Values.Values,
                v => Assert.Equal("{\"a\":\"1\"}", v));
        }

        [Fact]
        public void PrivacyRegistryCodec_HighBit_RoundTripsInvariantUnderArabicCulture()
        {
            var previous = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = new CultureInfo("ar-EG");

                string dword = WindowsPrivacyRegistryStore.EncodeValue(
                    RegistryValueKind.DWord, -1);
                string qword = WindowsPrivacyRegistryStore.EncodeValue(
                    RegistryValueKind.QWord, -1L);

                Assert.Equal("D:4294967295", dword);
                Assert.Equal("Q:-1", qword);

                var decodedDword =
                    WindowsPrivacyRegistryStore.DecodeValue(dword);
                Assert.Equal(RegistryValueKind.DWord, decodedDword.Kind);
                Assert.Equal(-1, decodedDword.Value);

                var decodedQword =
                    WindowsPrivacyRegistryStore.DecodeValue(qword);
                Assert.Equal(RegistryValueKind.QWord, decodedQword.Kind);
                Assert.Equal(-1L, decodedQword.Value);

                // Snapshots recorded by the pre-fix signed DWord
                // reader must still roll back to the same bytes.
                Assert.Equal(-1, WindowsPrivacyRegistryStore
                    .DecodeValue("D:-1").Value);
            }
            finally
            {
                CultureInfo.CurrentCulture = previous;
            }
        }

        [Fact]
        public void SystemPurge_RejectsFreePathUnknownCategoryAndRebootPending()
        {
            var reboot = new FakeRebootProbe { Pending = true };
            var handler = CleanerBatchHandlers.Create(_root, reboot,
                new FakeDism(), () => Now)
                .Single(h => h.ActionId
                    == CleanerBatchHandlers.SystemPurgeActionId);

            BatchStep Step(string wire, Dictionary<string, JsonElement> p)
                => new BatchStep("s1",
                    CleanerBatchHandlers.SystemPurgeActionId,
                    "clean:" + wire, new StateValue.Text("0:0"), p);
            Dictionary<string, JsonElement> Params(string wire) => new()
            {
                ["category"] = JsonSerializer.SerializeToElement(wire),
                ["cutoffHours"] = JsonSerializer.SerializeToElement(24),
                ["scannedAtUtc"] = JsonSerializer.SerializeToElement(
                    Now.ToString("o"))
            };

            Assert.False(handler.ValidateParameters(
                Step("update-download", Params("update-download")),
                out string rebootError));
            Assert.Contains("Reboot pending", rebootError);
            Assert.False(handler.ValidateParameters(
                Step("evil", Params("evil")), out _));
            var withPath = Params("win-temp");
            withPath["path"] = JsonSerializer.SerializeToElement(
                @"C:\Windows\System32");
            Assert.False(handler.ValidateParameters(
                Step("win-temp", withPath), out _));
            reboot.Pending = false;
            Assert.True(handler.ValidateParameters(
                Step("win-temp", Params("win-temp")), out _));
        }

        [Fact]
        public void SystemPurge_DeletesOnlyFingerprintedEligible()
        {
            string old = Seed(@"Windows\Temp\old.tmp", 48);
            string readyBoot = Seed(
                @"Windows\Prefetch\ReadyBoot\boot.pf", 48);
            string prefetch = Seed(@"Windows\Prefetch\app.pf", 48);
            var handler = CleanerBatchHandlers.Create(_root,
                new FakeRebootProbe(), new FakeDism(), () => Now)
                .Single(h => h.ActionId
                    == CleanerBatchHandlers.SystemPurgeActionId);
            BatchStep StepFor(string wire) => new BatchStep("s1",
                CleanerBatchHandlers.SystemPurgeActionId, "clean:" + wire,
                new StateValue.Text("0:0"),
                new Dictionary<string, JsonElement>
                {
                    ["category"] = JsonSerializer.SerializeToElement(wire),
                    ["cutoffHours"] = JsonSerializer.SerializeToElement(24),
                    ["scannedAtUtc"] = JsonSerializer.SerializeToElement(
                        Now.ToString("o"))
                });
            handler.Apply(StepFor("win-temp"));
            // Prefetch/WER were removed from the catalog and wire
            // enum after Gemini review: rejected, never deleted.
            Assert.False(handler.ValidateParameters(
                StepFor("prefetch"), out _));
            Assert.False(handler.ValidateParameters(
                StepFor("wer-system"), out _));
            Assert.False(File.Exists(old));
            Assert.True(File.Exists(prefetch));
            Assert.True(File.Exists(readyBoot));
        }

        [Fact]
        public void Dism_RejectsResetBaseAndFreeMode_FixedPath()
        {
            var dism = new FakeDism();
            var handler = CleanerBatchHandlers.Create(_root,
                new FakeRebootProbe(), dism, () => Now)
                .Single(h => h.ActionId
                    == CleanerBatchHandlers.DismActionId);
            BatchStep StepFor(string mode) => new BatchStep("s1",
                CleanerBatchHandlers.DismActionId, "clean:dism-" + mode,
                new StateValue.Missing(),
                new Dictionary<string, JsonElement>
                {
                    ["mode"] = JsonSerializer.SerializeToElement(mode)
                });
            Assert.False(handler.ValidateParameters(
                StepFor("cleanup /ResetBase"), out _));
            Assert.True(handler.ValidateParameters(
                StepFor("analyze"), out _));
            handler.Apply(StepFor("analyze"));
            Assert.Equal(new[] { "analyze" }, dism.Modes);
            Assert.EndsWith(@"System32\dism.exe",
                WindowsDismRunner.DismPath,
                StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ResetBase",
                WindowsDismRunner.ArgumentsFor("cleanup"));
        }

        [Fact]
        public void ProductionRegistry_ExactlySevenApprovedActions()
        {
            var ids = BatchActionAllowlist.ProductionActionIds;
            Assert.Equal(7, ids.Count);
            Assert.Contains(CleanerBatchHandlers.SystemPurgeActionId, ids);
            Assert.Contains(CleanerBatchHandlers.DismActionId, ids);
            Assert.DoesNotContain(ids, id => id.StartsWith(
                "batch.test.", StringComparison.Ordinal));
        }

        [Fact]
        public void ViewModel_NoConfigureAwaitFalse()
        {
            string source = File.ReadAllText(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "..",
                "ViewModels", "SmartCleanerViewModel.cs"));
            Assert.DoesNotContain("ConfigureAwait(false)", source);
        }

        [Fact]
        public async Task SelectionChange_InvalidatesPreview()
        {
            Seed(@"Local\Temp\a.tmp", 48);
            var catalog = Catalog();
            var vm = new SmartCleanerViewModel(catalog,
                Scanner(), new CleanerExecutor(
                    Engine(new PrivacyTraces(new FakePrivacyStore())),
                    browserProbe: new FakeBrowserProbe(),
                    recycleBin: new FakeRecycleBin(),
                    privacy: new PrivacyTraces(new FakePrivacyStore()),
                    clock: () => Now));
            await vm.ScanAsync();
            Assert.True(vm.HasPreview);
            var row = vm.Rows.First(r => r.IsSelected);
            row.IsSelected = false;
            Assert.False(vm.HasPreview);
        }

        [Fact]
        public async Task CookiesHistory_SingleFileRootExecutes()
        {
            string cookies = Seed(
                @"Local\Google\Chrome\User Data\Default\Network\Cookies", 1);
            var privacy = new PrivacyTraces(new FakePrivacyStore());
            var preview = await Scanner(privacy: privacy).ScanAsync(
                new[] { CleanerCategoryId.CookiesHistoryChrome });
            Assert.Equal(1, preview.TotalFiles);
            var executor = new CleanerExecutor(Engine(privacy),
                browserProbe: new FakeBrowserProbe(),
                recycleBin: new FakeRecycleBin(), privacy: privacy,
                clock: () => Now);
            var result = await executor.ExecuteAsync(preview);
            Assert.Equal(CleanerApplyStatus.Applied, result.Status);
            Assert.False(File.Exists(cookies));
        }

        [Fact]
        public async Task RecentJump_DirectDeleteNoQuarantine()
        {
            string recent = Seed(
                @"Roaming\Microsoft\Windows\Recent\doc.lnk", 1);
            var privacy = new PrivacyTraces(new FakePrivacyStore());
            var preview = await Scanner(privacy: privacy).ScanAsync(
                new[] { CleanerCategoryId.RecentJumpLists });
            var executor = new CleanerExecutor(Engine(privacy),
                browserProbe: new FakeBrowserProbe(),
                recycleBin: new FakeRecycleBin(), privacy: privacy,
                clock: () => Now);
            var result = await executor.ExecuteAsync(preview);
            Assert.Equal(CleanerApplyStatus.Applied, result.Status);
            Assert.False(File.Exists(recent));
        }
    }
}
