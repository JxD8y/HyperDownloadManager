using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Media.Animation;
using HyperDownloadManager.Utils;
using HyperDownloadManager.ViewModels.DataUnit;
using HyperDownloadManager.ViewModels.Download;
using HyperDownloadManager.ViewModels.Download.Container;
using HyperDownloadManager.ViewModels.Settings;

namespace HyperDownloadManager.Dialogs.DownloadDialog
{
    /// <summary>
    /// Interaction logic for NewContainerDialog.xaml
    /// </summary>
    public partial class NewContainerDialog : Page
    {
        private HashSet<DownloadViewModel> selectedDownloads = new HashSet<DownloadViewModel>();
        private bool isNotifyShowing, userPathSelected = false;
        private ContainerViewModel model = new ContainerViewModel();
        private IReadOnlyList<int> sizeStepsGb = Array.Empty<int>();
        private IReadOnlyList<long> speedStepsKb = Array.Empty<long>();

        public NewContainerDialog()
        {
            InitializeComponent();
            this.name.Text = ContainerManager.DefaultContainerName;
            downloadGrid.ItemsSource = DownloadManager.DownloadViewModels;
            path.Text = SettingSupervisor.GeneralSettings.DefaultDownloadFolder ?? IOUtility.GetSystemDownloadFolder() ?? "";

            downloadButtonContent.Content = $"Add Download: (0)";
            InitializeSlidersAndScheduler();
        }

        private void InitializeSlidersAndScheduler()
        {
            int maxCapMax = Math.Max(100, DownloadManager.DownloadViewModels.Count);
            int defaultCap = Math.Clamp(Math.Max(ContainerManager.ContainerMaxCapacity, DownloadManager.DownloadViewModels.Count), 1, maxCapMax);
            MaxDownloadSlider.Minimum = 1;
            MaxDownloadSlider.Maximum = maxCapMax;
            MaxDownloadSlider.Value = defaultCap;
            MaxDownloadValueText.Text = defaultCap.ToString();
            MaxCountRangeHint.Text = $"(1 – {maxCapMax})";

            sizeStepsGb = SliderScaleHelper.BuildSizeStepsGb(0);
            MaxFileSizeSlider.Minimum = 0;
            MaxFileSizeSlider.Maximum = Math.Max(0, sizeStepsGb.Count - 1);
            MaxFileSizeSlider.Value = 0;
            MaxFileSizeValueText.Text = SliderScaleHelper.FormatSizeLimitGb(0);

            speedStepsKb = SliderScaleHelper.BuildSpeedStepsKb(0);
            MaxSpeedSlider.Minimum = 0;
            MaxSpeedSlider.Maximum = Math.Max(0, speedStepsKb.Count - 1);
            MaxSpeedSlider.Value = 0;
            MaxSpeedValueText.Text = SliderScaleHelper.FormatSpeedLimit(0);

            MaxConcurrentSlider.Minimum = 1;
            MaxConcurrentSlider.Maximum = SliderScaleHelper.MaxConcurrentSliderMaxIndex;
            int concurrentIdx = SliderScaleHelper.ConcurrentCountToSliderIndex(ContainerViewModel.DefaultMaxConcurrentDownloads);
            MaxConcurrentSlider.Value = concurrentIdx;
            MaxConcurrentValueText.Text = SliderScaleHelper.FormatConcurrentDownloads(
                SliderScaleHelper.SliderIndexToConcurrentCount(concurrentIdx));

            ScheduleOrderCombo.SelectedIndex = 0;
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
        #region ALertEvents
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
        private void deselectDownload_Click(object sender, RoutedEventArgs e)
        {
            downloadGrid.UnselectAll();
            selectedDownloads.Clear();
            downloadButtonContent.Content = $"Add Download: ({selectedDownloads.Count})";
        }
        private void selectFolder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            FolderBrowserDialog fileBrowse = new FolderBrowserDialog();
            fileBrowse.Description = $"\"{name.Text}\" path";
            fileBrowse.ShowNewFolderButton = true;
            if (fileBrowse.ShowDialog() == DialogResult.OK)
            {
                path.Text = fileBrowse.SelectedPath;
                userPathSelected = true;
            }
        }

        private void AddButton_MouseLeftButtonDown(object sender, MouseButtonEventArgs? e)
        {
            if (!ContainerViewModel.ValidateName(name.Text))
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
            int maxOccupied = sizeStepsGb.Count > 0 ? sizeStepsGb[sizeIdx] : 0;
            if (maxOccupied > 0)
            {
                long selectedTotalBytes = selectedDownloads.Sum(d => Math.Max(0L, d.FileSize.OriginData > 0 ? d.FileSize.OriginData : d.DownloadedSize.OriginData));
                long maxSizeBytes = UnitConverter.ConvertToByte(Unit.Gb, maxOccupied);
                if (selectedTotalBytes > maxSizeBytes)
                {
                    ShowNotifyMessage($"Selected downloads exceed Max Total File Size ({maxOccupied} GB).", true, 2000);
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

            using (HyperDownloadManager.Repository.LitedbSync.BeginBatch())
            {
                model = ContainerManager.CreateContainer(name.Text, maxCap, path.Text);
                model.Description = Description.Text;
                model.MaxOccupied = maxOccupied;
                model.MaxConcurrentDownloads = maxConcurrent;
                model.ScheduleOrder = scheduleOrder;
                model.SpeedLimit = speedLimit;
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
                    model.StartConditionInfo.StartMode = ContainerStartMode.Instant;
                }

                ContainerManager.UpdateContainer(model);
            }

            ShowNotifyMessage("Container created", false, 2000);
            GlobalSupervisor.DownloadPage?.SelectContainer(model);
            DialogManager.Close();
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

        private void CloseButton_Click(object sender, MouseButtonEventArgs e)
        {
            GlobalSupervisor.MainWindow?.CloseDialog();
        }

        private void Page_Loaded(object sender, RoutedEventArgs e)
        {
            Dispatcher.BeginInvoke(() =>
            {
                name.textbox.Focus();
                name.textbox.SelectAll();
            }, System.Windows.Threading.DispatcherPriority.Input);
        }

        private void Page_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Enter)
            {
                AddButton_MouseLeftButtonDown(this, null);
                e.Handled = true;
            }
        }
    }
}
