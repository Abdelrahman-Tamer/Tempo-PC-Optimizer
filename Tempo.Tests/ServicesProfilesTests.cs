using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Tempo.Services.Elevation;
using Tempo.Services.Optimization.Debloat;
using Tempo.Services.Optimization.Privacy;
using Tempo.Services.Optimization.Profiles;
using Tempo.Services.Optimization.Services;
using Tempo.Services.Optimization.Transactions;
using Tempo.ViewModels;
using Xunit;

namespace Tempo.Tests
{
    // Slice 6: Safe Services, Debloater & Profiles. Deterministic
    // fakes; no real SCM, PowerShell, registry, or UAC is touched.
    public class ServicesProfilesTests : IDisposable
    {
        private readonly string _root;
        private readonly string _mutexName;

        public ServicesProfilesTests()
        {
            _root = Path.Combine(Path.GetTempPath(),
                "tempo-services-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            _mutexName = "Local\\Tempo.ServicesTests."
                + Guid.NewGuid().ToString("N");
        }

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }

        private sealed class FakeServices : IServiceStore
        {
            internal Dictionary<string, ServiceSnapshot> State { get; }
                = new Dictionary<string, ServiceSnapshot>(
                    StringComparer.Ordinal);

            internal void Seed(string name,
                ServiceStartupType? type, bool running = false,
                params string[] dependents)
                => State[name] = new ServiceSnapshot(name, true, type,
                    running, dependents);

            public ServiceSnapshot Read(string serviceName)
                => State.TryGetValue(serviceName, out var snapshot)
                    ? snapshot
                    : ServiceSnapshot.Missing(serviceName);

            public void SetStartupType(string serviceName,
                ServiceStartupType startupType)
            {
                var current = Read(serviceName);
                State[serviceName] = current with
                {
                    StartupType = startupType
                };
            }
        }

        private sealed class FakeTweaks : ITweakRegistryStore
        {
            internal Dictionary<string, string> Values { get; }
                = new Dictionary<string, string>(
                    StringComparer.OrdinalIgnoreCase);

            private static string Key(RegistryHive hive, string subKey,
                string name) => hive + "|" + subKey + "|" + name;

            public string? Read(RegistryHive hive, string subKey,
                string name)
                => Values.TryGetValue(Key(hive, subKey, name),
                    out var value) ? value : null;

            public void Write(RegistryHive hive, string subKey,
                string name, string? encoded)
            {
                if (encoded == null)
                    Values.Remove(Key(hive, subKey, name));
                else
                    Values[Key(hive, subKey, name)] = encoded;
            }
        }

        private sealed class FakeAppx : IAppxStore
        {
            internal List<InstalledAppx> Packages { get; }
                = new List<InstalledAppx>();
            internal int ListCalls;
            internal List<string> Removed { get; } = new List<string>();

            public Task<IReadOnlyList<InstalledAppx>> ListAsync(
                CancellationToken ct = default)
            {
                ListCalls++;
                return Task.FromResult<IReadOnlyList<InstalledAppx>>(
                    Packages.ToList());
            }

            public Task RemoveAsync(string packageName,
                CancellationToken ct = default)
            {
                Removed.Add(packageName);
                Packages.RemoveAll(p => p.Name == packageName);
                return Task.CompletedTask;
            }
        }

        private sealed class FakeDevice : IDeviceProbe
        {
            private readonly DeviceFacts _facts;
            internal FakeDevice(bool? ssd, ulong ramGb)
                => _facts = new DeviceFacts(ssd,
                    ramGb * 1024UL * 1024 * 1024);
            public DeviceFacts Read() => _facts;
        }

        private sealed class FakeRestorePoints : IRestorePointService
        {
            public RestorePointOutcome TryBegin(string description)
                => new RestorePointOutcome(
                    RestorePointStatus.CreatedOrRecent, 7);
            public void TryEnd(long sequenceNumber) { }
        }

        private static InstalledAppx Package(string name,
            bool framework = false, string signature = "Store",
            bool nonRemovable = false)
            => new InstalledAppx(name, name + "_1.0_x64__test", "1.0",
                framework, signature, nonRemovable);

        private ProfileExecutor Executor(FakeServices services,
            FakeTweaks tweaks, FakeAppx appx, IDeviceProbe device)
        {
            var batch = new BatchLauncher(_root);
            var engine = new OptimizationTransactionEngine(
                PrivacyStateRestorers.CreateAll(tweaks, batch,
                        () => { })
                    .Concat(ServiceStateRestorers.CreateAll(services,
                        batch)).ToList(),
                new FakeRestorePoints(),
                Path.Combine(_root, "ledger"), _mutexName);
            return new ProfileExecutor(engine, batch, services, tweaks,
                new DebloatExecutor(appx), device, () => { });
        }

        private static FakeServices SeededServices()
        {
            var services = new FakeServices();
            foreach (var service in ServiceCatalog.All)
            {
                services.Seed(service.Name,
                    ServiceStartupType.Automatic);
            }
            return services;
        }

        [Fact]
        public void Catalog_ClosedTwelve_NoRedListNoWSearch()
        {
            Assert.Equal(12, ServiceCatalog.All.Count);
            Assert.Equal(7, ServiceCatalog.All.Count(s =>
                s.Tier == ServiceTier.Core));
            Assert.Contains(ServiceCatalog.All,
                s => s.Name == "dmwappushservice");
            Assert.DoesNotContain(ServiceCatalog.All,
                s => s.Name == "WSearch");
            foreach (var service in ServiceCatalog.All)
            {
                Assert.False(
                    HardcodedRedList.IsRedListed(service.Name),
                    service.Name);
                Assert.DoesNotContain("_", service.Name);
            }
        }

        [Fact]
        public void ProductionRegistry_ExactlyEightApprovedActions()
        {
            var ids = BatchActionAllowlist.ProductionActionIds;
            Assert.Equal(8, ids.Count);
            Assert.Contains(
                BatchActionAllowlist.ServiceStartupTypeActionId, ids);
            Assert.Equal("services.startup-type.set",
                BatchActionAllowlist.ServiceStartupTypeActionId);
            Assert.DoesNotContain(ids, id => id.StartsWith(
                "batch.test.", StringComparison.Ordinal));
        }

        private static BatchStep Step(string target, string mode,
            string desired, StateValue? expected = null,
            Dictionary<string, JsonElement>? parameters = null)
        {
            parameters ??= new Dictionary<string, JsonElement>(
                ServiceBatchParameters.For(target, mode, desired));
            return new BatchStep("s1",
                BatchActionAllowlist.ServiceStartupTypeActionId,
                target, expected ?? new StateValue.Text("automatic"),
                parameters);
        }

        [Fact]
        public void Handler_ApplyManualOnly_RestoreClosedEnum()
        {
            var services = SeededServices();
            var handler = ServiceBatchHandlers.Create(services)[0];
            Assert.True(handler.ValidateParameters(
                Step("DiagTrack", "apply", "manual"), out _));
            Assert.False(handler.ValidateParameters(
                Step("DiagTrack", "apply", "disabled"), out _));
            Assert.False(handler.ValidateParameters(
                Step("DiagTrack", "apply", "automatic"), out _));
            foreach (string restore in new[]
                     {
                         "automatic", "automatic-delayed", "manual",
                         "disabled"
                     })
            {
                Assert.True(handler.ValidateParameters(
                    Step("DiagTrack", "restore", restore), out _),
                    restore);
            }
            foreach (string banned in new[]
                     { "boot", "system", "WinDefend", "", "MANUAL" })
            {
                Assert.False(handler.ValidateParameters(
                    Step("DiagTrack", "restore", banned), out _),
                    banned);
            }
            // Free service name / red-listed target rejected.
            Assert.False(handler.ValidateParameters(
                Step("WinDefend", "apply", "manual"), out _));
            Assert.False(handler.ValidateParameters(
                Step("SomeRandomService", "apply", "manual"), out _));
            // Extra free-path parameter rejected.
            var withPath = new Dictionary<string, JsonElement>(
                ServiceBatchParameters.For("DiagTrack", "apply",
                    "manual"))
            {
                ["path"] = JsonDocument.Parse(
                    "\"CurrentControlSet\\\\Services\\\\DiagTrack\"")
                    .RootElement.Clone()
            };
            Assert.False(handler.ValidateParameters(
                Step("DiagTrack", "apply", "manual",
                    parameters: withPath), out _));
            // ExpectedBefore outside the enum rejected.
            Assert.False(handler.ValidateParameters(
                Step("DiagTrack", "apply", "manual",
                    new StateValue.Text("boot")), out _));
        }

        [Fact]
        public void Handler_CaptureApplyRestore_DelayedRoundTrip()
        {
            var services = new FakeServices();
            services.Seed("DiagTrack",
                ServiceStartupType.AutomaticDelayed, running: true,
                "DependentSvc");
            var handler = ServiceBatchHandlers.Create(services)[0];
            var step = Step("DiagTrack", "apply", "manual",
                new StateValue.Text("automatic-delayed"));
            Assert.Equal(new StateValue.Text("automatic-delayed"),
                handler.CaptureBefore(step));
            Assert.Equal(new StateValue.Text("manual"),
                handler.Apply(step));
            Assert.Equal(ServiceStartupType.Manual,
                services.Read("DiagTrack").StartupType);
            // Running service is never stopped by the handler.
            Assert.True(services.Read("DiagTrack").IsRunning);
            var restore = Step("DiagTrack", "restore",
                "automatic-delayed", new StateValue.Text("manual"));
            Assert.Equal(new StateValue.Text("automatic-delayed"),
                handler.Apply(restore));
            Assert.Equal(ServiceStartupType.AutomaticDelayed,
                services.Read("DiagTrack").StartupType);
            // Not installed: capture is Missing, apply refuses.
            var missing = Step("Fax", "apply", "manual",
                new StateValue.Missing());
            Assert.IsType<StateValue.Missing>(
                handler.CaptureBefore(missing));
            Assert.Throws<BatchStepException>(
                () => handler.Apply(missing));
        }

        [Theory]
        [InlineData(true, 16, true)]
        [InlineData(true, 32, true)]
        [InlineData(true, 8, false)]
        [InlineData(false, 32, false)]
        [InlineData(null, 32, false)]
        public void SysMain_EligibilityMatrix(bool? ssd, int ramGb,
            bool eligible)
        {
            var device = new DeviceFacts(ssd,
                (ulong)ramGb * 1024 * 1024 * 1024);
            Assert.Equal(eligible, device.SysMainEligible);
            var sysMain = ServiceCatalog.Find("SysMain")!;
            var state = ServiceCatalog.Classify(sysMain,
                new ServiceSnapshot("SysMain", true,
                    ServiceStartupType.Automatic, false,
                    Array.Empty<string>()), device);
            Assert.Equal(eligible
                    ? ServiceStateKind.Applicable
                    : ServiceStateKind.NotEligible,
                state.Kind);
            Assert.Equal(eligible, state.CanApply);
        }

        [Fact]
        public async Task Profiles_CompositionRules()
        {
            var services = SeededServices();
            services.Seed("WerSvc", ServiceStartupType.Manual);
            var appx = new FakeAppx();
            appx.Packages.Add(Package("Microsoft.BingNews"));
            var executor = Executor(services, new FakeTweaks(), appx,
                new FakeDevice(true, 16));
            var scan = await executor.ScanAsync();

            var balanced = executor.DefaultSelection(
                ProfileKind.Balanced, scan);
            Assert.Contains("service:DiagTrack", balanced);
            Assert.DoesNotContain("service:WerSvc", balanced);
            Assert.DoesNotContain("service:SysMain", balanced);
            Assert.DoesNotContain("service:Spooler", balanced);
            Assert.Contains("privacy:advertising-id-off", balanced);
            Assert.DoesNotContain("privacy:telemetry-required-only",
                balanced);
            Assert.DoesNotContain("privacy:visual-effects-reduced",
                balanced);
            Assert.DoesNotContain("debloat:Microsoft.BingNews",
                balanced);

            var gaming = executor.DefaultSelection(
                ProfileKind.Gaming, scan);
            Assert.Contains("service:SysMain", gaming);
            Assert.Contains("privacy:visual-effects-reduced", gaming);
            Assert.DoesNotContain("service:XblGameSave", gaming);
            Assert.DoesNotContain("service:XboxGipSvc", gaming);
            Assert.DoesNotContain("service:XboxNetApiSvc", gaming);
            Assert.DoesNotContain("service:Spooler", gaming);
            Assert.DoesNotContain("debloat:Microsoft.BingNews",
                gaming);

            var max = executor.DefaultSelection(ProfileKind.Max, scan);
            Assert.Contains("service:XblGameSave", max);
            Assert.Contains("service:Spooler", max);
            Assert.Contains("privacy:telemetry-required-only", max);
            Assert.Contains("debloat:Microsoft.BingNews", max);
            Assert.DoesNotContain("service:WerSvc", max);

            // AlreadyManual never enters a preview even if selected.
            var preview = executor.Preview(scan,
                new[] { "service:WerSvc", "service:DiagTrack" });
            Assert.Single(preview.Lines);
            Assert.Contains("DiagTrack", preview.Lines[0].DiffText);
        }

        [Fact]
        public async Task Gaming_SysMainLockedOnHdd()
        {
            var executor = Executor(SeededServices(), new FakeTweaks(),
                new FakeAppx(), new FakeDevice(false, 32));
            var scan = await executor.ScanAsync();
            var gaming = executor.DefaultSelection(
                ProfileKind.Gaming, scan);
            Assert.DoesNotContain("service:SysMain", gaming);
            Assert.Equal(ServiceStateKind.NotEligible,
                scan.Services.First(s =>
                    s.Service.Name == "SysMain").Kind);
        }

        [Fact]
        public void Debloat_EligibilityAndParsing()
        {
            Assert.True(DebloatCatalog.IsEligible(
                Package("Microsoft.BingNews")));
            Assert.False(DebloatCatalog.IsEligible(
                Package("Microsoft.BingNews", framework: true)));
            Assert.False(DebloatCatalog.IsEligible(
                Package("Microsoft.BingNews", signature: "System")));
            Assert.False(DebloatCatalog.IsEligible(
                Package("Microsoft.BingNews", nonRemovable: true)));
            Assert.False(DebloatCatalog.IsEligible(
                Package("Microsoft.WindowsStore")));
            Assert.False(DebloatCatalog.IsEligible(
                Package("Microsoft.MicrosoftEdge.Stable")));
            Assert.False(DebloatCatalog.IsAllowedName(
                "Microsoft.BingNews; Remove-AppxPackage"));
            Assert.False(DebloatCatalog.IsAllowedName(
                "$(evil).BingNews"));
            var parsed = WindowsAppxStore.ParseList(
                "[{\"Name\":\"Microsoft.BingNews\","
                + "\"PackageFullName\":\"Microsoft.BingNews_1\","
                + "\"Version\":\"1.0\",\"IsFramework\":false,"
                + "\"SignatureKind\":\"Store\","
                + "\"NonRemovable\":false}]");
            Assert.Single(parsed);
            Assert.Equal("Microsoft.BingNews", parsed[0].Name);
            Assert.EndsWith(
                @"System32\WindowsPowerShell\v1.0\powershell.exe",
                WindowsPowerShellRunner.PowerShellPath,
                StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("BingNews",
                WindowsAppxStore.RemoveScript);
        }

        [Fact]
        public async Task Debloat_RemoveVerified_DoubleChecks()
        {
            var appx = new FakeAppx();
            appx.Packages.Add(Package("Microsoft.BingNews"));
            appx.Packages.Add(Package("Microsoft.WindowsStore"));
            var debloat = new DebloatExecutor(appx);
            var scanned = await debloat.ScanAsync();
            Assert.Single(scanned);
            await debloat.RemoveVerifiedAsync("Microsoft.BingNews");
            Assert.Equal(new[] { "Microsoft.BingNews" }, appx.Removed);
            // Fresh scan before + verify after.
            Assert.True(appx.ListCalls >= 3);
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => debloat.RemoveVerifiedAsync(
                    "Microsoft.WindowsStore"));
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => debloat.RemoveVerifiedAsync(
                    "Microsoft.BingWeather"));
        }

        [Fact]
        public async Task Apply_UserItems_TransactionalIrreversibleDebloat()
        {
            var services = SeededServices();
            var tweaks = new FakeTweaks();
            var appx = new FakeAppx();
            appx.Packages.Add(Package("Microsoft.BingNews"));
            var executor = Executor(services, tweaks, appx,
                new FakeDevice(true, 16));
            var scan = await executor.ScanAsync();
            var preview = executor.Preview(scan, new[]
            {
                "privacy:advertising-id-off",
                "debloat:Microsoft.BingNews"
            });
            Assert.False(preview.HasSystem);
            Assert.True(preview.HasDebloat);
            var result = await executor.ApplyAsync(preview);
            Assert.Equal(ProfileApplyStatus.Applied, result.Status);
            Assert.Empty(appx.Packages);
            var advertising = TweakCatalog.Find(
                TweakCatalog.AdvertisingIdId)!;
            var spec = advertising.Values[0];
            Assert.Equal("D:0",
                tweaks.Read(spec.Hive, spec.SubKey, spec.Name));
            // Ledger: debloat entry is honestly irreversible with
            // the package identity recorded.
            var batch = new BatchLauncher(_root);
            var engine = new OptimizationTransactionEngine(
                PrivacyStateRestorers.CreateAll(tweaks, batch,
                        () => { })
                    .Concat(ServiceStateRestorers.CreateAll(services,
                        batch)).ToList(),
                new FakeRestorePoints(),
                Path.Combine(_root, "ledger"), _mutexName);
            var summaries = await engine.ListAsync();
            var tx = await engine.GetAsync(
                summaries[0].TransactionId);
            var debloatEntry = tx!.Entries.First(e =>
                e.ActionId == DebloatExecutor.ActionId);
            Assert.False(debloatEntry.IsReversible);
            Assert.Contains("Microsoft.BingNews",
                ((StateValue.Text)debloatEntry.BeforeState).Value);
        }

        [Fact]
        public async Task Apply_StalePreviewRejected()
        {
            var services = SeededServices();
            var executor = Executor(services, new FakeTweaks(),
                new FakeAppx(), new FakeDevice(true, 16));
            var scan = await executor.ScanAsync();
            var preview = executor.Preview(scan,
                new[] { "service:DiagTrack" });
            services.Seed("DiagTrack", ServiceStartupType.Disabled);
            var result = await executor.ApplyAsync(preview);
            Assert.Equal(ProfileApplyStatus.Rejected, result.Status);
            Assert.Equal(ServiceStartupType.Disabled,
                services.Read("DiagTrack").StartupType);
        }

        [Fact]
        public async Task ViewModel_SelectionChangeInvalidatesPreview()
        {
            var appx = new FakeAppx();
            appx.Packages.Add(Package("Microsoft.BingNews"));
            var executor = Executor(SeededServices(), new FakeTweaks(),
                appx, new FakeDevice(true, 16));
            var vm = new ServicesProfilesViewModel(executor);
            await vm.RefreshAsync();
            vm.SelectProfile(ProfileKind.Balanced);
            vm.BuildPreview();
            Assert.True(vm.HasPreview);
            var row = vm.Rows.First(r =>
                r.Key == "service:DiagTrack");
            row.IsSelected = false;
            Assert.False(vm.HasPreview);
            Assert.Equal(string.Empty, vm.PreviewText);
        }

        [Fact]
        public void EnumDependentServices_StructLayoutMatchesWin32()
        {
            // ENUM_SERVICE_STATUS = two LPWSTR pointers + SERVICE_STATUS
            // (seven DWORDs). The nine-DWORD SERVICE_STATUS_PROCESS
            // belongs to QueryServiceStatusEx only; using it here
            // strides past every dependent after the first.
            Assert.Equal(7 * sizeof(uint),
                Marshal.SizeOf<WindowsServiceStore.ServiceStatus>());
            int pointer = IntPtr.Size;
            int unpadded = 2 * pointer + 7 * sizeof(uint);
            int expectedStride = (unpadded + pointer - 1) / pointer
                * pointer;
            Assert.Equal(expectedStride,
                Marshal.SizeOf<WindowsServiceStore.EnumServiceStatus>());
            Assert.Equal(2 * pointer, (int)Marshal.OffsetOf<
                WindowsServiceStore.EnumServiceStatus>("ServiceStatus"));
            Assert.Equal(2 * pointer + sizeof(uint),
                (int)Marshal.OffsetOf<
                    WindowsServiceStore.EnumServiceStatus>(
                        "ServiceStatus")
                + (int)Marshal.OffsetOf<
                    WindowsServiceStore.ServiceStatus>(
                        "dwCurrentState"));
        }

        [Fact]
        public void RestoreHistory_RegistersAllStateRestorers()
        {
            string source = File.ReadAllText(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "..",
                "ViewModels", "RestoreHistoryViewModel.cs"));
            Assert.Contains("BootStateRestorers.CreateAll()", source);
            Assert.Contains("PrivacyStateRestorers.CreateAll()", source);
            Assert.Contains("ServiceStateRestorers.CreateAll()", source);
            Assert.Contains("new PrivacyTraces().CreateRestorer()",
                source);
        }

        [Fact]
        public void ViewModel_NoConfigureAwaitFalse()
        {
            string source = File.ReadAllText(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "..",
                "ViewModels", "ServicesProfilesViewModel.cs"));
            Assert.DoesNotContain("ConfigureAwait(false)", source);
        }
    }
}
