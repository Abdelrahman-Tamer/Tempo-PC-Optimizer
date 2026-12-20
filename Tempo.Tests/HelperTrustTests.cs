using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using Tempo.Services.Elevation;
using Xunit;

namespace Tempo.Tests
{
    public class HelperTrustTests
    {
        private static readonly SecurityIdentifier AdminSid =
            new(WellKnownSidType.BuiltinAdministratorsSid, null);
        private static readonly SecurityIdentifier SystemSid =
            new(WellKnownSidType.LocalSystemSid, null);
        private static readonly SecurityIdentifier TrustedInstallerSid =
            new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");
        private static readonly SecurityIdentifier UsersSid =
            new(WellKnownSidType.BuiltinUsersSid, null);
        private static readonly SecurityIdentifier CreatorOwnerSid =
            new(WellKnownSidType.CreatorOwnerSid, null);

        private sealed class FakeProbes : IHelperTrustProbes
        {
            public IReadOnlyList<string> ProgramFilesRoots { get; init; } = new[] { @"C:\Program Files" };
            public Func<string, bool> FileExistsFn { get; init; } = _ => true;
            public Func<string, bool> DirectoryExistsFn { get; init; } = _ => true;
            public Func<string, bool> HasReparsePointFn { get; init; } = _ => false;
            public Func<string, SecurityDescriptorSnapshot> DirSecurityFn { get; init; } =
                _ => TrustedDirectorySecurity(TrustedInstallerSid);
            public Func<string, SecurityDescriptorSnapshot> FileSecurityFn { get; init; } =
                _ => TrustedFileSecurity(SystemSid);
            public Func<string, AuthenticodeInspection> AuthFn { get; init; } = _ => new AuthenticodeInspection(
                true,
                HelperTrust.ExpectedPublisher,
                "CN=SignPath Foundation, O=SignPath Foundation",
                new[] { HelperTrust.CodeSigningEku });
            public Func<string, string, bool> VersionsMatchFn { get; init; } = (_, _) => true;

            public IReadOnlyList<string> GetProgramFilesRoots() => ProgramFilesRoots;
            public bool FileExists(string path) => FileExistsFn(path);
            public bool DirectoryExists(string path) => DirectoryExistsFn(path);
            public bool HasReparsePoint(string path) => HasReparsePointFn(path);
            public SecurityDescriptorSnapshot GetDirectorySecurity(string path) => DirSecurityFn(path);
            public SecurityDescriptorSnapshot GetFileSecurity(string path) => FileSecurityFn(path);
            public AuthenticodeInspection VerifyAuthenticode(string path) => AuthFn(path);
            public bool VersionsMatch(string appPath, string helperPath) => VersionsMatchFn(appPath, helperPath);
        }

        private static SecurityDescriptorSnapshot TrustedDirectorySecurity(SecurityIdentifier owner) => new(
            owner,
            new[]
            {
                new AclRuleSnapshot(TrustedInstallerSid, FileSystemRights.FullControl, AccessControlType.Allow, PropagationFlags.None),
                new AclRuleSnapshot(SystemSid, FileSystemRights.FullControl, AccessControlType.Allow, PropagationFlags.None),
                new AclRuleSnapshot(AdminSid, FileSystemRights.FullControl, AccessControlType.Allow, PropagationFlags.None),
                new AclRuleSnapshot(UsersSid, FileSystemRights.ReadAndExecute, AccessControlType.Allow, PropagationFlags.None),
                new AclRuleSnapshot(CreatorOwnerSid, (FileSystemRights)0x10000000, AccessControlType.Allow, PropagationFlags.InheritOnly)
            });

        private static SecurityDescriptorSnapshot TrustedFileSecurity(SecurityIdentifier owner) => new(
            owner,
            new[]
            {
                new AclRuleSnapshot(SystemSid, FileSystemRights.FullControl, AccessControlType.Allow, PropagationFlags.None),
                new AclRuleSnapshot(AdminSid, FileSystemRights.FullControl, AccessControlType.Allow, PropagationFlags.None),
                new AclRuleSnapshot(UsersSid, FileSystemRights.ReadAndExecute, AccessControlType.Allow, PropagationFlags.None)
            });

        [Theory]
        [InlineData(@"C:\Users\User\Downloads\Tempo.exe")]
        [InlineData(@"D:\Portable\Tempo\Tempo.exe")]
        [InlineData(@"C:\Program Files Evil\Tempo\Tempo.exe")]
        [InlineData(@"C:\Program Files\Tempo.exe")]
        [InlineData(@"\\attacker\share\Program Files\Tempo\Tempo.exe")]
        public void Verify_RejectsNonProgramFilesPaths(string appPath)
        {
            var verdict = HelperTrust.Verify(appPath, new FakeProbes());

            Assert.False(verdict.Allowed);
            Assert.Equal(HelperTrustFailureReason.NotUnderProgramFiles, verdict.FailureReason);
            Assert.Null(verdict.HelperPath);
        }

        [Fact]
        public void Verify_RejectsMissingHelperBinary()
        {
            var verdict = HelperTrust.Verify(
                @"C:\Program Files\Tempo PC Optimizer\Tempo.exe",
                new FakeProbes
                {
                    FileExistsFn = p => !p.EndsWith(HelperTrust.HelperFileName, StringComparison.OrdinalIgnoreCase)
                });

            Assert.False(verdict.Allowed);
            Assert.Equal(HelperTrustFailureReason.HelperMissing, verdict.FailureReason);
            Assert.Null(verdict.HelperPath);
        }

        [Fact]
        public void Verify_RejectsReparsePointInPath()
        {
            var verdict = HelperTrust.Verify(
                @"C:\Program Files\Tempo PC Optimizer\Tempo.exe",
                new FakeProbes { HasReparsePointFn = _ => true });

            Assert.False(verdict.Allowed);
            Assert.Equal(HelperTrustFailureReason.ReparsePointDetected, verdict.FailureReason);
            Assert.Null(verdict.HelperPath);
        }

        [Fact]
        public void Verify_RejectsRealJunctionAndUnsignedBinaryOnFilesystem()
        {
            string baseDir = Path.Combine(Path.GetTempPath(), "tempo-trust-fs-" + Guid.NewGuid().ToString("N"));
            string realProgramFiles = Path.Combine(baseDir, "ProgramFiles");
            string outsideDir = Path.Combine(baseDir, "Outside");
            string tempoDir = Path.Combine(realProgramFiles, "Tempo PC Optimizer");
            string unsignedApp = Path.Combine(tempoDir, "Tempo.exe");
            string unsignedHelper = Path.Combine(tempoDir, HelperTrust.HelperFileName);

            Directory.CreateDirectory(outsideDir);
            Directory.CreateDirectory(realProgramFiles);
            string junction = Path.Combine(realProgramFiles, "TempoJunction");

            try
            {
                // 1. Real unsigned binary in non-ProgramFiles fails closed via public Verify()
                Directory.CreateDirectory(tempoDir);
                File.WriteAllBytes(unsignedApp, new byte[] { 0x4D, 0x5A });
                File.WriteAllBytes(unsignedHelper, new byte[] { 0x4D, 0x5A });

                var nonPfVerdict = HelperTrust.Verify(unsignedApp);
                Assert.False(nonPfVerdict.Allowed);
                Assert.Equal(HelperTrustFailureReason.NotUnderProgramFiles, nonPfVerdict.FailureReason);

                // 2. Real junction fails closed even when root is trusted ProgramFiles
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
                Assert.True(proc!.WaitForExit(15000));
                Assert.Equal(0, proc.ExitCode);

                File.WriteAllBytes(Path.Combine(outsideDir, "Tempo.exe"), new byte[] { 0x4D, 0x5A });
                File.WriteAllBytes(Path.Combine(outsideDir, HelperTrust.HelperFileName), new byte[] { 0x4D, 0x5A });

                var probesWithRealFs = new FakeProbes
                {
                    ProgramFilesRoots = new[] { realProgramFiles },
                    FileExistsFn = File.Exists,
                    DirectoryExistsFn = Directory.Exists,
                    HasReparsePointFn = p => Tempo.Services.ElevatedIpcChannel.HasReparsePointInPath(p, requireAllExist: true)
                };
                var junctionVerdict = HelperTrust.Verify(Path.Combine(junction, "Tempo.exe"), probesWithRealFs);
                Assert.False(junctionVerdict.Allowed);
                Assert.Equal(HelperTrustFailureReason.ReparsePointDetected, junctionVerdict.FailureReason);

                // 3. Real WinVerifyTrust rejects unsigned MZ binary even if ACLs were simulated as trusted
                var unsignedVerdict = HelperTrust.Verify(
                    unsignedApp,
                    new FakeProbes
                    {
                        ProgramFilesRoots = new[] { realProgramFiles },
                        FileExistsFn = File.Exists,
                        DirectoryExistsFn = Directory.Exists,
                        HasReparsePointFn = p => Tempo.Services.ElevatedIpcChannel.HasReparsePointInPath(p, requireAllExist: true),
                        AuthFn = AuthenticodeVerifier.VerifyFile
                    });
                Assert.False(unsignedVerdict.Allowed);
                Assert.Equal(HelperTrustFailureReason.SignatureInvalidOrMissing, unsignedVerdict.FailureReason);
            }
            finally
            {
                try { Directory.Delete(junction, recursive: false); } catch { }
                try { Directory.Delete(baseDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void Verify_RejectsUntrustedOwnerOnDirectoryOrBinary()
        {
            var nonAdminUser = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);

            var badDirOwner = HelperTrust.Verify(
                @"C:\Program Files\Tempo PC Optimizer\Tempo.exe",
                new FakeProbes { DirSecurityFn = _ => TrustedDirectorySecurity(nonAdminUser) });
            Assert.False(badDirOwner.Allowed);
            Assert.Equal(HelperTrustFailureReason.UntrustedOwnership, badDirOwner.FailureReason);

            var badFileOwner = HelperTrust.Verify(
                @"C:\Program Files\Tempo PC Optimizer\Tempo.exe",
                new FakeProbes { FileSecurityFn = _ => TrustedFileSecurity(nonAdminUser) });
            Assert.False(badFileOwner.Allowed);
            Assert.Equal(HelperTrustFailureReason.UntrustedOwnership, badFileOwner.FailureReason);
        }

        [Theory]
        [InlineData(FileSystemRights.WriteData)]
        [InlineData(FileSystemRights.Modify)]
        [InlineData(FileSystemRights.FullControl)]
        [InlineData((FileSystemRights)0x40000000)] // GENERIC_WRITE
        [InlineData((FileSystemRights)0x10000000)] // GENERIC_ALL
        [InlineData(FileSystemRights.ChangePermissions)]
        [InlineData(FileSystemRights.TakeOwnership)]
        public void Verify_RejectsWeakNonAdminAcl(FileSystemRights weakRight)
        {
            var weakDirSec = new SecurityDescriptorSnapshot(
                AdminSid,
                new[]
                {
                    new AclRuleSnapshot(AdminSid, FileSystemRights.FullControl, AccessControlType.Allow, PropagationFlags.None),
                    new AclRuleSnapshot(UsersSid, weakRight, AccessControlType.Allow, PropagationFlags.None)
                });

            var dirVerdict = HelperTrust.Verify(
                @"C:\Program Files\Tempo PC Optimizer\Tempo.exe",
                new FakeProbes { DirSecurityFn = _ => weakDirSec });
            Assert.False(dirVerdict.Allowed);
            Assert.Equal(HelperTrustFailureReason.WeakAclDetected, dirVerdict.FailureReason);

            var fileVerdict = HelperTrust.Verify(
                @"C:\Program Files\Tempo PC Optimizer\Tempo.exe",
                new FakeProbes { FileSecurityFn = _ => weakDirSec });
            Assert.False(fileVerdict.Allowed);
            Assert.Equal(HelperTrustFailureReason.WeakAclDetected, fileVerdict.FailureReason);
        }

        [Fact]
        public void Verify_RejectsCreatorOwnerWithoutInheritOnly()
        {
            var creatorOwnerDirectWrite = new SecurityDescriptorSnapshot(
                AdminSid,
                new[]
                {
                    new AclRuleSnapshot(AdminSid, FileSystemRights.FullControl, AccessControlType.Allow, PropagationFlags.None),
                    new AclRuleSnapshot(CreatorOwnerSid, (FileSystemRights)0x10000000, AccessControlType.Allow, PropagationFlags.None)
                });

            var verdict = HelperTrust.Verify(
                @"C:\Program Files\Tempo PC Optimizer\Tempo.exe",
                new FakeProbes { DirSecurityFn = _ => creatorOwnerDirectWrite });
            Assert.False(verdict.Allowed);
            Assert.Equal(HelperTrustFailureReason.WeakAclDetected, verdict.FailureReason);
        }

        [Fact]
        public void Verify_RejectsInvalidSignatureWrongPublisherAndMissingEku()
        {
            var invalidSig = HelperTrust.Verify(
                @"C:\Program Files\Tempo PC Optimizer\Tempo.exe",
                new FakeProbes
                {
                    AuthFn = _ => new AuthenticodeInspection(false, HelperTrust.ExpectedPublisher, "CN=SignPath Foundation", new[] { HelperTrust.CodeSigningEku })
                });
            Assert.False(invalidSig.Allowed);
            Assert.Equal(HelperTrustFailureReason.SignatureInvalidOrMissing, invalidSig.FailureReason);

            foreach (var (publisher, dn) in new[]
            {
                ("Contoso Corp", "CN=Contoso Corp"),
                ("SignPath Foundation Evil LLC", "CN=SignPath Foundation Evil LLC"),
                ("SignPath Foundation", "CN=SignPath Foundation, O=Evil Corp"),
                (null, null)
            })
            {
                var wrongPub = HelperTrust.Verify(
                    @"C:\Program Files\Tempo PC Optimizer\Tempo.exe",
                    new FakeProbes
                    {
                        AuthFn = _ => new AuthenticodeInspection(true, publisher, dn, new[] { HelperTrust.CodeSigningEku })
                    });
                Assert.False(wrongPub.Allowed, publisher ?? "<null>");
                Assert.Equal(HelperTrustFailureReason.PublisherMismatch, wrongPub.FailureReason);
            }

            var noEku = HelperTrust.Verify(
                @"C:\Program Files\Tempo PC Optimizer\Tempo.exe",
                new FakeProbes
                {
                    AuthFn = _ => new AuthenticodeInspection(true, HelperTrust.ExpectedPublisher, "CN=SignPath Foundation", Array.Empty<string>())
                });
            Assert.False(noEku.Allowed);
            Assert.Equal(HelperTrustFailureReason.MissingCodeSigningEku, noEku.FailureReason);
        }

        [Fact]
        public void Verify_RejectsVersionMismatchAndExceptionsFailClosed()
        {
            var mismatch = HelperTrust.Verify(
                @"C:\Program Files\Tempo PC Optimizer\Tempo.exe",
                new FakeProbes { VersionsMatchFn = (_, _) => false });
            Assert.False(mismatch.Allowed);
            Assert.Equal(HelperTrustFailureReason.VersionMismatch, mismatch.FailureReason);

            var throwsOnAcl = HelperTrust.Verify(
                @"C:\Program Files\Tempo PC Optimizer\Tempo.exe",
                new FakeProbes { DirSecurityFn = _ => throw new UnauthorizedAccessException("denied") });
            Assert.False(throwsOnAcl.Allowed);
            Assert.Equal(HelperTrustFailureReason.AclInspectionFailed, throwsOnAcl.FailureReason);
        }

        [Fact]
        public void Verify_SucceedsOnlyWhenAllFourTrustGatesPass()
        {
            string appPath = @"C:\Program Files\Tempo PC Optimizer\Tempo.exe";
            var verdict = HelperTrust.Verify(appPath, new FakeProbes());

            Assert.True(verdict.Allowed);
            Assert.Equal(HelperTrustFailureReason.None, verdict.FailureReason);
            Assert.Equal(@"C:\Program Files\Tempo PC Optimizer\" + HelperTrust.HelperFileName, verdict.HelperPath);
        }
    }
}
