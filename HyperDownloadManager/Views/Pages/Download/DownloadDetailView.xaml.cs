using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HyperDownloadManager.Dialogs;
using HyperDownloadManager.Dialogs.MessageBoxDialog;
using HyperDownloadManager.Utils;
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
        private const int DefaultChartWindowSeconds = 5;
        private const int MaxBufferedSamples = 125;
        private const double ChartAnimationDurationMs = 1000.0;
        private const double MinChartFrameIntervalMs = 32.0;

        public int Id { get; private set; }
        public bool IsSeparateWindowOpen;

        private readonly DownloadViewModel model;
        private TimeSpan sTime;
        private readonly List<(double TimeSeconds, long RawSpeed)> recentSamples = new List<(double, long)>(MaxBufferedSamples);
        private readonly ObservableCollection<SectionThreadRow> threadRows = new ObservableCollection<SectionThreadRow>();
        private PlotModel? Plot;
        private TimeSpanAxis? xAxis;
        private LinearAxis? yAxis;
        private bool isThreadsViewActive = false;
        private int sectionRefreshQueued = 0;
        private volatile bool isCleanedUp = false;
        private volatile bool isPageLoaded = false;
        private readonly Dispatcher uiDispatcher;

        private int chartWindowSeconds = DefaultChartWindowSeconds;
        private bool suppressWindowSelectorChanged = false;

        private readonly Stopwatch chartAnimStopwatch = new Stopwatch();
        private bool isChartAnimating = false;
        private bool hasAnimatedFrame = false;
        private double animFromTime;
        private double animToTime;
        private double animFromSpeedRaw;
        private double animToSpeedRaw;
        private double animFromYMax = 100.0;
        private double animToYMax = 100.0;
        private double currentAnimTime;
        private double currentAnimSpeedRaw;
        private double currentAnimYMax = 100.0;
        private double prevSampleTimeForAnim;
        private double prevSampleSpeedForAnim;
        private double lastChartRenderMs = -MinChartFrameIntervalMs;
        private double activeDivisor = UnitConverter.KB;
        private string activeUnitLabel = "KB/s";

        public DownloadDetailView(DownloadViewModel viewModel)
        {
            InitializeComponent();
            this.uiDispatcher = this.Dispatcher;
            this.model = viewModel;
            this.Id = viewModel.Id;
            this.DataContext = model;
            ThreadsItemsControl.ItemsSource = threadRows;

            chartWindowSeconds = GetConfiguredChartWindowSeconds();
            SyncChartWindowSelector();

            Plot = CreatePlotModel();
            speedChart.DataContext = Plot;
            speedChart.ActualController.UnbindMouseDown(OxyMouseButton.Left);

            UpdateChartVisibility();

            this.Loaded += DownloadDetailView_Loaded;
            this.Unloaded += DownloadDetailView_Unloaded;
        }

        private void DownloadDetailView_Loaded(object sender, RoutedEventArgs e)
        {
            if (isCleanedUp)
                return;

            isPageLoaded = true;
            ThemeSettingsViewModel.OnThemeChanged -= OnThemeChanged;
            ThemeSettingsViewModel.OnThemeChanged += OnThemeChanged;
            SettingSupervisor.OnSettingsChanged -= OnGeneralSettingsChanged;
            SettingSupervisor.OnSettingsChanged += OnGeneralSettingsChanged;
            model.SectionsChanged -= Model_SectionsChanged;
            model.SectionsChanged += Model_SectionsChanged;
            model.PropertyChanged -= Model_PropertyChanged;
            model.PropertyChanged += Model_PropertyChanged;

            if (Plot == null)
            {
                Plot = CreatePlotModel();
                speedChart.DataContext = Plot;
            }

            if (GlobalSupervisor.GeneralSettingsViewModel.UseChart && recentSamples.Count == 0)
            {
                List<(double TimeSeconds, long RawSpeed)> history = model.GetSpeedHistorySnapshot(out double latestSec);
                if (history.Count > 0)
                {
                    recentSamples.AddRange(history);
                    sTime = TimeSpan.FromSeconds(latestSec);
                }
            }

            chartWindowSeconds = GetConfiguredChartWindowSeconds();
            SyncChartWindowSelector();
            UpdateChartVisibility();
            ApplyChartTheme();
            UpdateModeToggleVisuals();
            RefreshSectionsUi();
            SnapChartToLatest();
        }

        private void DownloadDetailView_Unloaded(object sender, RoutedEventArgs e)
        {
            isPageLoaded = false;
            StopChartAnimationLoop();
            ThemeSettingsViewModel.OnThemeChanged -= OnThemeChanged;
            SettingSupervisor.OnSettingsChanged -= OnGeneralSettingsChanged;
            model.SectionsChanged -= Model_SectionsChanged;
            model.PropertyChanged -= Model_PropertyChanged;

            if (!model.IsSeparateWindowOpen &&
                GlobalSupervisor.MainWindow != null &&
                GlobalSupervisor.MainWindow.mainFrame.Content != this)
            {
                model.ReleaseDetailPage();
            }
        }

        public void Cleanup()
        {
            if (isCleanedUp)
                return;
            isCleanedUp = true;
            isPageLoaded = false;

            StopChartAnimationLoop();
            ThemeSettingsViewModel.OnThemeChanged -= OnThemeChanged;
            SettingSupervisor.OnSettingsChanged -= OnGeneralSettingsChanged;
            model.SectionsChanged -= Model_SectionsChanged;
            model.PropertyChanged -= Model_PropertyChanged;

            threadRows.Clear();
            recentSamples.Clear();
            MultiProgressBar.Reset();
            ThreadDotsControl.Reset();

            speedChart.DataContext = null;
            speedChart.Model = null;
            if (Plot != null)
            {
                Plot.Series.Clear();
                Plot.Axes.Clear();
                Plot = null;
            }
            xAxis = null;
            yAxis = null;
            this.DataContext = null;
        }

        private void OnGeneralSettingsChanged(object? sender, EventArgs? e)
        {
            Dispatcher.BeginInvoke(() =>
            {
                int configured = GetConfiguredChartWindowSeconds();
                if (configured != chartWindowSeconds)
                {
                    chartWindowSeconds = configured;
                    SyncChartWindowSelector();
                    SnapChartToLatest();
                }
                UpdateChartVisibility();
            });
        }

        private void Model_SectionsChanged(object? sender, EventArgs e)
        {
            QueueSectionsUiRefresh();
        }

        private void Model_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(DownloadViewModel.CurrentState) ||
                e.PropertyName == nameof(DownloadViewModel.IsCompleted) ||
                e.PropertyName == nameof(DownloadViewModel.FileSize) ||
                (e.PropertyName == nameof(DownloadViewModel.CurrentPercent) && model.CurrentState == DownloadState.MergingSections))
            {
                QueueSectionsUiRefresh();
            }
        }

        private void QueueSectionsUiRefresh()
        {
            if (isCleanedUp || !isPageLoaded)
                return;

            if (Interlocked.CompareExchange(ref sectionRefreshQueued, 1, 0) != 0)
                return;

            if (uiDispatcher.HasShutdownStarted || uiDispatcher.HasShutdownFinished)
            {
                Interlocked.Exchange(ref sectionRefreshQueued, 0);
                return;
            }

            uiDispatcher.BeginInvoke(() =>
            {
                Interlocked.Exchange(ref sectionRefreshQueued, 0);
                RefreshSectionsUi();
            });
        }

        private void RefreshSectionsUi()
        {
            if (isCleanedUp || !isPageLoaded)
                return;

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

            ThreadDotsControl.UpdateThreads(
                sections,
                (int)configuredThreads,
                model.CurrentState,
                model.IsCompleted);

            ThreadsCountBadge.Text = sections.Count > 0 ? $"({sections.Count})" : $"({configuredThreads})";

            if (model.IsCompleted)
            {
                PartsSummaryText.Text = "All sections merged";
            }
            else if (model.CurrentState == DownloadState.MergingSections)
            {
                PartsSummaryText.Text = $"Merging {sections.Count} sections... ({model.CurrentPercent:0.0}%)";
            }
            else if (model.CurrentState == DownloadState.Repartitioning)
            {
                PartsSummaryText.Text = "Repartitioning sections...";
            }
            else if (sections.Count > 0)
            {
                PartsSummaryText.Text = model.CurrentState == DownloadState.Downloading
                    ? $"{activeCount} active / {sections.Count} parts ({completedCount} done)"
                    : $"{sections.Count} parts ({completedCount} done)";
            }
            else
            {
                PartsSummaryText.Text = $"{configuredThreads} thread(s)";
            }

            if (!isThreadsViewActive)
            {
                if (threadRows.Count > 0)
                    threadRows.Clear();
                return;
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
            Brush mergeBrush = ResolveBrush("MergeBrush", Color.FromRgb(168, 85, 247));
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
                    ? ("Merging", mergeBrush)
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
            ChartWindowSelector.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
            CardViewTitle.Text = active ? "Threads & Partitions" : "Transfer Speed";
            UpdateModeToggleVisuals();
            if (active)
            {
                StopChartAnimationLoop();
                RefreshSectionsUi();
            }
            else
            {
                threadRows.Clear();
                SnapChartToLatest();
            }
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
                Maximum = chartWindowSeconds,
                MajorStep = ComputeXMajorStep(chartWindowSeconds),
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
            {
                GlobalSupervisor.MainWindow.mainFrame.Content = GlobalSupervisor.DownloadPage;
                GlobalSupervisor.DownloadPage?.FocusDownloadList();
            }
            model.ReleaseDetailPage();
        }

        private static int GetConfiguredChartWindowSeconds()
        {
            int configured = GlobalSupervisor.GeneralSettingsViewModel?.ChartWindowSeconds ?? DefaultChartWindowSeconds;
            return Math.Clamp(configured <= 0 ? DefaultChartWindowSeconds : configured, 5, 120);
        }

        private void SyncChartWindowSelector()
        {
            if (ChartWindowSelector == null)
                return;

            suppressWindowSelectorChanged = true;
            try
            {
                int selectedIndex = 0;
                for (int i = 0; i < ChartWindowSelector.Items.Count; i++)
                {
                    if (ChartWindowSelector.Items[i] is ComboBoxItem item &&
                        int.TryParse(item.Tag?.ToString(), out int val) &&
                        val == chartWindowSeconds)
                    {
                        selectedIndex = i;
                        break;
                    }
                }
                ChartWindowSelector.SelectedIndex = selectedIndex;
            }
            finally
            {
                suppressWindowSelectorChanged = false;
            }
        }

        private void ChartWindowSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (suppressWindowSelectorChanged)
                return;

            if (ChartWindowSelector.SelectedItem is ComboBoxItem item &&
                int.TryParse(item.Tag?.ToString(), out int newWindowSeconds))
            {
                newWindowSeconds = Math.Clamp(newWindowSeconds, 5, 120);
                if (newWindowSeconds == chartWindowSeconds)
                    return;

                chartWindowSeconds = newWindowSeconds;
                if (SettingSupervisor.GeneralSettings != null)
                {
                    SettingSupervisor.GeneralSettings.ChartWindowSeconds = newWindowSeconds;
                    SettingSupervisor.SaveGeneralSettings();
                }

                SnapChartToLatest();
            }
        }

        public void ChartUpdate()
        {
            if (isCleanedUp || !isPageLoaded || !GlobalSupervisor.GeneralSettingsViewModel.UseChart)
                return;

            if (uiDispatcher.HasShutdownStarted || uiDispatcher.HasShutdownFinished)
                return;

            uiDispatcher.BeginInvoke(() =>
            {
                if (isCleanedUp || !isPageLoaded || Plot == null)
                    return;

                if (recentSamples.Count == 0)
                {
                    recentSamples.Add((0.0, 0L));
                    currentAnimTime = 0.0;
                    currentAnimSpeedRaw = 0.0;
                    hasAnimatedFrame = true;
                }

                sTime = TimeSpan.FromSeconds(sTime.TotalSeconds + 1);
                double currentSec = sTime.TotalSeconds;
                long rawSpeed = Math.Max(0L, this.model.CurrentSpeed.OriginData);

                recentSamples.Add((currentSec, rawSpeed));

                double pruneCutoff = currentSec - MaxBufferedSamples;
                while (recentSamples.Count > 0 && recentSamples[0].TimeSeconds < pruneCutoff)
                {
                    recentSamples.RemoveAt(0);
                }
                while (recentSamples.Count > MaxBufferedSamples)
                {
                    recentSamples.RemoveAt(0);
                }

                double windowEnd = Math.Max(chartWindowSeconds, currentSec);
                double windowStart = Math.Max(0, windowEnd - chartWindowSeconds);

                long windowPeakRaw = ComputeWindowPeak(windowStart);
                bool useBit = GlobalSupervisor.GeneralSettingsViewModel.UseBit;
                (double targetDivisor, string targetUnitLabel) = SelectScaleUnit(windowPeakRaw, useBit);
                (double targetNiceMax, _) = ComputeDynamicYBounds(windowPeakRaw / targetDivisor);

                double prevDivisor = activeDivisor > 0 ? activeDivisor : targetDivisor;
                double carriedYMax = hasAnimatedFrame
                    ? currentAnimYMax * (prevDivisor / targetDivisor)
                    : targetNiceMax;

                if (carriedYMax <= 0 || double.IsNaN(carriedYMax) || double.IsInfinity(carriedYMax))
                    carriedYMax = targetNiceMax;

                double prevSampleSec = recentSamples.Count >= 2 ? recentSamples[^2].TimeSeconds : 0.0;
                double prevSampleSpeed = recentSamples.Count >= 2 ? recentSamples[^2].RawSpeed : 0.0;

                bool canContinueSmoothly = hasAnimatedFrame && currentAnimTime < currentSec && currentAnimTime >= prevSampleSec - 1.5;
                animFromTime = canContinueSmoothly ? currentAnimTime : prevSampleSec;
                animToTime = currentSec;
                animFromSpeedRaw = canContinueSmoothly ? currentAnimSpeedRaw : prevSampleSpeed;
                animToSpeedRaw = rawSpeed;
                prevSampleTimeForAnim = prevSampleSec;
                prevSampleSpeedForAnim = prevSampleSpeed;
                animFromYMax = carriedYMax;
                animToYMax = targetNiceMax;
                activeDivisor = targetDivisor;
                activeUnitLabel = targetUnitLabel;

                if (!isPageLoaded || isThreadsViewActive)
                {
                    currentAnimTime = animToTime;
                    currentAnimSpeedRaw = animToSpeedRaw;
                    currentAnimYMax = animToYMax;
                    hasAnimatedFrame = true;
                    return;
                }

                lastChartRenderMs = -MinChartFrameIntervalMs;
                chartAnimStopwatch.Restart();
                StartChartAnimationLoop();
            });
        }

        private void SnapChartToLatest()
        {
            if (Plot == null || xAxis == null || yAxis == null)
                return;

            StopChartAnimationLoop();

            if (recentSamples.Count == 0)
            {
                xAxis.Minimum = 0;
                xAxis.Maximum = chartWindowSeconds;
                xAxis.MajorStep = ComputeXMajorStep(chartWindowSeconds);
                xAxis.Reset();
                Plot.InvalidatePlot(false);
                return;
            }

            double latestSec = recentSamples[^1].TimeSeconds;
            long latestSpeed = recentSamples[^1].RawSpeed;
            double windowEnd = Math.Max(chartWindowSeconds, latestSec);
            double windowStart = Math.Max(0, windowEnd - chartWindowSeconds);

            long windowPeakRaw = ComputeWindowPeak(windowStart);
            bool useBit = GlobalSupervisor.GeneralSettingsViewModel.UseBit;
            (double targetDivisor, string targetUnitLabel) = SelectScaleUnit(windowPeakRaw, useBit);
            (double targetNiceMax, _) = ComputeDynamicYBounds(windowPeakRaw / targetDivisor);

            activeDivisor = targetDivisor;
            activeUnitLabel = targetUnitLabel;
            animToTime = latestSec;
            animToSpeedRaw = latestSpeed;
            currentAnimTime = latestSec;
            currentAnimSpeedRaw = latestSpeed;
            currentAnimYMax = targetNiceMax;
            hasAnimatedFrame = true;

            RenderChartFrame(currentAnimTime, currentAnimSpeedRaw, currentAnimYMax, activeDivisor, activeUnitLabel);
        }

        private long ComputeWindowPeak(double windowStart)
        {
            long peak = 0;
            for (int i = 0; i < recentSamples.Count; i++)
            {
                if (recentSamples[i].TimeSeconds >= windowStart && recentSamples[i].RawSpeed > peak)
                {
                    peak = recentSamples[i].RawSpeed;
                }
            }
            return peak;
        }

        private void StartChartAnimationLoop()
        {
            if (isChartAnimating)
                return;

            isChartAnimating = true;
            CompositionTarget.Rendering -= OnChartAnimationFrame;
            CompositionTarget.Rendering += OnChartAnimationFrame;
        }

        private void StopChartAnimationLoop()
        {
            if (!isChartAnimating)
                return;

            isChartAnimating = false;
            CompositionTarget.Rendering -= OnChartAnimationFrame;
        }

        private void OnChartAnimationFrame(object? sender, EventArgs e)
        {
            if (isCleanedUp || !GlobalSupervisor.GeneralSettingsViewModel.UseChart || !isPageLoaded || !IsVisible || isThreadsViewActive)
            {
                StopChartAnimationLoop();
                return;
            }

            double elapsedMs = chartAnimStopwatch.Elapsed.TotalMilliseconds;
            double u = Math.Clamp(elapsedMs / ChartAnimationDurationMs, 0.0, 1.0);
            if (u < 1.0 && (elapsedMs - lastChartRenderMs) < MinChartFrameIntervalMs)
                return;

            lastChartRenderMs = elapsedMs;
            double ease = 1.0 - Math.Pow(1.0 - u, 3.0);

            currentAnimTime = animFromTime + (animToTime - animFromTime) * u;
            if (currentAnimTime < prevSampleTimeForAnim && prevSampleTimeForAnim > animFromTime)
            {
                double segU = Math.Clamp((currentAnimTime - animFromTime) / (prevSampleTimeForAnim - animFromTime), 0.0, 1.0);
                currentAnimSpeedRaw = animFromSpeedRaw + (prevSampleSpeedForAnim - animFromSpeedRaw) * segU;
            }
            else
            {
                double segStartTime = Math.Max(animFromTime, prevSampleTimeForAnim);
                double segStartSpeed = prevSampleTimeForAnim >= animFromTime ? prevSampleSpeedForAnim : animFromSpeedRaw;
                double span = Math.Max(0.001, animToTime - segStartTime);
                double segU = Math.Clamp((currentAnimTime - segStartTime) / span, 0.0, 1.0);
                double segEase = 1.0 - Math.Pow(1.0 - segU, 3.0);
                currentAnimSpeedRaw = segStartSpeed + (animToSpeedRaw - segStartSpeed) * segEase;
            }

            currentAnimYMax = animFromYMax + (animToYMax - animFromYMax) * ease;
            hasAnimatedFrame = true;

            RenderChartFrame(currentAnimTime, currentAnimSpeedRaw, currentAnimYMax, activeDivisor, activeUnitLabel);

            if (u >= 1.0)
            {
                StopChartAnimationLoop();
            }
        }

        private void RenderChartFrame(double headTime, double headSpeedRaw, double yMax, double divisor, string unitLabel)
        {
            if (Plot == null || Plot.Series.Count == 0 || Plot.Series[0] is not AreaSeries speedPoints || xAxis == null || yAxis == null)
                return;

            double windowEnd = Math.Max(chartWindowSeconds, headTime);
            double windowStart = Math.Max(0, windowEnd - chartWindowSeconds);
            double sampleCutoff = windowStart - 2.0;

            speedPoints.Points.Clear();
            double lastCommittedTime = -1.0;
            for (int i = 0; i < recentSamples.Count; i++)
            {
                var sample = recentSamples[i];
                if (sample.TimeSeconds >= headTime - 0.02)
                    break;

                if (sample.TimeSeconds >= sampleCutoff)
                {
                    speedPoints.Points.Add(new DataPoint(sample.TimeSeconds, sample.RawSpeed / divisor));
                    lastCommittedTime = sample.TimeSeconds;
                }
            }

            if (headTime > lastCommittedTime)
            {
                speedPoints.Points.Add(new DataPoint(headTime, Math.Max(0.0, headSpeedRaw) / divisor));
            }

            speedPoints.TrackerFormatString = $"{{4:0.##}} {unitLabel}";

            xAxis.Minimum = windowStart;
            xAxis.Maximum = windowEnd;
            xAxis.MajorStep = ComputeXMajorStep(chartWindowSeconds);

            double safeYMax = Math.Max(1.0, yMax);
            yAxis.Minimum = 0;
            yAxis.Maximum = safeYMax;
            yAxis.MajorStep = ComputeNiceStepForMax(safeYMax);
            yAxis.Unit = unitLabel;

            Plot.InvalidatePlot(true);
        }

        private static double ComputeXMajorStep(int windowSeconds)
        {
            if (windowSeconds <= 6)
                return 1;
            if (windowSeconds <= 12)
                return 2;
            if (windowSeconds <= 20)
                return 3;
            if (windowSeconds <= 35)
                return 5;
            return 10;
        }

        private static double ComputeNiceStepForMax(double max)
        {
            if (max <= 0)
                return 25;

            double roughStep = max / 4.0;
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

            return niceFraction * magnitude;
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
            if (this.model.IsSeparateWindowOpen)
            {
                await DialogManager.ShowMessageBox("Cannot show settings while main app is not present", MessageLevel.Info, ButtonOrder.OK, true);
            }
            else
            {
                var settingsPage = new DownloadSettingsView(this.model);
                DialogManager.ShowDialog("Download Settings", settingsPage, DialogMode.InApp);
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

        public void HandleKeyDown(KeyEventArgs e)
        {
            if (KeyboardHelper.IsOpenDropDownOrMenu() || KeyboardHelper.IsTextInputFocused())
                return;

            ModifierKeys modifiers = Keyboard.Modifiers;

            if (e.Key == Key.Escape ||
                (modifiers == ModifierKeys.Alt && e.SystemKey == Key.Left) ||
                (modifiers == ModifierKeys.None && e.Key == Key.Back))
            {
                if (this.model.IsSeparateWindowOpen)
                    this.model.DownloadWindow?.Close();
                else
                    BackToMain_Click(this, new RoutedEventArgs());

                e.Handled = true;
                return;
            }

            if (modifiers == ModifierKeys.Control)
            {
                if (e.Key == Key.T)
                {
                    SetThreadsViewActive(!isThreadsViewActive);
                    e.Handled = true;
                    return;
                }
                if (e.Key == Key.D && !this.model.IsSeparateWindowOpen)
                {
                    NewWindow_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                    return;
                }
                if (e.Key == Key.E && !this.model.IsCompleted)
                {
                    DownloadSettings_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                    return;
                }
            }

            if (modifiers == ModifierKeys.None)
            {
                if (e.Key == Key.Space && !KeyboardHelper.IsInteractiveControlFocused() && !this.model.IsCompleted)
                {
                    if (this.model.IsWorking)
                        PauseDownload_Click(this, new RoutedEventArgs());
                    else
                        ResumeDownload_Click(this, new RoutedEventArgs());

                    e.Handled = true;
                    return;
                }

                if (e.Key == Key.Delete)
                {
                    DeleteDownload_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                }
            }
        }
    }
}
