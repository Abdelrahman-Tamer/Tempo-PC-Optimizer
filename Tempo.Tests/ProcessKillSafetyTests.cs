using System;
using System.Collections.Generic;
using System.IO;
using Tempo.Services;
using Xunit;

namespace Tempo.Tests
{
    public class ProcessKillSafetyTests
    {
        private static readonly DateTime Start = new DateTime(2026, 12, 19, 10, 0, 0, DateTimeKind.Local);

        private static ProcessIdentity Identity(int pid, string name = "node", string path = @"C:\Program Files\nodejs\node.exe", DateTime? start = null, int sessionId = 1)
            => new ProcessIdentity(pid, start ?? Start, path, name, sessionId);

        [Fact]
        public void Kill_OnlyTargetsCapturedPids_NotSameNameProcesses()
        {
            // Two node instances were displayed; a third same-name instance
            // started later (or was never shown) and must not be targeted.
            var captured = new List<ProcessIdentity> { Identity(100), Identity(200) };
            var live = new List<ProcessIdentity> { Identity(100), Identity(200), Identity(300) };

            var targets = ProcessIdentity.SelectKillTargets(captured, live);

            Assert.Equal(2, targets.Count);
            Assert.Contains(targets, t => t.Pid == 100);
            Assert.Contains(targets, t => t.Pid == 200);
            Assert.DoesNotContain(targets, t => t.Pid == 300);
        }

        [Fact]
        public void Kill_SkipsProcess_WhenStartTimeOrPathChanged()
        {
            var captured = Identity(100);

            // PID recycled by a newer instance of the same program.
            Assert.False(captured.MatchesLiveProcess(100, Start.AddMinutes(5), captured.Path));
            // PID recycled by a different executable.
            Assert.False(captured.MatchesLiveProcess(100, Start, @"C:\Users\someone\Downloads\node.exe"));
            // Different PID entirely.
            Assert.False(captured.MatchesLiveProcess(101, Start, captured.Path));
            // Exact same instance still matches.
            Assert.True(captured.MatchesLiveProcess(100, Start, captured.Path));
        }

        [Fact]
        public void KilledCount_IncrementsOnlyAfterHasExited()
        {
            var results = new List<(bool, double)>
            {
                (true, 120.0),
                (false, 300.0), // survived the kill attempt: not counted, memory not claimed
                (true, 80.0)
            };

            var (killedCount, freedMb) = ProcessIdentity.SummarizeKillResults(results);

            Assert.Equal(2, killedCount);
            Assert.Equal(200.0, freedMb);
        }

        [Fact]
        public void IsProtectedProcess_FakeExplorerFromUserFolder_NotProtected()
        {
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string fakeExplorer = Path.Combine(userProfile, "Downloads", "explorer.exe");
            string fakeSvchost = Path.Combine(userProfile, "AppData", "Local", "Temp", "svchost.exe");

            Assert.False(HardwareMonitorService.IsProtectedProcess("explorer", fakeExplorer, sessionId: 1));
            Assert.False(HardwareMonitorService.IsProtectedProcess("svchost", fakeSvchost, sessionId: 1));
        }

        [Fact]
        public void IsProtectedProcess_RealSystemPath_Protected()
        {
            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string realExplorer = Path.Combine(winDir, "explorer.exe");
            string realSvchost = Path.Combine(winDir, "System32", "svchost.exe");

            Assert.True(HardwareMonitorService.IsProtectedProcess("explorer", realExplorer, sessionId: 1));
            Assert.True(HardwareMonitorService.IsProtectedProcess("svchost", realSvchost, sessionId: 0));
            // Core session-0 processes have no readable path and stay protected.
            Assert.True(HardwareMonitorService.IsProtectedProcess("system", null, sessionId: 0));
            // An ordinary app is never protected, wherever it lives.
            Assert.False(HardwareMonitorService.IsProtectedProcess("notepad", Path.Combine(winDir, "System32", "notepad.exe"), sessionId: 1));
        }
    }
}
