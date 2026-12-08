using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using HyperDownloadManager.ViewModels.Download.Container;
using HyperDownloadManager.ViewModels.Download;
using HyperDownloadManager.ViewModels.Download.DownloadCore;
using HyperDownloadManager.ViewModels.Proxy;
using System.IO;
using System.Windows.Media.Animation;
using HyperDownloadManager.ViewModels.DataUnit;
using HyperDownloadManager.ViewModels.Download.DownloadIO;
using HyperDownloadManager.Utils;
using HyperDownloadManager.ViewModels.Download.Conditions;

namespace HyperDownloadManager.Dialogs.DownloadDialog
{
    /// <summary>
    /// Interaction logic for NewDownloadDialog.xaml
    /// </summary>
    public partial class NewDownloadDialog : Page
    {
        private ConfigViewModel defaultConfig = new ConfigViewModel();
        private ContainerViewModel? downloadContainer = ContainerManager.CurrentContainer;
        private ObservableCollection<DownloadUriInfo> MultiDownloadList = new ObservableCollection<DownloadUriInfo>();
        private bool singleDownload = true, catching = false;
        private bool isNotifyShowing = false;
        private bool linkMultimode = false;
        private string destinationFolder = "";
        private DownloadUriInfo? remoteInfo;
        private CancellationTokenSource? probeCts;

        public NewDownloadDialog(string Url,ContainerViewModel container):this()
        {
            this.downloadContainer = container;
            foreach(var item in ContainersCombo.Items)
            {
                if(item is ComboBoxItem boxItem)
                {
                    if((boxItem.Tag as ContainerViewModel)?.Id == container.Id)
                        ContainersCombo.SelectedItem = boxItem;
                }
            }
            this.Link.Text = Url;
            this.Link_TextChanged(this, null);
        }
        private bool conditionDownloadsPopulated = false;

        public NewDownloadDialog()
        {
            InitializeComponent();
            if (this.downloadContainer == null)
                throw new NullReferenceException("Selected container was null");

            PopulateContainersCombo(forMultiLinkMode: false);

            destinationFolder = this.downloadContainer.Path;
            FilePath.Text = destinationFolder;
            multiDataDownloadGrid.ItemsSource = MultiDownloadList;
        }

        private void PopulateContainersCombo(bool forMultiLinkMode)
        {
            ContainersCombo.Items.Clear();

            if (forMultiLinkMode)
            {
                ContainersCombo.Items.Add(new ComboBoxItem
                {
                    Content = "+ Create New Container",
                    Tag = null
                });
            }

            ComboBoxItem? match = null;
            foreach (ContainerViewModel containerViewModel in ContainerManager.Containers)
            {
                if (forMultiLinkMode && containerViewModel.IsMain)
                    continue;

                var item = new ComboBoxItem
                {
                    Content = $"{containerViewModel.Id} : {containerViewModel.Name}",
                    Tag = containerViewModel
                };
                ContainersCombo.Items.Add(item);

                if (!forMultiLinkMode && (this.downloadContainer == containerViewModel || ContainerManager.CurrentContainer == containerViewModel))
                {
                    match = item;
                }
            }

            if (forMultiLinkMode)
            {
                ContainersCombo.SelectedIndex = 0;
            }
            else if (match != null)
            {
                ContainersCombo.SelectedItem = match;
            }
            else if (ContainersCombo.Items.Count > 0)
            {
                ContainersCombo.SelectedIndex = 0;
            }

            UpdateContainerNameVisibility();
        }

        private void UpdateContainerNameVisibility()
        {
            bool creatingNewInMultiMode = linkMultimode &&
                ContainersCombo.SelectedItem is ComboBoxItem sel &&
                sel.Tag == null;

            if (containername != null)
            {
                containername.Visibility = creatingNewInMultiMode ? Visibility.Visible : Visibility.Collapsed;
            }

            UpdateContainerSubfolderHint();
        }

        private void UpdateContainerSubfolderHint()
        {
            if (ContainerSubfolderHint == null)
                return;

            bool creatingNewInMultiMode = linkMultimode &&
                ContainersCombo.SelectedItem is ComboBoxItem sel &&
                sel.Tag == null;

            if (!creatingNewInMultiMode)
            {
                ContainerSubfolderHint.Visibility = Visibility.Collapsed;
                ContainerSubfolderHint.Text = string.Empty;
                return;
            }

            string baseFolder = FilePath?.Text?.Trim() ?? string.Empty;
            string cName = containername?.Text?.Trim() ?? string.Empty;
            string previewFolder = string.IsNullOrEmpty(cName)
                ? "<ContainerName>"
                : cName;

            string combined = string.IsNullOrEmpty(baseFolder)
                ? previewFolder
                : Path.Combine(baseFolder, previewFolder);

            ContainerSubfolderHint.Text = $"Container folder: {combined}";
            ContainerSubfolderHint.Visibility = Visibility.Visible;
        }

        private void FilePath_TextChanged(object sender, TextChangedEventArgs e)
        {
            UpdateContainerSubfolderHint();
        }

        private void ContainerName_TextChanged(object sender, TextChangedEventArgs e)
        {
            UpdateContainerSubfolderHint();
        }

        private void StartConditionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (StartConditionCombo.SelectedIndex == 4 && !conditionDownloadsPopulated)
            {
                conditionDownloadsPopulated = true;
                var candidates = new List<DownloadViewModel>();
                foreach (DownloadViewModel downloadViewModel in DownloadManager.DownloadViewModels)
                {
                    if (!downloadViewModel.IsCompleted)
                        candidates.Add(downloadViewModel);
                }
                ConditionDownload.ItemsSource = candidates;
            }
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
        #region LinkEvents
        private ConfigViewModel CreateProbeConfig()
        {
            ConfigViewModel probeConfig = defaultConfig.Clone();
            string? customReferer = RefererBox?.Text?.Trim();
            if (!string.IsNullOrWhiteSpace(customReferer))
            {
                probeConfig.Headers = CoreFactory.MergeHeaders(probeConfig.Headers, $"Referer: {customReferer}");
            }
            return probeConfig;
        }

        private async Task<DownloadUriInfo?> GetUriInfo(Uri url, CancellationToken cancellationToken = default)
        {
            try
            {
                catching = true;
                UrlProbeResult probeResult = await HttpDownloadCore.ProbeUrlAsync(url, CreateProbeConfig(), cancellationToken);
                if (cancellationToken.IsCancellationRequested)
                    return null;

                DownloadUriInfo? uriInfo = probeResult.Info;
                if (uriInfo == null)
                {
                    string message = probeResult.FailureReason switch
                    {
                        UrlProbeFailureReason.UnexpectedHtmlErrorPage =>
                            "Server returned a web/error page instead of a file. Try setting a Referer in Advanced Options.",
                        UrlProbeFailureReason.AccessDenied =>
                            "Server denied access (HTTP 403/401). Try setting a Referer in Advanced Options.",
                        _ => "fail to get file info"
                    };
                    int duration = probeResult.FailureReason == UrlProbeFailureReason.None ? 1000 : 3000;
                    ShowNotifyMessage(message, true, duration);
                    return null;
                }
                int port = url.Port > 0 ? url.Port : (string.Equals(url.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ? 80 : 443);
                long ping = NetworkUtility.GetServerPing(url.Host, port);
                uriInfo.Ping = ping;
                uriInfo.Icon = IOUtility.GetFileIcon(uriInfo.FileName);
                return uriInfo;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception ex)
            {
                ShowNotifyMessage($"an error occurred {ex.Message}");
                return null;
            }
            finally
            {
                catching = false;
            }
        }

        private void Link_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                if (!this.linkMultimode && !catching)
                {
                    AddDownloadLabel_MouseLeftButtonDown(this, null);
                }
            }
        }

        private void Page_Loaded(object sender, RoutedEventArgs e)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (!linkMultimode)
                {
                    Link.textbox.Focus();
                    Link.textbox.SelectAll();
                }
            }, System.Windows.Threading.DispatcherPriority.Input);
        }

        private void Page_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (KeyboardHelper.IsOpenDropDownOrMenu())
                return;

            ModifierKeys modifiers = Keyboard.Modifiers;

            if (modifiers == ModifierKeys.Control && e.Key == Key.Enter)
            {
                AddDownloadLabel_MouseLeftButtonDown(this, null);
                e.Handled = true;
                return;
            }

            if (modifiers == ModifierKeys.Control && e.Key == Key.M)
            {
                multiLinkMode_MouseLeftButtonDown(this, null);
                e.Handled = true;
                return;
            }

            if (modifiers == ModifierKeys.Control && e.Key == Key.E)
            {
                expandSettings_MouseLeftButtonDown(this, null);
                e.Handled = true;
                return;
            }

            if (modifiers == ModifierKeys.None && e.Key == Key.Delete && linkMultimode && multiDataDownloadGrid.IsKeyboardFocusWithin)
            {
                if (multiDataDownloadGrid.SelectedItem is DownloadUriInfo info && MultiDownloadList.Contains(info))
                {
                    MultiDownloadList.Remove(info);
                    e.Handled = true;
                }
            }
        }

        private void RefererBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!linkMultimode && !string.IsNullOrWhiteSpace(Link?.textbox?.Text))
            {
                Link_TextChanged(this, e);
            }
        }

        private async void Link_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!linkMultimode)
            {
                string link = Link.textbox.Text;
                if (NetworkUtility.isUrl(link, out Uri? _url) && _url != null)
                {
                    probeCts?.Cancel();
                    probeCts?.Dispose();
                    probeCts = new CancellationTokenSource();
                    CancellationToken token = probeCts.Token;

                    FileIcon.Visibility = Visibility.Collapsed;
                    DownloadUriInfo? probed = await GetUriInfo(_url, token);
                    if (token.IsCancellationRequested)
                        return;

                    remoteInfo = probed;
                    if (remoteInfo != null)
                    {
                        filename.Content = IOUtility.AdjustFileNameString(remoteInfo.FileName);
                        filesize.Content = remoteInfo.Size.DataValue.ToString("0.00");
                        fileszunit.Content = remoteInfo.Size.DataUnit.ToString();
                        pinglabel.Content = remoteInfo.Ping;
                        resumabil.Content = remoteInfo.Resumable;
                        this.FileIcon.Source = remoteInfo.Icon;
                        FileIcon.Visibility = Visibility.Visible;
                        if (!remoteInfo.Resumable)
                        {
                            ShowNotifyMessage($"this file does not have Pause ability", true, 2000);
                        }
                    }
                    else
                    {
                        AddDownloadLabel.IsEnabled = true;
                    }
                }
            }
        }
        #endregion
        #region MultiDownloadEvents
        private void DeleteSelectedDownload_Click(object sender, RoutedEventArgs e)
        {
            DownloadUriInfo info = (DownloadUriInfo)(multiDataDownloadGrid.SelectedItem);
            if (MultiDownloadList.Contains(info))
                MultiDownloadList.Remove(info);
        }
        string url = "";
        private void multiDownloadGrid_DragEnter(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.UnicodeText))
            {
                DropMessage.Visibility = Visibility.Visible;
                url = (string)e.Data.GetData(DataFormats.UnicodeText);
            }
            else if (e.Data.GetDataPresent(DataFormats.Text))
            {
                url = (string)e.Data.GetData(DataFormats.Text);
                DropMessage.Visibility = Visibility.Visible;
            }
        }
        private void multiDownloadGrid_DragLeave(object sender, DragEventArgs e)
        {
            DropMessage.Visibility = Visibility.Collapsed;
        }
        private async void multiDownloadGrid_Drop(object sender, DragEventArgs e)
        {
            DropMessageText.Visibility = Visibility.Collapsed;
            multiDownloadGrid.AllowDrop = false;
            DropMessage.AllowDrop = false;
            Uri dropUri;
            if (url != "" && NetworkUtility.isUrl(url, out dropUri))
            {
                destinationFolder = FilePath.Text;
                DownloadUriInfo? remoteInfo = await GetUriInfo(dropUri);
                if (remoteInfo != null)
                    MultiDownloadList.Add(remoteInfo);

                else
                    ShowNotifyMessage("fail to add Download.", true, 1500);
            }
            multiDownloadGrid.AllowDrop = true;
            DropMessage.AllowDrop = true;
            DropMessageText.Visibility = Visibility.Visible;
            DropMessage.Visibility = Visibility.Collapsed;
            if (MultiDownloadList.Count > 0)
            {
                AddDownloadLabel.IsEnabled = true;
            }
            url = "";
        }
        #endregion

        #region UiEvents
        private void selectFolder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            System.Windows.Forms.FolderBrowserDialog fbDialog = new System.Windows.Forms.FolderBrowserDialog();
            if (fbDialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            {
                FilePath.Text = fbDialog.SelectedPath;
                destinationFolder = fbDialog.SelectedPath;
                if (remoteInfo != null)
                    AddDownloadLabel.IsEnabled = true;
            }
        }
        private void ConditionDownload_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if ((sender as ComboBox)?.SelectedItem is DownloadViewModel model)
            {
                if (model.CurrentState == DownloadState.Completed)
                {
                    ShowNotifyMessage("Selected download is completed and cannot be used as trigger", true);
                    defaultConfig.StartConditionInfo.ConditionType = AutoStartConditionType.Instant;
                    return;
                }
                defaultConfig.StartConditionInfo.ConditionType = AutoStartConditionType.DownloadStateChange;
                defaultConfig.StartConditionInfo.DownloadId = model.Id;
            }
        }
        bool expanded = false;
        private void expandSettings_MouseLeftButtonDown(object sender, MouseButtonEventArgs? e)
        {
            if (!expanded)
            {
                Settings.Visibility = Visibility.Visible;
                multiDownloadGrid.Height = 120;
                expanded = true;
                Dispatcher.BeginInvoke(() => Settings.BringIntoView(), System.Windows.Threading.DispatcherPriority.Loaded);
            }
            else
            {
                multiDownloadGrid.Height = linkMultimode ? 170 : 120;
                Settings.Visibility = Visibility.Collapsed;
                expanded = false;
                ContentScrollViewer.ScrollToTop();
            }
        }
        private void multiLinkMode_MouseLeftButtonDown(object sender, MouseButtonEventArgs? e)
        {
            if (!linkMultimode)
            {
                multiLinkMode.Visibility = Visibility.Collapsed;
                linkMultimode = true;
                multiDownloadGrid.Visibility = Visibility.Visible;
                multiDownloadGrid.Height = 170;
                Settings.Visibility = Visibility.Collapsed;
                expanded = false;

                // Move container selector from Advanced directly above Save Folder path
                AdvancedContainerHost.Content = null;
                AdvancedContainerHost.Visibility = Visibility.Collapsed;
                MultiModeContainerHost.Content = ContainmentSettings;
                MultiModeContainerHost.Visibility = Visibility.Visible;

                PopulateContainersCombo(forMultiLinkMode: true);
                if (string.IsNullOrWhiteSpace(FilePath.Text))
                {
                    FilePath.Text = GlobalSupervisor.GeneralSettingsViewModel.DefaultDownloadFolder
                        ?? IOUtility.GetSystemDownloadFolder()
                        ?? string.Empty;
                }
            }
            else
            {
                linkMultimode = false;
                multiLinkMode.Visibility = Visibility.Visible;
                multiDownloadGrid.Visibility = Visibility.Collapsed;

                // Move container selector back inside Advanced Options
                MultiModeContainerHost.Content = null;
                MultiModeContainerHost.Visibility = Visibility.Collapsed;
                AdvancedContainerHost.Content = ContainmentSettings;
                AdvancedContainerHost.Visibility = Visibility.Visible;

                PopulateContainersCombo(forMultiLinkMode: false);
            }
        }

        private void CloseButton_Click(object sender, MouseButtonEventArgs e)
        {
            GlobalSupervisor.MainWindow?.CloseDialog();
        }
        #endregion

        private void AddDownloadLabel_MouseLeftButtonDown(object sender, MouseButtonEventArgs? e)
        {
            try
            {
                if (!catching)
                {
                    if (linkMultimode)
                    {
                        if (MultiDownloadList.Count == 0)
                        {
                            ShowNotifyMessage("No download have been added", true);
                            return;
                        }

                        string baseDir = FilePath.Text?.Trim() ?? string.Empty;
                        if (!Directory.Exists(baseDir))
                        {
                            ShowNotifyMessage("check the selected folder.", true);
                            return;
                        }

                        if (!PrepareLocalSettings())
                            return;

                        bool creatingNewContainer = ContainersCombo.SelectedItem is not ComboBoxItem selectedItem || selectedItem.Tag == null;
                        string targetDownloadDir;

                        if (creatingNewContainer)
                        {
                            string newName = containername.Text?.Trim() ?? string.Empty;
                            if (string.IsNullOrWhiteSpace(newName))
                            {
                                ShowNotifyMessage("Container name cannot be empty", true);
                                return;
                            }
                            if (!ContainerViewModel.ValidateName(newName) || newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                            {
                                ShowNotifyMessage("Container name is invalid or already exists", true, 1800);
                                return;
                            }

                            string containerFolder = Path.Combine(baseDir, newName);
                            Directory.CreateDirectory(containerFolder);
                            downloadContainer = ContainerManager.CreateContainer(newName, MultiDownloadList.Count + 10, containerFolder);
                            targetDownloadDir = containerFolder;
                        }
                        else
                        {
                            downloadContainer = (ContainerViewModel)((ComboBoxItem)ContainersCombo.SelectedItem!).Tag!;
                            long batchTotalBytes = MultiDownloadList.Sum(i => Math.Max(0L, i.Size.OriginData));
                            if (!downloadContainer.IsMain)
                            {
                                if (downloadContainer.MaxCapacity > 0 &&
                                    downloadContainer.Nodes.Count + MultiDownloadList.Count > downloadContainer.MaxCapacity)
                                {
                                    ShowNotifyMessage($"Container \"{downloadContainer.Name}\" capacity ({downloadContainer.MaxCapacity}) exceeded.", true, 2000);
                                    return;
                                }
                                if (downloadContainer.MaxOccupied > 0 &&
                                    downloadContainer.GetCurrentTotalBytes() + batchTotalBytes > downloadContainer.MaxOccupiedBytes)
                                {
                                    ShowNotifyMessage($"Batch exceeds container \"{downloadContainer.Name}\" max total size ({downloadContainer.MaxOccupied} GB).", true, 2000);
                                    return;
                                }
                            }
                            targetDownloadDir = baseDir;
                        }

                        using (HyperDownloadManager.Repository.LitedbSync.BeginBatch())
                        {
                            foreach (DownloadUriInfo info in MultiDownloadList)
                            {
                                info.SaveDirectory = targetDownloadDir;
                                ConfigViewModel itemConfig = defaultConfig.Clone();
                                DownloadViewModel viewModel = DownloadManager.Create(info, itemConfig, downloadContainer);
                                if (itemConfig.StartConditionInfo.ConditionType != AutoStartConditionType.Instant)
                                {
                                    DownloadManager.SetStart(viewModel);
                                }
                            }
                        }
                        GlobalSupervisor.DownloadPage?.SelectContainer(downloadContainer);
                    }
                    else
                    {
                        if (!PrepareLocalSettings())
                            return;

                        string saveDir = downloadContainer?.Path ?? "";
                        if (Directory.Exists(FilePath.Text))
                        {
                            if (FilePath.Text != downloadContainer?.Path || saveDir == "")
                            {
                                saveDir = FilePath.Text;
                                if (remoteInfo != null)
                                    remoteInfo.SaveDirectory = saveDir;
                            }
                        }
                        else
                        {
                            ShowNotifyMessage("check the selected folder.", true);
                            return;
                        }
                        if (remoteInfo != null)
                        {
                            if (downloadContainer != null)
                            {
                                if (!downloadContainer.CanAcceptDownload(remoteInfo.Size.OriginData, out string? rejectionReason))
                                {
                                    ShowNotifyMessage(rejectionReason ?? "Container limit reached.", true, 2500);
                                    return;
                                }

                                DownloadViewModel viewModel = DownloadManager.Create(remoteInfo, defaultConfig, downloadContainer);
                                if (defaultConfig.StartConditionInfo.ConditionType != AutoStartConditionType.Instant)
                                {
                                    DownloadManager.SetStart(viewModel);
                                }
                            }
                            else
                            {
                                ShowNotifyMessage("container is not set", true);
                                return;
                            }
                        }
                        else
                        {
                            ShowNotifyMessage("Check the Url and Selected Folder.", true);
                            return;
                        }
                    }
                }
                else
                {
                    ShowNotifyMessage("Wait until Server Send file info.", true);
                    return;
                }
            }
            catch(Exception ex)
            {
                ShowNotifyMessage(ex.Message, true);
                return;
            }
            GlobalSupervisor.MainWindow.CloseDialog(this, null);
        }

        private void ContainersCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ContainersCombo.SelectedItem is ComboBoxItem item)
            {
                if (item.Tag is ContainerViewModel selectedContainer)
                {
                    this.FilePath.Text = selectedContainer.Path;
                }
                else if (linkMultimode && string.IsNullOrWhiteSpace(FilePath.Text))
                {
                    this.FilePath.Text = GlobalSupervisor.GeneralSettingsViewModel.DefaultDownloadFolder
                        ?? IOUtility.GetSystemDownloadFolder()
                        ?? string.Empty;
                }
            }
            UpdateContainerNameVisibility();
        }

        private void filename_Loaded(object sender, RoutedEventArgs e)
        {
            if (filename != null)
            {
                DoubleAnimation doubleAnimation = new DoubleAnimation
                {
                    From = 300,
                    To = -300,
                    Duration = new Duration(TimeSpan.FromSeconds(10)),
                    RepeatBehavior = RepeatBehavior.Forever
                };
                filename.BeginAnimation(Canvas.LeftProperty, doubleAnimation);
            }
        }

        private bool PrepareLocalSettings()
        {
            defaultConfig = new ConfigViewModel();
            string? customReferer = RefererBox?.Text?.Trim();
            if (!string.IsNullOrWhiteSpace(customReferer))
            {
                defaultConfig.Headers = CoreFactory.MergeHeaders(defaultConfig.Headers, $"Referer: {customReferer}");
            }
            ProxyType proxyType = ViewModels.Proxy.ProxyType.None;
            if (!string.IsNullOrEmpty(proxyhost.Text))
            {
                switch (ProxyType.SelectedIndex)
                {
                    case 0:
                        proxyType = ViewModels.Proxy.ProxyType.Http;
                        break;
                    case 1:
                        proxyType = ViewModels.Proxy.ProxyType.Socks4;
                        break;
                    case 2:
                        proxyType = ViewModels.Proxy.ProxyType.Socks5;
                        break;
                }
                if (!NetworkUtility.isUrl(proxyhost.Text))
                {
                    ShowNotifyMessage("Invalid Proxy Host Address", true);
                    return false;
                }
                if (string.IsNullOrEmpty(proxyport.Text))
                {
                    ShowNotifyMessage("Proxy Port is empty", true);
                    return false;
                }
                if (!NetworkUtility.CheckProxy(new ProxyViewModel() { ProxyAddress = proxyhost.Text, ProxyType = proxyType, Port = UInt32.Parse(proxyport.Text) }))
                {
                    ShowNotifyMessage("Proxy is not Working", true);
                    return false;
                }
                defaultConfig.ProxyViewModel = new ProxyViewModel()
                {
                    ProxyAddress = proxyhost.Text,
                    ProxyType = proxyType,
                    Port = UInt32.Parse(proxyport.Text)
                };
            }
            if (GlobalSupervisor.NetworkSettingsViewModel.GlobalProxyExist() && !(defaultConfig.ProxyViewModel?.ContainsProxy() ?? false))
            {
                defaultConfig.ProxyViewModel = GlobalSupervisor.NetworkSettingsViewModel.ProxyViewModel;
            }

            if (!linkMultimode)
            {
                if (ContainersCombo.SelectedItem != null)
                {
                    if(ContainersCombo.SelectedItem is ComboBoxItem item)
                        this.downloadContainer = (ContainerViewModel)((item).Tag);
                }
                else
                {
                    ShowNotifyMessage("Container settings are invalid", true);
                    return false;
                }
            }
            
            switch (StartConditionCombo.SelectedIndex)
            {
                case 0:
                    defaultConfig.StartConditionInfo.ConditionType = AutoStartConditionType.Instant;
                    break;
                case 4:
                    {
                        defaultConfig.StartConditionInfo.ConditionType = AutoStartConditionType.DownloadStateChange;

                        if (ConditionDownload.SelectedItem is DownloadViewModel triggerDl)
                            defaultConfig.StartConditionInfo.DownloadId = triggerDl.Id;
                        else
                        {
                            ShowNotifyMessage("Select a download for scheduling", true);
                            return false;
                        }
                    }
                    break;
                case 3:
                    defaultConfig.StartConditionInfo.ConditionType = AutoStartConditionType.AllDownloadFinish;
                    break;
                case 1:
                    {
                        defaultConfig.StartConditionInfo.ConditionType = AutoStartConditionType.RelativeTime;
                        if (TimerDownload.Value == null || TimerDownload.Value <= TimeSpan.Zero)
                        {
                            ShowNotifyMessage("Download cannot schedule for this time", true);
                            return false;
                        }
                        defaultConfig.StartConditionInfo.StartIn = TimerDownload.Value ?? TimeSpan.FromMinutes(1);
                    }
                    break;
                case 2:
                    {
                        defaultConfig.StartConditionInfo.ConditionType = AutoStartConditionType.AbsoluteTime;
                        if (DatePicker.Value == null || DatePicker.Value <= DateTime.Now)
                        {
                            ShowNotifyMessage("Download cannot Schedule for this Date", true);
                            return false;
                        }
                        defaultConfig.StartConditionInfo.StartAt = DatePicker.Value ?? DateTime.Now;
                    }
                    break;
            }
            return true;
        }
    }
}
