using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Tempo.Services;
using Tempo.Services.Optimization.Gaming;
using Tempo.ViewModels;

namespace Tempo.Views
{
    public partial class GamingView : UserControl
    {
        private readonly GamingViewModel _viewModel
            = new GamingViewModel();
        private readonly ForegroundWatcher _watcher
            = new ForegroundWatcher();
        private readonly DispatcherTimer _autoTimer;

        public GamingView()
        {
            InitializeComponent();
            RuleList.ItemsSource = _viewModel.Rows;
            TxtGameSettings.Text = _viewModel.SettingsText;
            SyncText();
            _watcher.ForegroundChanged += () =>
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _viewModel.AutoTick();
                    SyncText();
                }));
            // Debounce/game-exit checks while auto-detect is on.
            _autoTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            _autoTimer.Tick += (_, _) =>
            {
                _viewModel.AutoTick();
                SyncText();
            };
            Unloaded += (_, _) =>
            {
                _watcher.Stop();
                _autoTimer.Stop();
            };
        }

        private void SyncText()
        {
            TxtGamingStatus.Text = _viewModel.StatusText;
            TxtGamingPreview.Text = _viewModel.PreviewText;
        }

        private void Option_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.PowerPlanOption = ChkPower.IsChecked == true;
            _viewModel.TrimOption = ChkTrim.IsChecked == true;
            _viewModel.AutoDetectOption = ChkAuto.IsChecked == true;
            if (_viewModel.AutoDetectOption)
            {
                _watcher.Start();
                _autoTimer.Start();
            }
            else
            {
                _watcher.Stop();
                _autoTimer.Stop();
            }
            SyncText();
        }

        private void BtnAddGame_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.AddRule(TxtRulePath.Text, isGame: true,
                aboveNormal: false);
            SyncText();
        }

        private void BtnAddGameAbove_Click(object sender,
            RoutedEventArgs e)
        {
            var confirm = MessageBox.Show(
                LocalizationManager.GetString("GamingAboveWarn",
                    "AboveNormal can starve audio/input on some "
                    + "systems. It applies only to this exact game "
                    + "and restores on stop. Continue?"),
                LocalizationManager.GetString("GamingTitle",
                    "Gaming Mode"),
                MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (confirm != MessageBoxResult.Yes) return;
            _viewModel.AddRule(TxtRulePath.Text, isGame: true,
                aboveNormal: true);
            SyncText();
        }

        private void BtnAddQuiet_Click(object sender,
            RoutedEventArgs e)
        {
            _viewModel.AddRule(TxtRulePath.Text, isGame: false,
                aboveNormal: false);
            SyncText();
        }

        private void BtnPreview_Click(object sender,
            RoutedEventArgs e)
        {
            _viewModel.BuildPreview();
            SyncText();
        }

        private void BtnStart_Click(object sender, RoutedEventArgs e)
        {
            if (!_viewModel.HasPreview)
            {
                TxtGamingStatus.Text = LocalizationManager
                    .GetString("GamingPreviewFirst",
                        "Preview first: exact diff before starting.");
                return;
            }
            var confirm = MessageBox.Show(_viewModel.PreviewText,
                LocalizationManager.GetString("GamingTitle",
                    "Gaming Mode"),
                MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (confirm != MessageBoxResult.Yes) return;
            _viewModel.Start();
            SyncText();
        }

        private void BtnStop_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.Stop();
            SyncText();
        }

        private void BtnSettings_Click(object sender,
            RoutedEventArgs e)
        {
            if (sender is Button button
                && button.Tag is string uri)
                WindowsGameSettingsReader.OpenSettings(uri);
        }
    }
}
