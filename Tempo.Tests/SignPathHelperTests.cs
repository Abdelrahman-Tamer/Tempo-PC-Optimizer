using System;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using Tempo.Models;
using Tempo.Services;
using Tempo.Services.Elevation;
using Xunit;

namespace Tempo.Tests
{
    // Slice 12: SignPath helper trust, installer hardening, updater
    // exact publisher. Deterministic; no real UAC/signing in CI.
    public class SignPathHelperTests
    {
        private static string RepoFile(params string[] parts)
            => File.ReadAllText(Path.Combine(
                new[] { AppDomain.CurrentDomain.BaseDirectory,
                    "..", "..", "..", ".." }.Concat(parts).ToArray()));

        [Fact]
        public void AclDecision_UserWriteRulesRejected()
        {
            var write = FileSystemRights.WriteData;
            Assert.True(HelperTrust.RulesAllowUserWrite(new[]
            {
                ((WellKnownSidType?)WellKnownSidType.BuiltinUsersSid,
                    false, write, true)
            }));
            Assert.True(HelperTrust.RulesAllowUserWrite(new[]
            {
                ((WellKnownSidType?)null, true, write, true)
            }));
            Assert.False(HelperTrust.RulesAllowUserWrite(new[]
            {
                ((WellKnownSidType?)WellKnownSidType.BuiltinUsersSid,
                    false, FileSystemRights.ReadAndExecute, true),
                ((WellKnownSidType?)WellKnownSidType.WorldSid,
                    false, write, false)
            }));
        }

        [Fact]
        public void Updater_ExactPublisherOnly_SubstringRejected()
        {
            var spoof = UpdateService.EvaluateAuthenticodeGate(
                AuthenticodeGateMode.Enforce,
                HelperTrust.ExpectedPublisher,
                "SignPath Foundation Evil LLC", true);
            Assert.False(spoof.Allowed);
            var exact = UpdateService.EvaluateAuthenticodeGate(
                AuthenticodeGateMode.Enforce,
                HelperTrust.ExpectedPublisher,
                "SignPath Foundation", true);
            Assert.True(exact.Allowed);
        }

#if !DEBUG
        [Fact]
        public void PortableCopy_CannotElevate()
        {
            string fake = Path.Combine(Path.GetTempPath(),
                "tempo-portable-" + Guid.NewGuid().ToString("N"),
                "Tempo.exe");
            var verdict = HelperTrust.Verify(fake);
            Assert.False(verdict.Allowed);
            Assert.Contains("Program Files", verdict.Reason);
        }
#endif

        [Fact]
        public void HelperProject_BclOnly_NoWpfNoSensors()
        {
            string csproj = RepoFile("Tempo.ElevatedHelper",
                "Tempo.ElevatedHelper.csproj");
            Assert.DoesNotContain("UseWPF", csproj);
            Assert.DoesNotContain("LibreHardwareMonitor", csproj);
            Assert.Contains("Tempo.Elevation.Core", csproj);
            string program = RepoFile("Tempo.ElevatedHelper",
                "Program.cs");
            Assert.Contains("BatchElevatedRunner.Run", program);
            string app = RepoFile("App.xaml.cs");
            Assert.DoesNotContain("BatchElevatedRunner.Run(", app);
        }

        [Fact]
        public void Installer_ExplicitPayload_SignedUninstallerIfdef()
        {
            string iss = RepoFile("installer", "TempoSetup.iss");
            Assert.DoesNotContain("publish_tempo\\*", iss);
            Assert.DoesNotContain("recursesubdirs", iss);
            Assert.Contains("Tempo.ElevatedHelper.exe", iss);
            Assert.Contains("#ifdef SIGNING_ENABLED", iss);
            Assert.Contains("SignedUninstaller=yes", iss);
            Assert.DoesNotContain("DelTree", iss);
        }

        [Fact]
        public void RegistryStaysEight_AndDocsHonest()
        {
            Assert.Equal(8, BatchActionAllowlist.ProductionActionIds.Count);
            string policy = RepoFile("CODE_SIGNING_POLICY.md");
            Assert.Contains("unsigned", policy);
            Assert.Contains("SignPath Foundation", policy);
        }
    }
}
