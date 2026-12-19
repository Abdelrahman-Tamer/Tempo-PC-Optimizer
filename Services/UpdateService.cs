using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Tempo.Models;

namespace Tempo.Services
{
    public enum UpdateInstallStatus
    {
        Success,
        UserCancelledUac,
        HashMismatch,
        AuthenticodeRejected,
        FileNotFound,
        Failed
    }

    public readonly struct AuthenticodeGateResult
    {
        public AuthenticodeGateResult(bool allowed, string? warning)
        {
            Allowed = allowed;
            Warning = warning;
        }

        public bool Allowed { get; }
        public string? Warning { get; }
    }

    // Updater trust model (P0 #4, ADR 0003): the SHA-256 in the release
    // body comes from the same release as the binary, so on its own it is
    // circular trust. This service therefore pins the exact expected
    // asset name for the release version, allowlists GitHub download
    // hosts (including every redirect hop), refuses versions that are
    // not newer than the running build, downloads into a DACL-restricted
    // per-update directory, re-hashes immediately before the elevated
    // launch, and runs an Authenticode publisher check behind a
    // WarnOnly/Enforce gate until real signing is active.
    public class UpdateService
    {
        private const string GitHubRepo = "Abdelrahman-Tamer/Tempo-PC-Optimizer";
        private const string ReleasesApiUrl = "https://api.github.com/repos/" + GitHubRepo + "/releases/latest";

        // Verified against the live latest release (v2.2.8) on 2026-12-19:
        // assets are "Tempo-Setup-v2.2.8.exe" and "Tempo-v2.2.8-win-x64.zip".
        internal static string ExpectedAssetName(string cleanVersion) => $"Tempo-Setup-v{cleanVersion}.exe";

        private static readonly string[] DownloadHosts = { "github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com" };
        private static readonly string[] ApiHosts = { "api.github.com", "github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com" };
        private static readonly Regex PinnedAssetFileName = new Regex(
            @"^Tempo-Setup-v\d+\.\d+\.\d+\.exe$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly HttpClient _httpClient;
        private readonly Version? _currentVersionOverride;
        private readonly Func<UpdateSettings> _loadSettings;
        private readonly Action<UpdateSettings> _saveSettings;

        // handler/currentVersion/settings delegates are test seams only;
        // production uses the defaults.
        public UpdateService(
            HttpMessageHandler? handler = null,
            Version? currentVersion = null,
            Func<UpdateSettings>? loadSettings = null,
            Action<UpdateSettings>? saveSettings = null)
        {
            // Redirects are followed manually so every hop's host can be
            // checked against the allowlist (github.com redirects asset
            // downloads to objects.githubusercontent.com).
            _httpClient = handler != null
                ? new HttpClient(handler, disposeHandler: false)
                : new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
            _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Tempo-PC-Optimizer-Client");
            _httpClient.Timeout = TimeSpan.FromSeconds(25);
            _currentVersionOverride = currentVersion;
            _loadSettings = loadSettings ?? UpdateSettings.Load;
            _saveSettings = saveSettings ?? (s => s.Save());
        }

        public static Version GetCurrentVersion()
        {
            try
            {
                var ver = Assembly.GetExecutingAssembly().GetName().Version;
                if (ver != null)
                {
                    return new Version(ver.Major, ver.Minor, Math.Max(0, ver.Build));
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }
            return new Version(2, 2, 8);
        }

        internal static bool IsAllowlistedHttpsUrl(string url, string[] allowedHosts)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            {
                return false;
            }
            foreach (string host in allowedHosts)
            {
                if (string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        public async Task<UpdateCheckResult> CheckForUpdatesAsync(bool force = false)
        {
            var settings = _loadSettings();

            // Caching check: avoid flooding the GitHub API (60 req/hr).
            // The timestamp is only written after a successful parse and
            // validation below, so a cached result means the last check
            // genuinely succeeded.
            if (!force && settings.LastCheckTimeUtc.HasValue)
            {
                var hoursSinceLastCheck = (DateTime.UtcNow - settings.LastCheckTimeUtc.Value).TotalHours;
                if (hoursSinceLastCheck < 6)
                {
                    return UpdateCheckResult.UpToDate();
                }
            }

            try
            {
                using var response = await GetFollowingAllowlistedRedirectsAsync(
                    ReleasesApiUrl, ApiHosts, HttpCompletionOption.ResponseContentRead, CancellationToken.None)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    return UpdateCheckResult.CheckFailed(
                        $"GitHub API returned HTTP {(int)response.StatusCode}.");
                }

                string json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                string tagName = root.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() ?? "" : "";
                string releaseName = root.TryGetProperty("name", out var nameProp) ? nameProp.GetString() ?? "" : "";
                string releaseBody = root.TryGetProperty("body", out var bodyProp) ? bodyProp.GetString() ?? "" : "";
                DateTime? publishedAt = null;
                if (root.TryGetProperty("published_at", out var pubProp) && pubProp.TryGetDateTime(out var dt))
                {
                    publishedAt = dt;
                }

                string cleanTag = tagName.Trim().TrimStart('v', 'V');
                if (!Version.TryParse(cleanTag, out var latestVersion))
                {
                    if (Version.TryParse(cleanTag + ".0", out var normalizedVer))
                    {
                        latestVersion = normalizedVer;
                        cleanTag = latestVersion.ToString(3);
                    }
                    else
                    {
                        return UpdateCheckResult.CheckFailed($"Unrecognized release tag '{tagName}'.");
                    }
                }

                var currentVersion = _currentVersionOverride ?? GetCurrentVersion();

                var info = new UpdateInfo
                {
                    IsUpdateAvailable = false,
                    CurrentVersion = currentVersion.ToString(3),
                    LatestVersion = cleanTag,
                    ReleaseName = string.IsNullOrEmpty(releaseName) ? $"Tempo v{cleanTag}" : releaseName,
                    ReleaseNotes = releaseBody,
                    PublishedAt = publishedAt
                };

                // Never offer a version that is not strictly newer.
                if (latestVersion <= currentVersion)
                {
                    MarkCheckSucceeded(settings);
                    return UpdateCheckResult.UpToDate(info);
                }

                bool isSkipped = !force && !string.IsNullOrEmpty(settings.SkippedVersion) &&
                                 settings.SkippedVersion.Trim().TrimStart('v', 'V') == cleanTag;
                if (isSkipped)
                {
                    MarkCheckSucceeded(settings);
                    return UpdateCheckResult.UpToDate(info);
                }

                // Pin the exact asset name for this version; any other
                // .exe in the release is not the installer we trust.
                string expectedAsset = ExpectedAssetName(cleanTag);
                string downloadUrl = "";
                long fileSize = 0;
                if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var asset in assetsProp.EnumerateArray())
                    {
                        string assetName = asset.TryGetProperty("name", out var an) ? an.GetString() ?? "" : "";
                        if (string.Equals(assetName, expectedAsset, StringComparison.OrdinalIgnoreCase))
                        {
                            downloadUrl = asset.TryGetProperty("browser_download_url", out var dl) ? dl.GetString() ?? "" : "";
                            fileSize = asset.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var szVal) ? szVal : 0;
                            break;
                        }
                    }
                }

                if (string.IsNullOrEmpty(downloadUrl))
                {
                    return UpdateCheckResult.CheckFailed(
                        $"Release v{cleanTag} does not contain the expected installer asset '{expectedAsset}'.");
                }

                if (!IsAllowlistedHttpsUrl(downloadUrl, DownloadHosts))
                {
                    return UpdateCheckResult.CheckFailed(
                        "Release download URL is not on an allowlisted GitHub host.");
                }

                string expectedSha256 = ExtractSha256FromBody(releaseBody, expectedAsset);
                if (expectedSha256.Length != 64)
                {
                    return UpdateCheckResult.CheckFailed(
                        "Release metadata does not contain a SHA-256 checksum for the installer asset.");
                }

                info.IsUpdateAvailable = true;
                info.DownloadUrl = downloadUrl;
                info.ExpectedSha256 = expectedSha256;
                info.FileSize = fileSize;

                MarkCheckSucceeded(settings);
                return UpdateCheckResult.UpdateAvailable(info);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException or IOException)
            {
                // No cache timestamp is written here: a failed check must
                // neither look like "up to date" nor suppress retries.
                return UpdateCheckResult.CheckFailed(ex.Message);
            }
        }

        private void MarkCheckSucceeded(UpdateSettings settings)
        {
            settings.LastCheckTimeUtc = DateTime.UtcNow;
            _saveSettings(settings);
        }

        private async Task<HttpResponseMessage> GetFollowingAllowlistedRedirectsAsync(
            string url, string[] allowedHosts, HttpCompletionOption completionOption, CancellationToken cancellationToken)
        {
            string currentUrl = url;
            for (int hop = 0; hop <= 5; hop++)
            {
                if (!IsAllowlistedHttpsUrl(currentUrl, allowedHosts))
                {
                    throw new InvalidOperationException(
                        "Update URL rejected: host is not on the GitHub allowlist.");
                }

                var response = await _httpClient.GetAsync(currentUrl, completionOption, cancellationToken)
                    .ConfigureAwait(false);

                if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                    or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect
                    or HttpStatusCode.PermanentRedirect)
                {
                    Uri? location = response.Headers.Location;
                    response.Dispose();
                    if (location == null)
                    {
                        throw new InvalidOperationException("Update server returned a redirect without a location.");
                    }
                    currentUrl = location.IsAbsoluteUri
                        ? location.AbsoluteUri
                        : new Uri(new Uri(currentUrl), location).AbsoluteUri;
                    continue;
                }

                return response;
            }
            throw new InvalidOperationException("Update download exceeded the maximum redirect count.");
        }

        public async Task<string> DownloadInstallerAsync(
            string downloadUrl,
            string expectedSha256,
            IProgress<int>? progress = null,
            CancellationToken cancellationToken = default)
        {
            // Gate 1: HTTPS on an allowlisted GitHub host only.
            if (!IsAllowlistedHttpsUrl(downloadUrl, DownloadHosts))
            {
                throw new InvalidOperationException(
                    "Insecure or non-allowlisted download URL rejected. Updates require HTTPS from GitHub.");
            }

            // Gate 2: the URL must name the pinned installer asset shape.
            string assetFileName = Path.GetFileName(new Uri(downloadUrl).AbsolutePath);
            if (!PinnedAssetFileName.IsMatch(assetFileName))
            {
                throw new InvalidOperationException(
                    "Invalid update payload name. Only the pinned Tempo-Setup-v<version>.exe asset is permitted.");
            }

            // Gate 3: mandatory SHA-256 (no bypass).
            if (string.IsNullOrWhiteSpace(expectedSha256) || expectedSha256.Trim().Length != 64)
            {
                throw new InvalidDataException("Update rejected: missing or invalid SHA-256 checksum in release metadata.");
            }

            // Gate 4: unpredictable, DACL-restricted per-update directory
            // under %LOCALAPPDATA%\Tempo\Updates (not shared %TEMP%), so another local
            // process/user cannot swap the installer between download,
            // verification, and the elevated launch.
            string tempDir = CreateRestrictedUpdateDirectory();
            string targetFile = Path.Combine(tempDir, assetFileName);

            try
            {
                using var response = await GetFollowingAllowlistedRedirectsAsync(
                    downloadUrl, DownloadHosts, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                long totalBytes = response.Content.Headers.ContentLength ?? -1L;
                const long MaxDownloadBytes = 100 * 1024 * 1024;
                if (totalBytes > MaxDownloadBytes)
                {
                    throw new InvalidDataException($"Update rejected: Content-Length ({totalBytes / (1024 * 1024)} MB) exceeds 100 MB safety threshold.");
                }

                using var contentStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using (var fileStream = new FileStream(targetFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, true))
                {
                    var buffer = new byte[8192];
                    long totalRead = 0;
                    int bytesRead;

                    while ((bytesRead = await contentStream.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        totalRead += bytesRead;
                        if (totalRead > MaxDownloadBytes)
                        {
                            throw new InvalidDataException("Update rejected: download stream exceeded 100 MB safety threshold.");
                        }

                        await fileStream.WriteAsync(buffer, 0, bytesRead, cancellationToken).ConfigureAwait(false);

                        if (totalBytes > 0 && progress != null)
                        {
                            progress.Report((int)((totalRead * 100) / totalBytes));
                        }
                    }
                }

                // Gate 5: strict SHA-256 verification after download
                // (LaunchInstaller re-hashes again immediately pre-launch).
                if (!VerifySha256(targetFile, expectedSha256))
                {
                    throw new InvalidDataException("SHA-256 checksum verification failed. The downloaded file might be corrupted or tampered with.");
                }

                return targetFile;
            }
            catch (Exception)
            {
                try { if (File.Exists(targetFile)) File.Delete(targetFile); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: false); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                throw;
            }
        }

        internal static string CreateRestrictedUpdateDirectory()
        {
            // Dedicated staging under %LOCALAPPDATA%\Tempo\Updates
            // instead of shared %TEMP%: every existing component is
            // checked for reparse points (junction/symlink redirection),
            // and the per-update directory gets a protected DACL for the
            // current user + Administrators + SYSTEM only.
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string tempoDir = Path.Combine(localAppData, "Tempo");
            string updatesDir = Path.Combine(tempoDir, "Updates");

            foreach (string component in new[] { localAppData, tempoDir, updatesDir })
            {
                if (Directory.Exists(component) &&
                    (File.GetAttributes(component) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new InvalidOperationException(
                        "Update staging path contains a reparse point and was rejected.");
                }
            }

            var security = BuildUpdateDirectorySecurity();
            if (!Directory.Exists(updatesDir))
            {
                new DirectoryInfo(updatesDir).Create(security);
            }
            else
            {
                new DirectoryInfo(updatesDir).SetAccessControl(security);
            }

            string tempDir = Path.Combine(updatesDir, "update-" + Guid.NewGuid().ToString("N"));
            // Fail closed: if the restricted directory cannot be created,
            // the download does not proceed into an unrestricted location.
            new DirectoryInfo(tempDir).Create(BuildUpdateDirectorySecurity());
            return tempDir;
        }

        private static DirectorySecurity BuildUpdateDirectorySecurity()
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            using var identity = WindowsIdentity.GetCurrent();
            var currentUser = identity.User
                ?? throw new InvalidOperationException("Could not resolve the current user for the update directory ACL.");
            var principals = new[]
            {
                currentUser,
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null)
            };
            foreach (var principal in principals)
            {
                security.AddAccessRule(new FileSystemAccessRule(
                    principal,
                    FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));
            }
            return security;
        }

        public static bool VerifySha256(string filePath, string expectedHash)
        {
            if (!File.Exists(filePath) || string.IsNullOrWhiteSpace(expectedHash)) return false;
            try
            {
                string cleanExpected = expectedHash.Trim();
                if (cleanExpected.Length != 64) return false;

                using var sha256 = SHA256.Create();
                using var stream = File.OpenRead(filePath);
                byte[] hashBytes = sha256.ComputeHash(stream);
                byte[] expectedBytes = Convert.FromHexString(cleanExpected);

                return CryptographicOperations.FixedTimeEquals(hashBytes, expectedBytes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
            {
                return false;
            }
        }

        // Pure gate logic (unit-tested without WinVerifyTrust): WarnOnly
        // always allows but reports why the signature did not fully
        // verify; Enforce requires a valid signature from the expected
        // publisher. See ADR 0003 for the flip condition.
        internal static AuthenticodeGateResult EvaluateAuthenticodeGate(
            AuthenticodeGateMode mode,
            string? expectedPublisher,
            string? actualPublisher,
            bool signatureValid)
        {
            // Slice 12: exact publisher only. Substring matching let
            // "SignPath Foundation Evil LLC" pass; it is gone.
            bool publisherMatches = signatureValid
                && !string.IsNullOrWhiteSpace(expectedPublisher)
                && !string.IsNullOrWhiteSpace(actualPublisher)
                && string.Equals(actualPublisher.Trim(),
                    expectedPublisher.Trim(), StringComparison.Ordinal);

            if (publisherMatches)
            {
                return new AuthenticodeGateResult(allowed: true, warning: null);
            }

            string warning = !signatureValid
                ? "Installer has no valid Authenticode signature."
                : $"Installer publisher '{actualPublisher}' does not match the expected publisher '{expectedPublisher}'.";

            return mode == AuthenticodeGateMode.Enforce
                ? new AuthenticodeGateResult(allowed: false, warning: warning)
                : new AuthenticodeGateResult(allowed: true, warning: warning);
        }

        // Real Authenticode verification via WinVerifyTrust plus the
        // signer certificate's publisher name. Returns (false, null) for
        // unsigned or untrusted files.
        internal static (bool SignatureValid, string? Publisher) VerifyAuthenticode(string filePath)
        {
            try
            {
                if (!WinVerifyTrustFile(filePath))
                {
                    return (false, null);
                }

#pragma warning disable SYSLIB0057
                using var rawCert = X509Certificate.CreateFromSignedFile(filePath);
#pragma warning restore SYSLIB0057
                using var cert = new X509Certificate2(rawCert);
                string publisher = cert.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
                return (true, string.IsNullOrWhiteSpace(publisher) ? cert.Subject : publisher);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return (false, null);
            }
        }

        private static bool WinVerifyTrustFile(string filePath)
        {
            var actionId = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
            IntPtr filePathPtr = Marshal.StringToCoTaskMemUni(filePath);
            IntPtr fileInfoPtr = IntPtr.Zero;
            try
            {
                var fileInfo = new WinTrustFileInfo
                {
                    cbStruct = (uint)Marshal.SizeOf<WinTrustFileInfo>(),
                    pcwszFilePath = filePathPtr,
                    hFile = IntPtr.Zero,
                    pgKnownSubject = IntPtr.Zero
                };
                fileInfoPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WinTrustFileInfo>());
                Marshal.StructureToPtr(fileInfo, fileInfoPtr, fDeleteOld: false);

                // Strict verification (P2 #27): whole-chain revocation
                // checking with cache-only URL retrieval, so no network
                // fetch is triggered. Only when revocation status is
                // genuinely unavailable offline do we retry without the
                // revocation check; a revoked certificate
                // (CRYPT_E_REVOKED) never falls back.
                int Verify(uint revocationChecks, uint provFlags)
                {
                    var data = new WinTrustData
                    {
                        cbStruct = (uint)Marshal.SizeOf<WinTrustData>(),
                        dwUIChoice = 2,           // WTD_UI_NONE
                        fdwRevocationChecks = revocationChecks,
                        dwUnionChoice = 1,        // WTD_CHOICE_FILE
                        pFile = fileInfoPtr,
                        dwStateAction = 1,        // WTD_STATEACTION_VERIFY
                        dwProvFlags = provFlags
                    };

                    int result = WinVerifyTrust(IntPtr.Zero, ref actionId, ref data);

                    data.dwStateAction = 2;       // WTD_STATEACTION_CLOSE
                    WinVerifyTrust(IntPtr.Zero, ref actionId, ref data);

                    return result;
                }

                const uint WtdRevokeWholeChain = 1;
                const uint WtdRevokeNone = 0;
                const uint WtdCacheOnlyUrlRetrieval = 0x00001000;
                const uint WtdRevocationCheckNone = 0x00000010;

                int result = Verify(WtdRevokeWholeChain, WtdCacheOnlyUrlRetrieval);
                if (result == unchecked((int)0x80092013)   // CRYPT_E_REVOCATION_OFFLINE
                    || result == unchecked((int)0x80092012)) // CRYPT_E_NO_REVOCATION_CHECK
                {
                    result = Verify(WtdRevokeNone,
                        WtdCacheOnlyUrlRetrieval | WtdRevocationCheckNone);
                }

                return result == 0;
            }
            finally
            {
                if (fileInfoPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(fileInfoPtr);
                Marshal.FreeCoTaskMem(filePathPtr);
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WinTrustFileInfo
        {
            public uint cbStruct;
            public IntPtr pcwszFilePath;
            public IntPtr hFile;
            public IntPtr pgKnownSubject;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WinTrustData
        {
            public uint cbStruct;
            public IntPtr pPolicyCallbackData;
            public IntPtr pSIPClientData;
            public uint dwUIChoice;
            public uint fdwRevocationChecks;
            public uint dwUnionChoice;
            public IntPtr pFile;
            public uint dwStateAction;
            public IntPtr hWVTStateData;
            public IntPtr pwszURLReference;
            public uint dwProvFlags;
            public uint dwUIContext;
            public IntPtr pSignatureSettings;
        }

        [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false, CharSet = CharSet.Unicode)]
        private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, ref WinTrustData pWVTData);

        // Re-hashes immediately before the elevated launch so a file
        // swapped after the post-download check is rejected, then applies
        // the Authenticode gate from settings (WarnOnly by default, so
        // the current unsigned update path keeps working).
        public static UpdateInstallStatus LaunchInstaller(
            string installerPath,
            string expectedSha256,
            bool silent = true,
            UpdateSettings? settings = null)
        {
            string resolvedPath = Path.GetFullPath(installerPath);
            if (!File.Exists(resolvedPath))
            {
                return UpdateInstallStatus.FileNotFound;
            }

            // Re-hash the resolved path immediately before Process.Start.
            if (!VerifySha256(resolvedPath, expectedSha256))
            {
                return UpdateInstallStatus.HashMismatch;
            }

            settings ??= UpdateSettings.Load();
            var (signatureValid, publisher) = VerifyAuthenticode(resolvedPath);
#if TEMPO_ENFORCE_SIGNING
            // Signed build: settings (user-writable) cannot downgrade
            // the gate or change the expected publisher.
            var gate = EvaluateAuthenticodeGate(
                AuthenticodeGateMode.Enforce,
                Elevation.HelperTrust.ExpectedPublisher,
                publisher, signatureValid);
#else
            var gate = EvaluateAuthenticodeGate(
                settings.AuthenticodeGate, settings.ExpectedPublisher, publisher, signatureValid);
#endif
            if (!gate.Allowed)
            {
                return UpdateInstallStatus.AuthenticodeRejected;
            }

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = resolvedPath,
                    Arguments = silent ? "/SILENT /NORESTART /CLOSEAPPLICATIONS" : "",
                    UseShellExecute = true,
                    Verb = "runas" // Request UAC elevation for Program Files installation
                };

                Process.Start(psi);
                return UpdateInstallStatus.Success;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                return UpdateInstallStatus.UserCancelledUac;
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                return UpdateInstallStatus.Failed;
            }
        }

        private static string ExtractSha256FromBody(string body, string expectedAssetName)
        {
            if (string.IsNullOrEmpty(body)) return "";

            // 1. Hash on the pinned asset's own line:
            //    "Tempo-Setup-v2.2.8.exe: <hash>"
            var assetMatch = Regex.Match(body,
                Regex.Escape(expectedAssetName) + @"[^\r\n]*?([a-fA-F0-9]{64})",
                RegexOptions.IgnoreCase);
            if (assetMatch.Success)
            {
                return assetMatch.Groups[1].Value.Trim();
            }

            // 2. Direct tag: SHA256: <hash> or SHA-256: <hash>
            var match = Regex.Match(body, @"SHA-?256[:\s=]+([a-fA-F0-9]{64})", RegexOptions.IgnoreCase);
            if (match.Success)
            {
                return match.Groups[1].Value.Trim();
            }

            return "";
        }
    }
}
