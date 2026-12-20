using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Win32;
using Tempo.Services;
using Tempo.Services.Elevation;
using Xunit;

namespace Tempo.Tests
{
    // LocalizationManager.CurrentLanguage is process-wide static state, and
    // xUnit runs test classes in parallel by default. Classes that set or
    // depend on the UI language share this non-parallel collection so a
    // language switch in one class cannot leak into another (CI run #3:
    // UiAndReleaseTests left the language at "ar" and the system-managed
    // label test intermittently saw the Arabic label).
    [CollectionDefinition("LocalizationState", DisableParallelization = true)]
    public class LocalizationStateCollection
    {
    }

    [Collection("LocalizationState")]
    public class StartupAndBootTests
    {
        [Fact]
        public void StartupGuard_RejectsSystemManagedEntries()
        {
            var service = new HardwareMonitorService();
            var app = new StartupAppItem
            {
                Name = "WindowsSecurityHealth",
                Command = "SecurityHealthSystray.exe",
                Location = "HKCU",
                IsSystemManaged = true,
                IsEnabled = true
            };

            bool result = service.ToggleStartupApp(app);
            Assert.False(result);
            Assert.True(app.IsEnabled); // State should not change
        }

        [Fact]
        public void ExcludedProcessNames_HasExactly37Entries()
        {
            Assert.Equal(37, CleanupService.ExcludedProcessNames.Count);
            Assert.Contains("Tempo", CleanupService.ExcludedProcessNames);
            Assert.Contains("RuntimeBroker", CleanupService.ExcludedProcessNames);
            Assert.Contains("explorer", CleanupService.ExcludedProcessNames);
            Assert.Contains("svchost", CleanupService.ExcludedProcessNames);
            Assert.Contains("dwm", CleanupService.ExcludedProcessNames);
            Assert.Contains("MsMpEng", CleanupService.ExcludedProcessNames);
        }

        [Fact]
        public void ProtectedSystemProcesses_ContainsCriticalSystemProcessesAndTempo()
        {
            Assert.Equal(41, HardwareMonitorService.ProtectedSystemProcesses.Count);
            Assert.Contains("system", HardwareMonitorService.ProtectedSystemProcesses);
            Assert.Contains("smss", HardwareMonitorService.ProtectedSystemProcesses);
            Assert.Contains("csrss", HardwareMonitorService.ProtectedSystemProcesses);
            Assert.Contains("lsass", HardwareMonitorService.ProtectedSystemProcesses);
            Assert.Contains("services", HardwareMonitorService.ProtectedSystemProcesses);
            Assert.Contains("wininit", HardwareMonitorService.ProtectedSystemProcesses);
            // "tempo" is protected so the user cannot accidentally kill Tempo from within itself.
            Assert.Contains("tempo", HardwareMonitorService.ProtectedSystemProcesses);
        }

        [Fact]
        public void BootIdStaleness_RejectsMismatchOrStaleTimestamps()
        {
            DateTime bootTime = DateTime.UtcNow.AddHours(-2);
            string currentBootId = bootTime.ToString("o");

            // Valid cache
            var validCache = new BootMeasureCache
            {
                Timestamp = DateTime.UtcNow.AddHours(-1),
                BootId = currentBootId,
                MainPathBootMs = 25000
            };
            bool isStaleValid = (validCache.Timestamp < DateTime.UtcNow.AddDays(-14))
                || (validCache.Timestamp < bootTime)
                || string.IsNullOrEmpty(validCache.BootId)
                || !string.Equals(validCache.BootId, currentBootId, StringComparison.OrdinalIgnoreCase);
            Assert.False(isStaleValid);

            // Mismatched BootId (from previous reboot)
            string oldBootId = DateTime.UtcNow.AddDays(-1).ToString("o");
            var mismatchedCache = new BootMeasureCache
            {
                Timestamp = DateTime.UtcNow.AddHours(-1),
                BootId = oldBootId,
                MainPathBootMs = 25000
            };
            bool isStaleMismatch = (mismatchedCache.Timestamp < DateTime.UtcNow.AddDays(-14))
                || (mismatchedCache.Timestamp < bootTime)
                || string.IsNullOrEmpty(mismatchedCache.BootId)
                || !string.Equals(mismatchedCache.BootId, currentBootId, StringComparison.OrdinalIgnoreCase);
            Assert.True(isStaleMismatch);

            // Stale timestamp (> 14 days)
            var oldTimestampCache = new BootMeasureCache
            {
                Timestamp = DateTime.UtcNow.AddDays(-15),
                BootId = currentBootId,
                MainPathBootMs = 25000
            };
            bool isStaleOldTimestamp = (oldTimestampCache.Timestamp < DateTime.UtcNow.AddDays(-14))
                || (oldTimestampCache.Timestamp < bootTime)
                || string.IsNullOrEmpty(oldTimestampCache.BootId)
                || !string.Equals(oldTimestampCache.BootId, currentBootId, StringComparison.OrdinalIgnoreCase);
            Assert.True(isStaleOldTimestamp);

            // Empty BootId
            var emptyBootIdCache = new BootMeasureCache
            {
                Timestamp = DateTime.UtcNow.AddHours(-1),
                BootId = "",
                MainPathBootMs = 25000
            };
            bool isStaleEmptyBootId = (emptyBootIdCache.Timestamp < DateTime.UtcNow.AddDays(-14))
                || (emptyBootIdCache.Timestamp < bootTime)
                || string.IsNullOrEmpty(emptyBootIdCache.BootId)
                || !string.Equals(emptyBootIdCache.BootId, currentBootId, StringComparison.OrdinalIgnoreCase);
            Assert.True(isStaleEmptyBootId);
        }

        [Fact]
        public void StartupAppItem_SystemManagedStatusLabels()
        {
            // StatusLabel is localized via the static
            // LocalizationManager.CurrentLanguage, so pin the language
            // explicitly instead of assuming the "en" default (another
            // test class may have switched it to "ar"). The shared
            // LocalizationState collection keeps this deterministic
            // under xUnit parallel execution; restore afterwards so no
            // state leaks to later tests.
            string previousLanguage = LocalizationManager.CurrentLanguage;
            try
            {
                LocalizationManager.Initialize("en");

                var item = new StartupAppItem
                {
                    Name = "RuntimeBroker",
                    IsSystemManaged = true,
                    IsEnabled = true
                };

                Assert.Equal("System (Protected)", item.StatusLabel);
                Assert.NotNull(item.StatusDotBrush);
            }
            finally
            {
                LocalizationManager.Initialize(previousLanguage);
            }
        }

        // P1 #15: identity is (hive, view, name). Same name in HKCU and
        // HKLM are distinct entries with independent state; only an exact
        // identity duplicate collapses.
        [Fact]
        public void StartupScope_SameNameInHkcuAndHklm_AreDistinctEntries()
        {
            var disabled = new byte[12]; disabled[0] = 0x03;
            var apps = HardwareMonitorService.BuildStartupEntries(new[]
            {
                new StartupEntrySnapshot(RegistryHive.CurrentUser, RegistryView.Default,
                    "SameApp", @"C:\Users\x\SameApp.exe", null, true),
                new StartupEntrySnapshot(RegistryHive.LocalMachine, RegistryView.Registry64,
                    "SameApp", @"C:\Program Files\SameApp.exe", disabled, true),
                new StartupEntrySnapshot(RegistryHive.LocalMachine, RegistryView.Registry32,
                    "SameApp", @"C:\Program Files (x86)\SameApp.exe", null, true),
                // Exact identity duplicate collapses.
                new StartupEntrySnapshot(RegistryHive.CurrentUser, RegistryView.Default,
                    "sameapp", @"C:\Users\x\SameApp.exe", disabled, true),
            });

            Assert.Equal(3, apps.Count);
            var hkcu = apps.Single(a => a.Hive == RegistryHive.CurrentUser);
            var hklm64 = apps.Single(a => a.Hive == RegistryHive.LocalMachine
                && a.View == RegistryView.Registry64);
            var hklm32 = apps.Single(a => a.Hive == RegistryHive.LocalMachine
                && a.View == RegistryView.Registry32);
            Assert.True(hkcu.IsUserScope);
            Assert.False(hklm64.IsUserScope);
            Assert.True(hkcu.IsEnabled);
            Assert.False(hklm64.IsEnabled);
            Assert.True(hklm32.IsEnabled);
        }

        // P1 #15: a toggle changes only the marker byte; the original
        // StartupApproved bytes (incl. disable timestamp) are preserved.
        [Fact]
        public void StartupToggle_PreservesOriginalApprovedBytes()
        {
            var original = new byte[]
                { 0x03, 0x00, 0x00, 0x00, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88 };
            var enabled = HardwareMonitorService.BuildApprovedBytes(original, enable: true);
            Assert.Equal(0x02, enabled[0]);
            Assert.Equal(original.Skip(1), enabled.Skip(1));
            // Original array is not mutated.
            Assert.Equal(0x03, original[0]);

            var disabledAgain = HardwareMonitorService.BuildApprovedBytes(enabled, enable: false);
            Assert.Equal(original, disabledAgain);

            // No prior value: fresh 12-byte value with only the marker set.
            var fresh = HardwareMonitorService.BuildApprovedBytes(null, enable: false);
            Assert.Equal(12, fresh.Length);
            Assert.Equal(0x03, fresh[0]);
            Assert.All(fresh.Skip(1), b => Assert.Equal(0, b));
        }

        // P1 #15: a missing executable is Missing, not Disabled, and its
        // approved state is still reported honestly.
        [Fact]
        public void StartupEntry_MissingExecutable_IsNotReportedDisabled()
        {
            string previousLanguage = LocalizationManager.CurrentLanguage;
            try
            {
                LocalizationManager.Initialize("en");
                var apps = HardwareMonitorService.BuildStartupEntries(new[]
                {
                    new StartupEntrySnapshot(RegistryHive.CurrentUser, RegistryView.Default,
                        "GoneApp", @"C:\Gone\GoneApp.exe", null, false),
                    new StartupEntrySnapshot(RegistryHive.CurrentUser, RegistryView.Default,
                        "OffApp", @"C:\Apps\OffApp.exe",
                        new byte[] { 0x03, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, true),
                });

                var gone = apps.Single(a => a.Name == "GoneApp");
                Assert.True(gone.IsMissing);
                Assert.True(gone.IsEnabled);
                Assert.Equal("Missing", gone.StatusLabel);
                Assert.NotEqual(StartupImpactLevel.Disabled, gone.Impact);

                var off = apps.Single(a => a.Name == "OffApp");
                Assert.False(off.IsMissing);
                Assert.False(off.IsEnabled);
                Assert.Equal("Disabled", off.StatusLabel);
            }
            finally
            {
                LocalizationManager.Initialize(previousLanguage);
            }
        }

        [Fact]
        public void StartupEntry_FolderAndScheduledTaskSources_LockProtectedRedListEntries()
        {
            var entries = HardwareMonitorService.BuildAllStartupEntries(
                registrySnapshots: Array.Empty<StartupEntrySnapshot>(),
                folderSnapshots: new[]
                {
                    new StartupFolderEntrySnapshot(IsCommonAllUsers: false, "UserHelper.lnk", @"C:\Users\x\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup\UserHelper.lnk", null, true),
                    new StartupFolderEntrySnapshot(IsCommonAllUsers: true, "SharedAgent.lnk", @"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Startup\SharedAgent.lnk", new byte[] { 0x03, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, true)
                },
                scheduledTaskSnapshots: new[]
                {
                    new ScheduledTaskStartupSnapshot(@"\Vendor\Updater", "Vendor Updater", @"C:\Program Files\Vendor\updater.exe", true),
                    new ScheduledTaskStartupSnapshot(@"\Microsoft\Windows\Defrag\ScheduledDefrag", "ScheduledDefrag", @"C:\Windows\System32\defrag.exe", true)
                });

            var userFolder = entries.Single(e => e.Name == "UserHelper.lnk");
            Assert.Equal(StartupEntrySource.StartupFolderUser, userFolder.Source);
            Assert.True(userFolder.IsUserScope);
            Assert.False(userFolder.IsLockedProtected);
            Assert.Equal(BatchActionAllowlist.BootStartupFolderActionId, userFolder.AllowlistActionId);

            var commonFolder = entries.Single(e => e.Name == "SharedAgent.lnk");
            Assert.Equal(StartupEntrySource.StartupFolderCommon, commonFolder.Source);
            Assert.False(commonFolder.IsUserScope);
            Assert.False(commonFolder.IsEnabled);
            Assert.Equal("boot|folder|system|SharedAgent.lnk", commonFolder.TargetId);

            var vendorTask = entries.Single(e => e.TaskPath == @"\Vendor\Updater");
            Assert.Equal(StartupEntrySource.ScheduledTask, vendorTask.Source);
            Assert.False(vendorTask.IsLockedProtected);
            Assert.Equal(BatchActionAllowlist.BootScheduledTaskActionId, vendorTask.AllowlistActionId);

            var msTask = entries.Single(e => e.TaskPath == @"\Microsoft\Windows\Defrag\ScheduledDefrag");
            Assert.True(msTask.IsLockedProtected);
        }
    }
}
