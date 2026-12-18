using System;
using System.IO;
using System.Text.Json;

namespace Tempo.Models
{
    public class UpdateInfo
    {
        public bool IsUpdateAvailable { get; set; }
        public string CurrentVersion { get; set; } = "2.2.8";
        public string LatestVersion { get; set; } = "";
        public string ReleaseName { get; set; } = "";
        public string ReleaseNotes { get; set; } = "";
        public string DownloadUrl { get; set; } = "";
        public string ExpectedSha256 { get; set; } = "";
        public long FileSize { get; set; }
        public DateTime? PublishedAt { get; set; }
    }

    // Distinct outcome of an update check. A failed check (network,
    // parse, or release-validation failure) must never be presented to
    // the user as "up to date" (P2 #23).
    public enum UpdateCheckStatus
    {
        UpToDate,
        UpdateAvailable,
        CheckFailed
    }

    public class UpdateCheckResult
    {
        public UpdateCheckStatus Status { get; private set; }
        public UpdateInfo? Info { get; private set; }
        public string? ErrorMessage { get; private set; }

        private UpdateCheckResult(UpdateCheckStatus status, UpdateInfo? info, string? errorMessage)
        {
            Status = status;
            Info = info;
            ErrorMessage = errorMessage;
        }

        public static UpdateCheckResult UpToDate(UpdateInfo? info = null)
            => new UpdateCheckResult(UpdateCheckStatus.UpToDate, info, null);

        public static UpdateCheckResult UpdateAvailable(UpdateInfo info)
            => new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, info, null);

        public static UpdateCheckResult CheckFailed(string errorMessage)
            => new UpdateCheckResult(UpdateCheckStatus.CheckFailed, null, errorMessage);
    }

    // Authenticode publisher enforcement for downloaded installers.
    // WarnOnly (default) preserves the current unsigned update path while
    // the check runs and reports; Enforce is flipped on only once real
    // signing (SignPath) is active. See docs/adr/0003.
    public enum AuthenticodeGateMode
    {
        WarnOnly,
        Enforce
    }

    public class UpdateSettings
    {
        public DateTime? LastCheckTimeUtc { get; set; }
        public string? SkippedVersion { get; set; }
        public AuthenticodeGateMode AuthenticodeGate { get; set; } = AuthenticodeGateMode.WarnOnly;
        public string? ExpectedPublisher { get; set; }

        private static readonly string SettingsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Tempo");
        private static readonly string SettingsFilePath = Path.Combine(SettingsDir, "update_settings.json");

        public static UpdateSettings Load()
        {
            try
            {
                if (File.Exists(SettingsFilePath))
                {
                    string json = File.ReadAllText(SettingsFilePath);
                    return JsonSerializer.Deserialize<UpdateSettings>(json) ?? new UpdateSettings();
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Fallback to defaults on corrupt settings
            }
            return new UpdateSettings();
        }

        public void Save()
        {
            try
            {
                if (!Directory.Exists(SettingsDir))
                {
                    Directory.CreateDirectory(SettingsDir);
                }
                string json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(SettingsFilePath, json);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Non-critical write failure
            }
        }
    }
}
