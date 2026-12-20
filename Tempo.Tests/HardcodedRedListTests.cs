using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Tempo.Services.Elevation;
using Xunit;

namespace Tempo.Tests
{
    public class HardcodedRedListTests
    {
        private static readonly string[] ExpectedCriticalServices =
        {
            "WinDefend", "SecurityHealthService", "Sense",
            "wuauserv", "UsoSvc", "TrustedInstaller", "CryptSvc",
            "mpssvc", "BFE", "Dhcp", "Dnscache", "NlaSvc", "Netman",
            "AudioSrv", "AudioEndpointBuilder",
            "RpcSs", "DcomLaunch", "LSM", "SamSs", "EventLog",
            "PlugPlay", "Power", "ProfSvc", "Schedule", "Winmgmt",
            "UserManager", "SystemEventsBroker"
        };

        [Fact]
        public void CriticalServices_ContainsExact27AuthoritativeServices()
        {
            Assert.Equal(27, ExpectedCriticalServices.Length);
            Assert.Equal(27, HardcodedRedList.CriticalServices.Count);

            foreach (string service in ExpectedCriticalServices)
            {
                Assert.Contains(service, HardcodedRedList.CriticalServices, StringComparer.OrdinalIgnoreCase);
                Assert.True(HardcodedRedList.IsCriticalService(service), service);
                Assert.True(HardcodedRedList.IsRedListed(service), service);
            }
        }

        [Theory]
        [InlineData("WinDefend")]
        [InlineData("  windefend  ")]
        [InlineData("WINDEFEND\t")]
        [InlineData("service:TrustedInstaller")]
        [InlineData("services\\AudioSrv")]
        [InlineData("services/wuauserv")]
        [InlineData("HKLM\\SYSTEM\\CurrentControlSet\\Services\\mpssvc")]
        [InlineData("HKEY_LOCAL_MACHINE/SYSTEM/CurrentControlSet/Services/BFE")]
        public void Normalization_RejectsCaseWhitespaceAndPathWrappedCriticalServices(string input)
        {
            Assert.True(HardcodedRedList.IsCriticalService(input), input);
            Assert.True(HardcodedRedList.IsRedListed(input), input);
        }

        [Theory]
        [InlineData("Windows Defender")]
        [InlineData("windows-defender")]
        [InlineData("disable_defender")]
        [InlineData("Disable-Firewall")]
        [InlineData("DisableWindowsUpdate")]
        [InlineData("Windows Update")]
        [InlineData("Memory Management")]
        [InlineData("pagefile.sys")]
        [InlineData("HKLM\\SYSTEM\\CurrentControlSet\\Services\\Tcpip")]
        [InlineData("Registry Cleaner")]
        [InlineData("registry_cleaner")]
        [InlineData("clean:dism-resetbase")]
        [InlineData("/ResetBase")]
        [InlineData("defrag")]
        [InlineData("retrim")]
        [InlineData("ssdtrim")]
        [InlineData("trim")]
        public void ProtectedFragmentsAndBannedTokens_AreRedListed(string input)
        {
            Assert.True(HardcodedRedList.IsRedListed(input), input);
        }

        [Theory]
        [InlineData("powershell")]
        [InlineData("ScheduledTask")]
        [InlineData("nonsense-app")]
        [InlineData("SensorService")]
        [InlineData("DiagTrack")]
        [InlineData("boot|run|system|64|My%20App")]
        [InlineData("clean:win-temp")]
        public void LegitimateTokensContainingSubstrings_AreNotFalsePositives(string input)
        {
            Assert.False(HardcodedRedList.IsCriticalService(input), input);
            Assert.False(HardcodedRedList.IsRedListed(input), input);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData(@"C:\Windows\System32\cmd.exe")]
        [InlineData(@"C:\Windows\SysWOW64\kernel32.dll")]
        [InlineData(@"C:\Windows\WinSxS\amd64_test\file.dll")]
        [InlineData(@"C:\Windows\Prefetch\ReadyBoot\ReadyBoot.etl")]
        [InlineData(@"C:\Program Files\Windows Defender\MsMpEng.exe")]
        [InlineData(@"C:\Windows\Temp\..\System32\drivers\etc\hosts")]
        [InlineData(@"\\fileserver\share\temp\a.tmp")]
        [InlineData(@"C:\pagefile.sys")]
        [InlineData(@"C:\")]
        [InlineData(@"C:\Windows")]
        [InlineData(@"C:\Windows\")]
        public void ValidateCleanerPath_RejectsProtectedAndUnsafePaths(string? path)
        {
            var result = HardcodedRedList.ValidateCleanerPath(path);
            Assert.False(result.IsAllowed, path ?? "<null>");
            Assert.False(string.IsNullOrWhiteSpace(result.Reason));
        }

        [Theory]
        [InlineData(@"C:\Users\Alice\AppData\Local\Temp\cache_01.tmp")]
        [InlineData(@"C:\Windows\Temp\setup_log.tmp")]
        public void ValidateCleanerPath_AllowsSafeTempPaths(string path)
        {
            var result = HardcodedRedList.ValidateCleanerPath(path);
            Assert.True(result.IsAllowed, result.Reason ?? path);
            Assert.Null(result.Reason);
        }

        [Fact]
        public void ValidateTarget_EnforcesRulesPerTargetKind()
        {
            Assert.False(HardcodedRedList.ValidateTarget(RedListTargetKind.Service, "WinDefend").IsAllowed);
            Assert.False(HardcodedRedList.ValidateTarget(RedListTargetKind.Service, "  usosvc ").IsAllowed);
            Assert.True(HardcodedRedList.ValidateTarget(RedListTargetKind.Service, "DiagTrack").IsAllowed);

            Assert.False(HardcodedRedList.ValidateTarget(
                RedListTargetKind.Startup,
                @"boot|task|system|\Microsoft\Windows\Defrag\ScheduledDefrag").IsAllowed);
            Assert.False(HardcodedRedList.ValidateTarget(
                RedListTargetKind.Startup,
                "boot|run|system|64|SecApp",
                @"C:\Program Files\Windows Defender\MSASCuiL.exe").IsAllowed);
            Assert.True(HardcodedRedList.ValidateTarget(
                RedListTargetKind.Startup,
                "boot|run|system|64|My%20App",
                @"C:\Program Files\MyApp\MyApp.exe").IsAllowed);

            Assert.False(HardcodedRedList.ValidateTarget(RedListTargetKind.Debloat, "Microsoft.SecHealthUI").IsAllowed);
            Assert.False(HardcodedRedList.ValidateTarget(RedListTargetKind.Debloat, "Microsoft.WindowsStore").IsAllowed);
            Assert.True(HardcodedRedList.ValidateTarget(RedListTargetKind.Debloat, "Microsoft.BingNews").IsAllowed);
        }

        [Fact]
        public void ValidateBatchStep_RejectsRedListedTargetOrParameter()
        {
            var badTarget = new BatchStep(
                "s1",
                BatchActionAllowlist.ServiceStartupTypeActionId,
                "EventLog",
                new StateValue.Text("automatic"),
                new Dictionary<string, JsonElement>
                {
                    ["serviceName"] = JsonDocument.Parse("\"EventLog\"").RootElement.Clone(),
                    ["mode"] = JsonDocument.Parse("\"apply\"").RootElement.Clone(),
                    ["desiredState"] = JsonDocument.Parse("\"manual\"").RootElement.Clone()
                });

            Assert.False(HardcodedRedList.ValidateBatchStep(badTarget).IsAllowed);

            var badParam = new BatchStep(
                "s2",
                BatchActionAllowlist.BootRunApprovedActionId,
                "boot|run|system|64|Custom",
                new StateValue.Missing(),
                new Dictionary<string, JsonElement>
                {
                    ["view"] = JsonDocument.Parse("\"registry64\"").RootElement.Clone(),
                    ["valueName"] = JsonDocument.Parse("\"Windows Defender Helper\"").RootElement.Clone(),
                    ["approvedBytes"] = JsonDocument.Parse("null").RootElement.Clone()
                });

            Assert.False(HardcodedRedList.ValidateBatchStep(badParam).IsAllowed);
        }
    }
}
