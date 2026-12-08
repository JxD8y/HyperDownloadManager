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
        internal ObservableCollection<DownloadUriInfo> MultiDownloadList = new ObservableCollection<DownloadUriInfo>();
        private bool singleDownload = true, catching = false;
        private bool isNotifyShowing = false;
        private int notifyGeneration = 0;
        private bool linkMultimode = false;
        private string destinationFolder = "";
        private DownloadUriInfo? remoteInfo;
        private CancellationTokenSource? probeCts;
        private CancellationTokenSource? batchProbeCts;
        private readonly HashSet<string> inFlightBatchKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private int activeProbeCount = 0;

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

        public NewDownloadDialog(IEnumerable<string> urls, ContainerViewModel container) : this()
        {
            this.downloadContainer = container;
            EnterMultiLinkMode();
            if (!string.IsNullOrWhiteSpace(container.Path))
            {
                this.destinationFolder = container.Path;
                this.FilePath.Text = container.Path;
            }
            _ = AddUrlsToBatchAsync(urls);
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
            Unloaded += NewDownloadDialog_Unloaded;
        }

        private void NewDownloadDialog_Unloaded(object sender, RoutedEventArgs e)
        {
            try { probeCts?.Cancel(); } catch { }
            try { batchProbeCts?.Cancel(); } catch { }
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
            if (alertbox == null)
                return;

            int myGen = ++notifyGeneration;
            isNotifyShowing = true;
            infoicon.Visibility = warn ? Visibility.Collapsed : Visibility.Visible;
            this.alertText.Text = message;
            alertbox.Visibility = Visibility.Visible;
            alertbox.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.9, TimeSpan.FromMilliseconds(200)));
            await Task.Delay(duration);
            if (myGen != notifyGeneration)
                return;

            alertbox.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(200)));
            alertbox.Visibility = Visibility.Collapsed;
            infoicon.Visibility = Visibility.Visible;
            isNotifyShowing = false;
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

        private async Task<DownloadUriInfo?> GetUriInfo(
            Uri url,
            CancellationToken cancellationToken = default,
            bool suppressErrorToast = false)
        {
            Interlocked.Increment(ref activeProbeCount);
            catching = true;
            try
            {
                UrlProbeResult probeResult = await HttpDownloadCore.ProbeUrlAsync(url, CreateProbeConfig(), cancellationToken);
                if (cancellationToken.IsCancellationRequested)
                    return null;

                DownloadUriInfo? uriInfo = probeResult.Info;
                if (uriInfo == null)
                {
                    if (!suppressErrorToast)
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
                    }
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
                if (!suppressErrorToast)
                    ShowNotifyMessage($"an error occurred {ex.Message}");
                return null;
            }
            finally
            {
                if (Interlocked.Decrement(ref activeProbeCount) <= 0)
                {
                    Interlocked.Exchange(ref activeProbeCount, 0);
                    catching = false;
                }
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
                else if (containername.Visibility == Visibility.Visible)
                {
                    containername.textbox.Focus();
                }
            }, System.Windows.Threading.DispatcherPriority.Input);
        }

        private async void Page_PreviewKeyDown(object sender, KeyEventArgs e)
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

            if (modifiers == ModifierKeys.Control && e.Key == Key.V && linkMultimode && !KeyboardHelper.IsTextInputFocused())
            {
                if (Clipboard.ContainsText())
                {
                    List<string> pastedUrls = KeyboardHelper.ExtractUrls(Clipboard.GetText());
                    if (pastedUrls.Count > 0)
                    {
                        e.Handled = true;
                        await AddUrlsToBatchAsync(pastedUrls);
                    }
                }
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
            if (multiDataDownloadGrid.SelectedItem is DownloadUriInfo info && MultiDownloadList.Contains(info))
                MultiDownloadList.Remove(info);
        }

        private static string NormalizeUrlKey(string rawUrl)
        {
            string trimmed = rawUrl.Trim();
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri))
                return uri.AbsoluteUri;
            return trimmed;
        }

        private bool IsDuplicateBatchUrl(string candidateUrl, Uri? resolvedUri = null)
        {
            string candidateKey = NormalizeUrlKey(candidateUrl);
            string? resolvedKey = resolvedUri != null ? NormalizeUrlKey(resolvedUri.AbsoluteUri) : null;

            foreach (DownloadUriInfo existing in MultiDownloadList)
            {
                if (!string.IsNullOrWhiteSpace(existing.SourceUrl))
                {
                    string existingSourceKey = NormalizeUrlKey(existing.SourceUrl);
                    if (string.Equals(existingSourceKey, candidateKey, StringComparison.OrdinalIgnoreCase) ||
                        (resolvedKey != null && string.Equals(existingSourceKey, resolvedKey, StringComparison.OrdinalIgnoreCase)))
                    {
                        return true;
                    }
                }

                if (existing.Url != null)
                {
                    string existingUrlKey = NormalizeUrlKey(existing.Url.AbsoluteUri);
                    if (string.Equals(existingUrlKey, candidateKey, StringComparison.OrdinalIgnoreCase) ||
                        (resolvedKey != null && string.Equals(existingUrlKey, resolvedKey, StringComparison.OrdinalIgnoreCase)))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        internal async Task AddUrlsToBatchAsync(IEnumerable<string> rawUrls)
        {
            List<string> candidates = new List<string>();
            foreach (string raw in rawUrls)
            {
                if (KeyboardHelper.IsValidDownloadUrl(raw, out _))
                    candidates.Add(raw.Trim());
            }

            if (candidates.Count == 0)
            {
                ShowNotifyMessage("No valid download URL found.", true, 1500);
                return;
            }

            var toProbe = new List<(string RawUrl, string Key, Uri ParsedUri)>();
            int duplicateCount = 0;

            foreach (string candidate in candidates)
            {
                string key = NormalizeUrlKey(candidate);
                if (IsDuplicateBatchUrl(candidate) || !inFlightBatchKeys.Add(key))
                {
                    duplicateCount++;
                    continue;
                }

                if (Uri.TryCreate(candidate, UriKind.Absolute, out Uri? parsed))
                {
                    toProbe.Add((candidate, key, parsed));
                }
            }

            if (toProbe.Count == 0)
            {
                if (duplicateCount > 0)
                {
                    ShowNotifyMessage(
                        duplicateCount == 1
                            ? "Duplicate URL ignored (already in batch list)."
                            : $"{duplicateCount} duplicate URLs ignored (already in batch list).",
                        warn: true,
                        duration: 2200);
                }
                return;
            }

            batchProbeCts ??= new CancellationTokenSource();
            CancellationToken token = batchProbeCts.Token;

            DropMessage.Visibility = Visibility.Visible;
            DropMessageText.Visibility = Visibility.Collapsed;
            multiDownloadGrid.AllowDrop = false;
            DropMessage.AllowDrop = false;

            int addedCount = 0;
            int failedCount = 0;

            try
            {
                destinationFolder = FilePath.Text;
                using var throttler = new SemaphoreSlim(4);
                var probeTasks = toProbe.Select(async item =>
                {
                    await throttler.WaitAsync(token);
                    try
                    {
                        DownloadUriInfo? info = await GetUriInfo(item.ParsedUri, token, suppressErrorToast: true);
                        return (item.RawUrl, item.Key, Info: info);
                    }
                    finally
                    {
                        throttler.Release();
                    }
                }).ToList();

                var results = await Task.WhenAll(probeTasks);

                foreach (var result in results)
                {
                    inFlightBatchKeys.Remove(result.Key);
                    if (token.IsCancellationRequested)
                        continue;

                    if (result.Info == null)
                    {
                        failedCount++;
                        continue;
                    }

                    if (IsDuplicateBatchUrl(result.RawUrl, result.Info.Url))
                    {
                        duplicateCount++;
                        continue;
                    }

                    result.Info.SourceUrl = result.RawUrl;
                    MultiDownloadList.Add(result.Info);
                    addedCount++;
                }
            }
            catch (OperationCanceledException)
            {
                foreach (var item in toProbe)
                    inFlightBatchKeys.Remove(item.Key);
            }
            finally
            {
                multiDownloadGrid.AllowDrop = true;
                DropMessage.AllowDrop = true;
                DropMessageText.Visibility = Visibility.Visible;
                DropMessage.Visibility = Visibility.Collapsed;
                if (MultiDownloadList.Count > 0)
                    AddDownloadLabel.IsEnabled = true;
            }

            if (token.IsCancellationRequested)
                return;

            if (duplicateCount > 0 && addedCount > 0)
            {
                ShowNotifyMessage($"Added {addedCount} link(s); {duplicateCount} duplicate URL(s) ignored.", warn: true, duration: 2400);
            }
            else if (duplicateCount > 0)
            {
                ShowNotifyMessage(
                    duplicateCount == 1
                        ? "Duplicate URL ignored (already in batch list)."
                        : $"{duplicateCount} duplicate URLs ignored (already in batch list).",
                    warn: true,
                    duration: 2200);
            }
            else if (failedCount > 0 && addedCount == 0)
            {
                ShowNotifyMessage("fail to add Download.", true, 1500);
            }
            else if (failedCount > 0)
            {
                ShowNotifyMessage($"Added {addedCount} link(s); {failedCount} failed to probe.", warn: true, duration: 2200);
            }
        }

        private static string ExtractDropText(IDataObject data)
        {
            if (data.GetDataPresent(DataFormats.UnicodeText))
                return data.GetData(DataFormats.UnicodeText) as string ?? string.Empty;
            if (data.GetDataPresent(DataFormats.Text))
                return data.GetData(DataFormats.Text) as string ?? string.Empty;
            return string.Empty;
        }

        string url = "";
        private void multiDownloadGrid_DragEnter(object sender, DragEventArgs e)
        {
            string droppedText = ExtractDropText(e.Data);
            if (!string.IsNullOrWhiteSpace(droppedText))
            {
                url = droppedText;
                DropMessage.Visibility = Visibility.Visible;
            }
        }
        private void multiDownloadGrid_DragLeave(object sender, DragEventArgs e)
        {
            DropMessage.Visibility = Visibility.Collapsed;
        }
        private async void multiDownloadGrid_Drop(object sender, DragEventArgs e)
        {
            string droppedText = ExtractDropText(e.Data);
            if (string.IsNullOrWhiteSpace(droppedText))
                droppedText = url;
            url = "";

            DropMessage.Visibility = Visibility.Collapsed;
            List<string> extracted = KeyboardHelper.ExtractUrls(droppedText);
            await AddUrlsToBatchAsync(extracted);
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
        private void EnterMultiLinkMode()
        {
            if (linkMultimode)
                return;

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

        private void ExitMultiLinkMode()
        {
            if (!linkMultimode)
                return;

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

        private void multiLinkMode_MouseLeftButtonDown(object sender, MouseButtonEventArgs? e)
        {
            if (!linkMultimode)
                EnterMultiLinkMode();
            else
                ExitMultiLinkMode();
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
