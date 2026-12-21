using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Tempo.Services.Elevation;
using Xunit;

namespace Tempo.Tests
{
    /// <summary>
    /// CI-enforced RC Hardening Gate invariants (runs in headless CI; NOT tagged LocalUI).
    /// Locks down publish safety, elevation allowlist, HardcodedRedList, HelperTrust,
    /// dispatcher thread safety in ViewModels/, removed dangerous execution paths, and EN/AR parity.
    /// </summary>
    public class RcHardeningGateTests
    {
        private static string RepoRoot() => Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", ".."));

        private static readonly string[] ExpectedLockedActionIds =
        {
            "system.restore-point.create",
            "boot.run-approved.set",
            "boot.startup-folder-approved.set",
            "boot.scheduled-task.set-enabled",
            "clean.system-category.purge",
            "clean.dism.component-cleanup",
            "privacy.system-tweak.set",
            "services.startup-type.set"
        };

        private static readonly string[] Expected27CriticalServices =
        {
            "WinDefend", "SecurityHealthService", "Sense",
            "wuauserv", "UsoSvc", "TrustedInstaller", "CryptSvc",
            "mpssvc", "BFE", "Dhcp", "Dnscache", "NlaSvc", "Netman",
            "AudioSrv", "AudioEndpointBuilder",
            "RpcSs", "DcomLaunch", "LSM", "SamSs", "EventLog",
            "PlugPlay", "Power", "ProfSvc", "Schedule", "Winmgmt",
            "UserManager", "SystemEventsBroker"
        };

        [Theory]
        [InlineData("Tempo.csproj")]
        [InlineData("Tempo.ElevatedHelper\\Tempo.ElevatedHelper.csproj")]
        public void PublishProjects_DoNotEnablePublishTrimmedOrPublishSingleFile(string relativeCsprojPath)
        {
            string fullPath = Path.Combine(RepoRoot(), relativeCsprojPath);
            Assert.True(File.Exists(fullPath), $"Project file must exist at {fullPath}");

            XDocument doc = XDocument.Load(fullPath);
            foreach (string forbiddenProperty in new[] { "PublishTrimmed", "PublishSingleFile" })
            {
                var matches = doc.Descendants()
                    .Where(e => string.Equals(e.Name.LocalName, forbiddenProperty, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                foreach (XElement el in matches)
                {
                    Assert.False(
                        string.Equals(el.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase),
                        $"{relativeCsprojPath} must never enable <{forbiddenProperty}>true</{forbiddenProperty}>.");
                }
            }

            string projectDir = Path.GetDirectoryName(fullPath)!;
            string publishProfilesDir = Path.Combine(projectDir, "Properties", "PublishProfiles");
            if (Directory.Exists(publishProfilesDir))
            {
                foreach (string pubxml in Directory.EnumerateFiles(publishProfilesDir, "*.pubxml", SearchOption.AllDirectories))
                {
                    XDocument profileDoc = XDocument.Load(pubxml);
                    foreach (string forbiddenProperty in new[] { "PublishTrimmed", "PublishSingleFile" })
                    {
                        var matches = profileDoc.Descendants()
                            .Where(e => string.Equals(e.Name.LocalName, forbiddenProperty, StringComparison.OrdinalIgnoreCase))
                            .ToList();
                        foreach (XElement el in matches)
                        {
                            Assert.False(
                                string.Equals(el.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase),
                                $"{pubxml} must never enable <{forbiddenProperty}>true</{forbiddenProperty}>.");
                        }
                    }
                }
            }
        }

        [Fact]
        public void BatchActionAllowlist_RemainsLockedAtExactEightProductionActions()
        {
            Assert.Equal(8, BatchActionAllowlist.ProductionActionIds.Count);
            Assert.Equal(
                ExpectedLockedActionIds.OrderBy(id => id, StringComparer.Ordinal),
                BatchActionAllowlist.ProductionActionIds.OrderBy(id => id, StringComparer.Ordinal));
        }

        [Fact]
        public void HardcodedRedList_Protects27CriticalServices_RejectsResetBase_AndBlocksCoreAppx()
        {
            Assert.Equal(27, Expected27CriticalServices.Length);
            Assert.Equal(27, HardcodedRedList.CriticalServices.Count);

            foreach (string service in Expected27CriticalServices)
            {
                Assert.True(HardcodedRedList.IsCriticalService(service), $"Service {service} must be critical.");
                Assert.False(
                    HardcodedRedList.ValidateTarget(RedListTargetKind.Service, service).IsAllowed,
                    $"Service {service} must be blocked by HardcodedRedList.");
            }

            Assert.True(HardcodedRedList.IsRedListed("/ResetBase"));
            Assert.False(HardcodedRedList.ValidateTarget(RedListTargetKind.BatchStep, "/ResetBase").IsAllowed);
            Assert.Throws<ArgumentOutOfRangeException>(() => DismCommandLine.ArgumentsFor("/ResetBase"));
            Assert.DoesNotContain("/ResetBase", DismCommandLine.ArgumentsFor("analyze"), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("/ResetBase", DismCommandLine.ArgumentsFor("cleanup"), StringComparison.OrdinalIgnoreCase);

            foreach (string protectedAppx in new[]
            {
                "Microsoft.WindowsStore",
                "Microsoft.DesktopAppInstaller",
                "Microsoft.SecHealthUI",
                "Microsoft.WindowsDefender",
                "Microsoft.StorePurchaseApp"
            })
            {
                Assert.False(
                    HardcodedRedList.ValidateTarget(RedListTargetKind.Debloat, protectedAppx).IsAllowed,
                    $"Protected AppX '{protectedAppx}' must be blocked by HardcodedRedList.");
            }
        }

        [Fact]
        public void HelperTrust_EnforcesSignPathFoundationPublisher()
        {
            Assert.Equal("SignPath Foundation", HelperTrust.ExpectedPublisher);
        }

        [Fact]
        public void ViewModels_ContainZeroConfigureAwaitFalse()
        {
            string viewModelsDir = Path.Combine(RepoRoot(), "ViewModels");
            Assert.True(Directory.Exists(viewModelsDir), $"ViewModels directory must exist at {viewModelsDir}");

            string[] files = Directory.GetFiles(viewModelsDir, "*.cs", SearchOption.AllDirectories);
            Assert.NotEmpty(files);

            foreach (string file in files)
            {
                string content = File.ReadAllText(file);
                Assert.DoesNotContain("ConfigureAwait(false)", content, StringComparison.Ordinal);
            }
        }

        [Fact]
        public void ProductionUiAndServices_ContainZeroDangerousTrimOrResetBaseExecutionPaths()
        {
            string root = RepoRoot();
            string[] candidateFiles = Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
                .Where(p => p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                         || p.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase))
                .Where(p => !IsNonProductionPath(root, p))
                .ToArray();

            Assert.NotEmpty(candidateFiles);

            foreach (string file in candidateFiles)
            {
                string content = File.ReadAllText(file);
                string rel = Path.GetRelativePath(root, file);

                Assert.False(
                    content.Contains("BtnTrimDrive", StringComparison.Ordinal),
                    $"{rel} must not contain BtnTrimDrive.");
                Assert.False(
                    content.Contains("BtnSsdTrim_Click", StringComparison.Ordinal),
                    $"{rel} must not contain BtnSsdTrim_Click.");
                Assert.False(
                    content.Contains("Optimize-Volume", StringComparison.OrdinalIgnoreCase),
                    $"{rel} must not contain Optimize-Volume.");

                // Strip comments and string-literal explanations/error messages before checking for /ResetBase command execution
                string codeWithoutComments = StripComments(content, file.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase));
                Assert.False(
                    Regex.IsMatch(codeWithoutComments, @"/StartComponentCleanup\s+/ResetBase", RegexOptions.IgnoreCase),
                    $"{rel} must never invoke /StartComponentCleanup /ResetBase.");
                Assert.False(
                    Regex.IsMatch(codeWithoutComments, @"(Arguments|ArgumentsFor|ProcessStartInfo|StartProcess)\b[^\r\n;]*ResetBase", RegexOptions.IgnoreCase),
                    $"{rel} must never pass /ResetBase to a process invocation.");
            }
        }

        [Fact]
        public void StringsEnAndAr_Have100PercentKeyParity_AndZeroArabicInEnglish()
        {
            string root = RepoRoot();
            string enPath = Path.Combine(root, "Resources", "Strings.en.xaml");
            string arPath = Path.Combine(root, "Resources", "Strings.ar.xaml");

            Assert.True(File.Exists(enPath));
            Assert.True(File.Exists(arPath));

            var enDoc = XDocument.Load(enPath);
            var arDoc = XDocument.Load(arPath);
            XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";

            var enEntries = enDoc.Root!.Elements()
                .Select(e => (Key: (string?)e.Attribute(xNs + "Key"), Value: e.Value))
                .Where(pair => !string.IsNullOrEmpty(pair.Key))
                .ToDictionary(pair => pair.Key!, pair => pair.Value, StringComparer.Ordinal);

            var arEntries = arDoc.Root!.Elements()
                .Select(e => (Key: (string?)e.Attribute(xNs + "Key"), Value: e.Value))
                .Where(pair => !string.IsNullOrEmpty(pair.Key))
                .ToDictionary(pair => pair.Key!, pair => pair.Value, StringComparer.Ordinal);

            Assert.NotEmpty(enEntries);
            Assert.Empty(enEntries.Keys.Except(arEntries.Keys));
            Assert.Empty(arEntries.Keys.Except(enEntries.Keys));

            foreach (var kv in enEntries)
            {
                Assert.False(string.IsNullOrWhiteSpace(kv.Value), $"Strings.en.xaml key '{kv.Key}' must not be empty.");
                Assert.DoesNotMatch(@"[\u0600-\u06FF]", kv.Value);
            }

            foreach (var kv in arEntries)
            {
                Assert.False(string.IsNullOrWhiteSpace(kv.Value), $"Strings.ar.xaml key '{kv.Key}' must not be empty.");
            }
        }

        private static bool IsNonProductionPath(string root, string fullPath)
        {
            string rel = Path.GetRelativePath(root, fullPath).Replace('/', '\\');
            string[] segments = rel.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            return segments.Any(seg =>
                seg.Equals("Tempo.Tests", StringComparison.OrdinalIgnoreCase)
                || seg.Equals("bin", StringComparison.OrdinalIgnoreCase)
                || seg.Equals("obj", StringComparison.OrdinalIgnoreCase)
                || seg.Equals("scratch", StringComparison.OrdinalIgnoreCase)
                || seg.Equals("publish_tempo", StringComparison.OrdinalIgnoreCase)
                || seg.Equals("publish_zenith", StringComparison.OrdinalIgnoreCase)
                || seg.Equals(".git", StringComparison.OrdinalIgnoreCase));
        }

        private static string StripComments(string text, bool isXaml)
        {
            string noXmlComments = Regex.Replace(text, @"<!--.*?-->", string.Empty, RegexOptions.Singleline);
            if (isXaml)
                return noXmlComments;

            string noBlockComments = Regex.Replace(noXmlComments, @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
            return Regex.Replace(noBlockComments, @"//[^\r\n]*", string.Empty);
        }
    }
}
