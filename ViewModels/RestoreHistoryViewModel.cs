using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Tempo.Services.Elevation;
using Tempo.Services.Optimization.Boot;
using Tempo.Services.Optimization.Cleaner;
using Tempo.Services.Optimization.Transactions;

namespace Tempo.ViewModels
{
    /// <summary>Restore History presentation logic. Independent of
    /// MainWindow so Slice 11 can move it without surgery.</summary>
    public sealed class RestoreHistoryViewModel : INotifyPropertyChanged
    {
        private readonly IOptimizationTransactionEngine _engine;
        private bool _isLoaded;
        private bool _isBusy;

        public RestoreHistoryViewModel(IOptimizationTransactionEngine? engine = null)
        {
            _engine = engine ?? new OptimizationTransactionEngine(
                System.Linq.Enumerable.Concat(
                    BootStateRestorers.CreateAll(),
                    new[] { new PrivacyTraces().CreateRestorer() }));
        }

        public ObservableCollection<TransactionSummary> Transactions { get; }
            = new ObservableCollection<TransactionSummary>();

        public bool IsEmpty => _isLoaded && Transactions.Count == 0;

        public bool IsBusy
        {
            get => _isBusy;
            private set { _isBusy = value; OnPropertyChanged(); }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        /// <summary>Lazy: history is read on first visibility, and startup
        /// crash recovery runs once here instead of blocking app start.</summary>
        public async Task EnsureLoadedAsync()
        {
            if (_isLoaded || _isBusy)
                return;
            await RefreshAsync(recoverFirst: true).ConfigureAwait(false);
        }

        public async Task RefreshAsync(bool recoverFirst = false)
        {
            if (_isBusy)
                return;
            IsBusy = true;
            try
            {
                if (recoverFirst)
                {
                    // Orphan batch results first (helper finished, app
                    // died before reading), then crash recovery for the
                    // rest. Best effort: history must still load.
                    try
                    {
                        await BatchLauncher.RecoverOrphanResultsAsync(_engine)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is System.IO.IOException
                        or UnauthorizedAccessException
                        or InvalidOperationException)
                    {
                    }
                    await _engine.RecoverInterruptedAsync().ConfigureAwait(false);
                }
                var items = await _engine.ListAsync().ConfigureAwait(false);
                Transactions.Clear();
                foreach (var item in items)
                    Transactions.Add(item);
                _isLoaded = true;
                OnPropertyChanged(nameof(IsEmpty));
            }
            finally
            {
                IsBusy = false;
            }
        }

        public async Task<RollbackResult> RollbackAsync(TransactionSummary summary)
        {
            IsBusy = true;
            try
            {
                var result = await _engine.RollbackAsync(summary.TransactionId)
                    .ConfigureAwait(false);
                IsBusy = false;
                await RefreshAsync().ConfigureAwait(false);
                return result;
            }
            finally
            {
                IsBusy = false;
            }
        }

        private void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
