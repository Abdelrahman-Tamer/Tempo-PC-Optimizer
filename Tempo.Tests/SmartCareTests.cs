using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Win32;
using Tempo.Services;
using Tempo.Services.Optimization.AppSleep;
using Tempo.Services.Optimization.Cleaner;
using Tempo.Services.Optimization.Debloat;
using Tempo.Services.Optimization.Privacy;
using Tempo.Services.Optimization.Services;
using Tempo.Services.Optimization.SmartCare;
using Xunit;

namespace Tempo.Tests
{
    // Slice 7: Smart Care + App Sleep + maintenance. Deterministic
    // fakes; no real processes, tasks, registry or UAC touched.
    public class SmartCareTests : IDisposable
    {
        private readonly string _root = Path.Combine(
            Path.GetTempPath(),
            "tempo-smartcare-tests-" + Guid.NewGuid().ToString("N"));

        public SmartCareTests() => Directory.CreateDirectory(_root);

        public void Dispose()
        {
            try { Directory.Delete(_root, true); } catch { }
        }

        private sealed class FakeDevProbe : IDevToolProcessProbe
        {
            internal HashSet<CleanerCategoryId> Running { get; }
                = new HashSet<CleanerCategoryId>();
            public bool IsRunning(CleanerCategoryId category)
                => Running.Contains(category);
        }

        private sealed class FakeBrowserProbe : IBrowserProcessProbe
        {
            public bool IsRunning(string browserKey) => false;
        }

        private sealed class FakeServices : IServiceStore
        {
            public ServiceSnapshot Read(string serviceName)
                => new ServiceSnapshot(serviceName, true,
                    ServiceStartupType.Automatic, false,
                    Array.Empty<string>());
            public void SetStartupType(string serviceName,
                ServiceStartupType startupType) { }
        }

        private sealed class FakeTweaks : ITweakRegistryStore
        {
            public string? Read(RegistryHive hive, string subKey,
                string name) => null;
            public void Write(RegistryHive hive, string subKey,
                string name, string? encoded) { }
        }

        private sealed class FakeDevice : IDeviceProbe
        {
            public DeviceFacts Read() => new DeviceFacts(true,
                16UL * 1024 * 1024 * 1024);
        }

        private sealed class FakeAppx : IAppxStore
        {
            public Task<IReadOnlyList<InstalledAppx>> ListAsync(
                System.Threading.CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<InstalledAppx>>(
                    Array.Empty<InstalledAppx>());
            public Task RemoveAsync(string packageName,
                System.Threading.CancellationToken ct = default)
                => Task.CompletedTask;
        }

        private SmartCareExecutor Executor(FakeDevProbe? dev = null)
        {
            var catalog = new CleanerCatalog(_root);
            return new SmartCareExecutor(catalog: catalog,
                services: new FakeServices(),
                tweakStore: new FakeTweaks(),
                device: new FakeDevice(),
                browserProbe: new FakeBrowserProbe(),
                devProbe: dev ?? new FakeDevProbe(),
                debloat: new DebloatExecutor(new FakeAppx()),
                bootSummary: _ => Task.FromResult(
                    new BootSummary(3, 5, null)));
        }

        [Fact]
        public void Defaults_SafeCleanerAndBalancedOnly()
        {
            var executor = Executor();
            var cleanerKeys = executor.DefaultCleanerKeys();
            Assert.Contains("cleaner:UserTemp", cleanerKeys);
            Assert.DoesNotContain(cleanerKeys,
                k => k.Contains("Dev"));
            Assert.DoesNotContain(cleanerKeys,
                k => k.Contains("Dism"));
            Assert.DoesNotContain(cleanerKeys,
                k => k.Contains("Cookies"));
            Assert.DoesNotContain(cleanerKeys,
                k => k.Contains("System"));
            Assert.DoesNotContain(cleanerKeys,
                k => k.Contains("Recycle"));
        }

        [Fact]
        public void DevCatalog_ClosedRootsNeverGlobalPackages()
        {
            var catalog = new CleanerCatalog(_root);
            var dev = catalog.Categories.Where(c =>
                c.Id.ToString().StartsWith("Dev")).ToList();
            Assert.Equal(3, dev.Count);
            Assert.All(dev, c =>
            {
                Assert.True(c.IsOptIn);
                Assert.False(c.DefaultSelected);
                Assert.Equal(24, c.CutoffHours);
                Assert.All(c.Roots, r =>
                    Assert.DoesNotContain(".nuget", r));
            });
            Assert.Contains(dev.SelectMany(c => c.Roots),
                r => r.EndsWith("_cacache"));
            Assert.Contains(dev.SelectMany(c => c.Roots),
                r => r.EndsWith("v3-cache"));
        }

        [Fact]
        public async Task DevScanner_ToolRunningSkipsCategory()
        {
            var dev = new FakeDevProbe();
            dev.Running.Add(CleanerCategoryId.DevNpmCache);
            var scanner = new CleanerScanner(
                new CleanerCatalog(_root),
                browserProbe: new FakeBrowserProbe(),
                devProbe: dev);
            var preview = await scanner.ScanAsync(
                new[] { CleanerCategoryId.DevNpmCache });
            var item = Assert.Single(preview.Categories);
            Assert.Equal(CleanerSkipReason.ToolRunning,
                item.SkipReason);
            Assert.False(item.CanExecute);
        }

        [Fact]
        public async Task Preview_BootReadOnlyNoBootLines()
        {
            var executor = Executor();
            var scan = await executor.ScanAsync();
            Assert.Equal(3, scan.Boot.ReviewableCount);
            var keys = executor.DefaultCleanerKeys()
                .Concat(executor.DefaultProfileKeys(scan.Profile))
                .ToList();
            var preview = await executor.PreviewAsync(scan, keys);
            Assert.DoesNotContain(preview.Lines,
                l => l.Contains("boot:", StringComparison
                    .OrdinalIgnoreCase));
            Assert.DoesNotContain(keys,
                k => k.StartsWith("debloat:"));
        }

        private sealed class FakeQuieting : IProcessQuietingAdapter
        {
            internal Dictionary<int, (ProcessPriorityClass Priority,
                uint Control, uint State, DateTime Start)> State
                { get; } = new Dictionary<int,
                    (ProcessPriorityClass, uint, uint, DateTime)>();
            public int ForegroundPid { get; set; } = 999;
            public int CurrentSessionId => 1;
            internal List<(ProcessIdentity, long)> Candidates
                { get; } = new List<(ProcessIdentity, long)>();

            public IReadOnlyList<(ProcessIdentity, long)>
                ListCurrentSession() => Candidates;

            public bool TryRead(ProcessIdentity identity,
                out ProcessPriorityClass priority, out uint ecoControl,
                out uint ecoState, out string? error)
            {
                error = null;
                if (!State.TryGetValue(identity.Pid, out var state)
                    || state.Start != identity.StartTime)
                {
                    priority = ProcessPriorityClass.Normal;
                    ecoControl = 0;
                    ecoState = 0;
                    error = "Identity changed.";
                    return false;
                }
                priority = state.Priority;
                ecoControl = state.Control;
                ecoState = state.State;
                return true;
            }

            public bool TryApply(ProcessIdentity identity,
                ProcessPriorityClass priority, uint ecoControl,
                uint ecoState, out string? error)
            {
                error = null;
                if (!State.TryGetValue(identity.Pid, out var state)
                    || state.Start != identity.StartTime)
                {
                    error = "Identity changed.";
                    return false;
                }
                State[identity.Pid] = (priority, ecoControl,
                    ecoState, state.Start);
                return true;
            }
        }

        private static ProcessIdentity Identity(int pid, string path,
            int session = 1, string name = "app")
            => new ProcessIdentity(pid,
                new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Local),
                path, name, session);

        [Fact]
        public void Sleep_ExclusionsAndWakeRestoresOriginal()
        {
            var fake = new FakeQuieting();
            var service = new AppSleepService(fake);
            var eligible = Identity(42, @"C:\Apps\chat\chat.exe",
                name: "chat");
            fake.State[42] = (ProcessPriorityClass.Normal, 0, 0,
                eligible.StartTime);

            Assert.False(service.Sleep(Identity(999,
                @"C:\Apps\fg\fg.exe")).Success); // foreground
            Assert.False(service.Sleep(Identity(43,
                @"C:\Apps\x\x.exe", session: 0)).Success);
            Assert.False(service.Sleep(Identity(44,
                @"C:\Games\vgc.exe", name: "vgc")).Success);
            Assert.False(service.Sleep(Identity(45,
                @"C:\Program Files\WindowsApps\app\app.exe"))
                .Success); // UWP excluded
            Assert.False(service.Sleep(Identity(46, "")).Success);

            var slept = service.Sleep(eligible);
            Assert.True(slept.Success);
            Assert.Equal(ProcessPriorityClass.BelowNormal,
                fake.State[42].Priority);
            Assert.Equal(1u, fake.State[42].Control);
            Assert.Equal(1u, fake.State[42].State);

            // Recycled PID: different creation time never wakes.
            var recycled = eligible with
            {
                StartTime = eligible.StartTime.AddHours(1)
            };
            Assert.False(service.Wake(recycled).Success);
            Assert.Equal(ProcessPriorityClass.BelowNormal,
                fake.State[42].Priority);

            Assert.True(service.Wake(eligible).Success);
            Assert.Equal(ProcessPriorityClass.Normal,
                fake.State[42].Priority);
            Assert.Equal(0u, fake.State[42].Control);
            Assert.Empty(service.Sleeping);
        }

        private sealed class FakeMaintenance
            : IMaintenanceTaskAdapter
        {
            internal string? Exe;
            public MaintenanceTaskState Read(string currentExePath)
                => new MaintenanceTaskState(Exe != null, Exe,
                    Exe != null && MaintenanceTaskService.IsStale(
                        Exe, currentExePath), null);
            public void Create(string exePath) => Exe = exePath;
            public void Delete() => Exe = null;
        }

        [Fact]
        public void Maintenance_EnableDisableAndStalePath()
        {
            var fake = new FakeMaintenance();
            var service = new MaintenanceTaskService(fake,
                @"C:\Tempo\Tempo.exe");
            Assert.False(service.State().Exists);
            service.Enable();
            Assert.True(service.State().Exists);
            Assert.False(service.State().IsStalePath);
            fake.Exe = @"D:\Old\Tempo.exe";
            Assert.True(service.State().IsStalePath);
            service.Disable();
            Assert.False(service.State().Exists);
            Assert.Equal("--smart-care-scan",
                MaintenanceTaskService.ScanArgument);
        }

        [Fact]
        public void ViewModel_NoConfigureAwaitFalse()
        {
            string? dir = AppContext.BaseDirectory;
            while (dir != null
                   && !File.Exists(Path.Combine(dir,
                       "ViewModels", "SmartCareViewModel.cs")))
                dir = Directory.GetParent(dir)?.FullName;
            Assert.NotNull(dir);
            string source = File.ReadAllText(Path.Combine(dir!,
                "ViewModels", "SmartCareViewModel.cs"));
            Assert.DoesNotContain("ConfigureAwait(false)", source);
            string main = File.ReadAllText(Path.Combine(dir!,
                "MainWindow.xaml.cs"));
            Assert.DoesNotContain("QuickCleanTemp()", main);
            Assert.DoesNotContain("DevCachesFlush()", main);
        }
    }
}
