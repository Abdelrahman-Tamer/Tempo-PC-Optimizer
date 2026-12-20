using System;
using System.Windows;
using System.Windows.Controls;
using Tempo.Services;
using Tempo.Services.Optimization.Transactions;
using Tempo.ViewModels;

namespace Tempo.Views
{
    public partial class RestoreHistoryView : UserControl
    {
        private readonly RestoreHistoryViewModel _viewModel = new RestoreHistoryViewModel();

        public RestoreHistoryView()
        {
            InitializeComponent();
            HistoryList.ItemsSource = _viewModel.Transactions;
            IsVisibleChanged += async (_, _) =>
            {
                if (IsVisible)
                {
                    try
                    {
                        await _viewModel.EnsureLoadedAsync();
                        UpdateEmptyState();
                    }
                    catch (Exception)
                    {
                        HistoryEmptyBanner.Visibility = Visibility.Visible;
                    }
                }
            };
        }

        private void UpdateEmptyState()
            => HistoryEmptyBanner.Visibility = _viewModel.IsEmpty
                ? Visibility.Visible
                : Visibility.Collapsed;

        private async void BtnRefreshHistory_Click(object sender, RoutedEventArgs e)
        {
            await _viewModel.RefreshAsync();
            UpdateEmptyState();
        }

        private async void BtnRollback_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { DataContext: TransactionSummary summary })
                return;
            string message = LocalizationManager.GetString(
                "RestoreHistoryConfirm", "Restore the original state for this change?");
            var answer = MessageBox.Show(message,
                LocalizationManager.GetString("RestoreHistoryTitle", "Restore History"),
                MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes)
                return;
            await _viewModel.RollbackAsync(summary);
            UpdateEmptyState();
        }
    }
}
