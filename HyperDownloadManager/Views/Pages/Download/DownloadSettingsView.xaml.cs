using System.Windows;
using System.Windows.Controls;
using HyperDownloadManager.Dialogs;
using HyperDownloadManager.Dialogs.MessageBoxDialog;
using HyperDownloadManager.ViewModels.DataUnit;
using HyperDownloadManager.ViewModels.Download;
using HyperDownloadManager.ViewModels.Download.Conditions;
using HyperDownloadManager.ViewModels.Download.Container;
using HyperDownloadManager.ViewModels.Proxy;

namespace HyperDownloadManager.Views.Pages.Download
{
    /// <summary>
    /// Interaction logic for DownloadSettingsView.xaml
    /// </summary>
    public partial class DownloadSettingsView : Page
    {
        private readonly DownloadViewModel model;
        private bool conditionDownloadsPopulated = false;
        private IReadOnlyList<long> speedStepsKb = Array.Empty<long>();

        public DownloadSettingsView(DownloadViewModel viewModel)
        {
            InitializeComponent();

            this.model = viewModel;
            DataContext = this.model.ConfigViewModel;

            switch (this.model.ConfigViewModel?.CompleteType)
            {
                case FinishType.None:
                    CompletionOptionCombo.SelectedIndex = 0;
                    break;
                case FinishType.Shutdown:
                    CompletionOptionCombo.SelectedIndex = 1;
                    break;
            }

            if (this.model.ConfigViewModel?.MaxFileSize == 0)
                this.model.ConfigViewModel.MaxFileSize = (long)UnitConverter.ToGb(this.model.DownloadedSize.OriginData) + 1;

            InitializeConnectionsSlider();
            InitializeSpeedLimitSlider();

            switch (this.model.ConfigViewModel?.StartConditionInfo.ConditionType)
            {
                case AutoStartConditionType.Instant:
                    StartConditionCombo.SelectedIndex = 0;
                    break;
                case AutoStartConditionType.DownloadStateChange:
                    EnsureConditionDownloadsPopulated();
                    StartConditionCombo.SelectedIndex = 4;
                    break;
                case AutoStartConditionType.AllDownloadFinish:
                    StartConditionCombo.SelectedIndex = 3;
                    break;
                case AutoStartConditionType.RelativeTime:
                    StartConditionCombo.SelectedIndex = 1;
                    TimerDownload.Value = this.model.ConfigViewModel.StartConditionInfo.StartIn;
                    break;
                case AutoStartConditionType.AbsoluteTime:
                    StartConditionCombo.SelectedIndex = 2;
                    DatePicker.Value = this.model.ConfigViewModel.StartConditionInfo.StartAt;
                    break;
            }

            if (this.model.ConfigViewModel?.ProxyViewModel is ProxyViewModel)
            {
                switch (this.model.ConfigViewModel.ProxyViewModel?.ProxyType)
                {
                    case ProxyType.None:
                        ProxyTypeCombo.SelectedIndex = 0;
                        break;
                    case ProxyType.Http:
                        ProxyTypeCombo.SelectedIndex = 1;
                        break;
                    case ProxyType.Socks4:
                        ProxyTypeCombo.SelectedIndex = 2;
                        break;
                    case ProxyType.Socks5:
                        ProxyTypeCombo.SelectedIndex = 3;
                        break;
                }
            }
            else
                ProxyTypeCombo.SelectedIndex = 0;
        }

        private void StartConditionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (StartConditionCombo.SelectedIndex == 4)
            {
                EnsureConditionDownloadsPopulated();
            }
        }

        private void EnsureConditionDownloadsPopulated()
        {
            if (conditionDownloadsPopulated)
                return;
            conditionDownloadsPopulated = true;

            int targetId = this.model.ConfigViewModel?.StartConditionInfo.DownloadId ?? 0;
            var candidates = new List<DownloadViewModel>();
            DownloadViewModel? selectedCandidate = null;
            foreach (DownloadViewModel downloadViewModel in DownloadManager.DownloadViewModels)
            {
                if (downloadViewModel.Id == this.model.Id || downloadViewModel.IsCompleted)
                    continue;
                candidates.Add(downloadViewModel);
                if (downloadViewModel.Id == targetId)
                    selectedCandidate = downloadViewModel;
            }

            ConditionDownload.ItemsSource = candidates;
            if (selectedCandidate != null)
                ConditionDownload.SelectedItem = selectedCandidate;
        }

        private void InitializeConnectionsSlider()
        {
            uint minAllowed = this.model.ConfigViewModel?.GetMinimumAllowedConnections() ?? ConfigViewModel.MinConnectionsLimit;
            uint current = this.model.ConfigViewModel?.Connections ?? minAllowed;

            if (!this.model.ResumeSupport)
            {
                ConnectionsSlider.Minimum = ConfigViewModel.MinConnectionsLimit;
                ConnectionsSlider.Maximum = ConfigViewModel.MaxConnectionsLimit;
                ConnectionsSlider.Value = ConfigViewModel.MinConnectionsLimit;
                ConnectionsSlider.IsEnabled = false;
                ConnectionsValueText.Text = "1";
                ConnectionsRangeHint.Text = "(Single connection — Range unsupported)";
                return;
            }

            minAllowed = Math.Clamp(minAllowed, ConfigViewModel.MinConnectionsLimit, ConfigViewModel.MaxConnectionsLimit);
            current = Math.Clamp(current, minAllowed, ConfigViewModel.MaxConnectionsLimit);

            ConnectionsSlider.Minimum = minAllowed;
            ConnectionsSlider.Maximum = ConfigViewModel.MaxConnectionsLimit;
            ConnectionsSlider.Value = current;
            ConnectionsSlider.IsEnabled = minAllowed < ConfigViewModel.MaxConnectionsLimit;
            ConnectionsValueText.Text = current.ToString();
            ConnectionsRangeHint.Text = minAllowed >= ConfigViewModel.MaxConnectionsLimit
                ? "(Max 30 reached)"
                : $"(Min: {minAllowed} active • Max: {ConfigViewModel.MaxConnectionsLimit})";
        }

        private void ConnectionsSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (ConnectionsValueText != null)
            {
                int snapped = (int)Math.Round(e.NewValue);
                ConnectionsValueText.Text = snapped.ToString();
            }
        }

        private long? GetContainerSpeedCapKb()
        {
            var container = this.model.Container;
            if (container != null && !container.IsMain && container.SpeedLimit > 0)
                return container.SpeedLimit;
            return null;
        }

        private void InitializeSpeedLimitSlider()
        {
            long? containerCap = GetContainerSpeedCapKb();
            long currentLimit = this.model.ConfigViewModel?.SpeedLimit ?? 0;
            if (containerCap.HasValue && (currentLimit <= 0 || currentLimit > containerCap.Value))
            {
                currentLimit = containerCap.Value;
            }

            speedStepsKb = SliderScaleHelper.BuildSpeedStepsKb(currentLimit, containerCap);
            int maxIndex = Math.Max(0, speedStepsKb.Count - 1);
            int idx = SliderScaleHelper.FindStepIndex(speedStepsKb, currentLimit);

            SpeedLimitSlider.Minimum = 0;
            SpeedLimitSlider.Maximum = maxIndex;
            SpeedLimitSlider.IsEnabled = maxIndex > 0;
            SpeedLimitSlider.Value = idx;

            long selectedKb = speedStepsKb.Count > 0 ? speedStepsKb[idx] : 0;
            SpeedLimitValueText.Text = SliderScaleHelper.FormatSpeedLimit(selectedKb);
            SpeedLimitRangeHint.Text = containerCap.HasValue
                ? $"(Container cap: {SliderScaleHelper.FormatSpeedLimit(containerCap.Value)})"
                : "(Unlimited – 100 MB/s)";
        }

        private void SpeedLimitSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (SpeedLimitValueText == null || speedStepsKb.Count == 0)
                return;

            int idx = Math.Clamp((int)Math.Round(e.NewValue), 0, speedStepsKb.Count - 1);
            SpeedLimitValueText.Text = SliderScaleHelper.FormatSpeedLimit(speedStepsKb[idx]);
        }

        private long GetSelectedSpeedLimitKb()
        {
            if (speedStepsKb.Count == 0)
                return 0;

            int idx = Math.Clamp((int)Math.Round(SpeedLimitSlider.Value), 0, speedStepsKb.Count - 1);
            long value = speedStepsKb[idx];
            long? containerCap = GetContainerSpeedCapKb();
            if (containerCap.HasValue && (value <= 0 || value > containerCap.Value))
                value = containerCap.Value;
            return value;
        }

        private async void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            if (model.CurrentState == DownloadState.MergingSections)
            {
                await DialogManager.ShowMessageBox("Cannot change settings while merging sections", MessageLevel.Warning, ButtonOrder.OK, true);
                return;
            }

            if (!long.TryParse(maxFileSizeBox.Text, out long maxFileSize) || maxFileSize < 0)
            {
                await DialogManager.ShowMessageBox("Invalid max file size", MessageLevel.Error, ButtonOrder.OK, true);
                return;
            }
            if (maxFileSize > 0 && maxFileSize < UnitConverter.ToGb(model.DownloadedSize.OriginData))
            {
                await DialogManager.ShowMessageBox("Max file size cannot be smaller than current downloaded size", MessageLevel.Error, ButtonOrder.OK, true);
                return;
            }
            long speedLimit = GetSelectedSpeedLimitKb();

            uint minAllowed = this.model.ConfigViewModel?.GetMinimumAllowedConnections() ?? ConfigViewModel.MinConnectionsLimit;
            uint connections = (uint)Math.Round(ConnectionsSlider.Value);

            if (!model.ResumeSupport)
            {
                connections = ConfigViewModel.MinConnectionsLimit;
            }
            else if (connections < minAllowed || connections > ConfigViewModel.MaxConnectionsLimit)
            {
                await DialogManager.ShowMessageBox(
                    $"Connections must be between {minAllowed} and {ConfigViewModel.MaxConnectionsLimit}.",
                    MessageLevel.Error,
                    ButtonOrder.OK,
                    true);
                return;
            }

            ConfigViewModel config = new ConfigViewModel();
            config.MaxFileSize = maxFileSize;
            config.SpeedLimit = speedLimit;
            config.Connections = connections;

            switch (CompletionOptionCombo.SelectedIndex)
            {
                case 0:
                    config.CompleteType = FinishType.None;
                    break;
                case 1:
                    config.CompleteType = FinishType.Shutdown;
                    break;
            }
            config.ShowFinalDialog = shownotificationcheck.IsChecked ?? true;
            switch (StartConditionCombo.SelectedIndex)
            {
                case 0:
                    config.StartConditionInfo.ConditionType = AutoStartConditionType.Instant;
                    break;
                case 4:
                    if (ConditionDownload.SelectedItem is not DownloadViewModel selectedDl)
                    {
                        await DialogManager.ShowMessageBox("Please select a download trigger.", MessageLevel.Error, ButtonOrder.OK, true);
                        return;
                    }
                    config.StartConditionInfo.ConditionType = AutoStartConditionType.DownloadStateChange;
                    config.StartConditionInfo.DownloadId = selectedDl.Id;
                    break;
                case 3:
                    config.StartConditionInfo.ConditionType = AutoStartConditionType.AllDownloadFinish;
                    break;
                case 1:
                    config.StartConditionInfo.ConditionType = AutoStartConditionType.RelativeTime;
                    config.StartConditionInfo.StartIn = TimerDownload.Value ?? DateTime.Now.TimeOfDay;
                    break;
                case 2:
                    config.StartConditionInfo.ConditionType = AutoStartConditionType.AbsoluteTime;
                    config.StartConditionInfo.StartAt = DatePicker.Value ?? DateTime.Now;
                    break;
            }

            if (!config.ValidateStartUpSettings())
            {
                await DialogManager.ShowMessageBox("Invalid startup settings detected", MessageLevel.Error, ButtonOrder.OK, true);
                return;
            }

            config.Headers = defheadertext.Text;
            config.AuthUser = Siteuser.Text;
            config.AuthPass = SitePass.Text;

            config.ProxyViewModel = new ProxyViewModel
            {
                ProxyType = ProxyTypeCombo.SelectedIndex switch
                {
                    1 => ProxyType.Http,
                    2 => ProxyType.Socks4,
                    3 => ProxyType.Socks5,
                    _ => ProxyType.None
                },
                ProxyAddress = proxyhost.Text ?? string.Empty,
                Port = uint.TryParse(proxyport.Text, out uint proxyPort) ? proxyPort : 0u,
                User = authuser.Text ?? string.Empty,
                Pass = authpass.Text ?? string.Empty
            };

            this.model.ConfigViewModel?.UpdateSettingValue(config);
            InitializeConnectionsSlider();
            InitializeSpeedLimitSlider();

            await DialogManager.ShowMessageBox("Setting updated successfully!", MessageLevel.Info, ButtonOrder.OK, true);
        }

        private async void ResetSettingsButton_Click(object sender, RoutedEventArgs e)
        {
            if (!this.model.IsWorking)
            {
                if (await DialogManager.ShowMessageBox("Are you sure to reset all download's settings?", MessageLevel.Warning, ButtonOrder.YESNO, true) == MessageBoxStatus.YES)
                {
                    ConfigViewModel config = new ConfigViewModel();
                    long? containerCap = GetContainerSpeedCapKb();
                    if (containerCap.HasValue)
                        config.SpeedLimit = containerCap.Value;
                    if (this.model.ConfigViewModel != null)
                    {
                        config.Connections = Math.Clamp(
                            config.Connections,
                            this.model.ConfigViewModel.GetMinimumAllowedConnections(),
                            ConfigViewModel.MaxConnectionsLimit);
                    }
                    this.model.ConfigViewModel?.UpdateSettingValue(config);
                    InitializeConnectionsSlider();
                    InitializeSpeedLimitSlider();
                    await DialogManager.ShowMessageBox("Setting reset was successful.", MessageLevel.Info, ButtonOrder.OK, true);
                }
            }
            else
            {
                await DialogManager.ShowMessageBox("Cannot change settings while downloading", MessageLevel.Error, ButtonOrder.OK, true);
            }
        }

        private void CloseButton_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            GlobalSupervisor.MainWindow?.CloseDialog();
        }

        private void Page_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.Control &&
                e.Key == System.Windows.Input.Key.S)
            {
                SaveButton_Click(this, new RoutedEventArgs());
                e.Handled = true;
            }
        }
    }
}
