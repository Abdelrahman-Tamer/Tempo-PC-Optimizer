using System;
using System.Windows;
using System.Windows.Controls;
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
            CleanerList.ItemsSource = _viewModel.Rows;
            IsVisibleChanged += (_, _) =>
            {
                if (!IsVisible)
                    _viewModel.CancelScan();
            };
        }

        private async void BtnScanCleaner_Click(object sender,
            RoutedEventArgs e)
        {
            await _viewModel.ScanAsync();
            TxtCleanerStatus.Text = _viewModel.StatusText;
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
            await _viewModel.ApplyAsync();
            TxtCleanerStatus.Text = _viewModel.StatusText;
        }
    }
}
