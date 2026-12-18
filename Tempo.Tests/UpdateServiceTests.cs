using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Tempo.Models;
using Tempo.Services;
using Xunit;

namespace Tempo.Tests
{
    // Updater hardening (PR #3, P0 #4 / P2 #23). All network behavior is
    // faked through the injected HttpMessageHandler seam; the pinned
    // asset name matches the live v2.2.8 release verified 2026-12-19
    // (Tempo-Setup-v2.2.8.exe), so test releases use the same shape.
    public class UpdateServiceTests
    {
        private const string FakeSha256 =
            "ea359f5bd965e0cb5dabc53d23909e7e24b160382598b5152cb6959b1fa06ab3";

        private sealed class FakeHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

            public FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
                => _responder = responder;

            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromResult(_responder(request));
        }

        private static string ReleaseJson(
            string tag = "v2.3.0",
            string assetName = "Tempo-Setup-v2.3.0.exe",
            string downloadUrl = "https://github.com/Abdelrahman-Tamer/Tempo-PC-Optimizer/releases/download/v2.3.0/Tempo-Setup-v2.3.0.exe")
        {
            string body = $"Tempo-Setup-v2.3.0.exe: {FakeSha256}";
            return "{"
                + $"\"tag_name\":\"{tag}\","
                + "\"name\":\"Tempo " + tag + "\","
                + $"\"body\":\"{body}\","
                + "\"published_at\":\"2026-12-19T00:00:00Z\","
                + "\"assets\":[{"
                + $"\"name\":\"{assetName}\","
                + $"\"browser_download_url\":\"{downloadUrl}\","
                + "\"size\":4363015"
                + "}]}";
        }

        private static UpdateService ServiceReturning(
            string json,
            Version? currentVersion = null,
            UpdateSettings? settings = null,
            Action<UpdateSettings>? onSave = null)
        {
            var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
            return new UpdateService(
                handler,
                currentVersion ?? new Version(2, 2, 8),
                loadSettings: () => settings ?? new UpdateSettings(),
                saveSettings: onSave ?? (_ => { }));
        }

        [Fact]
        public async Task CheckForUpdates_RejectsAssetWithUnexpectedName()
        {
            // A differently-named .exe (even a plausible one) is not the
            // pinned installer asset for this version.
            var service = ServiceReturning(ReleaseJson(assetName: "Tempo-Setup.exe"));

            var result = await service.CheckForUpdatesAsync(force: true);

            Assert.Equal(UpdateCheckStatus.CheckFailed, result.Status);
            Assert.Null(result.Info);
        }

        [Fact]
        public async Task CheckForUpdates_RejectsDownloadHostOutsideAllowlist()
        {
            var service = ServiceReturning(ReleaseJson(
                downloadUrl: "https://evil.example.com/releases/download/v2.3.0/Tempo-Setup-v2.3.0.exe"));

            var result = await service.CheckForUpdatesAsync(force: true);

            Assert.Equal(UpdateCheckStatus.CheckFailed, result.Status);
            Assert.Null(result.Info);
        }

        [Fact]
        public async Task CheckForUpdates_RejectsVersionNotNewerThanCurrent()
        {
            // Same version as running, and an older version: neither is
            // offered as an update.
            var same = ServiceReturning(ReleaseJson(
                tag: "v2.2.8",
                assetName: "Tempo-Setup-v2.2.8.exe",
                downloadUrl: "https://github.com/Abdelrahman-Tamer/Tempo-PC-Optimizer/releases/download/v2.2.8/Tempo-Setup-v2.2.8.exe"));
            var sameResult = await same.CheckForUpdatesAsync(force: true);
            Assert.Equal(UpdateCheckStatus.UpToDate, sameResult.Status);
            Assert.False(sameResult.Info?.IsUpdateAvailable ?? false);

            var older = ServiceReturning(ReleaseJson(
                tag: "v2.2.7",
                assetName: "Tempo-Setup-v2.2.7.exe",
                downloadUrl: "https://github.com/Abdelrahman-Tamer/Tempo-PC-Optimizer/releases/download/v2.2.7/Tempo-Setup-v2.2.7.exe"));
            var olderResult = await older.CheckForUpdatesAsync(force: true);
            Assert.Equal(UpdateCheckStatus.UpToDate, olderResult.Status);
            Assert.False(olderResult.Info?.IsUpdateAvailable ?? false);
        }

        [Fact]
        public async Task CheckForUpdates_NetworkFailure_ReturnsCheckFailed_NotUpToDate()
        {
            var handler = new FakeHandler(_ => throw new HttpRequestException("network unreachable"));
            var service = new UpdateService(
                handler,
                new Version(2, 2, 8),
                loadSettings: () => new UpdateSettings(),
                saveSettings: _ => { });

            var result = await service.CheckForUpdatesAsync(force: true);

            Assert.Equal(UpdateCheckStatus.CheckFailed, result.Status);
            Assert.NotEqual(UpdateCheckStatus.UpToDate, result.Status);
        }

        [Fact]
        public async Task CheckForUpdates_ParseFailure_DoesNotWriteCacheTimestamp()
        {
            var settings = new UpdateSettings();
            int saveCount = 0;
            var service = ServiceReturning(
                "this is not json",
                settings: settings,
                onSave: _ => saveCount++);

            var result = await service.CheckForUpdatesAsync(force: true);

            Assert.Equal(UpdateCheckStatus.CheckFailed, result.Status);
            Assert.Equal(0, saveCount);
            Assert.Null(settings.LastCheckTimeUtc);
        }

        [Fact]
        public void DownloadInstaller_RehashBeforeLaunch_DetectsTamperedFile()
        {
            // Simulate the swap window: file verified after download,
            // then replaced before the elevated launch. LaunchInstaller
            // re-hashes immediately before launching and must refuse
            // without starting anything.
            string dir = Path.Combine(Path.GetTempPath(), "Tempo-Test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string installer = Path.Combine(dir, "Tempo-Setup-v2.3.0.exe");
            try
            {
                File.WriteAllBytes(installer, Encoding.UTF8.GetBytes("genuine installer bytes"));
                string genuineHash;
                using (var sha = SHA256.Create())
                {
                    genuineHash = Convert.ToHexString(
                        sha.ComputeHash(File.ReadAllBytes(installer))).ToLowerInvariant();
                }
                Assert.True(UpdateService.VerifySha256(installer, genuineHash));

                File.WriteAllBytes(installer, Encoding.UTF8.GetBytes("tampered installer bytes"));

                var status = UpdateService.LaunchInstaller(
                    installer, genuineHash, silent: true, settings: new UpdateSettings());

                Assert.Equal(UpdateInstallStatus.HashMismatch, status);
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
            }
        }

        [Fact]
        public void DownloadDirectory_IsUnderLocalAppDataTempoUpdates()
        {
            string dir = UpdateService.CreateRestrictedUpdateDirectory();
            try
            {
                string expectedRoot = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Tempo", "Updates");
                Assert.StartsWith(expectedRoot, dir, StringComparison.OrdinalIgnoreCase);
                Assert.True(Directory.Exists(dir));
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
            }
        }

        [Fact]
        public void AuthenticodeGate_WhenDisabled_AllowsUnsignedWithWarning()
        {
            // WarnOnly is the shipped default until signing is active:
            // the current unsigned update path must keep working, with
            // the missing signature surfaced as a warning.
            var result = UpdateService.EvaluateAuthenticodeGate(
                AuthenticodeGateMode.WarnOnly,
                expectedPublisher: "Abdelrahman Emam",
                actualPublisher: null,
                signatureValid: false);

            Assert.True(result.Allowed);
            Assert.False(string.IsNullOrWhiteSpace(result.Warning));
        }

        [Fact]
        public void AuthenticodeGate_WhenEnabled_RejectsWrongPublisher()
        {
            // Pure gate seam: deterministic on any runner, no real
            // WinVerifyTrust needed to prove the Enforce decision.
            var wrongPublisher = UpdateService.EvaluateAuthenticodeGate(
                AuthenticodeGateMode.Enforce,
                expectedPublisher: "Abdelrahman Emam",
                actualPublisher: "Totally Legit Software LLC",
                signatureValid: true);
            Assert.False(wrongPublisher.Allowed);

            var unsigned = UpdateService.EvaluateAuthenticodeGate(
                AuthenticodeGateMode.Enforce,
                expectedPublisher: "Abdelrahman Emam",
                actualPublisher: null,
                signatureValid: false);
            Assert.False(unsigned.Allowed);

            var correctPublisher = UpdateService.EvaluateAuthenticodeGate(
                AuthenticodeGateMode.Enforce,
                expectedPublisher: "Abdelrahman Emam",
                actualPublisher: "Abdelrahman Emam",
                signatureValid: true);
            Assert.True(correctPublisher.Allowed);
            Assert.Null(correctPublisher.Warning);
        }
    }
}
