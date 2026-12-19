using System.Windows;
using System.Windows.Controls;
using Tempo.Services;
using Tempo.ViewModels;

namespace Tempo.Views
{
    public partial class SmartCareView : UserControl
    {
        private readonly SmartCareViewModel _viewModel
            = new SmartCareViewModel();
        private bool _loaded;

        public SmartCareView()
        {
            InitializeComponent();
            SmartCareList.ItemsSource = _viewModel.Rows;
            SleepList.ItemsSource = _viewModel.SleepRows;
            IsVisibleChanged += async (_, _) =>
            {
                if (IsVisible && !_loaded)
                {
                    _loaded = true;
                    await _viewModel.RefreshAsync();
                    SyncText();
                }
            };
        }

        private async System.Threading.Tasks.Task EnsureLoadedAsync()
        {
            if (!_loaded)
            {
                _loaded = true;
                await _viewModel.RefreshAsync();
            }
        }

        private void SyncText()
        {
            TxtSmartCareStatus.Text = _viewModel.StatusText;
            TxtSmartCarePreview.Text = _viewModel.PreviewText;
            TxtBootSummary.Text = _viewModel.BootText;
            TxtMaintenance.Text = _viewModel.MaintenanceText;
            TxtSpaceSummary.Text = _viewModel.SpaceSummary;
            TxtStartupSummary.Text = _viewModel.StartupSummary;
            TxtPrivacySummary.Text = _viewModel.PrivacySummary;
            BtnExecute.IsEnabled = _viewModel.HasPreview;
            BtnScan.IsEnabled = !_viewModel.HasPreview;
        }

        private async void BtnPreviewSmartCare_Click(object sender,
            RoutedEventArgs e)
        {
            await EnsureLoadedAsync();
            await _viewModel.BuildPreviewAsync();
            SyncText();
        }

        private async void BtnApplySmartCare_Click(object sender,
            RoutedEventArgs e)
        {
            if (!_viewModel.HasPreview)
            {
                TxtSmartCareStatus.Text = LocalizationManager
                    .GetString("SmartCarePreviewFirst",
                        "Preview first: nothing changes without an "
                        + "exact diff.");
                return;
            }
            var confirm = MessageBox.Show(_viewModel.PreviewText,
                LocalizationManager.GetString("SmartCareTitle",
                    "Smart Care"),
                MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (confirm != MessageBoxResult.Yes) return;
            await _viewModel.ApplyAsync();
            SyncText();
            await _viewModel.RefreshAsync();
            SyncText();
        }

        private void BtnToggleSleep_Click(object sender,
            RoutedEventArgs e)
        {
            if (sender is Button button
                && button.DataContext is SleepRow row)
            {
                _viewModel.ToggleSleep(row);
                SyncText();
            }
        }

        private void BtnMaintenanceOn_Click(object sender,
            RoutedEventArgs e)
        {
            _viewModel.SetMaintenance(true);
            SyncText();
        }

        private void BtnMaintenanceOff_Click(object sender,
            RoutedEventArgs e)
        {
            _viewModel.SetMaintenance(false);
            SyncText();
        }
    }
}
