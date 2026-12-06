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
        DownloadViewModel model = new DownloadViewModel();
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

            DownloadManager.UpdateDownload(this.model);
            switch (this.model.ConfigViewModel?.StartConditionInfo.ConditionType)
            {
                case AutoStartConditionType.Instant:
                    StartConditionCombo.SelectedIndex = 0;
                    break;
                case AutoStartConditionType.DownloadStateChange:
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

            foreach (DownloadViewModel downloadViewModel in DownloadManager.DownloadViewModels)
            {
                if (downloadViewModel.Id == this.model.Id)
                    continue;
                if (downloadViewModel.CurrentState != DownloadState.Completed)
                {
                    ConditionDownload.Items.Add(new ComboBoxItem()
                    {
                        Content = downloadViewModel.DownloadName,
                        Tag = downloadViewModel.Id,
                        IsSelected = downloadViewModel.Id == this.model.ConfigViewModel?.StartConditionInfo.DownloadId
                    });
                }
            }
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
            if (!long.TryParse(maxSpeedBox.Text, out long speedLimit) || speedLimit < 0)
            {
                await DialogManager.ShowMessageBox("Invalid speed limit", MessageLevel.Error, ButtonOrder.OK, true);
                return;
            }
            if (!uint.TryParse(connectioncountbox.Text, out uint connections) || connections < 1)
            {
                await DialogManager.ShowMessageBox("Connections count must be at least 1", MessageLevel.Error, ButtonOrder.OK, true);
                return;
            }
            if (!model.ResumeSupport && connections > 1)
            {
                await DialogManager.ShowMessageBox("Server does not support Range requests; connections forced to 1.", MessageLevel.Warning, ButtonOrder.OK, true);
                connections = 1;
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
                    if (ConditionDownload.SelectedItem is not ComboBoxItem selectedDl)
                    {
                        await DialogManager.ShowMessageBox("Please select a download trigger.", MessageLevel.Error, ButtonOrder.OK, true);
                        return;
                    }
                    config.StartConditionInfo.ConditionType = AutoStartConditionType.DownloadStateChange;
                    config.StartConditionInfo.DownloadId = (int)selectedDl.Tag;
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

            await DialogManager.ShowMessageBox("Setting updated successfully!", MessageLevel.Info, ButtonOrder.OK, true);
        }

        private async void ResetSettingsButton_Click(object sender, RoutedEventArgs e)
        {
            if (!this.model.IsWorking)
            {
                if (await DialogManager.ShowMessageBox("Are you sure to reset all download's settings?", MessageLevel.Warning, ButtonOrder.YESNO, true) == MessageBoxStatus.YES)
                {
                    ConfigViewModel config = new ConfigViewModel();
                    this.model.ConfigViewModel?.UpdateSettingValue(config);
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
    }
}
