using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Media.Animation;
using HyperDownloadManager.ViewModels.DataUnit;
using HyperDownloadManager.ViewModels.Download;
using HyperDownloadManager.ViewModels.Download.Container;

namespace HyperDownloadManager.Views.Pages.Download
{
    /// <summary>
    /// Interaction logic for ContainerSettingsView.xaml
    /// </summary>
    public partial class ContainerSettingsView : Page
    {
        public ContainerViewModel model;
        private HashSet<DownloadViewModel> selectedDownloads = new HashSet<DownloadViewModel>();
        private bool isNotifyShowing;
        private IReadOnlyList<int> sizeStepsGb = Array.Empty<int>();
        private IReadOnlyList<long> speedStepsKb = Array.Empty<long>();

        public ContainerSettingsView(ContainerViewModel viewModel)
        {
            InitializeComponent();
            this.model = viewModel;
            this.DataContext = model;

            switch (model.StartConditionInfo.StartMode)
            {
                case ContainerStartMode.Instant:
                    StartConditionCombo.SelectedIndex = 0;
                    break;
                case ContainerStartMode.AbsoluteTime:
                    StartConditionCombo.SelectedIndex = 2;
                    this.DatePicker.Value = model.StartConditionInfo.StartIn;
                    break;
                case ContainerStartMode.RelativeTime:
                    StartConditionCombo.SelectedIndex = 1;
                    this.TimerDownload.Value = model.StartConditionInfo.StartAt;
                    break;
            }
            foreach (DownloadViewModel dvm in DownloadManager.DownloadViewModels)
            {
                if (dvm.ContainerId == this.model.Id)
                {
                    selectedDownloads.Add(dvm);
                }
            }
            downloadGrid.ItemsSource = DownloadManager.DownloadViewModels;
            downloadButtonContent.Content = $"Add Download: ({selectedDownloads.Count})";

            InitializeSlidersAndScheduler();
        }

        private void InitializeSlidersAndScheduler()
        {
            int maxCapMax = Math.Max(100, Math.Max(model.MaxCapacity, selectedDownloads.Count));
            int capValue = model.MaxCapacity > 0 ? model.MaxCapacity : ContainerManager.ContainerMaxCapacity;
            capValue = Math.Clamp(capValue, Math.Max(1, selectedDownloads.Count), maxCapMax);
            MaxDownloadSlider.Minimum = 1;
            MaxDownloadSlider.Maximum = maxCapMax;
            MaxDownloadSlider.Value = capValue;
            MaxDownloadValueText.Text = capValue.ToString();
            MaxCountRangeHint.Text = $"(1 – {maxCapMax})";

            int currentSizeGb = Math.Max(0, model.MaxOccupied);
            sizeStepsGb = SliderScaleHelper.BuildSizeStepsGb(currentSizeGb);
            MaxFileSizeSlider.Minimum = 0;
            MaxFileSizeSlider.Maximum = Math.Max(0, sizeStepsGb.Count - 1);
            int sizeIdx = SliderScaleHelper.FindStepIndex(sizeStepsGb, currentSizeGb);
            MaxFileSizeSlider.Value = sizeIdx;
            MaxFileSizeValueText.Text = SliderScaleHelper.FormatSizeLimitGb(sizeStepsGb[sizeIdx]);

            long currentSpeedKb = Math.Max(0L, model.SpeedLimit);
            speedStepsKb = SliderScaleHelper.BuildSpeedStepsKb(currentSpeedKb);
            MaxSpeedSlider.Minimum = 0;
            MaxSpeedSlider.Maximum = Math.Max(0, speedStepsKb.Count - 1);
            int speedIdx = SliderScaleHelper.FindStepIndex(speedStepsKb, currentSpeedKb);
            MaxSpeedSlider.Value = speedIdx;
            MaxSpeedValueText.Text = SliderScaleHelper.FormatSpeedLimit(speedStepsKb[speedIdx]);

            MaxConcurrentSlider.Minimum = 1;
            MaxConcurrentSlider.Maximum = SliderScaleHelper.MaxConcurrentSliderMaxIndex;
            int concurrentIdx = SliderScaleHelper.ConcurrentCountToSliderIndex(model.MaxConcurrentDownloads);
            MaxConcurrentSlider.Value = concurrentIdx;
            MaxConcurrentValueText.Text = SliderScaleHelper.FormatConcurrentDownloads(
                SliderScaleHelper.SliderIndexToConcurrentCount(concurrentIdx));

            ScheduleOrderCombo.SelectedIndex = Math.Clamp((int)model.ScheduleOrder, 0, ScheduleOrderCombo.Items.Count - 1);
        }

        private void MaxDownloadSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (MaxDownloadValueText != null)
                MaxDownloadValueText.Text = ((int)Math.Round(e.NewValue)).ToString();
        }

        private void MaxFileSizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (MaxFileSizeValueText == null || sizeStepsGb.Count == 0)
                return;
            int idx = Math.Clamp((int)Math.Round(e.NewValue), 0, sizeStepsGb.Count - 1);
            MaxFileSizeValueText.Text = SliderScaleHelper.FormatSizeLimitGb(sizeStepsGb[idx]);
        }

        private void MaxSpeedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (MaxSpeedValueText == null || speedStepsKb.Count == 0)
                return;
            int idx = Math.Clamp((int)Math.Round(e.NewValue), 0, speedStepsKb.Count - 1);
            MaxSpeedValueText.Text = SliderScaleHelper.FormatSpeedLimit(speedStepsKb[idx]);
        }

        private void MaxConcurrentSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (MaxConcurrentValueText == null)
                return;
            int idx = (int)Math.Round(e.NewValue);
            MaxConcurrentValueText.Text = SliderScaleHelper.FormatConcurrentDownloads(
                SliderScaleHelper.SliderIndexToConcurrentCount(idx));
        }

        private void selectFolder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            FolderBrowserDialog fileBrowse = new FolderBrowserDialog();
            fileBrowse.Description = $"\"{model.Name}\" path";
            fileBrowse.ShowNewFolderButton = true;
            if (fileBrowse.ShowDialog() == DialogResult.OK)
            {
                path.Text = fileBrowse.SelectedPath;
            }
        }
        #region AlertEvent
        private async void ShowNotifyMessage(string message, bool warn = false, int duration = 1000)
        {
            if (!isNotifyShowing && alertbox != null)
            {
                isNotifyShowing = true;
                if (warn)
                    infoicon.Visibility = Visibility.Collapsed;
                this.alertText.Text = message;
                alertbox.Visibility = Visibility.Visible;
                this.alertbox.Focus();
                alertbox.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.9, TimeSpan.FromMilliseconds(200)));
                await Task.Delay(duration);
                alertbox.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(200)));
                alertbox.Visibility = Visibility.Collapsed;
                infoicon.Visibility = Visibility.Visible;
                isNotifyShowing = false;
            }
        }
        #endregion
        private void Save_MouseLeftButtonDown(object sender, MouseButtonEventArgs? e)
        {
            if (!ContainerViewModel.ValidateName(name.Text, model.Name))
            {
                ShowNotifyMessage("Name is not valid", true, 1500);
                return;
            }
            int maxCap = Math.Max(1, (int)Math.Round(MaxDownloadSlider.Value));
            if (maxCap < selectedDownloads.Count)
            {
                ShowNotifyMessage($"You selected more downloads ({selectedDownloads.Count}) than Max Download Count ({maxCap}).", true, 2000);
                return;
            }
            int sizeIdx = sizeStepsGb.Count > 0 ? Math.Clamp((int)Math.Round(MaxFileSizeSlider.Value), 0, sizeStepsGb.Count - 1) : 0;
            int maxSize = sizeStepsGb.Count > 0 ? sizeStepsGb[sizeIdx] : 0;
            if (maxSize > 0)
            {
                long selectedTotalBytes = selectedDownloads.Sum(d => Math.Max(0L, d.FileSize.OriginData > 0 ? d.FileSize.OriginData : d.DownloadedSize.OriginData));
                long maxSizeBytes = UnitConverter.ConvertToByte(Unit.Gb, maxSize);
                if (selectedTotalBytes > maxSizeBytes)
                {
                    ShowNotifyMessage($"Selected downloads exceed Max Total File Size ({maxSize} GB).", true, 2000);
                    return;
                }
            }
            int speedIdx = speedStepsKb.Count > 0 ? Math.Clamp((int)Math.Round(MaxSpeedSlider.Value), 0, speedStepsKb.Count - 1) : 0;
            long speedLimit = speedStepsKb.Count > 0 ? speedStepsKb[speedIdx] : 0;
            int maxConcurrent = SliderScaleHelper.SliderIndexToConcurrentCount((int)Math.Round(MaxConcurrentSlider.Value));
            ContainerScheduleOrder scheduleOrder = (ContainerScheduleOrder)Math.Clamp(ScheduleOrderCombo.SelectedIndex, 0, 5);
            if (!ContainerViewModel.ValidateDescription(Description.Text))
            {
                ShowNotifyMessage("too long Description. only 120 char allowed.", true);
                return;
            }
            if (!ContainerViewModel.ValidatePath(path.Text))
            {
                ShowNotifyMessage("Path is empty or does not exist.", true);
                return;
            }
            if (StartConditionCombo.SelectedIndex == 1)
            {
                if (TimerDownload.Value == null || TimerDownload.Value <= TimeSpan.Zero)
                {
                    ShowNotifyMessage("Timer delay must be greater than 00:00:00", true);
                    return;
                }
            }
            else if (StartConditionCombo.SelectedIndex == 2)
            {
                if (DatePicker.Value == null || DatePicker.Value <= DateTime.Now)
                {
                    ShowNotifyMessage("Scheduled date/time must be in the future", true);
                    return;
                }
            }

            model.Name = name.Text;
            model.Description = Description.Text;
            model.MaxCapacity = maxCap;
            model.MaxOccupied = maxSize;
            model.MaxConcurrentDownloads = maxConcurrent;
            model.ScheduleOrder = scheduleOrder;
            model.SpeedLimit = speedLimit;
            model.Path = path.Text;

            using (HyperDownloadManager.Repository.LitedbSync.BeginBatch())
            {
                if (model.ClearNodes())
                    model.AddRangeNodes(selectedDownloads);

                model.ApplySpeedLimitToNodes(persistToDb: true);

                if (StartConditionCombo.SelectedIndex == 1)
                {
                    model.StartConditionInfo.StartMode = ContainerStartMode.RelativeTime;
                    model.StartConditionInfo.StartAt = TimerDownload.Value ?? TimeSpan.FromMinutes(1);
                    model.ArmSchedule();
                }
                else if (StartConditionCombo.SelectedIndex == 2)
                {
                    model.StartConditionInfo.StartMode = ContainerStartMode.AbsoluteTime;
                    model.StartConditionInfo.StartIn = DatePicker.Value ?? DateTime.Now.AddMinutes(1);
                    model.ArmSchedule();
                }
                else
                {
                    model.CancelSchedule();
                }

                ContainerManager.UpdateContainer(model);
            }

            ShowNotifyMessage("Container settings updated", false, 2000);
        }

        private void Reset_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            model.ResetContainer();
            selectedDownloads.Clear();
            downloadGrid.UnselectAll();
            downloadButtonContent.Content = "Add Download: (0)";
            StartConditionCombo.SelectedIndex = 0;
            InitializeSlidersAndScheduler();
            ShowNotifyMessage("Settings successfully reset", false, 3000);
        }

        private void addDownload_Click(object sender, RoutedEventArgs e)
        {
            foreach (var item in downloadGrid.SelectedItems)
            {
                if (item is DownloadViewModel viewModel)
                    this.selectedDownloads.Add(viewModel);
            }
            downloadGrid.UnselectAll();
            downloadButtonContent.Content = $"Add Download: ({selectedDownloads.Count})";
        }
        private void deselectDownload_Click(object sender, RoutedEventArgs e)
        {
            downloadGrid.UnselectAll();
            selectedDownloads.Clear();
            downloadButtonContent.Content = $"Add Download: ({selectedDownloads.Count})";
        }

        private void CloseButton_Click(object sender, MouseButtonEventArgs e)
        {
            GlobalSupervisor.MainWindow?.CloseDialog();
        }

        private void Page_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.S)
            {
                Save_MouseLeftButtonDown(this, null);
                e.Handled = true;
            }
        }
    }
}
