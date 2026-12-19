using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Tempo.Services;
using Tempo.ViewModels;

namespace Tempo.Views
{
    public partial class SmartCleanerView : UserControl
    {
        private readonly SmartCleanerViewModel _viewModel
            = new SmartCleanerViewModel();

        public SmartCleanerView()
        {
            InitializeComponent();
            SystemList.ItemsSource = _viewModel.Rows
                .Where(r => r.GroupKey == "System").ToList();
            BrowsersList.ItemsSource = _viewModel.Rows
                .Where(r => r.GroupKey == "Browsers").ToList();
            UserList.ItemsSource = _viewModel.Rows
                .Where(r => r.GroupKey == "User").ToList();
            _viewModel.PropertyChanged += OnViewModelChanged;
            UpdateSelectedCount();
            IsVisibleChanged += (_, _) =>
            {
                if (!IsVisible)
                    _viewModel.CancelScan();
                else
                    LoadDriveBar();
            };
            LoadDriveBar();
        }

        private void OnViewModelChanged(object? sender,
            PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(
                    SmartCleanerViewModel.SelectedCount))
                UpdateSelectedCount();
        }

        private void UpdateSelectedCount()
            => TxtSelectedCount.Text = string.Format(
                LocalizationManager.GetString(
                    "CleanerSelectedFormat", "{0} selected"),
                _viewModel.SelectedCount);

        private void LoadDriveBar()
        {
            try
            {
                var drive = new DriveInfo("C");
                if (!drive.IsReady || drive.TotalSize <= 0) return;
                double freeGb = drive.AvailableFreeSpace / 1073741824.0;
                double totalGb = drive.TotalSize / 1073741824.0;
                TxtDriveFree.Text = string.Format(
                    LocalizationManager.GetString(
                        "CleanerDriveFreeFormat",
                        "{0:F1} GB free of {1:F1} GB"),
                    freeGb, totalGb);
                ProgDriveUsed.Value = Math.Clamp(
                    100.0 * (1.0 - (double)drive.AvailableFreeSpace
                        / drive.TotalSize), 0, 100);
            }
            catch (Exception ex) when (ex is IOException
                or UnauthorizedAccessException or ArgumentException)
            {
                TxtDriveFree.Text = string.Empty;
            }
        }

        private async void BtnScanCleaner_Click(object sender,
            RoutedEventArgs e)
        {
            BtnScanCleaner.IsEnabled = false;
            try
            {
                await _viewModel.ScanAsync();
                TxtCleanerStatus.Text = _viewModel.StatusText;
            }
            finally { BtnScanCleaner.IsEnabled = true; }
        }

        private async void BtnApplyCleaner_Click(object sender,
            RoutedEventArgs e)
        {
            if (!_viewModel.HasPreview)
            {
                TxtCleanerStatus.Text = LocalizationManager.GetString(
                    "CleanerScanFirst",
                    "Scan first: nothing is deleted without a preview.");
                return;
            }
            var confirm = MessageBox.Show(
                _viewModel.BuildConfirmationText(),
                LocalizationManager.GetString("CleanerTitle",
                    "Smart Cleaner"),
                MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (confirm != MessageBoxResult.Yes)
                return;
            BtnApplyCleaner.IsEnabled = false;
            BtnApplyCleaner.Content = LocalizationManager.GetString(
                "CleanerWorking", "Working…");
            try
            {
                var result = await _viewModel.ApplyAsync();
                TxtCleanerStatus.Text = _viewModel.StatusText;
                if (result != null)
                {
                    // Inline success in the button itself, no toast.
                    BtnApplyCleaner.Content =
                        LocalizationManager.GetString(
                            "CleanerCleanedInline", "✓ Space reclaimed");
                    if (TryFindResource("Success") is Brush success)
                        BtnApplyCleaner.Background = success;
                    LoadDriveBar();
                    await Task.Delay(4200);
                }
            }
            finally
            {
                BtnApplyCleaner.ClearValue(BackgroundProperty);
                BtnApplyCleaner.SetResourceReference(
                    ContentProperty, "CleanerApply");
                BtnApplyCleaner.IsEnabled = true;
            }
        }
    }
}
