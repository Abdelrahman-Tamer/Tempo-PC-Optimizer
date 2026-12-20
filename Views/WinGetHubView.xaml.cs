using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Tempo.Services;
using Tempo.ViewModels;

namespace Tempo.Views
{
    public partial class WinGetHubView : UserControl
    {
        private readonly WinGetHubViewModel _viewModel
            = new WinGetHubViewModel();

        public WinGetHubView()
        {
            InitializeComponent();
            CatalogList.ItemsSource = _viewModel.CatalogRows;
            UpgradeList.ItemsSource = _viewModel.UpgradeRows;
            InstalledList.ItemsSource = _viewModel.InstalledRows;
            _viewModel.PropertyChanged += OnViewModelChanged;
            SyncText();
            Segment_Click(SegInstalled, new RoutedEventArgs());
        }

        private void OnViewModelChanged(object? sender,
            PropertyChangedEventArgs e)
            => Dispatcher.BeginInvoke(new Action(SyncText));

        private void SyncText()
        {
            TxtWinGetStatus.Text = _viewModel.StatusText;
            TxtWinGetPreview.Text = _viewModel.PreviewText;
            TxtWinGetLog.Text = _viewModel.LogText;
            TxtWinGetLog.ScrollToEnd();
        }

        private void Segment_Click(object sender, RoutedEventArgs e)
        {
            bool catalog = sender == SegCatalog;
            SegCatalog.IsChecked = catalog;
            SegInstalled.IsChecked = !catalog;
            TxtCatalogTitle.Visibility = catalog ? Visibility.Visible : Visibility.Collapsed;
            CatalogList.Visibility = catalog ? Visibility.Visible : Visibility.Collapsed;
            TxtUpgradesTitle.Visibility = catalog ? Visibility.Collapsed : Visibility.Visible;
            UpgradeList.Visibility = catalog ? Visibility.Collapsed : Visibility.Visible;
            TxtInstalledTitle.Visibility = catalog ? Visibility.Collapsed : Visibility.Visible;
            InstalledList.Visibility = catalog ? Visibility.Collapsed : Visibility.Visible;
        }

        private void Option_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.Consent = ChkConsent.IsChecked == true;
            _viewModel.Interactive
                = ChkInteractive.IsChecked == true;
            SyncText();
        }

        private async void BtnRefresh_Click(object sender,
            RoutedEventArgs e)
        {
            await _viewModel.RefreshAsync();
            SyncText();
        }

        private void BtnPreview_Click(object sender,
            RoutedEventArgs e)
        {
            _viewModel.BuildPreview();
            SyncText();
        }

        private async void BtnApply_Click(object sender,
            RoutedEventArgs e)
        {
            if (!_viewModel.HasPreview)
            {
                _viewModel.BuildPreview();
                SyncText();
                if (!_viewModel.HasPreview) return;
            }
            string message = _viewModel.PreviewText;
            if (_viewModel.HasUninstallSelected)
            {
                message += "\n\n" + LocalizationManager.GetString(
                    "WinGetUninstallWarn",
                    "Uninstall is irreversible and may remove "
                    + "app data. Continue?");
            }
            var confirm = MessageBox.Show(message,
                LocalizationManager.GetString("WinGetTitle",
                    "WinGet App Hub"),
                MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (confirm != MessageBoxResult.Yes) return;
            await _viewModel.ApplyAsync();
            SyncText();
        }

        private void BtnCancel_Click(object sender,
            RoutedEventArgs e)
        {
            _viewModel.Cancel();
            SyncText();
        }
    }
}
