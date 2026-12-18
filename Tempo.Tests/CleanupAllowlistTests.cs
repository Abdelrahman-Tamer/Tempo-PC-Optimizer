using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Tempo.Services;
using Xunit;

namespace Tempo.Tests
{
    public class CleanupAllowlistTests
    {
        [Fact]
        public void IsSafePath_RejectsTempEnvPointingToUserWorkFolder()
        {
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

            // A TEMP/TMP value redirected at a work folder is not an expected
            // Temp root and must never become a deletion root (P0 #2).
            string workFolder = Path.Combine(userProfile, "Documents", "MyProject");
            Assert.False(CleanupService.IsExpectedTempRoot(workFolder, localAppData, winDir));
            Assert.False(CleanupService.IsSafePath(Path.Combine(workFolder, "important.txt")));

            string downloads = Path.Combine(userProfile, "Downloads");
            Assert.False(CleanupService.IsExpectedTempRoot(downloads, localAppData, winDir));
        }

        [Fact]
        public void IsSafePath_RejectsUncShareRoot()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

            Assert.False(CleanupService.IsExpectedTempRoot(@"\\server\share\Temp", localAppData, winDir));
            Assert.False(CleanupService.IsSafePath(@"\\server\share\Temp\file.tmp"));
        }

        [Fact]
        public void IsSafePath_AllowsKnownTempRoots()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

            string userTemp = Path.Combine(localAppData, "Temp");
            string windowsTemp = Path.Combine(winDir, "Temp");

            Assert.True(CleanupService.IsExpectedTempRoot(userTemp, localAppData, winDir));
            Assert.True(CleanupService.IsExpectedTempRoot(windowsTemp, localAppData, winDir));
            Assert.True(CleanupService.IsSafePath(Path.Combine(userTemp, "sample.tmp")));
            Assert.True(CleanupService.IsSafePath(Path.Combine(windowsTemp, "sample.tmp")));
            // A random folder elsewhere on disk is not on the allowlist.
            Assert.False(CleanupService.IsSafePath(@"C:\SomeRandomFolder\file.tmp"));
        }

        [Fact]
        public void SafeEnumerateFiles_ExcludesFilesNewerThan24Hours()
        {
            string root = Path.Combine(Path.GetTempPath(), "tempo-cutoff-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                string oldFile = Path.Combine(root, "old.tmp");
                string newFile = Path.Combine(root, "new.tmp");
                File.WriteAllText(oldFile, "old");
                File.WriteAllText(newFile, "new");
                File.SetLastWriteTime(oldFile, DateTime.Now.AddHours(-48));
                File.SetLastWriteTime(newFile, DateTime.Now.AddHours(-1));

                var files = CleanupService
                    .SafeEnumerateFiles(new DirectoryInfo(root), apply24HourCutoff: true)
                    .Select(f => f.Name)
                    .ToList();

                Assert.Contains("old.tmp", files);
                Assert.DoesNotContain("new.tmp", files);
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }

        [Fact]
        public void DefaultQuickClean_ExcludesSensitiveSystemLocations()
        {
            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string[] sensitive =
            {
                Path.Combine(winDir, "Prefetch"),
                Path.Combine(winDir, "SoftwareDistribution", "Download"),
                Path.Combine(winDir, "Logs", "CBS"),
                Path.Combine(winDir, "Minidump")
            };

            var defaultDirs = CleanupService.GetQuickCleanDirectories(includeSensitiveSystemLocations: false);
            foreach (string dir in sensitive)
            {
                Assert.DoesNotContain(defaultDirs, d => d.Equals(dir, StringComparison.OrdinalIgnoreCase));
                // And the default allowlist refuses files inside them.
                Assert.False(CleanupService.IsSafePath(Path.Combine(dir, "sample.bin")));
            }
            Assert.DoesNotContain(defaultDirs, d => d.IndexOf("WER", StringComparison.OrdinalIgnoreCase) >= 0);

            // They appear only behind the explicit opt-in.
            var optInDirs = CleanupService.GetQuickCleanDirectories(includeSensitiveSystemLocations: true);
            foreach (string dir in sensitive)
            {
                Assert.Contains(optInDirs, d => d.Equals(dir, StringComparison.OrdinalIgnoreCase));
                Assert.True(CleanupService.IsSafePath(
                    Path.Combine(dir, "sample.bin"),
                    includeSensitiveSystemLocations: true));
            }
            Assert.Contains(optInDirs, d => d.IndexOf("WER", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        [Fact]
        public void Delete_RejectsPathWithReparseAncestor()
        {
            // Real junction on windows-latest: a junction planted inside an
            // allowed Temp root points outside it. Deleting through it must be
            // refused even though the lexical path looks allowlisted (P1 #7).
            string baseDir = Path.Combine(Path.GetTempPath(), "tempo-junction-test-" + Guid.NewGuid().ToString("N"));
            string outsideDir = Path.Combine(baseDir, "outside");
            string rootDir = Path.Combine(baseDir, "root");
            Directory.CreateDirectory(outsideDir);
            Directory.CreateDirectory(rootDir);
            string junction = Path.Combine(rootDir, "link");
            string victim = Path.Combine(outsideDir, "victim.txt");
            File.WriteAllText(victim, "do not delete");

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

                var throughJunction = new FileInfo(Path.Combine(junction, "victim.txt"));
                Assert.False(CleanupService.TryDeleteFileSafely(throughJunction));
                Assert.True(File.Exists(victim), "file outside the allowlist was deleted through a junction");
            }
            finally
            {
                // Remove the junction itself (not its target), then the tree.
                try { Directory.Delete(junction, recursive: false); } catch { }
                try { Directory.Delete(baseDir, recursive: true); } catch { }
            }
        }
    }
}
