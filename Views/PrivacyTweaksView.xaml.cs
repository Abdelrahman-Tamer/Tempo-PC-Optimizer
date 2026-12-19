using System.Windows;
using System.Windows.Controls;
using Tempo.Services;
using Tempo.ViewModels;

namespace Tempo.Views
{
    public partial class PrivacyTweaksView : UserControl
    {
        private readonly PrivacyTweaksViewModel _viewModel
            = new PrivacyTweaksViewModel();
        private bool _loaded;

        public PrivacyTweaksView()
        {
            InitializeComponent();
            PrivacyList.ItemsSource = _viewModel.Rows;
            IsVisibleChanged += async (_, _) =>
            {
                if (IsVisible && !_loaded)
                {
                    _loaded = true;
                    await _viewModel.RefreshAsync();
                }
            };
        }

        private async void BtnPreviewPrivacy_Click(object sender,
            RoutedEventArgs e)
        {
            if (!_loaded)
            {
                _loaded = true;
                await _viewModel.RefreshAsync();
            }
            _viewModel.BuildPreview();
            TxtPrivacyStatus.Text = _viewModel.StatusText;
            TxtPrivacyPreview.Text = _viewModel.PreviewText;
        }

        private async void BtnApplyPrivacy_Click(object sender,
            RoutedEventArgs e)
        {
            if (!_viewModel.HasPreview)
            {
                TxtPrivacyStatus.Text = LocalizationManager.GetString(
                    "PrivacyPreviewFirst",
                    "Preview first: nothing changes without an exact "
                    + "diff.");
                return;
            }
            var confirm = MessageBox.Show(
                _viewModel.PreviewText,
                LocalizationManager.GetString("PrivacyTitle",
                    "Privacy & Tweaks"),
                MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (confirm != MessageBoxResult.Yes)
                return;
            await _viewModel.ApplyAsync();
            TxtPrivacyStatus.Text = _viewModel.StatusText;
            TxtPrivacyPreview.Text = string.Empty;
            await _viewModel.RefreshAsync();
            TxtPrivacyStatus.Text = _viewModel.StatusText;
        }
    }
}
