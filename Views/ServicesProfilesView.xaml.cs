using System.Windows;
using System.Windows.Controls;
using Tempo.Services;
using Tempo.Services.Optimization.Profiles;
using Tempo.ViewModels;

namespace Tempo.Views
{
    public partial class ServicesProfilesView : UserControl
    {
        private readonly ServicesProfilesViewModel _viewModel
            = new ServicesProfilesViewModel();
        private bool _loaded;

        public ServicesProfilesView()
        {
            InitializeComponent();
            ServicesList.ItemsSource = _viewModel.Rows;
            IsVisibleChanged += async (_, _) =>
            {
                if (IsVisible && !_loaded)
                {
                    _loaded = true;
                    await _viewModel.RefreshAsync();
                    TxtServicesStatus.Text = _viewModel.StatusText;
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

        private async void BtnProfileBalanced_Click(object sender,
            RoutedEventArgs e)
        {
            await EnsureLoadedAsync();
            _viewModel.SelectProfile(ProfileKind.Balanced);
            TxtServicesStatus.Text = _viewModel.StatusText;
            TxtServicesPreview.Text = string.Empty;
        }

        private async void BtnProfileGaming_Click(object sender,
            RoutedEventArgs e)
        {
            await EnsureLoadedAsync();
            _viewModel.SelectProfile(ProfileKind.Gaming);
            TxtServicesStatus.Text = _viewModel.StatusText;
            TxtServicesPreview.Text = string.Empty;
        }

        private async void BtnProfileMax_Click(object sender,
            RoutedEventArgs e)
        {
            await EnsureLoadedAsync();
            _viewModel.SelectProfile(ProfileKind.Max);
            TxtServicesStatus.Text = _viewModel.StatusText;
            TxtServicesPreview.Text = string.Empty;
        }

        private async void BtnPreviewServices_Click(object sender,
            RoutedEventArgs e)
        {
            await EnsureLoadedAsync();
            _viewModel.BuildPreview();
            TxtServicesStatus.Text = _viewModel.StatusText;
            TxtServicesPreview.Text = _viewModel.PreviewText;
        }

        private async void BtnApplyServices_Click(object sender,
            RoutedEventArgs e)
        {
            if (!_viewModel.HasPreview)
            {
                TxtServicesStatus.Text = LocalizationManager.GetString(
                    "ServicesPreviewFirst",
                    "Preview first: nothing changes without an exact "
                    + "diff.");
                return;
            }
            var confirm = MessageBox.Show(
                _viewModel.PreviewText,
                LocalizationManager.GetString("ServicesTitle",
                    "Services, Debloater & Profiles"),
                MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (confirm != MessageBoxResult.Yes)
                return;
            await _viewModel.ApplyAsync();
            TxtServicesStatus.Text = _viewModel.StatusText;
            TxtServicesPreview.Text = string.Empty;
            await _viewModel.RefreshAsync();
            TxtServicesStatus.Text = _viewModel.StatusText;
        }
    }
}
