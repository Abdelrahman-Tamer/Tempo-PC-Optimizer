using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Tempo.ViewModels;

namespace Tempo.Views
{
    public partial class BenchmarksView : UserControl
    {
        private readonly BenchmarksViewModel _viewModel
            = new BenchmarksViewModel();

        public BenchmarksView()
        {
            InitializeComponent();
            BenchList.ItemsSource = _viewModel.Rows;
            _viewModel.PropertyChanged += OnViewModelChanged;
            Loaded += (_, _) => DrawChart();
            SyncText();
        }

        private void OnViewModelChanged(object? sender,
            PropertyChangedEventArgs e)
            => Dispatcher.BeginInvoke(new Action(() =>
            {
                SyncText();
                DrawChart();
            }));

        private void SyncText()
        {
            TxtBenchStatus.Text = _viewModel.StatusText;
            TxtBenchCompare.Text = _viewModel.CompareText;
        }

        // Native polyline, gaps for missing values; the
        // table below always carries exact numbers.
        private void DrawChart()
        {
            BenchChart.Children.Clear();
            double w = BenchChart.ActualWidth;
            double h = BenchChart.ActualHeight;
            if (w < 40 || h < 20) return;
            string[] kinds = { "Idle", "Boot", "Disk",
                "Launch" };
            var points = kinds
                .Select(k => _viewModel.ChartPoints(k))
                .FirstOrDefault(p => p.Count(v => v.HasValue)
                    >= 2);
            if (points == null) return;
            double min = points.Where(v => v.HasValue)
                .Min(v => v!.Value);
            double max = points.Where(v => v.HasValue)
                .Max(v => v!.Value);
            if (max <= min) max = min + 1;
            Point? prev = null;
            for (int i = 0; i < points.Count; i++)
            {
                if (!points[i].HasValue)
                { prev = null; continue; }
                double x = points.Count == 1 ? w / 2
                    : i * w / (points.Count - 1);
                double y = h - 4 - (points[i]!.Value - min)
                    / (max - min) * (h - 8);
                var pt = new Point(x, y);
                if (prev.HasValue)
                {
                    BenchChart.Children.Add(new Line
                    {
                        X1 = prev.Value.X, Y1 = prev.Value.Y,
                        X2 = pt.X, Y2 = pt.Y,
                        Stroke = Brushes.DeepSkyBlue,
                        StrokeThickness = 2
                    });
                }
                prev = pt;
            }
        }

        private string Label()
            => string.IsNullOrWhiteSpace(TxtBenchLabel.Text)
                ? "Custom" : TxtBenchLabel.Text.Trim();

        private async void BtnBoot_Click(
            object sender, RoutedEventArgs e)
            => await _viewModel.CaptureBootAsync(Label());

        private async void BtnIdle_Click(
            object sender, RoutedEventArgs e)
            => await _viewModel.CaptureIdleAsync(Label());

        private async void BtnDisk_Click(
            object sender, RoutedEventArgs e)
            => await _viewModel.CaptureDiskAsync(Label());

        private async void BtnLaunch_Click(
            object sender, RoutedEventArgs e)
            => await _viewModel.CaptureLaunchAsync(
                Label(), TxtBenchExe.Text.Trim());

        private void BtnCancel_Click(
            object sender, RoutedEventArgs e)
            => _viewModel.Cancel();

        private void BtnCompare_Click(
            object sender, RoutedEventArgs e)
            => _viewModel.Compare();

        private void BtnPin_Click(
            object sender, RoutedEventArgs e)
            => _viewModel.TogglePinSelected();

        private void BtnDelete_Click(
            object sender, RoutedEventArgs e)
            => _viewModel.DeleteSelected();

        private void BtnExport_Click(
            object sender, RoutedEventArgs e)
        {
            string json = _viewModel.ExportSelected();
            if (json.Length == 0) return;
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Filter = "JSON (*.json)|*.json",
                FileName = "tempo-benchmark.json"
            };
            if (dlg.ShowDialog() == true)
                File.WriteAllText(dlg.FileName, json);
        }
    }
}
