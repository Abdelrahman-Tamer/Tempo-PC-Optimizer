using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Tempo.Services;
using Tempo.Services.Elevation;
using Tempo.Services.Optimization.Transactions;
using Tempo.Services.Safety;
using Tempo.ViewModels;
using Xunit;

namespace Tempo.Tests
{
    public class TuneViewModelTests : IDisposable
    {
        private readonly string _tempDir;

        public TuneViewModelTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "tempo-tune-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }

        private sealed class FakePreviewHost : ITunePreviewHost
        {
            public bool ConfirmResult { get; set; } = true;
            public int Calls { get; private set; }
            public string? LastTitle { get; private set; }
            public string? LastTokenHash { get; private set; }

            public Task<bool> ConfirmPreviewAsync(
                string title,
                string badgeText,
                string summaryBody,
                OperationPreview preview,
                bool isWarning,
                CancellationToken ct = default)
            {
                Calls++;
                LastTitle = title;
                LastTokenHash = preview.Token.Sha256Hash;
                return Task.FromResult(ConfirmResult);
            }
        }

        private sealed class FakePrivacyAdapter : ITunePrivacyAdapter
        {
            public int ApplyCalls { get; private set; }
            public int HklmCalls { get; private set; }
            public Dictionary<string, (bool IsEnabled, StateValue State)> States { get; } = new(StringComparer.Ordinal);

            public FakePrivacyAdapter()
            {
                // 5 HKCU + 3 HKLM = 8
                States["advertising-id-off"] = (false, new StateValue.Missing());
                States["tailored-experiences-off"] = (false, new StateValue.Text("{\"TailoredExperiencesWithDiagnosticDataEnabled\":\"D:1\"}"));
                States["start-bing-search-off"] = (false, new StateValue.Missing());
                States["feedback-frequency-never"] = (false, new StateValue.Missing());
                States["tips-and-lockscreen-off"] = (false, new StateValue.Missing());
                States["telemetry-required-only"] = (false, new StateValue.Text("{\"AllowTelemetry\":\"D:3\"}"));
                States["delivery-optimization-no-peering"] = (false, new StateValue.Missing());
                States["activity-history-off"] = (false, new StateValue.Missing());
            }

            public Task<IReadOnlyList<PrivacyTweakModel>> LoadPrivacyTweaksAsync(bool isPortableMode, CancellationToken ct = default)
            {
                var defs = TuneViewModel.BuildDefaultPrivacyDefinitions();
                var list = defs.Select(d =>
                {
                    var st = States[d.TweakId];
                    return d.ToModel(st.IsEnabled, st.State, isPortableMode);
                }).ToList();
                return Task.FromResult<IReadOnlyList<PrivacyTweakModel>>(list);
            }

            public Task<TuneOperationOutcome> SetPrivacyTweakAsync(
                PrivacyTweakModel tweak,
                bool enablePrivacy,
                OperationPreview approvedPreview,
                bool isPortableMode,
                CancellationToken ct = default)
            {
                ApplyCalls++;
                if (tweak.IsMachineScope)
                    HklmCalls++;

                if (tweak.IsMachineScope && isPortableMode)
                    return Task.FromResult(new TuneOperationOutcome(false, Array.Empty<TransactionRecord>(), "Disabled in Portable mode."));

                var before = States[tweak.TweakId].State;
                StateValue after = enablePrivacy
                    ? new StateValue.Text($"{{\"{tweak.TweakId}\":\"applied\"}}")
                    : new StateValue.Missing();
                States[tweak.TweakId] = (enablePrivacy, after);

                var tx = new TransactionRecord(
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    DateTimeOffset.UtcNow,
                    "tune.privacy",
                    tweak.TweakId,
                    tweak.IsMachineScope ? BatchActionAllowlist.PrivacySystemTweakActionId : TuneConstants.PrivacyHkcuActionId,
                    tweak.TitleEn,
                    before,
                    after,
                    IsReversible: true,
                    TransactionRecordStatus.Applied,
                    Metadata: new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["tweakId"] = tweak.TweakId,
                        ["scope"] = tweak.IsMachineScope ? "machine" : "user"
                    });

                return Task.FromResult(new TuneOperationOutcome(true, new[] { tx }, "Applied"));
            }

            public async Task<TuneOperationOutcome> SetPrivacyBatchAsync(
                IReadOnlyList<PrivacyTweakModel> tweaks,
                bool enablePrivacy,
                OperationPreview approvedPreview,
                bool isPortableMode,
                CancellationToken ct = default)
            {
                var records = new List<TransactionRecord>();
                foreach (var tweak in tweaks)
                {
                    var res = await SetPrivacyTweakAsync(tweak, enablePrivacy, approvedPreview, isPortableMode, ct);
                    if (res.Success)
                        records.AddRange(res.RecordedTransactions);
                }
                return new TuneOperationOutcome(records.Count > 0, records, "Batch applied");
            }
        }

        private sealed class FakeServicesAdapter : ITuneServicesAdapter
        {
            public int SetManualCalls { get; private set; }
            public Dictionary<string, string> StartTypes { get; } = new(StringComparer.OrdinalIgnoreCase);

            public FakeServicesAdapter()
            {
                foreach (var svc in TuneCatalog.SafeServices)
                    StartTypes[svc.ServiceName] = "automatic";
            }

            public Task<IReadOnlyList<SafeServiceModel>> LoadServicesAsync(bool isPortableMode, CancellationToken ct = default)
            {
                var list = TuneCatalog.SafeServices
                    .Select(s => SafeServiceModel.Create(
                        s,
                        StartTypes.TryGetValue(s.ServiceName, out string? st) ? st : "manual",
                        isRunning: true,
                        exists: StartTypes.ContainsKey(s.ServiceName),
                        isPortableMode: isPortableMode))
                    .ToList();
                return Task.FromResult<IReadOnlyList<SafeServiceModel>>(list);
            }

            public Task<TuneOperationOutcome> SetServiceManualAsync(
                SafeServiceModel service,
                OperationPreview approvedPreview,
                bool isPortableMode,
                CancellationToken ct = default)
            {
                SetManualCalls++;
                if (isPortableMode)
                    return Task.FromResult(new TuneOperationOutcome(false, Array.Empty<TransactionRecord>(), "Disabled in Portable mode."));

                string prev = StartTypes[service.ServiceName];
                StartTypes[service.ServiceName] = "manual";

                var tx = new TransactionRecord(
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    DateTimeOffset.UtcNow,
                    "tune.services",
                    service.ServiceName,
                    BatchActionAllowlist.ServiceStartupTypeActionId,
                    service.ServiceName,
                    new StateValue.Text(prev),
                    new StateValue.Text("manual"),
                    IsReversible: true,
                    TransactionRecordStatus.Applied,
                    Metadata: new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["serviceName"] = service.ServiceName
                    });

                return Task.FromResult(new TuneOperationOutcome(true, new[] { tx }, "Set to Manual"));
            }
        }

        private sealed class FakeProfilesAdapter : ITuneProfilesAdapter
        {
            public Guid BalancedGuid { get; } = new("381b4222-f694-41f0-9685-ff5bb260df2e");
            public Guid HighPerfGuid { get; } = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
            public Guid PowerSaverGuid { get; } = new("a1841308-3541-4fab-bc81-f71556f20b4a");

            public Guid ActivePowerPlanGuid { get; set; }
            public VisualEffectsPreset ActiveVisualPreset { get; set; } = VisualEffectsPreset.Balanced;
            public StateValue CurrentVisualState { get; set; } = new StateValue.Text("{\"VisualFXSetting\":\"D:0\"}");
            public int PowerPlanSwitchCalls { get; private set; }
            public int VisualFxSwitchCalls { get; private set; }

            public FakeProfilesAdapter()
            {
                ActivePowerPlanGuid = BalancedGuid;
            }

            public Task<ProfilesSnapshot> LoadProfilesSnapshotAsync(CancellationToken ct = default)
            {
                var plans = new[]
                {
                    new PowerPlanModel(BalancedGuid, "Balanced", ActivePowerPlanGuid == BalancedGuid),
                    new PowerPlanModel(HighPerfGuid, "High performance", ActivePowerPlanGuid == HighPerfGuid),
                    new PowerPlanModel(PowerSaverGuid, "Power saver", ActivePowerPlanGuid == PowerSaverGuid)
                };
                return Task.FromResult(new ProfilesSnapshot(
                    plans,
                    ActivePowerPlanGuid,
                    ActiveVisualPreset,
                    CurrentVisualState));
            }

            public Task<TuneOperationOutcome> SetPowerPlanAsync(
                PowerPlanModel targetPlan,
                OperationPreview approvedPreview,
                CancellationToken ct = default)
            {
                PowerPlanSwitchCalls++;
                var before = new StateValue.Text(ActivePowerPlanGuid.ToString("D"));
                ActivePowerPlanGuid = targetPlan.SchemeGuid;
                var after = new StateValue.Text(ActivePowerPlanGuid.ToString("D"));

                var tx = new TransactionRecord(
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    DateTimeOffset.UtcNow,
                    "tune.profiles",
                    "active-powerplan",
                    TuneConstants.PowerPlanActionId,
                    targetPlan.FriendlyName,
                    before,
                    after,
                    IsReversible: true,
                    TransactionRecordStatus.Applied,
                    Metadata: new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["schemeGuid"] = targetPlan.SchemeGuid.ToString("D")
                    });

                return Task.FromResult(new TuneOperationOutcome(true, new[] { tx }, "Power plan switched"));
            }

            public Task<TuneOperationOutcome> SetVisualEffectsAsync(
                VisualEffectsPreset preset,
                OperationPreview approvedPreview,
                CancellationToken ct = default)
            {
                VisualFxSwitchCalls++;
                var before = CurrentVisualState;
                ActiveVisualPreset = preset;
                var after = new StateValue.Text($"{{\"VisualFXSetting\":\"D:{(int)preset}\"}}");
                CurrentVisualState = after;

                var tx = new TransactionRecord(
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    DateTimeOffset.UtcNow,
                    "tune.profiles",
                    "visual-fx",
                    TuneConstants.VisualFxActionId,
                    preset.ToString(),
                    before,
                    after,
                    IsReversible: true,
                    TransactionRecordStatus.Applied);

                return Task.FromResult(new TuneOperationOutcome(true, new[] { tx }, "Visual FX updated"));
            }
        }

        private sealed class FakeTuneTransactionAdapter : ITuneTransactionAdapter
        {
            public List<TransactionRecord> Records { get; } = new();

            public Task RecordBatchAsync(IEnumerable<TransactionRecord> records, CancellationToken ct = default)
            {
                Records.AddRange(records);
                return Task.CompletedTask;
            }

            public Task<IReadOnlyList<TransactionRecord>> GetActiveTransactionsAsync(string? categoryPrefix = null, CancellationToken ct = default)
            {
                var q = Records.Where(r => r.IsReversible && r.Status == TransactionRecordStatus.Applied);
                if (!string.IsNullOrEmpty(categoryPrefix))
                    q = q.Where(r => r.Category.StartsWith(categoryPrefix, StringComparison.Ordinal));
                return Task.FromResult<IReadOnlyList<TransactionRecord>>(q.Reverse().ToList());
            }

            public Task<RollbackExecutionResult> RollbackTransactionAsync(Guid transactionId, CancellationToken ct = default)
            {
                int idx = Records.FindIndex(r => r.TransactionId == transactionId);
                if (idx < 0)
                    return Task.FromResult(new RollbackExecutionResult(RollbackOperationStatus.NotFound, 0, 0, 0, 0, Array.Empty<Guid>(), Array.Empty<Guid>()));

                Records[idx] = Records[idx] with
                {
                    Status = TransactionRecordStatus.Restored,
                    RestoredAtUtc = DateTimeOffset.UtcNow
                };
                return Task.FromResult(new RollbackExecutionResult(RollbackOperationStatus.Succeeded, 1, 0, 0, 0, new[] { transactionId }, Array.Empty<Guid>()));
            }
        }

        private static TuneViewModel CreateSut(
            FakePrivacyAdapter? privacy = null,
            FakeServicesAdapter? services = null,
            FakeProfilesAdapter? profiles = null,
            FakeTuneTransactionAdapter? tx = null,
            FakePreviewHost? previewHost = null,
            bool isPortable = false)
        {
            return new TuneViewModel(
                new PreviewContractEngine(),
                privacy ?? new FakePrivacyAdapter(),
                services ?? new FakeServicesAdapter(),
                profiles ?? new FakeProfilesAdapter(),
                tx ?? new FakeTuneTransactionAdapter(),
                previewHost ?? new FakePreviewHost(),
                isPortableProvider: () => isPortable);
        }

        [Fact]
        public async Task Privacy_HasExactEightTweaks_CancelCausesZeroMutation_AndBeforeStateLoggedReversible()
        {
            var privacy = new FakePrivacyAdapter();
            var tx = new FakeTuneTransactionAdapter();
            var host = new FakePreviewHost { ConfirmResult = false };
            var vm = CreateSut(privacy: privacy, tx: tx, previewHost: host);

            await vm.LoadAsync();
            Assert.Equal(8, vm.PrivacyTweaks.Count);
            Assert.Equal(5, vm.PrivacyTweaks.Count(t => !t.IsMachineScope));
            Assert.Equal(3, vm.PrivacyTweaks.Count(t => t.IsMachineScope));

            var adId = vm.PrivacyTweaks.First(t => t.TweakId == "advertising-id-off");
            bool cancelledOk = await vm.TogglePrivacyTweakAsync(adId, enablePrivacy: true);
            Assert.False(cancelledOk);
            Assert.Equal(0, privacy.ApplyCalls);
            Assert.Empty(tx.Records);

            host.ConfirmResult = true;
            bool appliedOk = await vm.TogglePrivacyTweakAsync(adId, enablePrivacy: true);
            Assert.True(appliedOk);
            Assert.Equal(1, privacy.ApplyCalls);
            var rec = Assert.Single(tx.Records);
            Assert.True(rec.IsReversible);
            Assert.IsType<StateValue.Missing>(rec.BeforeState);
            Assert.NotNull(rec.AfterState);
        }

        [Fact]
        public async Task Privacy_PortableMode_AllowsHkcuZeroUac_AndDisablesHklmFailClosed()
        {
            var privacy = new FakePrivacyAdapter();
            var tx = new FakeTuneTransactionAdapter();
            var vm = CreateSut(privacy: privacy, tx: tx, isPortable: true);

            await vm.LoadAsync();
            Assert.True(vm.IsPortableMode);

            var hkcuTweak = vm.PrivacyTweaks.First(t => !t.IsMachineScope);
            var hklmTweak = vm.PrivacyTweaks.First(t => t.IsMachineScope);
            Assert.True(hkcuTweak.CanToggle);
            Assert.False(hklmTweak.CanToggle);

            Assert.True(await vm.TogglePrivacyTweakAsync(hkcuTweak, enablePrivacy: true));
            Assert.False(await vm.TogglePrivacyTweakAsync(hklmTweak, enablePrivacy: true));
            Assert.Equal(0, privacy.HklmCalls);
            Assert.Single(tx.Records);
        }

        [Fact]
        public async Task Services_RejectsAll27RedListedAndDisabledOnApply_AllowsManualAndRollback_AndPortableDisables()
        {
            var services = new FakeServicesAdapter();
            var tx = new FakeTuneTransactionAdapter();
            var vm = CreateSut(services: services, tx: tx, isPortable: false);

            await vm.LoadAsync();
            Assert.Equal(TuneCatalog.SafeServices.Count, vm.SafeServices.Count);
            Assert.Empty(vm.SafeServices.Select(s => s.ServiceName).Intersect(HardcodedRedList.CriticalServices, StringComparer.OrdinalIgnoreCase));

            // All 27 critical services rejected fail-closed in ViewModel
            foreach (string critical in HardcodedRedList.CriticalServices)
            {
                var forged = new SafeServiceModel
                {
                    ServiceName = critical,
                    DisplayName = critical,
                    CurrentStartType = "automatic"
                };
                Assert.False(await vm.SetServiceManualAsync(forged));
            }
            Assert.Equal(0, services.SetManualCalls);

            // Disabled startup mode rejected fail-closed
            var spooler = vm.SafeServices.First(s => s.ServiceName == "Spooler");
            Assert.False(await vm.ValidateServiceStartupRequestAsync(spooler, "disabled"));

            // Manual succeeds and records exact BeforeState
            Assert.True(await vm.SetServiceManualAsync(spooler));
            var rec = Assert.Single(tx.Records);
            Assert.True(rec.IsReversible);
            Assert.Equal("automatic", Assert.IsType<StateValue.Text>(rec.BeforeState).Value);
            Assert.Equal("manual", Assert.IsType<StateValue.Text>(rec.AfterState).Value);

            // Rollback succeeds
            Assert.True(await vm.RestoreServiceAsync(spooler));
            Assert.Equal(TransactionRecordStatus.Restored, tx.Records[0].Status);

            // Portable mode disables services with zero mutation
            var portableVm = CreateSut(services: new FakeServicesAdapter(), isPortable: true);
            await portableVm.LoadAsync();
            Assert.All(portableVm.SafeServices, s => Assert.False(s.CanSetManual));
            Assert.False(await portableVm.SetServiceManualAsync(portableVm.SafeServices[0]));
        }

        [Fact]
        public async Task Profiles_SwitchesPowerPlanAndVisualFxWithPreviewAndUndo_ZeroPlacebo()
        {
            var profiles = new FakeProfilesAdapter();
            var tx = new FakeTuneTransactionAdapter();
            var host = new FakePreviewHost { ConfirmResult = false };
            var vm = CreateSut(profiles: profiles, tx: tx, previewHost: host);

            await vm.LoadAsync();
            var highPerf = vm.PowerPlans.First(p => p.SchemeGuid == profiles.HighPerfGuid);

            // Cancel preview = 0 mutation
            Assert.False(await vm.SelectPowerPlanAsync(highPerf));
            Assert.Equal(0, profiles.PowerPlanSwitchCalls);
            Assert.Empty(tx.Records);

            // Confirm preview = switches & logs previous GUID
            host.ConfirmResult = true;
            Assert.True(await vm.SelectPowerPlanAsync(highPerf));
            Assert.Equal(profiles.HighPerfGuid, profiles.ActivePowerPlanGuid);
            var ppTx = Assert.Single(tx.Records);
            Assert.True(ppTx.IsReversible);
            Assert.Equal(profiles.BalancedGuid.ToString("D"), Assert.IsType<StateValue.Text>(ppTx.BeforeState).Value);

            // Visual FX switch
            Assert.True(await vm.SelectVisualEffectsAsync(VisualEffectsPreset.BestPerformance));
            Assert.Equal(VisualEffectsPreset.BestPerformance, profiles.ActiveVisualPreset);
            Assert.Equal(2, tx.Records.Count);
            Assert.True(tx.Records[1].IsReversible);

            // Undo last profile change
            Assert.True(await vm.UndoLastProfileAsync());
            Assert.Equal(TransactionRecordStatus.Restored, tx.Records[1].Status);
        }

        [Fact]
        public async Task RollbackHandlers_RestorePrivacyServicesAndProfilesEndToEndViaTransactionEngine()
        {
            string ledgerPath = Path.Combine(_tempDir, "restore-ledger.json");
            var hkcuStore = new InMemoryHkcuPrivacyStore();
            var powerStore = new InMemoryPowerStore();
            var visualStore = new InMemoryVisualFxStore();
            var elevatedCalls = new List<BatchStep>();

            var handlers = TuneTransactionRollbackHandler.CreateAll(
                isPortableProvider: () => false,
                hkcuStore: hkcuStore,
                powerPlanStore: powerStore,
                visualFxStore: visualStore,
                elevatedExecutor: (steps, _) =>
                {
                    elevatedCalls.AddRange(steps);
                    return Task.FromResult(new RollbackStepResult(true));
                });

            using var engine = new OptimizationTransactionEngine(ledgerPath, handlers);

            // 1. HKCU privacy tweak originally Missing -> rollback deletes created key/value
            hkcuStore.Values["advertising-id-off"] = new StateValue.Text("{\"Enabled\":\"D:0\"}");
            var txHkcu = new TransactionRecord(
                Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow,
                "tune.privacy", "advertising-id-off", TuneConstants.PrivacyHkcuActionId,
                "Advertising ID", new StateValue.Missing(), new StateValue.Text("{\"Enabled\":\"D:0\"}"),
                true, TransactionRecordStatus.Applied);

            // 2. HKLM privacy tweak -> rollback emits privacy.system-tweak.set restore step
            var txHklm = new TransactionRecord(
                Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow,
                "tune.privacy", "telemetry-required-only", BatchActionAllowlist.PrivacySystemTweakActionId,
                "Telemetry", new StateValue.Text("{\"AllowTelemetry\":\"D:3\"}"), new StateValue.Text("{\"AllowTelemetry\":\"D:1\"}"),
                true, TransactionRecordStatus.Applied);

            // 3. Service startup type -> rollback emits services.startup-type.set restore step with original Automatic
            var txSvc = new TransactionRecord(
                Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow,
                "tune.services", "Spooler", BatchActionAllowlist.ServiceStartupTypeActionId,
                "Spooler", new StateValue.Text("automatic"), new StateValue.Text("manual"),
                true, TransactionRecordStatus.Applied);

            // 4. Power plan -> rollback restores previous GUID
            powerStore.ActiveScheme = Guid.Parse("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
            var txPower = new TransactionRecord(
                Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow,
                "tune.profiles", "active-powerplan", TuneConstants.PowerPlanActionId,
                "Power Plan", new StateValue.Text("381b4222-f694-41f0-9685-ff5bb260df2e"),
                new StateValue.Text("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c"),
                true, TransactionRecordStatus.Applied);

            // 5. Visual FX -> rollback restores previous VisualFX snapshot
            visualStore.CurrentState = new StateValue.Text("{\"VisualFXSetting\":\"D:2\"}");
            var txVisual = new TransactionRecord(
                Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow,
                "tune.profiles", "visual-fx", TuneConstants.VisualFxActionId,
                "Visual FX", new StateValue.Text("{\"VisualFXSetting\":\"D:1\"}"),
                new StateValue.Text("{\"VisualFXSetting\":\"D:2\"}"),
                true, TransactionRecordStatus.Applied);

            await engine.RecordBatchAsync(new[] { txHkcu, txHklm, txSvc, txPower, txVisual });
            var rollbackResult = await engine.RollbackAllAsync();

            Assert.Equal(RollbackOperationStatus.Succeeded, rollbackResult.Status);
            Assert.Equal(5, rollbackResult.RestoredCount);
            Assert.False(hkcuStore.Values.ContainsKey("advertising-id-off"));
            Assert.Equal(Guid.Parse("381b4222-f694-41f0-9685-ff5bb260df2e"), powerStore.ActiveScheme);
            Assert.Equal("{\"VisualFXSetting\":\"D:1\"}", Assert.IsType<StateValue.Text>(visualStore.CurrentState).Value);
            Assert.Equal(2, elevatedCalls.Count);
            Assert.Contains(elevatedCalls, s => s.ActionId == BatchActionAllowlist.PrivacySystemTweakActionId
                && s.Parameters["mode"].GetString() == "restore");
            Assert.Contains(elevatedCalls, s => s.ActionId == BatchActionAllowlist.ServiceStartupTypeActionId
                && s.Parameters["mode"].GetString() == "restore"
                && s.Parameters["desiredState"].GetString() == "automatic");
        }

        private sealed class InMemoryHkcuPrivacyStore : IHkcuPrivacyStore
        {
            public Dictionary<string, StateValue> Values { get; } = new(StringComparer.Ordinal);
            public void RestoreSnapshot(string tweakId, StateValue beforeState)
            {
                if (beforeState is StateValue.Missing)
                    Values.Remove(tweakId);
                else
                    Values[tweakId] = beforeState;
            }
        }

        private sealed class InMemoryPowerStore : IPowerPlanStore
        {
            public Guid ActiveScheme { get; set; }
            public bool SetActiveScheme(Guid guid) { ActiveScheme = guid; return true; }
        }

        private sealed class InMemoryVisualFxStore : IVisualFxStore
        {
            public StateValue CurrentState { get; set; } = new StateValue.Missing();
            public bool RestoreSnapshot(StateValue beforeState) { CurrentState = beforeState; return true; }
        }
    }
}
