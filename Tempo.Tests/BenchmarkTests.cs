using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Tempo.Services.Optimization.Benchmarks;
using Tempo.ViewModels;
using Xunit;

namespace Tempo.Tests
{
    // Slice 10: Honest Benchmarks. Deterministic only;
    // no real Event Log or exe launch in CI.
    public class BenchmarkTests
    {
        private const string BootXml =
            "<Event xmlns=\"http://schemas.microsoft.com/win/2004/08/events/event\">"
            + "<System><EventID>100</EventID>"
            + "<TimeCreated SystemTime=\"2026-12-19T08:00:00Z\"/>"
            + "<EventRecordID>4242</EventRecordID></System>"
            + "<EventData>"
            + "<Data Name=\"BootTime\">45000</Data>"
            + "<Data Name=\"MainPathBootTime\">30000</Data>"
            + "<Data Name=\"PostBootTime\">15000</Data>"
            + "<Data Name=\"BootKernelInitTime\">-5</Data>"
            + "<Data Name=\"BootDriverInitTime\">99999999</Data>"
            + "</EventData></Event>";

        [Fact]
        public void BootXml_ParsesFieldsMissingIsNull()
        {
            var data = BootEventParser.Parse100(BootXml);
            Assert.NotNull(data);
            Assert.Equal(4242, data!.RecordId);
            Assert.Equal(30000,
                data.Fields["MainPathBootTime"]);
            Assert.Null(data.Fields["BootKernelInitTime"]);
            Assert.Null(data.Fields["BootDriverInitTime"]);
            Assert.Null(data.Fields["BootExplorerInitTime"]);
            Assert.Null(BootEventParser.Parse100("<broken"));
        }

        [Fact]
        public void Degradation101_DedupeKeepsMaxCap()
        {
            string Xml(string path, int total) =>
                "<Event><EventData>"
                + "<Data Name=\"Name\">app</Data>"
                + "<Data Name=\"AppPath\">" + path + "</Data>"
                + "<Data Name=\"TotalTime\">" + total
                + "</Data></EventData></Event>";
            var items = new[]
            {
                BootEventParser.Parse101(Xml("C:\\a.exe", 100))!,
                BootEventParser.Parse101(Xml("C:\\a.exe", 500))!,
                BootEventParser.Parse101(Xml("C:\\b.exe", 200))!
            };
            var deduped = BootEventParser.Dedupe101(items);
            Assert.Equal(2, deduped.Count);
            Assert.Equal(500, deduped[0].TotalTimeMs);
        }

        [Fact]
        public void StaleBoot_Detected()
        {
            var boot = new DateTime(2026, 12, 19, 9, 0, 0,
                DateTimeKind.Utc);
            Assert.True(BootEventParser
                .IsStaleForCurrentBoot(
                    boot.AddHours(-2), boot));
            Assert.False(BootEventParser
                .IsStaleForCurrentBoot(
                    boot.AddMinutes(-1), boot));
        }

        [Fact]
        public void IdleMath_CpuMedianWarmupQuality()
        {
            // total 1000, idle 800 => 20% busy.
            Assert.Equal(20, IdleMath.CpuPercent(
                0, 0, 0, 800, 600, 400), 3);
            var clean = IdleMath.Summarize(
                new double[] { 90, 2, 3, 4, 3 });
            Assert.Equal(3, clean.MedianCpu);
            Assert.Equal("Clean", clean.Quality);
            var noisy = IdleMath.Summarize(
                new double[] { 0, 1, 60, 2, 3 });
            Assert.Equal("Noisy", noisy.Quality);
        }

        [Fact]
        public void Background_DefinitionExcludesTempo()
        {
            var census = IdleMath.CountBackground(new[]
            {
                (0, false, false, 0L),
                (1, true, false, 0L),
                (1, false, false, 0L),
                (1, false, true, 123L)
            });
            Assert.Equal(4, census.Total);
            Assert.Equal(1, census.Session0);
            Assert.Equal(1, census.BackgroundUser);
            Assert.Equal(123, census.TempoWorkingSetBytes);
        }

        private static BenchSnapshot Snap(
            string kind, double core, string label = "Before")
        {
            string coreName = kind switch
            {
                "Boot" => "MainPathBootTime",
                "Disk" => "FreeBytes",
                "Launch" => "LaunchMsMedian",
                _ => "CpuMedianPercent"
            };
            return new BenchSnapshot
            {
                Kind = kind, Label = label,
                Conditions = new BenchConditions
                {
                    OnAcPower = true, PowerPlan = "Balanced",
                    UptimeMinutes = 60, OsBuild = "26100",
                    TotalRamBytes = 16L << 30
                },
                Metrics = new Dictionary<string, double?>
                { [coreName] = core }
            };
        }

        [Fact]
        public void Compare_PercentRegressionCaution()
        {
            var before = Snap("Idle", 10);
            var after = Snap("Idle", 15, "After");
            after.Conditions.OnAcPower = false;
            var r = BenchmarkComparer.Compare(before, after);
            Assert.Equal(Comparability.Caution, r.Verdict);
            var row = r.Rows.Single();
            Assert.Equal(5, row.Delta);
            Assert.Equal(50, row.Percent);
            Assert.True(row.IsRegression);
        }

        [Fact]
        public void Compare_ZeroBasePercentNull()
        {
            var r = BenchmarkComparer.Compare(
                Snap("Idle", 0), Snap("Idle", 5, "After"));
            Assert.Null(r.Rows.Single().Percent);
        }

        [Fact]
        public void Compare_NotComparableCases()
        {
            Assert.Equal(Comparability.NotComparable,
                BenchmarkComparer.Compare(
                    Snap("Idle", 1), Snap("Disk", 1))
                    .Verdict);
            var b1 = Snap("Boot", 30000);
            var b2 = Snap("Boot", 20000, "After");
            b1.BootRecordId = 7; b2.BootRecordId = 7;
            Assert.Equal(Comparability.NotComparable,
                BenchmarkComparer.Compare(b1, b2).Verdict);
            var l1 = Snap("Launch", 100);
            var l2 = Snap("Launch", 90, "After");
            l1.ExePath = "C:\\a.exe";
            l2.ExePath = "C:\\b.exe";
            Assert.Equal(Comparability.NotComparable,
                BenchmarkComparer.Compare(l1, l2).Verdict);
            var missing = Snap("Idle", 1);
            missing.Metrics["CpuMedianPercent"] = null;
            Assert.Equal(Comparability.NotComparable,
                BenchmarkComparer.Compare(
                    missing, Snap("Idle", 1, "After"))
                    .Verdict);
        }

        [Fact]
        public void Disk_LogicalVsVolumeKeptSeparate()
        {
            var s = Snap("Disk", 1000);
            s.LogicalCleanedBytes = 500;
            s.VolumeFreeDeltaBytes = -200;
            string json = BenchmarkStore.ExportJson(s, null);
            Assert.Contains("LogicalCleanedBytes", json);
            Assert.Contains("VolumeFreeDeltaBytes", json);
            Assert.Contains("-200", json);
        }

        [Fact]
        public void Store_RoundTripQuarantineRetentionPin()
        {
            string dir = Path.Combine(Path.GetTempPath(),
                "tempo-bench-" + Guid.NewGuid().ToString("N"));
            try
            {
                var store = new BenchmarkStore(dir);
                var pinned = Snap("Idle", 1);
                pinned.Pinned = true;
                pinned.CapturedUtc = DateTime.UtcNow
                    .AddDays(-10);
                store.Save(pinned);
                for (int i = 0;
                    i < BenchmarkStore.Retention + 5; i++)
                {
                    var s = Snap("Idle", i);
                    s.CapturedUtc = DateTime.UtcNow
                        .AddMinutes(i);
                    store.Save(s);
                }
                var all = store.LoadAll();
                Assert.True(all.Count
                    <= BenchmarkStore.Retention + 1);
                Assert.Contains(all, s => s.Id == pinned.Id);
                // Corrupt one file: quarantined, rest load.
                string file = Directory.GetFiles(dir,
                    "bench-*.json").First();
                File.WriteAllText(file, "{corrupt");
                var after = store.LoadAll();
                Assert.True(after.Count < all.Count);
                Assert.NotEmpty(Directory.GetFiles(dir,
                    "*.corrupt-*"));
            }
            finally
            {
                if (Directory.Exists(dir))
                    Directory.Delete(dir, true);
            }
        }

        [Fact]
        public void ViewModel_NoConfigureAwaitFalse()
        {
            string? root = AppContext.BaseDirectory;
            while (root != null
                && !File.Exists(Path.Combine(root,
                    "Tempo.csproj")))
                root = Directory.GetParent(root)?.FullName;
            Assert.NotNull(root);
            string src = File.ReadAllText(Path.Combine(
                root!, "ViewModels",
                "BenchmarksViewModel.cs"));
            Assert.DoesNotContain("ConfigureAwait(false)",
                src);
        }
    }
}
