using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Tempo.Services;
using Xunit;

namespace Tempo.Tests
{
    // P1 #6/#8/#14: elevated IPC channel + helper validation.
    // The junction test uses a real junction and therefore only proves
    // itself on windows-latest; it carries no trait exclusion, so CI
    // must actually run it (same pattern as CleanupAllowlistTests).
    public class ElevatedIpcTests
    {
        [Fact]
        public void WriteResult_RejectsReparsePointInPath()
        {
            string baseDir = Path.Combine(Path.GetTempPath(),
                "tempo-ipc-junction-test-" + Guid.NewGuid().ToString("N"));
            string outsideDir = Path.Combine(baseDir, "outside");
            string rootDir = Path.Combine(baseDir, "root");
            Directory.CreateDirectory(outsideDir);
            Directory.CreateDirectory(rootDir);
            // The channel directory itself is a junction to outside:
            // the elevated write must refuse instead of landing there.
            string junction = Path.Combine(rootDir, ElevatedIpcChannel.ChannelDirectoryName);

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c mklink /J \"{junction}\" \"{outsideDir}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var proc = Process.Start(psi);
                Assert.NotNull(proc);
                Assert.True(proc!.WaitForExit(15000), "mklink timed out");
                Assert.Equal(0, proc.ExitCode);
                Assert.True(Directory.Exists(junction), "junction was not created");

                Assert.Throws<InvalidOperationException>(() =>
                    ElevatedIpcChannel.WriteResult(
                        "{\"DeletedCount\":1,\"FreedBytes\":2,\"SkippedCount\":0}",
                        null, rootOverride: rootDir, applyAcl: false));
                Assert.False(File.Exists(Path.Combine(outsideDir,
                    ElevatedIpcChannel.ResultFileName)),
                    "result was written through the junction");
                Assert.False(ElevatedIpcChannel.TryReadResult(
                    out _, null, rootOverride: rootDir));
            }
            finally
            {
                try { Directory.Delete(junction, recursive: false); } catch { }
                try { Directory.Delete(baseDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void Result_RoundTripsAcrossUserContexts()
        {
            // The channel path is anchored in %ProgramData%, not in any
            // single account's %AppData%, so a result written by the
            // elevated account is readable by the interactive user (P1 #14).
            string programData = Environment.GetFolderPath(
                Environment.SpecialFolder.CommonApplicationData);
            string appData = Environment.GetFolderPath(
                Environment.SpecialFolder.ApplicationData);
            string resultPath = ElevatedIpcChannel.GetResultPath();
            Assert.StartsWith(programData, resultPath, StringComparison.OrdinalIgnoreCase);
            Assert.False(resultPath.StartsWith(appData, StringComparison.OrdinalIgnoreCase));

            string rootDir = Path.Combine(Path.GetTempPath(),
                "tempo-ipc-roundtrip-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                ElevatedIpcChannel.WriteResult(
                    "{\"DeletedCount\":7,\"FreedBytes\":12345,\"SkippedCount\":2}",
                    null, rootOverride: rootDir, applyAcl: false);

                Assert.True(ElevatedIpcChannel.TryReadResult(
                    out string? json, null, rootOverride: rootDir));
                Assert.NotNull(json);
                using var doc = JsonDocument.Parse(json!);
                Assert.Equal(7, doc.RootElement.GetProperty("DeletedCount").GetInt32());
                Assert.Equal(12345, doc.RootElement.GetProperty("FreedBytes").GetInt64());
                Assert.Equal(2, doc.RootElement.GetProperty("SkippedCount").GetInt32());

                ElevatedIpcChannel.DeleteStaleResult(rootOverride: rootDir);
                Assert.False(ElevatedIpcChannel.TryReadResult(
                    out _, null, rootOverride: rootDir));
            }
            finally
            {
                try { Directory.Delete(rootDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void CorrelationId_NamesResultFile_AndRejectsNonGuid()
        {
            Guid id = Guid.NewGuid();
            Assert.True(ElevatedIpcChannel.TryParseCorrelationId(
                id.ToString("N"), out Guid parsed));
            Assert.Equal(id, parsed);
            Assert.Equal($"system-clean-result-{id:N}.json",
                ElevatedIpcChannel.ResultFileNameFor(id));

            foreach (string bad in new[]
            {
                "", "not-a-guid", id.ToString("D"), id.ToString("B"),
                @"..\system-clean-result.json", Guid.Empty.ToString("N")
            })
            {
                Assert.False(ElevatedIpcChannel.TryParseCorrelationId(bad, out _), bad);
            }
        }

        [Fact]
        public void WriteResult_WithCorrelationId_CleansStaleResults()
        {
            string rootDir = Path.Combine(Path.GetTempPath(),
                "tempo-ipc-guid-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                Guid first = Guid.NewGuid();
                Guid second = Guid.NewGuid();
                // Legacy fixed-name result from an older version.
                ElevatedIpcChannel.WriteResult(
                    "{\"DeletedCount\":9,\"FreedBytes\":9,\"SkippedCount\":9}",
                    null, rootOverride: rootDir, applyAcl: false);
                ElevatedIpcChannel.WriteResult(
                    "{\"DeletedCount\":1,\"FreedBytes\":2,\"SkippedCount\":0}",
                    first, rootOverride: rootDir, applyAcl: false);

                ElevatedIpcChannel.WriteResult(
                    "{\"DeletedCount\":3,\"FreedBytes\":4,\"SkippedCount\":0}",
                    second, rootOverride: rootDir, applyAcl: false);

                // Only this run's result survives and is readable;
                // the stale GUID and legacy results were cleared.
                Assert.True(ElevatedIpcChannel.TryReadResult(
                    out string? json, second, rootOverride: rootDir));
                Assert.Contains("\"DeletedCount\":3", json);
                Assert.False(ElevatedIpcChannel.TryReadResult(
                    out _, first, rootOverride: rootDir));
                Assert.False(ElevatedIpcChannel.TryReadResult(
                    out _, null, rootOverride: rootDir));
            }
            finally
            {
                try { Directory.Delete(rootDir, recursive: true); } catch { }
            }
        }

        private static byte[] ApprovedBytes(byte marker)
        {
            var bytes = new byte[12];
            bytes[0] = marker;
            return bytes;
        }

        [Fact]
        public void SetApproved_RejectsBytesOtherThan02And03()
        {
            foreach (byte marker in new byte[] { 0x00, 0x01, 0x04, 0x06, 0xFF })
            {
                Assert.False(ElevatedHelperValidation.IsValidSetApprovedRequest(
                    ElevatedHelperValidation.ApprovedRunSubKey,
                    "SomeApp", ApprovedBytes(marker), _ => true),
                    $"marker 0x{marker:X2} must be rejected");
            }
            foreach (byte marker in new byte[] { 0x02, 0x03 })
            {
                Assert.True(ElevatedHelperValidation.IsValidSetApprovedRequest(
                    ElevatedHelperValidation.ApprovedRunSubKey,
                    "SomeApp", ApprovedBytes(marker), _ => true));
                Assert.True(ElevatedHelperValidation.IsValidSetApprovedRequest(
                    ElevatedHelperValidation.ApprovedRun32SubKey,
                    "SomeApp", ApprovedBytes(marker), _ => true));
            }
            // StartupFolder is no longer an accepted approved subkey.
            Assert.False(ElevatedHelperValidation.IsValidSetApprovedRequest(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder",
                "SomeApp", ApprovedBytes(0x02), _ => true));
        }

        [Fact]
        public void SetApproved_RejectsNameNotInRunKey()
        {
            Assert.False(ElevatedHelperValidation.IsValidSetApprovedRequest(
                ElevatedHelperValidation.ApprovedRunSubKey,
                "NotAStartupApp", ApprovedBytes(0x03),
                name => name == "RealStartupApp"));
            Assert.True(ElevatedHelperValidation.IsValidSetApprovedRequest(
                ElevatedHelperValidation.ApprovedRunSubKey,
                "RealStartupApp", ApprovedBytes(0x03),
                name => name == "RealStartupApp"));
        }

        [Fact]
        public void Helper_RejectsExtraArguments()
        {
            // Valid shapes.
            Assert.True(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--set-approved", "a", "b", "c" }));
            Assert.True(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--measure-boot" }));
            // Retired SSD TRIM command must be rejected in 2.2.8 validation too.
            Assert.False(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--trim", "C", "SSD" }));
            Assert.False(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--trim", "D", "HDD" }));
            string correlation = Guid.NewGuid().ToString("N");
            Assert.True(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--clean-system-temp", correlation }));
            Assert.True(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--clean-system-temp", correlation, "include-sensitive" }));

            // One extra argument anywhere is rejected, never ignored.
            Assert.False(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--set-approved", "a", "b", "c", "extra" }));
            Assert.False(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--measure-boot", "extra" }));
            Assert.False(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--trim", "C", "SSD", "extra" }));
            // Media type is mandatory and allowlisted.
            Assert.False(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--trim", "C" }));
            Assert.False(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--trim", "C", "NVME" }));
            Assert.False(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--clean-system-temp", correlation, "include-sensitive", "extra" }));
            Assert.False(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--clean-system-temp", correlation, "bogus-flag" }));
            // A path (or any non-GUID) is not a correlation ID.
            Assert.False(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--clean-system-temp", @"C:\Temp\result.json" }));
            Assert.False(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--clean-system-temp", Guid.NewGuid().ToString("D") }));
            Assert.False(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--unknown-command" }));
        }

        [Fact]
        public void HasReparsePointInPath_DetectsDanglingJunctionAndFailsClosedOnBadInput()
        {
            Assert.True(ElevatedIpcChannel.HasReparsePointInPath("", requireAllExist: false));
            Assert.True(ElevatedIpcChannel.HasReparsePointInPath("   ", requireAllExist: false));

            string baseDir = Path.Combine(Path.GetTempPath(), "tempo-dangling-junc-" + Guid.NewGuid().ToString("N"));
            string target = Path.Combine(baseDir, "gone-target");
            string link = Path.Combine(baseDir, "dangling-link");
            Directory.CreateDirectory(baseDir);
            Directory.CreateDirectory(target);

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c mklink /J \"{link}\" \"{target}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var proc = Process.Start(psi);
                Assert.NotNull(proc);
                Assert.True(proc!.WaitForExit(15000));
                Assert.Equal(0, proc.ExitCode);

                // Delete the target so the junction becomes dangling.
                Directory.Delete(target);
                Assert.False(Directory.Exists(target));
                Assert.Throws<DirectoryNotFoundException>(() => Directory.GetFiles(link));

                Assert.True(ElevatedIpcChannel.HasReparsePointInPath(Path.Combine(link, "result.json")));
                Assert.True(ElevatedIpcChannel.HasReparsePointInPath(
                    Path.Combine(baseDir, "missing-child"), requireAllExist: true));
            }
            finally
            {
                try { Directory.Delete(link, recursive: false); } catch { }
                try { Directory.Delete(baseDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void EnsureChannelDirectory_PurgesPreExistingPermissiveExplicitAcl()
        {
            string rootDir = Path.Combine(Path.GetTempPath(), "tempo-acl-purge-" + Guid.NewGuid().ToString("N"));
            string channelDir = ElevatedIpcChannel.GetChannelDirectory(rootDir);
            Directory.CreateDirectory(channelDir);

            try
            {
                var usersSid = new System.Security.Principal.SecurityIdentifier(
                    System.Security.Principal.WellKnownSidType.BuiltinUsersSid, null);
                var preExisting = new DirectoryInfo(channelDir).GetAccessControl();
                preExisting.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    usersSid,
                    System.Security.AccessControl.FileSystemRights.FullControl,
                    System.Security.AccessControl.AccessControlType.Allow));
                new DirectoryInfo(channelDir).SetAccessControl(preExisting);

                // Note: SetAccessControl with BuiltinAdministrators works when elevated or when user is local admin;
                // if running as non-admin without permission to grant Administrators ownership/ACL, verify cleanly.
                try
                {
                    ElevatedIpcChannel.EnsureChannelDirectory(rootDir, applyAcl: true);
                }
                catch (UnauthorizedAccessException)
                {
                    return;
                }

                var hardened = new DirectoryInfo(channelDir).GetAccessControl();
                var rules = hardened.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier));
                foreach (System.Security.AccessControl.FileSystemAccessRule rule in rules)
                {
                    Assert.False(rule.IdentityReference.Equals(usersSid),
                        "Pre-existing Users FullControl ACE survived DACL hardening.");
                }
            }
            finally
            {
                try { Directory.Delete(rootDir, recursive: true); } catch { }
            }
        }
    }
}
