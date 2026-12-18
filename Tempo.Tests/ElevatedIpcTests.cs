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
                        rootOverride: rootDir, applyAcl: false));
                Assert.False(File.Exists(Path.Combine(outsideDir,
                    ElevatedIpcChannel.ResultFileName)),
                    "result was written through the junction");
                Assert.False(ElevatedIpcChannel.TryReadResult(
                    out _, rootOverride: rootDir));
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
                    rootOverride: rootDir, applyAcl: false);

                Assert.True(ElevatedIpcChannel.TryReadResult(
                    out string? json, rootOverride: rootDir));
                Assert.NotNull(json);
                using var doc = JsonDocument.Parse(json!);
                Assert.Equal(7, doc.RootElement.GetProperty("DeletedCount").GetInt32());
                Assert.Equal(12345, doc.RootElement.GetProperty("FreedBytes").GetInt64());
                Assert.Equal(2, doc.RootElement.GetProperty("SkippedCount").GetInt32());

                ElevatedIpcChannel.DeleteStaleResult(rootOverride: rootDir);
                Assert.False(ElevatedIpcChannel.TryReadResult(
                    out _, rootOverride: rootDir));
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
            Assert.True(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--trim", "C" }));
            Assert.True(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--clean-system-temp", "cGF0aA==" }));
            Assert.True(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--clean-system-temp", "cGF0aA==", "include-sensitive" }));

            // One extra argument anywhere is rejected, never ignored.
            Assert.False(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--set-approved", "a", "b", "c", "extra" }));
            Assert.False(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--measure-boot", "extra" }));
            Assert.False(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--trim", "C", "extra" }));
            Assert.False(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--clean-system-temp", "cGF0aA==", "include-sensitive", "extra" }));
            Assert.False(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--clean-system-temp", "cGF0aA==", "bogus-flag" }));
            Assert.False(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--unknown-command" }));
        }
    }
}
