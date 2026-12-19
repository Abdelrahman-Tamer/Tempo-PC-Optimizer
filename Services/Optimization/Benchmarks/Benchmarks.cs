using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Tempo.Services.Optimization.Benchmarks
{
    // Slice 10: Honest Benchmarks. Read-only, user-scope.
    // No score, no estimated totals: missing data stays
    // missing (null + explicit state), regressions are
    // shown as plainly as improvements, and logical
    // cleaned bytes are never equated with the observed
    // free-space delta. Registry stays at 8 actions.

    public enum BenchKind { Boot, Idle, Disk, Launch }

    public enum BootReadState
    {
        Available, NoEvents, AccessDenied, LogMissing,
        ParseFailed, StaleForCurrentBoot
    }

    public enum Comparability
    {
        Comparable, Caution, NotComparable
    }

    public sealed class BenchConditions
    {
        public bool? OnAcPower { get; set; }
        public string PowerPlan { get; set; } = string.Empty;
        public double UptimeMinutes { get; set; }
        public string OsBuild { get; set; } = string.Empty;
        public long TotalRamBytes { get; set; }
        public int LogicalProcessors { get; set; }
        // Unknown / On / Off; never guessed.
        public string FastStartup { get; set; } = "Unknown";
    }

    public sealed class BenchSnapshot
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public DateTime CapturedUtc { get; set; }
            = DateTime.UtcNow;
        public string Kind { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public bool Pinned { get; set; }
        public string Quality { get; set; } = string.Empty;
        public string State { get; set; } = string.Empty;
        public string Notes { get; set; } = string.Empty;
        public long? BootRecordId { get; set; }
        public string ExePath { get; set; } = string.Empty;
        // Kept strictly separate, never merged.
        public long? LogicalCleanedBytes { get; set; }
        public long? VolumeFreeDeltaBytes { get; set; }
        public BenchConditions Conditions { get; set; }
            = new BenchConditions();
        public Dictionary<string, double?> Metrics
            { get; set; } = new Dictionary<string, double?>();
    }

    public sealed class BootEventData
    {
        public long? RecordId { get; set; }
        public DateTime? TimeCreatedUtc { get; set; }
        public Dictionary<string, double?> Fields { get; }
            = new Dictionary<string, double?>();
        public List<DegradationItem> Degradation { get; }
            = new List<DegradationItem>();
    }

    public sealed class DegradationItem
    {
        public string Name { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public double? TotalTimeMs { get; set; }
        public double? DegradationTimeMs { get; set; }
    }

    public static class BootEventParser
    {
        private static readonly string[] MsFields =
        {
            "BootTime", "MainPathBootTime", "PostBootTime",
            "DegradationTime", "BootKernelInitTime",
            "BootDriverInitTime", "BootDevicesInitTime",
            "BootPrefetchInitTime", "BootAutoChkTime",
            "BootSmssInitTime",
            "BootCriticalServicesInitTime",
            "BootUserProfileProcessingTime",
            "BootMachineProfileProcessingTime",
            "BootExplorerInitTime", "BootFinishBootTime"
        };

        // Structured XML parse, namespace-agnostic.
        // Missing/negative/huge values become null,
        // never 0.
        public static BootEventData? Parse100(string xml)
        {
            XDocument doc;
            try { doc = XDocument.Parse(xml); }
            catch { return null; }
            var data = new BootEventData();
            foreach (var el in doc.Descendants())
            {
                string name = el.Name.LocalName;
                if (name == "EventRecordID"
                    && long.TryParse(el.Value,
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out long rid))
                    data.RecordId = rid;
                if (name == "TimeCreated")
                {
                    var attr = el.Attributes().FirstOrDefault(
                        a => a.Name.LocalName == "SystemTime");
                    if (attr != null && DateTime.TryParse(
                        attr.Value, CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal
                        | DateTimeStyles.AssumeUniversal,
                        out DateTime t))
                        data.TimeCreatedUtc = t;
                }
                if (name == "Data")
                {
                    string key = el.Attributes().FirstOrDefault(
                        a => a.Name.LocalName == "Name")
                        ?.Value ?? string.Empty;
                    if (MsFields.Contains(key))
                        data.Fields[key] = SanitizeMs(el.Value);
                    else if (key == "BootNumStartupApps")
                        data.Fields[key] = SanitizeMs(el.Value);
                }
            }
            foreach (string f in MsFields)
                if (!data.Fields.ContainsKey(f))
                    data.Fields[f] = null;
            return data;
        }

        internal static double? SanitizeMs(string raw)
        {
            if (!double.TryParse(raw,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out double v))
                return null;
            // Negative or absurd (>1h) is corrupt data.
            if (v < 0 || v > 3600000) return null;
            return v;
        }

        public static DegradationItem? Parse101(string xml)
        {
            XDocument doc;
            try { doc = XDocument.Parse(xml); }
            catch { return null; }
            var item = new DegradationItem();
            foreach (var el in doc.Descendants())
            {
                if (el.Name.LocalName != "Data") continue;
                string key = el.Attributes().FirstOrDefault(
                    a => a.Name.LocalName == "Name")?.Value
                    ?? string.Empty;
                if (key == "Name") item.Name = el.Value;
                else if (key == "AppPath"
                    || key == "Path") item.Path = el.Value;
                else if (key == "TotalTime")
                    item.TotalTimeMs = SanitizeMs(el.Value);
                else if (key == "DegradationTime")
                    item.DegradationTimeMs
                        = SanitizeMs(el.Value);
            }
            return item.Name.Length == 0
                && item.Path.Length == 0 ? null : item;
        }

        // Dedupe by full path else name, keep max
        // TotalTime, cap. Never summed into a total.
        public static List<DegradationItem> Dedupe101(
            IEnumerable<DegradationItem> items, int cap = 20)
        {
            var best = new Dictionary<string,
                DegradationItem>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                string key = item.Path.Length > 0
                    ? item.Path : item.Name;
                if (!best.TryGetValue(key, out var cur)
                    || (item.TotalTimeMs ?? -1)
                        > (cur.TotalTimeMs ?? -1))
                    best[key] = item;
            }
            return best.Values
                .OrderByDescending(i => i.TotalTimeMs ?? -1)
                .Take(cap).ToList();
        }

        public static bool IsStaleForCurrentBoot(
            DateTime? eventUtc, DateTime bootUtc)
            => eventUtc.HasValue
                && eventUtc.Value < bootUtc.AddMinutes(-5);
    }

    public static class IdleMath
    {
        // CPU % from GetSystemTimes deltas (100ns units).
        public static double CpuPercent(
            long idle0, long kernel0, long user0,
            long idle1, long kernel1, long user1)
        {
            long total = (kernel1 - kernel0)
                + (user1 - user0);
            long idle = idle1 - idle0;
            if (total <= 0) return 0;
            double busy = 100.0 * (total - idle) / total;
            return Math.Clamp(busy, 0, 100);
        }

        public static double Median(IReadOnlyList<double> v)
        {
            if (v.Count == 0) return 0;
            var s = v.OrderBy(x => x).ToArray();
            int m = s.Length / 2;
            return s.Length % 2 == 1
                ? s[m] : (s[m - 1] + s[m]) / 2;
        }

        public sealed class IdleSummary
        {
            public double MedianCpu { get; set; }
            public double MinCpu { get; set; }
            public double MaxCpu { get; set; }
            public string Quality { get; set; } = "Clean";
        }

        // First sample is warm-up and excluded.
        public static IdleSummary Summarize(
            IReadOnlyList<double> samples)
        {
            var used = samples.Skip(1).ToList();
            if (used.Count == 0) used = samples.ToList();
            var sum = new IdleSummary
            {
                MedianCpu = Median(used),
                MinCpu = used.Count > 0 ? used.Min() : 0,
                MaxCpu = used.Count > 0 ? used.Max() : 0
            };
            if (sum.MaxCpu - sum.MinCpu > 20
                || sum.MedianCpu > 25)
                sum.Quality = "Noisy";
            return sum;
        }

        // Background definition, shown in UI: current
        // user session (session > 0), no visible main
        // window, excluding Tempo (shown separately).
        public sealed class Census
        {
            public int Total { get; set; }
            public int Session0 { get; set; }
            public int UserSession { get; set; }
            public int BackgroundUser { get; set; }
            public long TempoWorkingSetBytes { get; set; }
        }

        public static Census CountBackground(
            IEnumerable<(int Session, bool HasWindow,
                bool IsTempo, long WorkingSet)> procs)
        {
            var c = new Census();
            foreach (var p in procs)
            {
                c.Total++;
                if (p.Session == 0) { c.Session0++; continue; }
                c.UserSession++;
                if (p.IsTempo)
                {
                    c.TempoWorkingSetBytes = p.WorkingSet;
                    continue;
                }
                if (!p.HasWindow) c.BackgroundUser++;
            }
            return c;
        }
    }

    public sealed class CompareRow
    {
        public string Metric { get; set; } = string.Empty;
        public double? Before { get; set; }
        public double? After { get; set; }
        public double? Delta { get; set; }
        // Null unless baseline > 0.
        public double? Percent { get; set; }
        public bool IsRegression { get; set; }
    }

    public sealed class CompareResult
    {
        public Comparability Verdict { get; set; }
        public List<string> Reasons { get; }
            = new List<string>();
        public List<CompareRow> Rows { get; }
            = new List<CompareRow>();
    }

    public static class BenchmarkComparer
    {
        private static readonly Dictionary<string, string>
            CoreMetric = new Dictionary<string, string>
            {
                ["Boot"] = "MainPathBootTime",
                ["Idle"] = "CpuMedianPercent",
                ["Disk"] = "FreeBytes",
                ["Launch"] = "LaunchMsMedian"
            };

        // Higher is better only for free space.
        private static bool HigherBetter(string metric)
            => metric == "FreeBytes";

        public static CompareResult Compare(
            BenchSnapshot before, BenchSnapshot after)
        {
            var r = new CompareResult
            { Verdict = Comparability.Comparable };
            if (before.Kind != after.Kind)
            {
                r.Verdict = Comparability.NotComparable;
                r.Reasons.Add("DifferentKind");
                return r;
            }
            if (before.Kind == "Launch"
                && !string.Equals(before.ExePath,
                    after.ExePath,
                    StringComparison.OrdinalIgnoreCase))
            {
                r.Verdict = Comparability.NotComparable;
                r.Reasons.Add("DifferentExe");
                return r;
            }
            if (before.Kind == "Boot"
                && before.BootRecordId.HasValue
                && before.BootRecordId == after.BootRecordId)
            {
                r.Verdict = Comparability.NotComparable;
                r.Reasons.Add("SameBootEvent");
                return r;
            }
            string core = CoreMetric.TryGetValue(
                before.Kind, out string? c) ? c : string.Empty;
            if (core.Length > 0
                && (!before.Metrics.TryGetValue(core,
                        out double? bv) || bv == null
                    || !after.Metrics.TryGetValue(core,
                        out double? av) || av == null))
            {
                r.Verdict = Comparability.NotComparable;
                r.Reasons.Add("MissingCoreMetric");
                return r;
            }
            void Caution(string reason)
            {
                r.Verdict = Comparability.Caution;
                r.Reasons.Add(reason);
            }
            if (before.Conditions.OnAcPower
                != after.Conditions.OnAcPower)
                Caution("PowerSourceDiffers");
            if (!string.Equals(before.Conditions.PowerPlan,
                    after.Conditions.PowerPlan,
                    StringComparison.OrdinalIgnoreCase)
                && before.Conditions.PowerPlan.Length > 0
                && after.Conditions.PowerPlan.Length > 0)
                Caution("PowerPlanDiffers");
            if (before.Quality == "Noisy"
                || after.Quality == "Noisy")
                Caution("NoisyCapture");
            bool beforeFresh
                = before.Conditions.UptimeMinutes < 5;
            bool afterFresh
                = after.Conditions.UptimeMinutes < 5;
            if (beforeFresh != afterFresh)
                Caution("UptimeBucketDiffers");
            if (before.Conditions.OsBuild
                    != after.Conditions.OsBuild
                || before.Conditions.TotalRamBytes
                    != after.Conditions.TotalRamBytes)
                Caution("MachineDiffers");
            if (before.Conditions.FastStartup
                != after.Conditions.FastStartup)
                Caution("FastStartupDiffers");

            var keys = before.Metrics.Keys
                .Union(after.Metrics.Keys)
                .OrderBy(k => k, StringComparer.Ordinal);
            foreach (string key in keys)
            {
                before.Metrics.TryGetValue(key,
                    out double? b);
                after.Metrics.TryGetValue(key,
                    out double? a);
                var row = new CompareRow
                { Metric = key, Before = b, After = a };
                if (b.HasValue && a.HasValue)
                {
                    row.Delta = a.Value - b.Value;
                    row.Percent = b.Value > 0
                        ? 100.0 * row.Delta.Value / b.Value
                        : (double?)null;
                    row.IsRegression = HigherBetter(key)
                        ? row.Delta.Value < 0
                        : row.Delta.Value > 0;
                }
                r.Rows.Add(row);
            }
            return r;
        }
    }

    // Atomic store mirroring the transaction ledger:
    // envelope {sha256, snapshot}, temp+flush+replace
    // +.bak, corrupt quarantine, retention 100 with
    // pinned snapshots never auto-pruned.
    public sealed class BenchmarkStore
    {
        private readonly string _dir;
        public const int Retention = 100;

        public BenchmarkStore(string? dir = null)
        {
            _dir = dir ?? Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData),
                "Tempo", "benchmarks");
        }

        private sealed class Envelope
        {
            public string Sha256 { get; set; } = string.Empty;
            public BenchSnapshot? Snapshot { get; set; }
        }

        private static string Hash(BenchSnapshot s)
        {
            string json = JsonSerializer.Serialize(s);
            return Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes(json)));
        }

        public void Save(BenchSnapshot snapshot)
        {
            Directory.CreateDirectory(_dir);
            if (new DirectoryInfo(_dir).Attributes
                .HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException(
                    "Benchmark directory is a reparse point.");
            var env = new Envelope
            { Sha256 = Hash(snapshot), Snapshot = snapshot };
            string path = Path.Combine(_dir,
                "bench-" + snapshot.Id.ToString("N") + ".json");
            string tmp = path + ".tmp";
            File.WriteAllText(tmp,
                JsonSerializer.Serialize(env));
            using (var fs = new FileStream(tmp,
                FileMode.Open, FileAccess.ReadWrite))
                fs.Flush(flushToDisk: true);
            if (File.Exists(path))
                File.Replace(tmp, path, path + ".bak");
            else
                File.Move(tmp, path);
            Prune();
        }

        public List<BenchSnapshot> LoadAll()
        {
            var list = new List<BenchSnapshot>();
            if (!Directory.Exists(_dir)) return list;
            foreach (string file in Directory.GetFiles(
                _dir, "bench-*.json"))
            {
                try
                {
                    var env = JsonSerializer.Deserialize
                        <Envelope>(File.ReadAllText(file));
                    if (env?.Snapshot == null
                        || env.Sha256 != Hash(env.Snapshot))
                    {
                        Quarantine(file);
                        continue;
                    }
                    list.Add(env.Snapshot);
                }
                catch { Quarantine(file); }
            }
            return list.OrderByDescending(s => s.CapturedUtc)
                .ToList();
        }

        private static void Quarantine(string file)
        {
            try
            {
                string dest = file + ".corrupt-"
                    + DateTime.UtcNow.ToString("yyyyMMddHHmmss",
                        CultureInfo.InvariantCulture);
                if (!File.Exists(dest)) File.Move(file, dest);
            }
            catch { /* best effort */ }
        }

        private void Prune()
        {
            var all = LoadAll();
            if (all.Count <= Retention) return;
            foreach (var old in all
                .OrderBy(s => s.CapturedUtc)
                .Where(s => !s.Pinned)
                .Take(all.Count - Retention))
            {
                try
                {
                    File.Delete(Path.Combine(_dir, "bench-"
                        + old.Id.ToString("N") + ".json"));
                }
                catch { /* best effort */ }
            }
        }

        public void Delete(Guid id)
        {
            string path = Path.Combine(_dir,
                "bench-" + id.ToString("N") + ".json");
            if (File.Exists(path)) File.Delete(path);
        }

        public static string ExportJson(
            BenchSnapshot snapshot, CompareResult? compare)
            => JsonSerializer.Serialize(
                new { Snapshot = snapshot, Compare = compare },
                new JsonSerializerOptions
                { WriteIndented = true });
    }

    public interface IBenchmarkCapture
    {
        Task<BenchSnapshot> CaptureBootAsync(
            string label, CancellationToken ct);
        Task<BenchSnapshot> CaptureIdleAsync(
            string label, IProgress<int>? progress,
            CancellationToken ct);
        BenchSnapshot CaptureDisk(string label);
        Task<BenchSnapshot> CaptureLaunchAsync(
            string label, string exePath, int runs,
            CancellationToken ct);
    }

    public sealed class WindowsBenchmarkCapture
        : IBenchmarkCapture
    {
        [DllImport("kernel32.dll")]
        private static extern bool GetSystemTimes(
            out long idle, out long kernel, out long user);

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatusEx
        {
            public uint Length;
            public uint MemoryLoad;
            public ulong TotalPhys;
            public ulong AvailPhys;
            public ulong TotalPageFile;
            public ulong AvailPageFile;
            public ulong TotalVirtual;
            public ulong AvailVirtual;
            public ulong AvailExtendedVirtual;
        }

        [DllImport("kernel32.dll")]
        private static extern bool GlobalMemoryStatusEx(
            ref MemoryStatusEx buffer);

        internal static BenchConditions Conditions()
        {
            bool? ac = null;
            try
            {
                ac = System.Windows.Forms.SystemInformation
                    .PowerStatus.PowerLineStatus
                    == System.Windows.Forms.PowerLineStatus.Online;
            }
            catch { ac = null; }
            long ram = 0;
            var mem = new MemoryStatusEx
            { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (GlobalMemoryStatusEx(ref mem))
                ram = (long)mem.TotalPhys;
            return new BenchConditions
            {
                OnAcPower = ac,
                UptimeMinutes
                    = Environment.TickCount64 / 60000.0,
                OsBuild = Environment.OSVersion.Version
                    .ToString(),
                TotalRamBytes = ram,
                LogicalProcessors
                    = Environment.ProcessorCount,
                FastStartup = "Unknown"
            };
        }

        public Task<BenchSnapshot> CaptureBootAsync(
            string label, CancellationToken ct)
            => Task.Run(() => CaptureBoot(label), ct);

        private BenchSnapshot CaptureBoot(string label)
        {
            var snap = new BenchSnapshot
            {
                Kind = "Boot", Label = label,
                Conditions = Conditions()
            };
            const string log
                = "Microsoft-Windows-Diagnostics-Performance/Operational";
            try
            {
                var query = new EventLogQuery(log,
                    PathType.LogName,
                    "*[System[(EventID=100 or EventID=101)]]")
                { ReverseDirection = true };
                using var reader = new EventLogReader(query);
                BootEventData? boot = null;
                var degradation = new List<DegradationItem>();
                int seen100 = 0;
                for (EventRecord? rec = reader.ReadEvent();
                    rec != null && seen100 < 10;
                    rec = reader.ReadEvent())
                {
                    using (rec)
                    {
                        string xml = rec.ToXml();
                        if (rec.Id == 100)
                        {
                            seen100++;
                            boot ??= BootEventParser
                                .Parse100(xml);
                        }
                        else if (boot != null
                            && degradation.Count < 100)
                        {
                            var item = BootEventParser
                                .Parse101(xml);
                            if (item != null)
                                degradation.Add(item);
                        }
                    }
                }
                if (boot == null)
                {
                    snap.State = BootReadState.NoEvents
                        .ToString();
                    snap.Notes = "No Event 100 found. "
                        + "Fast Startup resume may not "
                        + "produce a full boot event.";
                    return snap;
                }
                boot.Degradation.AddRange(
                    BootEventParser.Dedupe101(degradation));
                snap.BootRecordId = boot.RecordId;
                snap.Metrics = boot.Fields;
                snap.Metrics["DegradationItems"]
                    = boot.Degradation.Count;
                DateTime bootUtc = DateTime.UtcNow
                    .AddMilliseconds(-Environment.TickCount64);
                bool stale = BootEventParser
                    .IsStaleForCurrentBoot(
                        boot.TimeCreatedUtc, bootUtc);
                snap.State = stale
                    ? BootReadState.StaleForCurrentBoot
                        .ToString()
                    : BootReadState.Available.ToString();
                snap.Notes = "Windows-reported Event 100"
                    + (boot.TimeCreatedUtc.HasValue
                        ? " at " + boot.TimeCreatedUtc.Value
                            .ToString("u",
                                CultureInfo.InvariantCulture)
                        : string.Empty)
                    + ". Degradation items are "
                    + "Windows-reported, not summed.";
                return snap;
            }
            catch (UnauthorizedAccessException)
            {
                snap.State = BootReadState.AccessDenied
                    .ToString();
                snap.Notes = "Event Log access denied "
                    + "for the current user. No elevation "
                    + "is requested for benchmarks.";
                return snap;
            }
            catch (EventLogNotFoundException)
            {
                snap.State = BootReadState.LogMissing
                    .ToString();
                return snap;
            }
            catch (Exception ex)
            {
                snap.State = BootReadState.ParseFailed
                    .ToString();
                snap.Notes = ex.GetType().Name;
                return snap;
            }
        }

        public async Task<BenchSnapshot> CaptureIdleAsync(
            string label, IProgress<int>? progress,
            CancellationToken ct)
        {
            var samples = new List<double>();
            GetSystemTimes(out long i0, out long k0,
                out long u0);
            // Warm-up sample, excluded by Summarize.
            await Task.Delay(1000, ct);
            GetSystemTimes(out long i1, out long k1,
                out long u1);
            samples.Add(IdleMath.CpuPercent(
                i0, k0, u0, i1, k1, u1));
            for (int s = 0; s < 10; s++)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(1000, ct);
                GetSystemTimes(out long i2, out long k2,
                    out long u2);
                samples.Add(IdleMath.CpuPercent(
                    i1, k1, u1, i2, k2, u2));
                i1 = i2; k1 = k2; u1 = u2;
                progress?.Report((s + 1) * 10);
            }
            var summary = IdleMath.Summarize(samples);
            var census = CensusNow();
            var mem = new MemoryStatusEx
            { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            GlobalMemoryStatusEx(ref mem);
            long committed = (long)(mem.TotalPageFile
                - mem.AvailPageFile);
            return new BenchSnapshot
            {
                Kind = "Idle", Label = label,
                Quality = summary.Quality,
                State = "Available",
                Conditions = Conditions(),
                Notes = "10s protocol, warm-up excluded. "
                    + "Background = user session, no "
                    + "visible window, excl. Tempo.",
                Metrics = new Dictionary<string, double?>
                {
                    ["CpuMedianPercent"] = summary.MedianCpu,
                    ["CpuMinPercent"] = summary.MinCpu,
                    ["CpuMaxPercent"] = summary.MaxCpu,
                    ["CommittedBytes"] = committed,
                    ["CommitLimitBytes"]
                        = (long)mem.TotalPageFile,
                    ["AvailablePhysBytes"]
                        = (long)mem.AvailPhys,
                    ["ProcessTotal"] = census.Total,
                    ["ProcessSession0"] = census.Session0,
                    ["ProcessUserSession"]
                        = census.UserSession,
                    ["ProcessBackgroundUser"]
                        = census.BackgroundUser,
                    ["TempoWorkingSetBytes"]
                        = census.TempoWorkingSetBytes
                }
            };
        }

        private static IdleMath.Census CensusNow()
        {
            int self = Process.GetCurrentProcess().Id;
            var rows = new List<(int, bool, bool, long)>();
            foreach (var p in Process.GetProcesses())
            {
                using (p)
                {
                    try
                    {
                        rows.Add((p.SessionId,
                            p.MainWindowHandle != IntPtr.Zero,
                            p.Id == self,
                            p.WorkingSet64));
                    }
                    catch { /* exited mid-census */ }
                }
            }
            return IdleMath.CountBackground(rows);
        }

        public BenchSnapshot CaptureDisk(string label)
        {
            var snap = new BenchSnapshot
            {
                Kind = "Disk", Label = label,
                State = "Available",
                Conditions = Conditions(),
                Notes = "Observed free space. Logical "
                    + "cleaned bytes are recorded "
                    + "separately and never equated."
            };
            try
            {
                string root = Path.GetPathRoot(
                    Environment.SystemDirectory) ?? "C:\\";
                var drive = new DriveInfo(root);
                snap.Metrics["FreeBytes"]
                    = drive.AvailableFreeSpace;
                snap.Metrics["TotalBytes"] = drive.TotalSize;
            }
            catch
            {
                snap.State = "Unavailable";
            }
            return snap;
        }

        public async Task<BenchSnapshot> CaptureLaunchAsync(
            string label, string exePath, int runs,
            CancellationToken ct)
        {
            var snap = new BenchSnapshot
            {
                Kind = "Launch", Label = label,
                ExePath = exePath,
                Conditions = Conditions()
            };
            if (!File.Exists(exePath)
                || !exePath.EndsWith(".exe",
                    StringComparison.OrdinalIgnoreCase))
            {
                snap.State = "InvalidExe";
                return snap;
            }
            if (IsRunning(exePath))
            {
                snap.State = "AlreadyRunning";
                snap.Notes = "Refused: app already "
                    + "running, launch would not be cold.";
                return snap;
            }
            var times = new List<double>();
            int wanted = Math.Clamp(runs, 1, 3);
            for (int run = 0; run < wanted; run++)
            {
                ct.ThrowIfCancellationRequested();
                if (run > 0 && IsRunning(exePath))
                {
                    snap.Notes = "Later run skipped: "
                        + "app still running.";
                    break;
                }
                var sw = Stopwatch.StartNew();
                Process? proc = null;
                try
                {
                    proc = Process.Start(
                        new ProcessStartInfo(exePath)
                        { UseShellExecute = true });
                    if (proc == null)
                    {
                        snap.State = "Failed";
                        return snap;
                    }
                    bool window = false;
                    while (sw.ElapsedMilliseconds < 30000)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (proc.HasExited) break;
                        proc.Refresh();
                        if (proc.MainWindowHandle
                            != IntPtr.Zero)
                        { window = true; break; }
                        await Task.Delay(25, ct);
                    }
                    sw.Stop();
                    if (!window && !proc.HasExited)
                    {
                        snap.State = "TimedOut";
                        snap.Notes = "No main window in "
                            + "30s. App left running.";
                        return snap;
                    }
                    times.Add(sw.ElapsedMilliseconds);
                    snap.State = window
                        ? "LaunchedWindow" : "LaunchedNoWindow";
                }
                catch (OperationCanceledException)
                { throw; }
                catch (Exception ex)
                {
                    snap.State = "Failed";
                    snap.Notes = ex.GetType().Name;
                    return snap;
                }
                finally { proc?.Dispose(); }
            }
            if (times.Count > 0)
            {
                snap.Metrics["LaunchMsMedian"]
                    = IdleMath.Median(times);
                snap.Metrics["LaunchRuns"] = times.Count;
                snap.Notes = "Cache state: "
                    + (times.Count > 1
                        ? "first Unknown, later LikelyWarm. "
                        : "Unknown. ")
                    + "Runs ms: " + string.Join(", ",
                        times.Select(t => t.ToString("0",
                            CultureInfo.InvariantCulture)));
            }
            return snap;
        }

        private static bool IsRunning(string exePath)
        {
            string full = Path.GetFullPath(exePath);
            foreach (var p in Process.GetProcesses())
            {
                using (p)
                {
                    try
                    {
                        if (string.Equals(
                            p.MainModule?.FileName, full,
                            StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                    catch { /* access denied */ }
                }
            }
            return false;
        }
    }
}
