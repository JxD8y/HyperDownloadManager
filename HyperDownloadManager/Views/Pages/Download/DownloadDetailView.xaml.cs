using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HyperDownloadManager.Dialogs;
using HyperDownloadManager.Dialogs.MessageBoxDialog;
using HyperDownloadManager.ViewModels;
using HyperDownloadManager.ViewModels.DataUnit;
using HyperDownloadManager.ViewModels.Download;
using HyperDownloadManager.ViewModels.Settings;
using OxyPlot;
using OxyPlot.Axes;
using OxyPlot.Series;
using OxyPlot.Wpf;

namespace HyperDownloadManager.Views.Pages.Download
{
    public class SectionThreadRow : ViewModel
    {
        private string indexLabel = "";
        private string rangeText = "";
        private string sizeText = "";
        private double percent;
        private string percentText = "";
        private string statusText = "";
        private Brush statusBrush = Brushes.Gray;

        public string IndexLabel { get => indexLabel; set { indexLabel = value; OnPropertyChanged(); } }
        public string RangeText { get => rangeText; set { rangeText = value; OnPropertyChanged(); } }
        public string SizeText { get => sizeText; set { sizeText = value; OnPropertyChanged(); } }
        public double Percent { get => percent; set { percent = value; OnPropertyChanged(); } }
        public string PercentText { get => percentText; set { percentText = value; OnPropertyChanged(); } }
        public string StatusText { get => statusText; set { statusText = value; OnPropertyChanged(); } }
        public Brush StatusBrush { get => statusBrush; set { statusBrush = value; OnPropertyChanged(); } }
    }

    /// <summary>
    /// Interaction logic for DownloadDetailView.xaml
    /// </summary>
    public partial class DownloadDetailView : Page
    {
        private const int ChartWindowSeconds = 20;
        private const int MaxBufferedSamples = ChartWindowSeconds + 2;

        public int Id { get; private set; }
        public bool IsSeparateWindowOpen;

        private DownloadViewModel model = new DownloadViewModel();
        private TimeSpan sTime;
        private readonly List<(double TimeSeconds, long RawSpeed)> recentSamples = new List<(double, long)>(MaxBufferedSamples);
        private readonly ObservableCollection<SectionThreadRow> threadRows = new ObservableCollection<SectionThreadRow>();
        private PlotModel Plot = new PlotModel();
        private TimeSpanAxis? xAxis;
        private LinearAxis? yAxis;
        private bool isThreadsViewActive = false;
        private int sectionRefreshQueued = 0;

        public DownloadDetailView(DownloadViewModel viewModel)
        {
            InitializeComponent();
            this.model = viewModel;
            this.Id = viewModel.Id;
            this.DataContext = model;
            ThreadsItemsControl.ItemsSource = threadRows;

            Plot = CreatePlotModel();
            speedChart.DataContext = Plot;
            speedChart.ActualController.UnbindMouseDown(OxyMouseButton.Left);

            UpdateChartVisibility();
            RefreshSectionsUi();

            this.Loaded += DownloadDetailView_Loaded;
            this.Unloaded += DownloadDetailView_Unloaded;
        }

        private void DownloadDetailView_Loaded(object sender, RoutedEventArgs e)
        {
            ThemeSettingsViewModel.OnThemeChanged -= OnThemeChanged;
            ThemeSettingsViewModel.OnThemeChanged += OnThemeChanged;
            model.SectionsChanged -= Model_SectionsChanged;
            model.SectionsChanged += Model_SectionsChanged;
            model.PropertyChanged -= Model_PropertyChanged;
            model.PropertyChanged += Model_PropertyChanged;

            UpdateChartVisibility();
            ApplyChartTheme();
            UpdateModeToggleVisuals();
            RefreshSectionsUi();
        }

        private void DownloadDetailView_Unloaded(object sender, RoutedEventArgs e)
        {
            ThemeSettingsViewModel.OnThemeChanged -= OnThemeChanged;
            model.SectionsChanged -= Model_SectionsChanged;
            model.PropertyChanged -= Model_PropertyChanged;
        }

        private void Model_SectionsChanged(object? sender, EventArgs e)
        {
            QueueSectionsUiRefresh();
        }

        private void Model_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(DownloadViewModel.CurrentState) ||
                e.PropertyName == nameof(DownloadViewModel.IsCompleted) ||
                e.PropertyName == nameof(DownloadViewModel.FileSize))
            {
                QueueSectionsUiRefresh();
            }
        }

        private void QueueSectionsUiRefresh()
        {
            if (Interlocked.CompareExchange(ref sectionRefreshQueued, 1, 0) != 0)
                return;

            Dispatcher.BeginInvoke(() =>
            {
                Interlocked.Exchange(ref sectionRefreshQueued, 0);
                RefreshSectionsUi();
            });
        }

        private void RefreshSectionsUi()
        {
            List<DownloadSection> sections = model.GetSectionsSnapshot();
            MultiProgressBar.UpdateProgress(
                sections,
                model.FileSize.OriginData,
                model.CurrentPercent,
                model.CurrentState,
                model.IsCompleted);

            int completedCount = sections.Count(s => s.IsCompleted);
            int activeCount = sections.Count(s => s.IsActive && !s.IsCompleted);
            uint configuredThreads = Math.Max(1u, model.ConfigViewModel?.Connections ?? 1u);

            ThreadsCountBadge.Text = sections.Count > 0 ? $"({sections.Count})" : $"({configuredThreads})";

            if (model.IsCompleted)
            {
                PartsSummaryText.Text = "• All sections merged";
            }
            else if (model.CurrentState == DownloadState.MergingSections)
            {
                PartsSummaryText.Text = $"• Merging {sections.Count} sections...";
            }
            else if (model.CurrentState == DownloadState.Repartitioning)
            {
                PartsSummaryText.Text = "• Repartitioning sections...";
            }
            else if (sections.Count > 0)
            {
                PartsSummaryText.Text = model.CurrentState == DownloadState.Downloading
                    ? $"• {activeCount} active / {sections.Count} parts ({completedCount} done)"
                    : $"• {sections.Count} parts ({completedCount} done)";
            }
            else
            {
                PartsSummaryText.Text = $"• {configuredThreads} thread(s)";
            }

            if (sections.Count == 0)
            {
                threadRows.Clear();
                NoSectionsText.Visibility = Visibility.Visible;
                return;
            }

            NoSectionsText.Visibility = Visibility.Collapsed;

            while (threadRows.Count > sections.Count)
                threadRows.RemoveAt(threadRows.Count - 1);
            while (threadRows.Count < sections.Count)
                threadRows.Add(new SectionThreadRow());

            Brush primaryBrush = ResolveBrush("PrimaryBrush", Color.FromRgb(59, 130, 246));
            Brush successBrush = ResolveBrush("SuccessBrush", Color.FromRgb(16, 185, 129));
            Brush warningBrush = ResolveBrush("WarningBrush", Color.FromRgb(245, 158, 11));
            Brush infoBrush = ResolveBrush("InfoBrush", Color.FromRgb(59, 130, 246));
            Brush mutedBrush = ResolveBrush("MutedForegroundBrush", Color.FromRgb(148, 163, 184));
            Brush dangerBrush = ResolveBrush("DangerBrush", Color.FromRgb(239, 68, 68));

            for (int i = 0; i < sections.Count; i++)
            {
                DownloadSection sec = sections[i];
                SectionThreadRow row = threadRows[i];

                double pct = sec.TotalBytes > 0
                    ? Math.Clamp((sec.DownloadedBytes / (double)sec.TotalBytes) * 100.0, 0.0, 100.0)
                    : (model.IsCompleted ? 100.0 : 0.0);

                (string statusText, Brush statusBrush) = model.CurrentState == DownloadState.MergingSections
                    ? ("Merging", infoBrush)
                    : sec.IsCompleted
                        ? ("Completed", primaryBrush)
                        : sec.IsActive && model.CurrentState == DownloadState.Downloading
                            ? ("Downloading", successBrush)
                            : model.CurrentState == DownloadState.Error
                                ? ("Error", dangerBrush)
                                : model.CurrentState == DownloadState.Paused
                                    ? ("Paused", warningBrush)
                                    : ("Queued", mutedBrush);

                var startVal = new UnitValue(sec.StartOffset);
                var endVal = sec.EndOffset >= 0 ? new UnitValue(sec.EndOffset) : new UnitValue(0);
                var dlVal = new UnitValue(sec.DownloadedBytes);
                var totVal = sec.TotalBytes > 0 ? new UnitValue(sec.TotalBytes) : new UnitValue(0);

                row.IndexLabel = $"#{sec.Index + 1}";
                row.RangeText = sec.EndOffset >= 0
                    ? $"{startVal.DataValue:0.00} {startVal.DataUnit} – {endVal.DataValue:0.00} {endVal.DataUnit}"
                    : "Unknown total size";
                row.SizeText = sec.TotalBytes > 0
                    ? $"{dlVal.DataValue:0.00} {dlVal.DataUnit} / {totVal.DataValue:0.00} {totVal.DataUnit}"
                    : $"{dlVal.DataValue:0.00} {dlVal.DataUnit}";
                row.Percent = pct;
                row.PercentText = $"{pct:0.0}%";
                row.StatusText = statusText;
                row.StatusBrush = statusBrush;
            }
        }

        private static Brush ResolveBrush(string key, Color fallback)
        {
            if (Application.Current?.TryFindResource(key) is Brush brush)
                return brush;
            return new SolidColorBrush(fallback);
        }

        private void ChartModeBtn_Click(object sender, MouseButtonEventArgs e)
        {
            SetThreadsViewActive(false);
        }

        private void ThreadsModeBtn_Click(object sender, MouseButtonEventArgs e)
        {
            SetThreadsViewActive(true);
        }

        private void ThreadsTile_Click(object sender, MouseButtonEventArgs e)
        {
            SetThreadsViewActive(!isThreadsViewActive);
        }

        private void SetThreadsViewActive(bool active)
        {
            isThreadsViewActive = active;
            ChartViewContainer.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
            ThreadsViewContainer.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            CardViewTitle.Text = active ? "Threads & Partitions" : "Transfer Speed";
            UpdateModeToggleVisuals();
            if (active)
                RefreshSectionsUi();
        }

        private void UpdateModeToggleVisuals()
        {
            Brush activeBg = ResolveBrush("AccentSoftBrush", Color.FromArgb(34, 59, 130, 246));
            Brush activeFg = ResolveBrush("PrimaryBrush", Color.FromRgb(59, 130, 246));
            Brush mutedFg = ResolveBrush("MutedForegroundBrush", Color.FromRgb(148, 163, 184));

            ChartModeBtn.Background = isThreadsViewActive ? Brushes.Transparent : activeBg;
            ChartModeLabel.Foreground = isThreadsViewActive ? mutedFg : activeFg;

            ThreadsModeBtn.Background = isThreadsViewActive ? activeBg : Brushes.Transparent;
            ThreadsModeLabel.Foreground = isThreadsViewActive ? activeFg : mutedFg;
            ThreadsCountBadge.Foreground = isThreadsViewActive ? activeFg : mutedFg;
        }

        private void UpdateChartVisibility()
        {
            speedChart.Visibility = GlobalSupervisor.GeneralSettingsViewModel.UseChart
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        private void OnThemeChanged(object? sender, EventArgs e)
        {
            Dispatcher.Invoke(() =>
            {
                ApplyChartTheme();
                UpdateModeToggleVisuals();
                RefreshSectionsUi();
            });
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
            string initialUnit = GlobalSupervisor.GeneralSettingsViewModel.UseBit ? "Kb/s" : "KB/s";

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
                PlotMargins = new OxyThickness(48, 8, 10, 24)
            };

            xAxis = new TimeSpanAxis
            {
                Position = AxisPosition.Bottom,
                AxislineStyle = LineStyle.None,
                TickStyle = TickStyle.None,
                TicklineColor = gridColor,
                MajorGridlineStyle = LineStyle.None,
                MinorGridlineStyle = LineStyle.None,
                Minimum = 0,
                Maximum = ChartWindowSeconds,
                MajorStep = 5,
                TextColor = textColor,
                IsZoomEnabled = false,
                IsPanEnabled = false,
                Key = "XA"
            };

            yAxis = new LinearAxis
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
                Maximum = 100,
                MajorStep = 25,
                StringFormat = "0.##",
                Unit = initialUnit,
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
                TrackerFormatString = $"{{4:0.##}} {initialUnit}"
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
            if (!GlobalSupervisor.GeneralSettingsViewModel.UseChart)
                return;

            speedChart.Dispatcher.Invoke(() =>
            {
                sTime = TimeSpan.FromSeconds(sTime.TotalSeconds + 1);
                double currentSec = sTime.TotalSeconds;
                long rawSpeed = Math.Max(0L, this.model.CurrentSpeed.OriginData);

                recentSamples.Add((currentSec, rawSpeed));

                // Omit points older than the 20s window (+1 anchor point for smooth spline entry) to bound memory
                double pruneCutoff = currentSec - ChartWindowSeconds - 1;
                while (recentSamples.Count > 0 && recentSamples[0].TimeSeconds < pruneCutoff)
                {
                    recentSamples.RemoveAt(0);
                }
                while (recentSamples.Count > MaxBufferedSamples)
                {
                    recentSamples.RemoveAt(0);
                }

                if (Plot.Series.Count == 0 || Plot.Series[0] is not AreaSeries speedPoints || xAxis == null || yAxis == null)
                    return;

                double windowEnd = Math.Max(ChartWindowSeconds, currentSec);
                double windowStart = Math.Max(0, windowEnd - ChartWindowSeconds);

                // Calculate peak strictly within the visible 20s window so Y-axis scales up and down dynamically
                long windowPeakRaw = 0;
                for (int i = 0; i < recentSamples.Count; i++)
                {
                    if (recentSamples[i].TimeSeconds >= windowStart && recentSamples[i].RawSpeed > windowPeakRaw)
                    {
                        windowPeakRaw = recentSamples[i].RawSpeed;
                    }
                }

                bool useBit = GlobalSupervisor.GeneralSettingsViewModel.UseBit;
                (double divisor, string unitLabel) = SelectScaleUnit(windowPeakRaw, useBit);

                double peakScaled = windowPeakRaw / divisor;
                (double niceMax, double step) = ComputeDynamicYBounds(peakScaled);

                speedPoints.Points.Clear();
                for (int i = 0; i < recentSamples.Count; i++)
                {
                    var sample = recentSamples[i];
                    speedPoints.Points.Add(new DataPoint(sample.TimeSeconds, sample.RawSpeed / divisor));
                }
                speedPoints.TrackerFormatString = $"{{4:0.##}} {unitLabel}";

                xAxis.Minimum = windowStart;
                xAxis.Maximum = windowEnd;
                xAxis.MajorStep = 5;
                xAxis.Reset();

                yAxis.Minimum = 0;
                yAxis.Maximum = niceMax;
                yAxis.MajorStep = step;
                yAxis.Unit = unitLabel;
                yAxis.Reset();

                Plot.InvalidatePlot(true);
            });
        }

        private static (double Divisor, string UnitLabel) SelectScaleUnit(long peakRaw, bool useBit)
        {
            if (peakRaw >= UnitConverter.GB)
                return (UnitConverter.GB, useBit ? "Gb/s" : "GB/s");
            if (peakRaw >= UnitConverter.MB)
                return (UnitConverter.MB, useBit ? "Mb/s" : "MB/s");

            return (UnitConverter.KB, useBit ? "Kb/s" : "KB/s");
        }

        private static (double Max, double Step) ComputeDynamicYBounds(double scaledPeak)
        {
            if (scaledPeak <= 0)
                return (100, 25);

            const int targetIntervals = 4;
            double targetMax = scaledPeak * 1.15;
            double roughStep = targetMax / targetIntervals;
            double magnitude = Math.Pow(10, Math.Floor(Math.Log10(roughStep)));
            double fraction = roughStep / magnitude;

            double niceFraction = fraction switch
            {
                <= 1.0 => 1.0,
                <= 2.0 => 2.0,
                <= 2.5 => 2.5,
                <= 5.0 => 5.0,
                _ => 10.0
            };

            double step = niceFraction * magnitude;
            double max = Math.Ceiling(targetMax / step) * step;
            return (max, step);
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
