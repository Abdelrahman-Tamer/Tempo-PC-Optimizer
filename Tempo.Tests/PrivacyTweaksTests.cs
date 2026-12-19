using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Win32;
using Tempo.Services.Elevation;
using Tempo.Services.Optimization.Privacy;
using Tempo.Services.Optimization.Transactions;
using Tempo.ViewModels;
using Xunit;

namespace Tempo.Tests
{
    // Slice 5: Privacy & Tweaks Switchboard. Deterministic fake
    // registry store; no real registry, UAC, or policy is touched.
    public class PrivacyTweaksTests : IDisposable
    {
        private readonly string _root;
        private readonly string _mutexName;

        public PrivacyTweaksTests()
        {
            _root = Path.Combine(Path.GetTempPath(),
                "tempo-privacy-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            _mutexName = "Local\\Tempo.PrivacyTests."
                + Guid.NewGuid().ToString("N");
        }

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }

        private sealed class FakeStore : ITweakRegistryStore
        {
            internal Dictionary<string, string> Values { get; }
                = new Dictionary<string, string>(
                    StringComparer.OrdinalIgnoreCase);

            private static string Key(RegistryHive hive, string subKey,
                string name) => hive + "|" + subKey + "|" + name;

            internal void Seed(RegistryHive hive, string subKey,
                string name, string encoded)
                => Values[Key(hive, subKey, name)] = encoded;

            internal string? Peek(RegistryHive hive, string subKey,
                string name)
                => Values.TryGetValue(Key(hive, subKey, name),
                    out var value) ? value : null;

            public string? Read(RegistryHive hive, string subKey,
                string name) => Peek(hive, subKey, name);

            public void Write(RegistryHive hive, string subKey,
                string name, string? encoded)
            {
                if (encoded == null)
                    Values.Remove(Key(hive, subKey, name));
                else
                    Values[Key(hive, subKey, name)] = encoded;
            }
        }

        private sealed class FakeRestorePoints : IRestorePointService
        {
            public RestorePointOutcome TryBegin(string description)
                => new RestorePointOutcome(
                    RestorePointStatus.CreatedOrRecent, 7);
            public void TryEnd(long sequenceNumber) { }
        }

        private OptimizationTransactionEngine Engine(FakeStore store)
            => new OptimizationTransactionEngine(
                PrivacyStateRestorers.CreateAll(store,
                    new BatchLauncher(_root), () => { }),
                new FakeRestorePoints(),
                Path.Combine(_root, "ledger"), _mutexName);

        private TweakExecutor Executor(FakeStore store,
            OptimizationTransactionEngine? engine = null)
            => new TweakExecutor(engine ?? Engine(store),
                new BatchLauncher(_root), store, () => { });

        private static BatchStep Step(string targetId, string mode,
            IReadOnlyDictionary<string, string?> desired,
            StateValue? expectedBefore = null,
            Dictionary<string, JsonElement>? parameters = null)
        {
            parameters ??= new Dictionary<string, JsonElement>(
                PrivacyBatchParametersForTest(targetId, mode, desired));
            return new BatchStep("s1",
                BatchActionAllowlist.PrivacySystemTweakActionId,
                targetId, expectedBefore ?? new StateValue.Missing(),
                parameters);
        }

        private static IReadOnlyDictionary<string, JsonElement>
            PrivacyBatchParametersForTest(string tweakId, string mode,
                IReadOnlyDictionary<string, string?> desired)
        {
            JsonElement Element(string json)
                => JsonDocument.Parse(json).RootElement.Clone();
            return new Dictionary<string, JsonElement>(
                StringComparer.Ordinal)
            {
                ["tweakId"] = Element(JsonSerializer.Serialize(tweakId)),
                ["mode"] = Element(JsonSerializer.Serialize(mode)),
                ["desiredState"] = Element(JsonSerializer.Serialize(
                    TweakSnapshotCodec.Encode(desired)))
            };
        }

        private static Dictionary<string, string?> Desired(
            string name, string? value)
            => new Dictionary<string, string?> { [name] = value };

        [Fact]
        public void Catalog_ExactlyEightHonestTweaks_NoBannedPaths()
        {
            Assert.Equal(8, TweakCatalog.All.Count);
            Assert.Equal(3, TweakCatalog.All.Count(t =>
                t.Scope == TweakScope.System));
            string catalog = string.Join("\n", TweakCatalog.All
                .SelectMany(t => t.Values)
                .Select(v => v.SubKey + "|" + v.Name));
            foreach (string banned in new[]
                     {
                         "Defender", "SmartScreen", "WindowsUpdate",
                         "Pagefile", "Tcpip", "CurrentControlSet",
                         "FontSmoothing", "Thumbnail", "VisualFXSetting",
                         "UserPreferencesMask", "DiagTrack"
                     })
            {
                Assert.DoesNotContain(banned, catalog,
                    StringComparison.OrdinalIgnoreCase);
            }
            var telemetry = TweakCatalog.FindSystem(
                TweakCatalog.TelemetryId)!;
            Assert.Equal("D:1", telemetry.Values[0].AppliedEncoded);
            var visual = TweakCatalog.Find(
                TweakCatalog.VisualEffectsId)!;
            Assert.Contains(visual.Values,
                v => v.Name == "MinAnimate"
                    && v.AppliedEncoded == "S:0");
            Assert.Contains(visual.Values,
                v => v.Name == "EnableTransparency"
                    && v.AppliedEncoded == "D:0");
        }

        [Fact]
        public void ProductionRegistry_ExactlyEightApprovedActions()
        {
            var ids = BatchActionAllowlist.ProductionActionIds;
            Assert.Equal(8, ids.Count);
            Assert.Contains(
                BatchActionAllowlist.PrivacySystemTweakActionId, ids);
            Assert.Equal("privacy.system-tweak.set",
                BatchActionAllowlist.PrivacySystemTweakActionId);
            Assert.DoesNotContain(ids, id => id.StartsWith(
                "batch.test.", StringComparison.Ordinal));
        }

        [Fact]
        public void Handler_ApplyValuesFixed_RestoreRangesClosed()
        {
            var store = new FakeStore();
            var handler = PrivacyBatchHandlers.Create(store)[0];

            // Telemetry apply must be exactly 1, never 0.
            Assert.False(handler.ValidateParameters(Step(
                TweakCatalog.TelemetryId, "apply",
                Desired("AllowTelemetry", "D:0")), out _));
            Assert.True(handler.ValidateParameters(Step(
                TweakCatalog.TelemetryId, "apply",
                Desired("AllowTelemetry", "D:1")), out _));
            // Restore range 0-3 only.
            Assert.True(handler.ValidateParameters(Step(
                TweakCatalog.TelemetryId, "restore",
                Desired("AllowTelemetry", "D:3")), out _));
            Assert.True(handler.ValidateParameters(Step(
                TweakCatalog.TelemetryId, "restore",
                Desired("AllowTelemetry", null)), out _));
            Assert.False(handler.ValidateParameters(Step(
                TweakCatalog.TelemetryId, "restore",
                Desired("AllowTelemetry", "D:4")), out _));
            Assert.False(handler.ValidateParameters(Step(
                TweakCatalog.TelemetryId, "restore",
                Desired("AllowTelemetry", "S:1")), out _));
            // Delivery Optimization restore set is closed.
            Assert.True(handler.ValidateParameters(Step(
                TweakCatalog.DeliveryOptimizationId, "restore",
                Desired("DODownloadMode", "D:100")), out _));
            Assert.False(handler.ValidateParameters(Step(
                TweakCatalog.DeliveryOptimizationId, "restore",
                Desired("DODownloadMode", "D:4")), out _));
            // Activity needs both fixed keys, 0/1 only.
            Assert.False(handler.ValidateParameters(Step(
                TweakCatalog.ActivityHistoryId, "apply",
                Desired("PublishUserActivities", "D:0")), out _));
            Assert.False(handler.ValidateParameters(Step(
                TweakCatalog.ActivityHistoryId, "restore",
                new Dictionary<string, string?>
                {
                    ["PublishUserActivities"] = "D:2",
                    ["UploadUserActivities"] = "D:0"
                }), out _));
            // Unknown target, extra/free-path parameter, bad mode.
            Assert.False(handler.ValidateParameters(Step(
                "disable-defender", "apply",
                Desired("AllowTelemetry", "D:1")), out _));
            var withPath = new Dictionary<string, JsonElement>(
                PrivacyBatchParametersForTest(
                    TweakCatalog.TelemetryId, "apply",
                    Desired("AllowTelemetry", "D:1")))
            {
                ["path"] = JsonDocument.Parse(
                    "\"SOFTWARE\\\\Policies\"").RootElement.Clone()
            };
            Assert.False(handler.ValidateParameters(Step(
                TweakCatalog.TelemetryId, "apply",
                Desired("AllowTelemetry", "D:1"),
                parameters: withPath), out _));
            Assert.False(handler.ValidateParameters(Step(
                TweakCatalog.TelemetryId, "delete",
                Desired("AllowTelemetry", "D:1")), out _));
        }

        [Fact]
        public void Handler_CaptureBeforeActual_ApplyAndRestoreMissing()
        {
            var store = new FakeStore();
            var handler = PrivacyBatchHandlers.Create(store)[0];
            var tweak = TweakCatalog.FindSystem(
                TweakCatalog.TelemetryId)!;
            var spec = tweak.Values[0];

            Assert.IsType<StateValue.Missing>(handler.CaptureBefore(
                Step(tweak.Id, "apply",
                    Desired("AllowTelemetry", "D:1"))));
            var after = handler.Apply(Step(tweak.Id, "apply",
                Desired("AllowTelemetry", "D:1")));
            Assert.Equal("D:1",
                store.Peek(spec.Hive, spec.SubKey, spec.Name));
            Assert.IsType<StateValue.Text>(after);
            var captured = handler.CaptureBefore(Step(tweak.Id,
                "restore", Desired("AllowTelemetry", null)));
            Assert.Equal(after, captured);

            handler.Apply(Step(tweak.Id, "restore",
                Desired("AllowTelemetry", null)));
            Assert.Null(store.Peek(spec.Hive, spec.SubKey, spec.Name));

            // Restore of a documented original writes it back exactly.
            handler.Apply(Step(tweak.Id, "restore",
                Desired("AllowTelemetry", "D:3")));
            Assert.Equal("D:3",
                store.Peek(spec.Hive, spec.SubKey, spec.Name));
        }

        [Fact]
        public void RegistryCodec_HighBit_RoundTripsInvariantUnderArabicCulture()
        {
            var previous = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = new CultureInfo("ar-EG");

                string dword = WindowsTweakRegistryStore.EncodeValue(
                    RegistryValueKind.DWord, -1);
                string qword = WindowsTweakRegistryStore.EncodeValue(
                    RegistryValueKind.QWord, -1L);

                Assert.Equal("D:4294967295", dword);
                Assert.Equal("Q:-1", qword);

                var decodedDword =
                    WindowsTweakRegistryStore.DecodeValue(dword);
                Assert.Equal(RegistryValueKind.DWord, decodedDword.Kind);
                Assert.Equal(-1, decodedDword.Value);

                var decodedQword =
                    WindowsTweakRegistryStore.DecodeValue(qword);
                Assert.Equal(RegistryValueKind.QWord, decodedQword.Kind);
                Assert.Equal(-1L, decodedQword.Value);

                // Snapshots recorded by the pre-fix signed DWord
                // reader must still roll back to the same bytes.
                Assert.Equal(-1, WindowsTweakRegistryStore
                    .DecodeValue("D:-1").Value);
            }
            finally
            {
                CultureInfo.CurrentCulture = previous;
            }
        }

        [Fact]
        public async Task States_ClassificationAndPolicyOverrides()
        {
            var store = new FakeStore();
            var executor = Executor(store);
            var states = await executor.ReadStatesAsync();
            Assert.All(states, s => Assert.Equal(
                TweakStateKind.NotApplied, s.Kind));

            // External policy value (not Tempo's): read-only even
            // when it already equals the applied value.
            var telemetry = TweakCatalog.FindSystem(
                TweakCatalog.TelemetryId)!;
            store.Seed(telemetry.Values[0].Hive,
                telemetry.Values[0].SubKey, "AllowTelemetry", "D:1");
            var delivery = TweakCatalog.FindSystem(
                TweakCatalog.DeliveryOptimizationId)!;
            store.Seed(delivery.Values[0].Hive,
                delivery.Values[0].SubKey, "DODownloadMode", "D:2");
            // HKLM policy overrides for user tweaks.
            store.Seed(RegistryHive.LocalMachine,
                @"SOFTWARE\Policies\Microsoft\Windows\AppPrivacy",
                "LetAppsRunInBackground", "D:2");
            store.Seed(RegistryHive.LocalMachine,
                @"SOFTWARE\Policies\Microsoft\Windows\AdvertisingInfo",
                "DisabledByGroupPolicy", "D:1");
            // Custom user value and applied user value.
            var tailored = TweakCatalog.Find(
                TweakCatalog.TailoredExperiencesId)!;
            store.Seed(tailored.Values[0].Hive,
                tailored.Values[0].SubKey,
                tailored.Values[0].Name, "D:5");
            var appLaunch = TweakCatalog.Find(
                TweakCatalog.AppLaunchTrackingId)!;
            store.Seed(appLaunch.Values[0].Hive,
                appLaunch.Values[0].SubKey,
                appLaunch.Values[0].Name, "D:0");

            states = await executor.ReadStatesAsync();
            TweakStateKind Kind(string id)
                => states.First(s => s.Tweak.Id == id).Kind;
            Assert.Equal(TweakStateKind.ManagedByPolicy,
                Kind(TweakCatalog.TelemetryId));
            Assert.Equal(TweakStateKind.ManagedByPolicy,
                Kind(TweakCatalog.DeliveryOptimizationId));
            Assert.Equal(TweakStateKind.ManagedByPolicy,
                Kind(TweakCatalog.BackgroundUwpId));
            Assert.Equal(TweakStateKind.ManagedByPolicy,
                Kind(TweakCatalog.AdvertisingIdId));
            Assert.Equal(TweakStateKind.Custom,
                Kind(TweakCatalog.TailoredExperiencesId));
            Assert.Equal(TweakStateKind.Applied,
                Kind(TweakCatalog.AppLaunchTrackingId));
            Assert.Equal(TweakStateKind.NotApplied,
                Kind(TweakCatalog.ActivityHistoryId));

            // LetAppsRunInBackground 0 = user in control, not managed.
            store.Seed(RegistryHive.LocalMachine,
                @"SOFTWARE\Policies\Microsoft\Windows\AppPrivacy",
                "LetAppsRunInBackground", "D:0");
            states = await executor.ReadStatesAsync();
            Assert.Equal(TweakStateKind.NotApplied,
                Kind(TweakCatalog.BackgroundUwpId));
        }

        [Fact]
        public async Task States_TempoOwnedSystemTweakIsApplied()
        {
            var store = new FakeStore();
            var engine = Engine(store);
            var executor = Executor(store, engine);
            var telemetry = TweakCatalog.FindSystem(
                TweakCatalog.TelemetryId)!;
            store.Seed(telemetry.Values[0].Hive,
                telemetry.Values[0].SubKey, "AllowTelemetry", "D:1");
            // Ledger proves Tempo wrote it: applied, not external.
            await using (var scope = await engine.BeginAsync(
                new TransactionRequest("TxTitlePrivacyTweaks", null,
                    "Slice5",
                    RestorePointMode: RestorePointMode.NotRequested)))
            {
                await scope.RecordAsync(new StateChangeEntry(
                    BatchActionAllowlist.PrivacySystemTweakActionId,
                    telemetry.Id, new StateValue.Missing(), null,
                    IsReversible: true, DateTimeOffset.UtcNow));
                await scope.MarkAppliedAsync(
                    BatchActionAllowlist.PrivacySystemTweakActionId,
                    telemetry.Id,
                    new TweakSnapshot(telemetry,
                        TweakSnapshotCodec.AppliedValues(telemetry))
                        .ToStateValue());
                await scope.CommitAsync();
            }
            var states = await executor.ReadStatesAsync();
            Assert.Equal(TweakStateKind.Applied, states.First(s =>
                s.Tweak.Id == telemetry.Id).Kind);
        }

        [Fact]
        public async Task UserApply_RollbackRestoresBytesKindsAndMissing()
        {
            var store = new FakeStore();
            var engine = Engine(store);
            var executor = Executor(store, engine);
            // Custom originals: String MinAnimate "1", high-bit DWord
            // transparency, TaskbarAnimations missing.
            var visual = TweakCatalog.Find(
                TweakCatalog.VisualEffectsId)!;
            foreach (var spec in visual.Values)
            {
                if (spec.Name == "MinAnimate")
                    store.Seed(spec.Hive, spec.SubKey, spec.Name, "S:1");
                if (spec.Name == "EnableTransparency")
                    store.Seed(spec.Hive, spec.SubKey, spec.Name,
                        "D:4294967295");
            }
            var states = await executor.ReadStatesAsync();
            var preview = executor.Preview(states,
                new[] { visual.Id });
            Assert.Single(preview.Lines);
            Assert.Contains(preview.Lines[0].DiffLines,
                line => line.Contains("MinAnimate: 1 -> 0"));
            var result = await executor.ApplyAsync(preview);
            Assert.Equal(TweakApplyStatus.Applied, result.Status);
            foreach (var spec in visual.Values)
            {
                Assert.Equal(spec.AppliedEncoded,
                    store.Peek(spec.Hive, spec.SubKey, spec.Name));
            }

            var rollback = await engine.RollbackAsync(
                result.TransactionId!.Value);
            Assert.Equal(TransactionStatus.RolledBack, rollback.Status);
            foreach (var spec in visual.Values)
            {
                string? expected = spec.Name switch
                {
                    "MinAnimate" => "S:1",
                    "EnableTransparency" => "D:4294967295",
                    _ => null
                };
                Assert.Equal(expected,
                    store.Peek(spec.Hive, spec.SubKey, spec.Name));
            }
        }

        [Fact]
        public async Task Preview_ShortCustomValueDoesNotCrashDisplay()
        {
            var store = new FakeStore();
            var executor = Executor(store);
            var advertising = TweakCatalog.Find(
                TweakCatalog.AdvertisingIdId)!;
            store.Seed(advertising.Values[0].Hive,
                advertising.Values[0].SubKey,
                advertising.Values[0].Name, "x");

            var states = await executor.ReadStatesAsync();
            var preview = executor.Preview(states,
                new[] { advertising.Id });

            Assert.Contains(preview.Lines[0].DiffLines,
                line => line.Contains("Enabled: x -> 0"));
        }

        [Fact]
        public async Task Apply_StalePreviewAndManagedAreRejected()
        {
            var store = new FakeStore();
            var executor = Executor(store);
            var states = await executor.ReadStatesAsync();
            var preview = executor.Preview(states,
                new[] { TweakCatalog.AdvertisingIdId });
            var advertising = TweakCatalog.Find(
                TweakCatalog.AdvertisingIdId)!;
            store.Seed(advertising.Values[0].Hive,
                advertising.Values[0].SubKey,
                advertising.Values[0].Name, "D:1");
            var stale = await executor.ApplyAsync(preview);
            Assert.Equal(TweakApplyStatus.Rejected, stale.Status);
            Assert.Equal("D:1", store.Peek(advertising.Values[0].Hive,
                advertising.Values[0].SubKey,
                advertising.Values[0].Name));

            // Managed tweaks never enter a preview.
            store.Seed(RegistryHive.LocalMachine,
                @"SOFTWARE\Policies\Microsoft\Windows\AdvertisingInfo",
                "DisabledByGroupPolicy", "D:0");
            states = await executor.ReadStatesAsync();
            var managedPreview = executor.Preview(states,
                new[] { TweakCatalog.AdvertisingIdId });
            Assert.True(managedPreview.IsEmpty);
        }

        [Fact]
        public async Task ViewModel_PreviewInvalidationAndNoConfigureAwait()
        {
            var store = new FakeStore();
            var vm = new PrivacyTweaksViewModel(Executor(store));
            await vm.RefreshAsync();
            Assert.Equal(8, vm.Rows.Count);
            var row = vm.Rows.First(r =>
                r.Tweak.Id == TweakCatalog.AdvertisingIdId);
            row.IsSelected = true;
            vm.BuildPreview();
            Assert.True(vm.HasPreview);
            row.IsSelected = false;
            Assert.False(vm.HasPreview);

            foreach (string file in new[]
                     {
                         "PrivacyTweaksViewModel.cs",
                         "RestoreHistoryViewModel.cs"
                     })
            {
                string source = File.ReadAllText(Path.Combine(
                    AppContext.BaseDirectory, "..", "..", "..", "..",
                    "ViewModels", file));
                Assert.DoesNotContain("ConfigureAwait(false)", source);
            }
        }

        [Fact]
        public void Strings_ArEnParity()
        {
            string RepoFile(params string[] parts)
                => File.ReadAllText(Path.Combine(
                    new[] { AppContext.BaseDirectory, "..", "..", "..",
                        ".." }.Concat(parts).ToArray()));
            HashSet<string> Keys(string xaml)
                => new HashSet<string>(System.Text.RegularExpressions
                    .Regex.Matches(xaml, "x:Key=\"([^\"]+)\"")
                    .Select(m => m.Groups[1].Value));
            var en = Keys(RepoFile("Resources", "Strings.en.xaml"));
            var ar = Keys(RepoFile("Resources", "Strings.ar.xaml"));
            Assert.Equal(en, ar);
            Assert.Contains("PrivacyTitle", en);
            Assert.Contains("TxTitlePrivacyTweaks", en);
        }
    }
}
