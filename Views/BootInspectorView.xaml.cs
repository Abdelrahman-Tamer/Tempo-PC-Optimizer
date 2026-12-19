using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Tempo.Services;
using Tempo.Services.Optimization.Boot;
using Tempo.ViewModels;

namespace Tempo.Views
{
    public partial class BootInspectorView : UserControl
    {
        private readonly BootInspectorViewModel _viewModel
            = new BootInspectorViewModel();

        public BootInspectorView()
        {
            InitializeComponent();
            BootList.ItemsSource = _viewModel.Rows;
            IsVisibleChanged += async (_, _) =>
            {
                if (!IsVisible)
                {
                    _viewModel.CancelScan();
                    return;
                }
                try
                {
                    await _viewModel.EnsureLoadedAsync();
                    TxtBootStatus.Text = _viewModel.StatusText;
                }
                catch (Exception)
                {
                    TxtBootStatus.Text = LocalizationManager.GetString(
                        "BootScanPartial",
                        "Partial results: some sources could not be read.");
                }
            };
        }

        private async void BtnScanBoot_Click(object sender, RoutedEventArgs e)
        {
            await _viewModel.ScanAsync();
            TxtBootStatus.Text = _viewModel.StatusText;
        }

        private void BtnFilter_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: string tag }
                && Enum.TryParse<BootFilter>(tag, out var filter))
            {
                _viewModel.Filter = filter;
            }
        }

        private void TxtBootSearch_TextChanged(object sender,
            TextChangedEventArgs e)
            => _viewModel.Search = TxtBootSearch.Text;

        private async void BtnApplyBoot_Click(object sender, RoutedEventArgs e)
        {
            var preview = _viewModel.BuildPreview();
            if (preview.Changes.Count == 0)
                return;
            string lines = string.Join("\n", preview.Changes.Select(c =>
                (c.DesiredEnabled ? "✓ " : "✕ ") + c.Entry.Name
                + " (" + c.Entry.Source + "/" + c.Entry.Scope + ")"));
            string admin = preview.RequiresAdmin
                ? "\n" + LocalizationManager.GetString("BootPreviewAdmin",
                    "Administrator approval will be requested once.")
                : string.Empty;
            bool mixed = preview.Changes.Any(c =>
                    c.Entry.Scope == BootScope.System)
                && preview.Changes.Any(c =>
                    c.Entry.Scope == BootScope.User);
            string twoTransactions = mixed
                ? "\n" + LocalizationManager.GetString(
                    "BootPreviewTwoTransactions",
                    "System changes apply first as one recorded "
                    + "transaction, then your own changes as a "
                    + "second transaction.")
                : string.Empty;
            string caution = preview.CautionCount > 0
                ? "\n" + string.Format(LocalizationManager.GetString(
                    "BootPreviewCautionFormat",
                    "{0} caution entries included."), preview.CautionCount)
                : string.Empty;
            var answer = MessageBox.Show(
                LocalizationManager.GetString("BootPreviewTitle",
                    "Apply boot changes?") + "\n\n" + lines + admin + twoTransactions + caution,
                LocalizationManager.GetString("BootInspectorTitle",
                    "Deep Boot Inspector"),
                MessageBoxButton.YesNo,
                preview.CautionCount > 0
                    ? MessageBoxImage.Warning : MessageBoxImage.Question,
                MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes)
                return;
            await _viewModel.ApplyAsync();
            TxtBootStatus.Text = _viewModel.StatusText;
            await _viewModel.ScanAsync();
            TxtBootStatus.Text = _viewModel.StatusText;
        }
    }
}
