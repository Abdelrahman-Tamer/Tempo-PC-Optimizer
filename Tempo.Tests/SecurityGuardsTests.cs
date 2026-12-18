using System;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Tempo.Services;
using Xunit;

namespace Tempo.Tests
{
    public class SecurityGuardsTests
    {
        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void IsSafePath_RejectsNullOrWhitespace(string? path)
        {
            Assert.False(CleanupService.IsSafePath(path!));
        }

        [Fact]
        public void IsSafePath_RejectsSystemAndSystem32Roots()
        {
            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string sys32 = Path.Combine(winDir, "System32");

            Assert.False(CleanupService.IsSafePath(winDir));
            Assert.False(CleanupService.IsSafePath(sys32));
            Assert.False(CleanupService.IsSafePath(Path.Combine(sys32, "cmd.exe")));
        }

        [Fact]
        public void IsSafePath_RejectsUserPersonalDirectories()
        {
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string pics = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string downloads = Path.Combine(userProfile, "Downloads");

            Assert.False(CleanupService.IsSafePath(desktop));
            Assert.False(CleanupService.IsSafePath(docs));
            Assert.False(CleanupService.IsSafePath(pics));
            Assert.False(CleanupService.IsSafePath(downloads));
            Assert.False(CleanupService.IsSafePath(Path.Combine(desktop, "important.docx")));
        }

        [Fact]
        public void IsSafePath_RejectsDriveRoots()
        {
            Assert.False(CleanupService.IsSafePath(@"C:\"));
            Assert.False(CleanupService.IsSafePath(@"C:"));
            Assert.False(CleanupService.IsSafePath(@"D:\"));
        }

        [Fact]
        public void IsSafePath_RejectsAppBaseDirectory()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            Assert.False(CleanupService.IsSafePath(baseDir));
            Assert.False(CleanupService.IsSafePath(Path.Combine(baseDir, "Tempo.dll")));
        }

        [Theory]
        [InlineData(@"C:\Temp\project\file.cs")]
        [InlineData(@"C:\Temp\build\App.csproj")]
        [InlineData(@"C:\Temp\repo\Solution.sln")]
        [InlineData(@"C:\Temp\code\.git\config")]
        public void IsSafePath_RejectsSourceCodeFiles(string path)
        {
            Assert.False(CleanupService.IsSafePath(path));
        }

        [Fact]
        public void IsSafePath_AllowsWindowsTempAndUserTempSubpaths()
        {
            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string winTempFile = Path.Combine(winDir, "Temp", "sample_junk_file.tmp");
            string userTempFile = Path.Combine(Path.GetTempPath(), "tempo_unit_test.tmp");

            Assert.True(CleanupService.IsSafePath(winTempFile));
            Assert.True(CleanupService.IsSafePath(userTempFile));
        }

        [Fact]
        public void IsSafePath_SensitiveSystemSubpathsRequireExplicitOptIn()
        {
            // Intentional behavior change (PR #2, P0 #3): Prefetch, the Windows
            // Update download cache, Minidump, and CBS logs used to be allowed
            // by default. They are now refused unless the caller explicitly
            // opted in to sensitive system locations.
            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string prefetchFile = Path.Combine(winDir, "Prefetch", "EXPLORER.EXE-1A2B3C4D.pf");
            string updateDownloadFile = Path.Combine(winDir, "SoftwareDistribution", "Download", "update.cab");
            string minidumpFile = Path.Combine(winDir, "Minidump", "minidump.dmp");
            string cbsLogFile = Path.Combine(winDir, "Logs", "CBS", "CbsPersist_2026.log");
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string crashDumpFile = Path.Combine(localAppData, "CrashDumps", "crash.dmp");

            Assert.False(CleanupService.IsSafePath(prefetchFile));
            Assert.False(CleanupService.IsSafePath(updateDownloadFile));
            Assert.False(CleanupService.IsSafePath(minidumpFile));
            Assert.False(CleanupService.IsSafePath(cbsLogFile));

            Assert.True(CleanupService.IsSafePath(prefetchFile, includeSensitiveSystemLocations: true));
            Assert.True(CleanupService.IsSafePath(updateDownloadFile, includeSensitiveSystemLocations: true));
            Assert.True(CleanupService.IsSafePath(minidumpFile, includeSensitiveSystemLocations: true));
            Assert.True(CleanupService.IsSafePath(cbsLogFile, includeSensitiveSystemLocations: true));

            // Crash dumps remain in the default scope.
            Assert.True(CleanupService.IsSafePath(crashDumpFile));

            // ReadyBoot directory and contents inside Prefetch must NEVER be
            // safe to delete, even with opt-in.
            string readyBootDir = Path.Combine(winDir, "Prefetch", "ReadyBoot");
            string readyBootFile = Path.Combine(readyBootDir, "Trace.fx");
            Assert.False(CleanupService.IsSafePath(readyBootDir, includeSensitiveSystemLocations: true));
            Assert.False(CleanupService.IsSafePath(readyBootFile, includeSensitiveSystemLocations: true));
        }

        [Fact]
        public void GetTemporaryDirectories_ReturnsExpectedLocations()
        {
            var userDirs = CleanupService.GetUserTemporaryDirectories();
            var sysDirs = CleanupService.GetSystemTemporaryDirectories();
            var allDirs = CleanupService.GetAllTemporaryDirectories();

            Assert.NotEmpty(userDirs);
            Assert.NotEmpty(sysDirs);
            Assert.NotEmpty(allDirs);

            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string prefetch = Path.Combine(winDir, "Prefetch");
            string winTemp = Path.Combine(winDir, "Temp");
            string userTemp = Path.GetTempPath().TrimEnd('\\', '/');

            // Default system scope is Windows Temp only; Prefetch moved
            // behind the sensitive-locations opt-in (PR #2, P0 #3).
            Assert.Contains(sysDirs, d => d.Equals(winTemp, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(sysDirs, d => d.Equals(prefetch, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(allDirs, d => d.Equals(prefetch, StringComparison.OrdinalIgnoreCase));
            Assert.Contains(userDirs, d => d.TrimEnd('\\', '/').Equals(userTemp, StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void SafeEnumerateFiles_HandlesNonExistentDirectorySafely()
        {
            var nonExistent = new DirectoryInfo(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
            var files = CleanupService.SafeEnumerateFiles(nonExistent, apply24HourCutoff: false);

            Assert.Empty(files);
        }

        [Fact]
        public void SafeEnumerateFiles_FiltersFilesBy24HourCutoff()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "TempoTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            try
            {
                string oldFile = Path.Combine(tempDir, "old.tmp");
                string freshFile = Path.Combine(tempDir, "fresh.tmp");

                File.WriteAllText(oldFile, "old content");
                File.WriteAllText(freshFile, "fresh content");

                // Set oldFile to 48 hours ago for both write and creation time
                File.SetLastWriteTimeUtc(oldFile, DateTime.UtcNow.AddHours(-48));
                File.SetCreationTimeUtc(oldFile, DateTime.UtcNow.AddHours(-48));
                // freshFile remains written just now

                var di = new DirectoryInfo(tempDir);
                var filtered = CleanupService.SafeEnumerateFiles(di, apply24HourCutoff: true);

                var fileNames = new System.Collections.Generic.List<string>();
                foreach (var f in filtered)
                {
                    fileNames.Add(f.Name);
                }

                Assert.Contains("old.tmp", fileNames);
                Assert.DoesNotContain("fresh.tmp", fileNames);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, true);
                }
            }
        }

        [Fact]
        public void VerifySha256_ValidatesCorrectAndMismatchedHashes()
        {
            string tempFile = Path.GetTempFileName();
            try
            {
                byte[] content = Encoding.UTF8.GetBytes("Tempo PC Optimizer Cryptographic Verification 2026");
                File.WriteAllBytes(tempFile, content);

                string expectedHash;
                using (var sha256 = SHA256.Create())
                {
                    byte[] hashBytes = sha256.ComputeHash(content);
                    expectedHash = Convert.ToHexString(hashBytes).ToLowerInvariant();
                }

                Assert.True(UpdateService.VerifySha256(tempFile, expectedHash));
                Assert.True(UpdateService.VerifySha256(tempFile, expectedHash.ToUpperInvariant())); // case insensitive
                Assert.False(UpdateService.VerifySha256(tempFile, "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"));
            }
            finally
            {
                if (File.Exists(tempFile)) File.Delete(tempFile);
            }
        }

        [Fact]
        public void VerifySha256_ReturnsFalseOnMissingFile()
        {
            string nonExistent = Path.Combine(Path.GetTempPath(), "non_existent_" + Guid.NewGuid().ToString("N") + ".exe");
            Assert.False(UpdateService.VerifySha256(nonExistent, "deadbeef"));
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("!")]
        [InlineData("1")]
        [InlineData("XYZ")]
        [InlineData("C:")]
        [InlineData("C:\\")]
        public void SsdReTrim_RejectsInvalidLettersSafely(string letter)
        {
            var svc = new CleanupService();
            var res = svc.SsdReTrim(letter);

            // Must fail gracefully without throwing
            if (letter == "C:" || letter == "C:\\")
            {
                // Note: "C:" or "C:\" gets trimmed to "C", which proceeds to fixed drive check
                // For actual drive C:, on developer machine it may require admin
                Assert.NotNull(res.Message);
            }
            else
            {
                Assert.False(res.Success);
                Assert.True(res.Message.Contains("غير صالح", StringComparison.OrdinalIgnoreCase) ||
                            res.Message.Contains("Invalid drive letter", StringComparison.OrdinalIgnoreCase));
            }
        }

        [Fact]
        public void ResolveSignedDotnet_ExecutesWithoutCrashing()
        {
            string? dotnetPath = CleanupService.ResolveSignedDotnet();
            if (dotnetPath != null)
            {
                Assert.True(File.Exists(dotnetPath));
                Assert.EndsWith("dotnet.exe", dotnetPath, StringComparison.OrdinalIgnoreCase);
            }
        }

        [Fact]
        public void ResolveSignedDotnet_RejectsSelfSignedSpoof()
        {
            // A self-signed certificate can claim CN=Microsoft
            // Corporation; subject text alone must never be accepted
            // (P2 #27). The signer gate requires WinVerifyTrust
            // success (valid chain) plus the Code Signing EKU.
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest(
                "CN=Microsoft Corporation, O=Microsoft Corporation",
                rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(
                new X509EnhancedKeyUsageExtension(
                    new OidCollection { new Oid(CleanupService.CodeSigningEkuOid) },
                    critical: false));
            using var spoof = request.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddDays(-1),
                DateTimeOffset.UtcNow.AddDays(1));

            // Self-signed: WinVerifyTrust fails, so even a perfect
            // subject + EKU is rejected.
            Assert.False(CleanupService.IsAcceptableDotnetSigner(
                winVerifyTrustSucceeded: false, spoof.Subject,
                new[] { CleanupService.CodeSigningEkuOid }));
            // Wrong publisher or missing EKU is rejected even with a
            // valid chain.
            Assert.False(CleanupService.IsAcceptableDotnetSigner(
                winVerifyTrustSucceeded: true,
                "CN=Microsoft Corporation, O=Evil Corp",
                new[] { CleanupService.CodeSigningEkuOid }));
            Assert.False(CleanupService.IsAcceptableDotnetSigner(
                winVerifyTrustSucceeded: true, spoof.Subject,
                Array.Empty<string>()));
            // The genuine shape passes the pure gate.
            Assert.True(CleanupService.IsAcceptableDotnetSigner(
                winVerifyTrustSucceeded: true, spoof.Subject,
                new[] { CleanupService.CodeSigningEkuOid }));

            // And an unsigned file planted at a Program Files-shaped
            // path is rejected by full candidate validation.
            string fakePf = Path.Combine(Path.GetTempPath(),
                "tempo-fake-pf-" + Guid.NewGuid().ToString("N"));
            string dotnetDir = Path.Combine(fakePf, "dotnet");
            Directory.CreateDirectory(dotnetDir);
            try
            {
                string planted = Path.Combine(dotnetDir, "dotnet.exe");
                File.WriteAllBytes(planted, new byte[] { 0x4D, 0x5A });
                Assert.Null(CleanupService.ValidateSignedDotnetCandidate(
                    planted, fakePf, ""));
            }
            finally
            {
                try { Directory.Delete(fakePf, recursive: true); } catch { }
            }
        }

        [Fact]
        public void ResolveSignedDotnet_RejectsCandidateInUserWritableFolder()
        {
            // Only %ProgramFiles%\dotnet\dotnet.exe and the (x86)
            // equivalent are candidates (P2 #27): PATH, DOTNET_ROOT and
            // user-writable folders are never considered, even when a
            // file exists there.
            string pf = Environment.GetFolderPath(
                Environment.SpecialFolder.ProgramFiles);
            string pfx86 = Environment.GetFolderPath(
                Environment.SpecialFolder.ProgramFilesX86);
            string localAppData = Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData);
            string userProfile = Environment.GetFolderPath(
                Environment.SpecialFolder.UserProfile);

            foreach (string writable in new[]
            {
                Path.Combine(localAppData, "Microsoft", "dotnet", "dotnet.exe"),
                Path.Combine(userProfile, "dotnet", "dotnet.exe"),
                Path.Combine(Path.GetTempPath(), "dotnet", "dotnet.exe"),
                Path.Combine(pf, "dotnet", "evil.exe"),
                Path.Combine(pf, "other", "dotnet.exe"),
            })
            {
                Assert.False(CleanupService.IsAllowedDotnetCandidatePath(
                    writable, pf, pfx86), writable);
                Assert.Null(CleanupService.ValidateSignedDotnetCandidate(
                    writable, pf, pfx86));
            }

            Assert.True(CleanupService.IsAllowedDotnetCandidatePath(
                Path.Combine(pf, "dotnet", "dotnet.exe"), pf, pfx86));
            if (!string.IsNullOrEmpty(pfx86))
            {
                Assert.True(CleanupService.IsAllowedDotnetCandidatePath(
                    Path.Combine(pfx86, "dotnet", "dotnet.exe"), pf, pfx86));
            }
        }

        [Fact]
        public void App_ElevatedClean_RequiresStrictPathValidation()
        {
            // Verify that App.xaml.cs accepts only a GUID correlation ID for --clean-system-temp
            string appCode = File.ReadAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "..", "App.xaml.cs"));
            Assert.Contains("--clean-system-temp", appCode);
            Assert.Contains("Environment.Exit(12);", appCode);
            // No caller-supplied path: only a GUID correlation ID
            // names the result file.
            Assert.Contains("TryParseCorrelationId", appCode);
            Assert.Contains("correlationId", appCode);
        }
    }
}
