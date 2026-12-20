using System;
using System.IO;
using System.Linq;

namespace Tempo.Services.Elevation
{
    public enum RuntimeMode
    {
        Installed,
        Portable
    }

    public sealed record RuntimeModeInfo(
        RuntimeMode Mode,
        bool IsInstalled,
        bool IsPortable,
        bool CanElevate,
        string AppDirectory,
        string? BlockReason,
        HelperTrustVerdict HelperTrust);

    /// <summary>
    /// Detects Portable vs Installed runtime mode and enforces the fail-closed
    /// Portable gate before any UAC prompt is ever issued.
    /// </summary>
    public static class RuntimeModeDetector
    {
        public static readonly string[] PortableMarkerFiles =
        {
            "portable.txt",
            ".portable",
            "tempo.portable"
        };

        public static RuntimeModeInfo Detect(string? appExePath = null)
            => Detect(appExePath, null, null);

        internal static RuntimeModeInfo Detect(
            string? appExePath,
            IHelperTrustProbes? probes,
            Func<string, bool>? fileExists = null)
        {
            string? rawApp = !string.IsNullOrWhiteSpace(appExePath)
                ? appExePath
                : (!string.IsNullOrWhiteSpace(Environment.ProcessPath)
                    ? Environment.ProcessPath
                    : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Tempo.exe"));

            if (string.IsNullOrWhiteSpace(rawApp))
            {
                var failed = new HelperTrustVerdict(
                    false, HelperTrustFailureReason.AppPathUnavailable,
                    "Application executable path is unavailable.", null);
                return new RuntimeModeInfo(
                    RuntimeMode.Portable, false, true, false, string.Empty,
                    failed.Reason, failed);
            }

            string appDir;
            string fullAppPath;
            try
            {
                fullAppPath = Path.GetFullPath(rawApp.Trim());
                appDir = Path.GetDirectoryName(fullAppPath) ?? string.Empty;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                var failed = new HelperTrustVerdict(
                    false, HelperTrustFailureReason.AppPathUnavailable,
                    "Application path is invalid.", null);
                return new RuntimeModeInfo(
                    RuntimeMode.Portable, false, true, false, string.Empty,
                    failed.Reason, failed);
            }

            string[] pfRoots = probes != null
                ? probes.GetProgramFilesRoots().ToArray()
                : new[]
                {
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
                };

            bool underProgramFiles = !string.IsNullOrEmpty(appDir)
                && HelperTrust.IsUnderProgramFiles(appDir, pfRoots);

            Func<string, bool> existsCheck = fileExists ?? File.Exists;
            bool hasMarker = !string.IsNullOrEmpty(appDir) && HasPortableMarker(appDir, existsCheck);

            HelperTrustVerdict trustVerdict = probes != null
                ? HelperTrust.Verify(fullAppPath, probes)
                : HelperTrust.Verify(fullAppPath);

            bool isInstalled = underProgramFiles && !hasMarker;
            bool isPortable = !isInstalled;

            if (isPortable)
            {
                string portableReason = hasMarker
                    ? "Portable marker detected; elevated actions are disabled in Portable mode."
                    : "Tempo is running in Portable mode outside Program Files; elevated actions are disabled.";
                var portableVerdict = trustVerdict.Allowed
                    ? new HelperTrustVerdict(false, HelperTrustFailureReason.NotUnderProgramFiles, portableReason, null)
                    : trustVerdict with { Allowed = false, HelperPath = null, Reason = portableReason };
                return new RuntimeModeInfo(
                    RuntimeMode.Portable, false, true, false, appDir,
                    portableReason, portableVerdict);
            }

            return new RuntimeModeInfo(
                RuntimeMode.Installed,
                IsInstalled: true,
                IsPortable: false,
                CanElevate: trustVerdict.Allowed,
                AppDirectory: appDir,
                BlockReason: trustVerdict.Allowed ? null : trustVerdict.Reason,
                HelperTrust: trustVerdict);
        }

        public static HelperTrustVerdict EnsureElevationAllowed(string? appExePath = null)
            => Detect(appExePath).HelperTrust;

        internal static HelperTrustVerdict EnsureElevationAllowed(
            string? appExePath,
            IHelperTrustProbes probes,
            Func<string, bool>? fileExists = null)
            => Detect(appExePath, probes, fileExists).HelperTrust;

        private static bool HasPortableMarker(string appDir, Func<string, bool> fileExists)
        {
            try
            {
                foreach (string marker in PortableMarkerFiles)
                {
                    if (fileExists(Path.Combine(appDir, marker)))
                        return true;
                }
                return false;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return true; // fail closed into portable mode on marker inspection error
            }
        }
    }
}
