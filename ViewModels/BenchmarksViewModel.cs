using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Tempo.Services.Optimization.Benchmarks;

namespace Tempo.ViewModels
{
    public sealed class BenchRow : INotifyPropertyChanged
    {
        private bool _isBefore;
        private bool _isAfter;
        private readonly Action? _changed;

        public BenchRow(BenchSnapshot snapshot,
            Action? changed = null)
        {
            Snapshot = snapshot;
            _changed = changed;
        }

        public BenchSnapshot Snapshot { get; }
        public string Title => Snapshot.Kind + " · "
            + Snapshot.Label + " · "
            + Snapshot.CapturedUtc.ToString("yyyy-MM-dd HH:mm",
                CultureInfo.InvariantCulture)
            + (Snapshot.Pinned ? " · 📌" : string.Empty);
        public string Detail => Snapshot.State
            + (Snapshot.Quality.Length > 0
                ? " · " + Snapshot.Quality : string.Empty)
            + " · " + string.Join("  ",
                Snapshot.Metrics
                    .Where(m => m.Value.HasValue)
                    .Take(4)
                    .Select(m => m.Key + "="
                        + m.Value!.Value.ToString("0.##",
                            CultureInfo.InvariantCulture)));

        public bool IsBefore
        {
            get => _isBefore;
            set
            {
                if (_isBefore == value) return;
                _isBefore = value;
                OnPropertyChanged();
                _changed?.Invoke();
            }
        }

        public bool IsAfter
        {
            get => _isAfter;
            set
            {
                if (_isAfter == value) return;
                _isAfter = value;
                OnPropertyChanged();
                _changed?.Invoke();
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged(
            [CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this,
                new PropertyChangedEventArgs(name));
    }

    /// <summary>Honest Benchmarks presentation. Captures
    /// are read-only; selection changes invalidate the
    /// comparison. Continuations stay on the UI thread:
    /// no background-context capture.</summary>
    public sealed class BenchmarksViewModel
        : INotifyPropertyChanged
    {
        private readonly IBenchmarkCapture _capture;
        private readonly BenchmarkStore _store;
        private CancellationTokenSource? _cts;
        private string _statusText = string.Empty;
        private string _compareText = string.Empty;
        private bool _isBusy;
        private CompareResult? _compare;

        public BenchmarksViewModel(
            IBenchmarkCapture? capture = null,
            BenchmarkStore? store = null)
        {
            _capture = capture
                ?? new WindowsBenchmarkCapture();
            _store = store ?? new BenchmarkStore();
            Refresh();
        }

        public ObservableCollection<BenchRow> Rows { get; }
            = new ObservableCollection<BenchRow>();

        public string StatusText
        {
            get => _statusText;
            private set { _statusText = value; OnPropertyChanged(); }
        }

        public string CompareText
        {
            get => _compareText;
            private set { _compareText = value; OnPropertyChanged(); }
        }

        public bool IsBusy
        {
            get => _isBusy;
            private set { _isBusy = value; OnPropertyChanged(); }
        }

        // Chart series: core metric per kind over time,
        // nulls are gaps.
        public List<double?> ChartPoints(string kind)
        {
            string core = kind switch
            {
                "Boot" => "MainPathBootTime",
                "Idle" => "CpuMedianPercent",
                "Disk" => "FreeBytes",
                _ => "LaunchMsMedian"
            };
            return Rows.Select(r => r.Snapshot)
                .Where(s => s.Kind == kind)
                .OrderBy(s => s.CapturedUtc)
                .Select(s => s.Metrics.TryGetValue(core,
                    out double? v) ? v : null)
                .ToList();
        }

        public void Refresh()
        {
            Rows.Clear();
            foreach (var s in _store.LoadAll())
                Rows.Add(new BenchRow(s, InvalidateCompare));
            OnPropertyChanged(nameof(Rows));
        }

        private void InvalidateCompare()
        {
            _compare = null;
            CompareText = string.Empty;
        }

        private async Task RunCaptureAsync(
            Func<CancellationToken, Task<BenchSnapshot>> work)
        {
            if (IsBusy) return;
            IsBusy = true;
            _cts = new CancellationTokenSource();
            try
            {
                var snap = await work(_cts.Token);
                // Dedupe same boot event re-capture.
                bool dupe = snap.Kind == "Boot"
                    && snap.BootRecordId.HasValue
                    && Rows.Any(r => r.Snapshot.Kind == "Boot"
                        && r.Snapshot.BootRecordId
                            == snap.BootRecordId);
                if (dupe)
                {
                    StatusText = "Same boot event already "
                        + "captured; not duplicated.";
                    return;
                }
                _store.Save(snap);
                Refresh();
                StatusText = snap.Kind + " captured: "
                    + snap.State
                    + (snap.Quality.Length > 0
                        ? " (" + snap.Quality + ")" : "")
                    + ". " + snap.Notes;
            }
            catch (OperationCanceledException)
            {
                StatusText = "Capture cancelled.";
            }
            catch (Exception ex)
            {
                StatusText = "Capture failed: "
                    + ex.GetType().Name;
            }
            finally
            {
                IsBusy = false;
                _cts?.Dispose();
                _cts = null;
            }
        }

        public Task CaptureBootAsync(string label)
            => RunCaptureAsync(ct =>
                _capture.CaptureBootAsync(label, ct));

        public Task CaptureIdleAsync(string label)
            => RunCaptureAsync(ct =>
                _capture.CaptureIdleAsync(label,
                    new Progress<int>(p => StatusText
                        = "Idle capture " + p + "%…"), ct));

        public Task CaptureDiskAsync(string label)
            => RunCaptureAsync(_ => Task.FromResult(
                _capture.CaptureDisk(label)));

        public Task CaptureLaunchAsync(
            string label, string exePath)
            => RunCaptureAsync(ct =>
                _capture.CaptureLaunchAsync(
                    label, exePath, 3, ct));

        public void Cancel() => _cts?.Cancel();

        public void Compare()
        {
            var before = Rows.FirstOrDefault(
                r => r.IsBefore)?.Snapshot;
            var after = Rows.FirstOrDefault(
                r => r.IsAfter)?.Snapshot;
            if (before == null || after == null)
            {
                CompareText = "Select one Before and "
                    + "one After snapshot.";
                return;
            }
            _compare = BenchmarkComparer.Compare(
                before, after);
            var lines = new List<string>
            {
                "Verdict: " + _compare.Verdict
                    + (_compare.Reasons.Count > 0
                        ? " (" + string.Join(", ",
                            _compare.Reasons) + ")" : "")
            };
            foreach (var row in _compare.Rows)
            {
                string F(double? v) => v.HasValue
                    ? v.Value.ToString("0.##",
                        CultureInfo.InvariantCulture) : "—";
                lines.Add(row.Metric + ": " + F(row.Before)
                    + " → " + F(row.After)
                    + "  Δ " + F(row.Delta)
                    + (row.Percent.HasValue
                        ? " (" + row.Percent.Value
                            .ToString("+0.0;-0.0",
                                CultureInfo.InvariantCulture)
                            + "%)" : " (n/a)")
                    + (row.IsRegression
                        ? "  ⚠ regression" : ""));
            }
            CompareText = string.Join("\n", lines);
        }

        public void TogglePinSelected()
        {
            var row = Rows.FirstOrDefault(r => r.IsBefore)
                ?? Rows.FirstOrDefault(r => r.IsAfter);
            if (row == null) return;
            row.Snapshot.Pinned = !row.Snapshot.Pinned;
            _store.Save(row.Snapshot);
            Refresh();
        }

        public void DeleteSelected()
        {
            var row = Rows.FirstOrDefault(r => r.IsBefore)
                ?? Rows.FirstOrDefault(r => r.IsAfter);
            if (row == null) return;
            _store.Delete(row.Snapshot.Id);
            InvalidateCompare();
            Refresh();
        }

        public string ExportSelected()
        {
            var row = Rows.FirstOrDefault(r => r.IsAfter)
                ?? Rows.FirstOrDefault(r => r.IsBefore);
            if (row == null) return string.Empty;
            return BenchmarkStore.ExportJson(
                row.Snapshot, _compare);
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged(
            [CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this,
                new PropertyChangedEventArgs(name));
    }
}
