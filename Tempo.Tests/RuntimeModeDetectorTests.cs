using System;
using System.Collections.Generic;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Tempo.Services;
using Tempo.Services.Elevation;
using Xunit;

namespace Tempo.Tests
{
    public class RuntimeModeDetectorTests : IDisposable
    {
        private readonly string _root;

        public RuntimeModeDetectorTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "tempo-runtime-mode-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
        }

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }

        private sealed class FakeLauncher : IBatchProcessLauncher
        {
            public int LaunchCount { get; private set; }

            public Task<BatchProcessResult> LaunchAsync(
                IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct)
            {
                LaunchCount++;
                return Task.FromResult(new BatchProcessResult(false, false, 0, null));
            }
        }

        private sealed class StubProbes : IHelperTrustProbes
        {
            private static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);
            private static readonly SecurityIdentifier AdminSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);
            private static readonly SecurityIdentifier UsersSid = new(WellKnownSidType.BuiltinUsersSid, null);

            public bool HelperAllowed { get; init; } = true;
            public string ProgramFilesRoot { get; init; } = @"C:\Program Files";

            public IReadOnlyList<string> GetProgramFilesRoots() => new[] { ProgramFilesRoot };
            public bool FileExists(string path) => true;
            public bool DirectoryExists(string path) => true;
            public bool HasReparsePoint(string path) => false;
            public SecurityDescriptorSnapshot GetDirectorySecurity(string path) => new(
                SystemSid,
                new[]
                {
                    new AclRuleSnapshot(AdminSid, FileSystemRights.FullControl, AccessControlType.Allow, PropagationFlags.None),
                    new AclRuleSnapshot(UsersSid, FileSystemRights.ReadAndExecute, AccessControlType.Allow, PropagationFlags.None)
                });
            public SecurityDescriptorSnapshot GetFileSecurity(string path) => GetDirectorySecurity(path);
            public AuthenticodeInspection VerifyAuthenticode(string path) => new(
                HelperAllowed,
                HelperAllowed ? HelperTrust.ExpectedPublisher : null,
                HelperAllowed ? "CN=SignPath Foundation" : null,
                HelperAllowed ? new[] { HelperTrust.CodeSigningEku } : Array.Empty<string>());
            public bool VersionsMatch(string appPath, string helperPath) => true;
        }

        [Fact]
        public void Detect_OutsideProgramFiles_ReturnsPortableAndBlocksElevation()
        {
            string portableExe = Path.Combine(_root, "Tempo.exe");
            var info = RuntimeModeDetector.Detect(portableExe);

            Assert.Equal(RuntimeMode.Portable, info.Mode);
            Assert.True(info.IsPortable);
            Assert.False(info.IsInstalled);
            Assert.False(info.CanElevate);
            Assert.False(string.IsNullOrWhiteSpace(info.BlockReason));
        }

        [Theory]
        [InlineData("portable.txt")]
        [InlineData(".portable")]
        [InlineData("tempo.portable")]
        public void Detect_PortableMarkerInsideProgramFiles_ForcesPortableAndBlocksElevation(string marker)
        {
            string installedExe = @"C:\Program Files\Tempo PC Optimizer\Tempo.exe";
            string expectedMarker = Path.Combine(@"C:\Program Files\Tempo PC Optimizer", marker);

            var info = RuntimeModeDetector.Detect(
                installedExe,
                new StubProbes { HelperAllowed = true },
                fileExists: p => string.Equals(p, expectedMarker, StringComparison.OrdinalIgnoreCase));

            Assert.Equal(RuntimeMode.Portable, info.Mode);
            Assert.True(info.IsPortable);
            Assert.False(info.IsInstalled);
            Assert.False(info.CanElevate);
        }

        [Fact]
        public void Detect_InstalledWithoutTrustedHelper_BlocksElevationFailClosed()
        {
            string installedExe = @"C:\Program Files\Tempo PC Optimizer\Tempo.exe";
            var info = RuntimeModeDetector.Detect(
                installedExe,
                new StubProbes { HelperAllowed = false },
                fileExists: _ => false);

            Assert.Equal(RuntimeMode.Installed, info.Mode);
            Assert.True(info.IsInstalled);
            Assert.False(info.IsPortable);
            Assert.False(info.CanElevate);
            Assert.False(info.HelperTrust.Allowed);
        }

        [Fact]
        public void Detect_InstalledWithTrustedHelper_AllowsElevation()
        {
            string installedExe = @"C:\Program Files\Tempo PC Optimizer\Tempo.exe";
            var info = RuntimeModeDetector.Detect(
                installedExe,
                new StubProbes { HelperAllowed = true },
                fileExists: _ => false);

            Assert.Equal(RuntimeMode.Installed, info.Mode);
            Assert.True(info.IsInstalled);
            Assert.False(info.IsPortable);
            Assert.True(info.CanElevate);
            Assert.True(info.HelperTrust.Allowed);
        }

        [Fact]
        public async Task BatchElevationClient_InPortableMode_BlocksBeforeUacEverPrompts()
        {
            string portableExe = Path.Combine(_root, "Tempo.exe");
            var fakeLauncher = new FakeLauncher();
            var client = new BatchElevationClient(_root, fakeLauncher, exePathOverride: portableExe);

            var step = new BatchStep(
                "s1",
                BatchActionAllowlist.CleanDismActionId,
                "clean:dism-analyze",
                new StateValue.Missing(),
                new Dictionary<string, JsonElement>
                {
                    ["mode"] = JsonDocument.Parse("\"analyze\"").RootElement.Clone()
                });

            var outcome = await client.ExecuteAsync(
                Guid.NewGuid(),
                new[] { step },
                requestRestorePoint: false,
                "TxRestorePointBatch");

            Assert.Equal(BatchLaunchStatus.FailedToLaunch, outcome.Status);
            Assert.True(outcome.IsPortableMode);
            Assert.Equal(0, fakeLauncher.LaunchCount);
            Assert.False(Directory.Exists(BatchPlanStore.GetBatchDirectory(_root)));
        }

        [Fact]
        public async Task SystemBatchProcessLauncher_InPortableMode_BlocksBeforeUac()
        {
            string portableExe = Path.Combine(_root, "Tempo.exe");
            var launcher = new SystemBatchProcessLauncher(portableExe);

            var res = await launcher.LaunchAsync(
                new[] { "--init-batch-channel" },
                TimeSpan.FromSeconds(5),
                CancellationToken.None);

            Assert.False(res.CancelledByUser);
            Assert.Null(res.ExitCode);
            Assert.False(string.IsNullOrWhiteSpace(res.Error));
        }

        [Fact]
        public void Legacy228ElevatedEntrypoints_BlockBeforeUacInPortableOrUntrustedMode()
        {
            // In test / portable context, RuntimeModeDetector blocks elevation before runas
            Assert.False(RuntimeModeDetector.EnsureElevationAllowed().Allowed);

            var cleanRes = CleanupService.ExecuteSystemCleanElevated();
            Assert.False(cleanRes.Success);
            Assert.False(cleanRes.UserCancelled);
            Assert.False(string.IsNullOrWhiteSpace(cleanRes.Error));

            var hw = new HardwareMonitorService();
            var bootRes = hw.MeasureBootPerformanceElevated();
            Assert.Equal(BootMeasureResult.Failed, bootRes);
        }
    }
}
