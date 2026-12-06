using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HyperDownloadManager.Dialogs;
using HyperDownloadManager.Dialogs.MessageBoxDialog;
using HyperDownloadManager.ViewModels.DataUnit;
using HyperDownloadManager.ViewModels.Download;
using HyperDownloadManager.ViewModels.Settings;
using OxyPlot;
using OxyPlot.Axes;
using OxyPlot.Series;
using OxyPlot.Wpf;

namespace HyperDownloadManager.Views.Pages.Download
{
    /// <summary>
    /// Interaction logic for DownloadDetailView.xaml
    /// </summary>
    public partial class DownloadDetailView : Page
    {
        public int Id { get; private set; }
        public bool IsSeparateWindowOpen;

        private DownloadViewModel model = new DownloadViewModel();
        private TimeSpan sTime;
        private double maxObservedSpeed = 1.0;
        private PlotModel Plot = new PlotModel();

        public DownloadDetailView(DownloadViewModel viewModel)
        {
            InitializeComponent();
            this.model = viewModel;
            this.Id = viewModel.Id;
            this.DataContext = model;

            Plot = CreatePlotModel();
            speedChart.DataContext = Plot;
            speedChart.ActualController.UnbindMouseDown(OxyMouseButton.Left);

            if (GlobalSupervisor.GeneralSettingsViewModel.UseChart)
                speedChart.Visibility = Visibility.Visible;
            else
                speedChart.Visibility = Visibility.Collapsed;

            ThemeSettingsViewModel.OnThemeChanged += OnThemeChanged;
            this.Loaded += (_, _) => ApplyChartTheme();
        }

        private void OnThemeChanged(object? sender, EventArgs e)
        {
            Dispatcher.Invoke(ApplyChartTheme);
        }

        private static Color GetThemeColor(string key, Color fallback)
        {
            if (Application.Current?.TryFindResource(key) is SolidColorBrush brush)
                return brush.Color;
            if (Application.Current?.TryFindResource(key) is Color color)
                return color;
            return fallback;
        }

        private void ApplyChartTheme()
        {
            if (Plot == null) return;

            OxyColor textColor = GetThemeColor("MutedForegroundBrush", Color.FromRgb(148, 163, 184)).ToOxyColor();
            Color borderBase = GetThemeColor("BorderBrush", Color.FromRgb(45, 53, 72));
            OxyColor gridColor = OxyColor.FromAColor(90, borderBase.ToOxyColor());
            OxyColor accentColor = GetThemeColor("PrimaryBrush", Color.FromRgb(59, 130, 246)).ToOxyColor();

            Plot.TextColor = textColor;
            Plot.PlotAreaBorderColor = OxyColors.Transparent;

            foreach (var axis in Plot.Axes)
            {
                axis.TextColor = textColor;
                axis.TitleColor = textColor;
                axis.TicklineColor = gridColor;
                axis.MajorGridlineColor = gridColor;
            }

            if (Plot.Series.Count > 0 && Plot.Series[0] is AreaSeries area)
            {
                area.Color = accentColor;
                area.Fill = OxyColor.FromAColor(48, accentColor);
            }

            Plot.InvalidatePlot(false);
        }

        private PlotModel CreatePlotModel()
        {
            OxyColor textColor = GetThemeColor("MutedForegroundBrush", Color.FromRgb(148, 163, 184)).ToOxyColor();
            Color borderBase = GetThemeColor("BorderBrush", Color.FromRgb(45, 53, 72));
            OxyColor gridColor = OxyColor.FromAColor(90, borderBase.ToOxyColor());
            OxyColor accentColor = GetThemeColor("PrimaryBrush", Color.FromRgb(59, 130, 246)).ToOxyColor();

            PlotModel plotModel = new PlotModel
            {
                Background = OxyColors.Transparent,
                PlotAreaBackground = OxyColors.Transparent,
                PlotAreaBorderColor = OxyColors.Transparent,
                PlotAreaBorderThickness = new OxyThickness(0),
                TextColor = textColor,
                DefaultFont = "Segoe UI",
                DefaultFontSize = 11,
                Padding = new OxyThickness(4, 8, 8, 4),
                PlotMargins = new OxyThickness(42, 8, 10, 24)
            };

            TimeSpanAxis xAxis = new TimeSpanAxis
            {
                Position = AxisPosition.Bottom,
                AxislineStyle = LineStyle.None,
                TickStyle = TickStyle.None,
                TicklineColor = gridColor,
                MajorGridlineStyle = LineStyle.None,
                MinorGridlineStyle = LineStyle.None,
                TextColor = textColor,
                IsZoomEnabled = false,
                IsPanEnabled = false,
                Key = "XA"
            };

            LinearAxis yAxis = new LinearAxis
            {
                Position = AxisPosition.Left,
                AxislineStyle = LineStyle.None,
                TickStyle = TickStyle.None,
                TicklineColor = gridColor,
                MajorGridlineStyle = LineStyle.Dash,
                MinorGridlineStyle = LineStyle.None,
                MajorGridlineColor = gridColor,
                TextColor = textColor,
                Angle = 0,
                Minimum = 0,
                Maximum = double.NaN,
                StringFormat = "0.##",
                Unit = "Mb/s",
                IsZoomEnabled = false,
                IsPanEnabled = false,
                Key = "YA"
            };

            plotModel.Axes.Add(xAxis);
            plotModel.Axes.Add(yAxis);

            plotModel.Series.Add(new AreaSeries
            {
                Color = accentColor,
                Fill = OxyColor.FromAColor(48, accentColor),
                StrokeThickness = 2.2,
                InterpolationAlgorithm = InterpolationAlgorithms.CanonicalSpline,
                MarkerType = MarkerType.None,
                BrokenLineColor = OxyColors.Transparent,
                XAxisKey = xAxis.Key,
                YAxisKey = yAxis.Key,
                TrackerFormatString = "{4:0.00} Mb/s"
            });

            return plotModel;
        }

        private void BackToMain_Click(object sender, RoutedEventArgs e)
        {
            if (GlobalSupervisor.MainWindow != null)
                GlobalSupervisor.MainWindow.mainFrame.Content = GlobalSupervisor.DownloadPage;
        }

        public void ChartUpdate()
        {
            if (GlobalSupervisor.GeneralSettingsViewModel.UseChart)
            {
                speedChart.Dispatcher.Invoke(() =>
                {
                    sTime = TimeSpan.FromSeconds(sTime.TotalSeconds + 1);
                    if (Plot.Series.Count != 0 && Plot.Series[0] is AreaSeries speedPoints)
                    {
                        float speed = UnitConverter.ToMb(this.model.CurrentSpeed.OriginData);
                        if (speed > maxObservedSpeed)
                            maxObservedSpeed = speed;

                        speedPoints.Points.Add(new DataPoint(sTime.TotalSeconds, speed));
                        Plot.DefaultYAxis.Zoom(0, Math.Max(1.0, maxObservedSpeed * 1.25));
                        Plot.InvalidatePlot(true);
                    }
                });
            }
        }

        private void NewWindow_Click(object sender, RoutedEventArgs e)
        {
            DownloadWindow downloadWindow = new DownloadWindow(this.model);
            downloadWindow.MainFrame.Content = this;
            NewWindow.Visibility = Visibility.Collapsed;
            BackToMain.Visibility = Visibility.Collapsed;
            this.model.IsSeparateWindowOpen = true;
            if (GlobalSupervisor.MainWindow != null)
                GlobalSupervisor.MainWindow.mainFrame.Content = GlobalSupervisor.DownloadPage;
            this.model.DownloadWindow = downloadWindow;
            downloadWindow.Show();
        }

        private async void DownloadSettings_Click(object sender, RoutedEventArgs e)
        {
            if (this.model.DownloadSettingsPage != null)
            {
                if (this.model.IsSeparateWindowOpen)
                {
                    await DialogManager.ShowMessageBox("Cannot show settings while main app is not present", MessageLevel.Info, ButtonOrder.OK, true);
                }
                else
                {
                    this.model.DownloadSettingsPage = new DownloadSettingsView(this.model);
                    DialogManager.ShowDialog("Download Settings", this.model.DownloadSettingsPage, DialogMode.InApp);
                }
            }
        }

        private void ResumeDownload_Click(object sender, RoutedEventArgs e)
        {
            if (!this.model.IsWorking)
                DownloadManager.SetStart(this.model);
        }

        private void PauseDownload_Click(object sender, RoutedEventArgs e)
        {
            if (this.model.CurrentState == DownloadState.Downloading || this.model.CurrentState == DownloadState.Verifying)
                DownloadManager.SetStop(this.model);
        }

        private async void DeleteDownload_Click(object sender, RoutedEventArgs e)
        {
            if (await DialogManager.ShowMessageBox("Are you sure to remove this download?", MessageLevel.Warning, ButtonOrder.YESNO) == MessageBoxStatus.YES)
            {
                DownloadManager.SetStop(this.model);
                DownloadManager.Remove(this.model);
                if (this.model.IsSeparateWindowOpen)
                {
                    this.model.DownloadWindow?.Close();
                }
                else if (GlobalSupervisor.MainWindow != null)
                {
                    GlobalSupervisor.MainWindow.mainFrame.Content = GlobalSupervisor.DownloadPage;
                }
            }
        }
    }
}
