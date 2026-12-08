using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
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
using System.Windows.Shapes;
using System.Windows.Threading;
using HyperDownloadManager.Dialogs;
using HyperDownloadManager.Dialogs.DownloadDialog;
using HyperDownloadManager.Dialogs.MessageBoxDialog;
using HyperDownloadManager.Log;
using HyperDownloadManager.Utils;
using HyperDownloadManager.ViewModels.Download;
using HyperDownloadManager.ViewModels.Download.Container;
using HyperDownloadManager.Views.Pages;
using HyperDownloadManager.Views.Pages.Download;

namespace HyperDownloadManager.Views
{
    /// <summary>
    /// Interaction logic for Downloads.xaml
    /// </summary>
    public partial class Downloads : Page
    {
        private int selected_id = 0;
        private DownloadViewModel? selectedDownload;
        private ContainerViewModel? lastSyncedContainer;
        private readonly DispatcherTimer searchDebounceTimer;
        private readonly DispatcherTimer containerProgressTimer;

        public Downloads()
        {
            InitializeComponent();
            searchDebounceTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(120)
            };
            searchDebounceTimer.Tick += SearchDebounceTimer_Tick;

            containerProgressTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(500)
            };
            containerProgressTimer.Tick += ContainerProgressTimer_Tick;

            DelDownload.IsEnabled = false;
            ContainerTabsControl.ItemsSource = ContainerManager.Containers;

            if (ContainerManager.CurrentContainer == null)
            {
                if (ContainerManager.MainContainer != null)
                    ContainerManager.ChooseContainer(ContainerManager.MainContainer.Id);
                else if (ContainerManager.Containers.Count > 0)
                    ContainerManager.ChooseContainer(ContainerManager.Containers[0].Id);
                else
                {
                    throw new Exception("No container exist to load");
                }
            }

            downloadscontainer.ItemsSource = ContainerManager.CurrentContainer?.Nodes;
            this.DataContext = ContainerManager.CurrentContainer;
            lastSyncedContainer = ContainerManager.CurrentContainer;
            DelDownload.IsEnabled = false;
            stateButton.IsEnabled = false;
            Filter_MouseLeftButtonDown(CompletedFilter, null);

            Loaded += Downloads_Loaded;
            Unloaded += Downloads_Unloaded;
        }

        private void Downloads_Loaded(object sender, RoutedEventArgs e)
        {
            ContainerManager.OnSelectedContainerChanged -= ContainerManager_OnSelectedContainerChanged;
            ContainerManager.OnSelectedContainerChanged += ContainerManager_OnSelectedContainerChanged;

            if (!ReferenceEquals(lastSyncedContainer, ContainerManager.CurrentContainer))
            {
                ContainerManager_OnSelectedContainerChanged(null, EventArgs.Empty);
            }
            else
            {
                RefreshAllContainerSummaries();
            }

            containerProgressTimer.Start();
        }

        private void Downloads_Unloaded(object sender, RoutedEventArgs e)
        {
            containerProgressTimer.Stop();
            searchDebounceTimer.Stop();
            ContainerManager.OnSelectedContainerChanged -= ContainerManager_OnSelectedContainerChanged;
        }

        private void ContainerProgressTimer_Tick(object? sender, EventArgs e)
        {
            bool hasRunning = DownloadManager.Running.Count > 0;
            bool hasScheduled = false;
            foreach (ContainerViewModel c in ContainerManager.Containers)
            {
                if (c.IsWaitingOnSchedule)
                {
                    hasScheduled = true;
                    c.RefreshScheduleStatusText();
                }
                if (hasRunning && (c.HasActiveDownloads || c == ContainerManager.CurrentContainer))
                {
                    c.RefreshProgress();
                }
            }

            if (!hasRunning && !hasScheduled)
            {
                // Still keep progress current once; cheap idle check
                ContainerManager.CurrentContainer?.RefreshProgress();
            }
        }

        private static void RefreshAllContainerSummaries()
        {
            foreach (ContainerViewModel c in ContainerManager.Containers)
            {
                c.RefreshProgress();
                c.RefreshScheduleStatusText();
            }
        }

        private void SearchDebounceTimer_Tick(object? sender, EventArgs e)
        {
            searchDebounceTimer.Stop();
            ApplySearchAndFilter();
        }
        private void ContainerManager_OnSelectedContainerChanged(object? sender, EventArgs e)
        {
            ContainerTabsControl.ItemsSource = ContainerManager.Containers;
            this.DataContext = ContainerManager.CurrentContainer;
            lastSyncedContainer = ContainerManager.CurrentContainer;
            ContainerManager.CurrentContainer?.RefreshProgress();
            ContainerManager.CurrentContainer?.RefreshScheduleStatusText();
            ClearSelection();
            ApplySearchAndFilter();
        }

        public void FocusDownloadList()
        {
            downloadscontainer.Focus();
        }

        private DownloadViewModel? GetSelectedDownload()
        {
            if (selected_id == 0 || selectedDownload == null)
                return null;
            return MatchesCurrentFilter(selectedDownload) ? selectedDownload : null;
        }

        private void ClearSelection()
        {
            if (selectedDownload != null)
            {
                selectedDownload.Selected = false;
                selectedDownload = null;
            }

            selected_id = 0;
            DelDownload.IsEnabled = false;
            stateButton.IsEnabled = false;
        }

        private void addNew_Click(object sender, RoutedEventArgs e)
        {
            DialogManager.ShowDialog("New Download", new NewDownloadDialog());
        }

        private void SelectDownloadRow(DownloadViewModel downloadViewModel, bool scrollIntoView = false)
        {
            if (selectedDownload != null && !ReferenceEquals(selectedDownload, downloadViewModel))
                selectedDownload.Selected = false;

            selectedDownload = downloadViewModel;
            downloadViewModel.Selected = true;
            downloadViewModel.ErrorMessage = "";
            selected_id = downloadViewModel.Id;
            stateButton.IsEnabled = !downloadViewModel.IsCompleted;
            DelDownload.IsEnabled = true;
            PauseButton.Visibility = downloadViewModel.IsWorking ? Visibility.Visible : Visibility.Collapsed;

            if (scrollIntoView)
            {
                downloadscontainer.ScrollIntoView(downloadViewModel);
            }
        }

        private void DownloadRow_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is Grid grid && grid.Tag is int id)
            {
                DownloadViewModel? downloadViewModel = DownloadManager.GetDownloadViewModel(id);
                if (downloadViewModel != null)
                {
                    SelectDownloadRow(downloadViewModel);
                    FocusDownloadList();
                }
            }
        }

        private async void ShowDownloadDetail(object sender, MouseButtonEventArgs e)
        {
            try
            {
                if (sender is Grid grid && grid.Tag is int id)
                {
                    DownloadViewModel? downloadViewModel = DownloadManager.GetDownloadViewModel(id);
                    if (downloadViewModel == null)
                        return;

                    if (e.ClickCount == 2)
                    {
                        await ActivateDownloadAsync(downloadViewModel);
                    }
                    else
                    {
                        SelectDownloadRow(downloadViewModel);
                        FocusDownloadList();
                    }
                }
            }
            catch (Exception ex)
            {
                LogManager.Log(MessageLevel.Error, LogSection.Download, $"cannot show download: {ex.Message}");
            }
        }

        private async Task ActivateDownloadAsync(DownloadViewModel downloadViewModel)
        {
            try
            {
                if (downloadViewModel.IsCompleted)
                {
                    string fileName = string.IsNullOrWhiteSpace(downloadViewModel.CurrentFileName)
                        ? "this file"
                        : downloadViewModel.CurrentFileName;
                    MessageBoxStatus? answer = await DialogManager.ShowMessageBox(
                        $"Do you want to open this finished download?\n\n{fileName}",
                        MessageLevel.Info,
                        ButtonOrder.YESNO,
                        false);
                    if (answer == MessageBoxStatus.YES)
                    {
                        await OpenDownloadedFileWithFallbackAsync(downloadViewModel);
                    }
                }
                else if (!downloadViewModel.IsSeparateWindowOpen && GlobalSupervisor.MainWindow != null)
                {
                    GlobalSupervisor.MainWindow.mainFrame.Content = downloadViewModel.GetOrCreateDetailPage();
                }
            }
            catch (Exception ex)
            {
                LogManager.Log(MessageLevel.Error, LogSection.Download, $"cannot show download: {ex.Message}");
            }
        }

        private static async Task OpenDownloadedFileWithFallbackAsync(DownloadViewModel downloadViewModel)
        {
            if (IOUtility.OpenFile(downloadViewModel.FileSavePath))
                return;

            MessageBoxStatus? fallback = await DialogManager.ShowMessageBox(
                "Could not open the file (it may have been moved or removed).\nOpen the containing folder instead?",
                MessageLevel.Warning,
                ButtonOrder.YESNO,
                false);
            if (fallback == MessageBoxStatus.YES)
            {
                if (!IOUtility.ShowInFolder(downloadViewModel.FileSavePath, downloadViewModel.CurrentSaveFileDirectory))
                {
                    await DialogManager.ShowMessageBox(
                        "The destination folder could not be found.",
                        MessageLevel.Error,
                        ButtonOrder.OK,
                        false);
                }
            }
        }
        #region TopButtonsEvents
        #region ContainerEvents
        private void ContainerTab_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.Tag is int id && ContainerManager.ContainerExist(id))
            {
                var target = ContainerManager.GetContainer(id);
                target.IsHighLighted = false;
                SelectContainer(target);
            }
        }

        private void ContainerTabsScroller_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (sender is ScrollViewer sv)
            {
                sv.ScrollToHorizontalOffset(sv.HorizontalOffset - e.Delta);
                e.Handled = true;
            }
        }

        public void SelectContainer(ContainerViewModel viewModel)
        {
            ContainerManager.ChooseContainer(viewModel.Id);
        }

        private void containerAdd_Click(object sender, RoutedEventArgs e)
        {
            DialogManager.ShowDialog("", new NewContainerDialog());
        }

        private void ActiveContainerSettings_Click(object sender, RoutedEventArgs e)
        {
            var current = ContainerManager.CurrentContainer;
            if (current != null && !current.IsMain)
            {
                DialogManager.ShowDialog("", new ContainerSettingsView(current));
            }
        }

        private void CancelContainerSchedule_Click(object sender, MouseButtonEventArgs e)
        {
            ContainerManager.CurrentContainer?.CancelSchedule();
        }

        private async void ContainerStartAllBtn_Click(object sender, RoutedEventArgs e)
        {
            await StartContainerWithScheduleCheckAsync(ContainerManager.CurrentContainer);
        }

        private async void ContainerStopAllBtn_Click(object sender, RoutedEventArgs e)
        {
            ContainerViewModel? containerViewModel = ContainerManager.CurrentContainer;
            if (containerViewModel != null)
            {
                if (await DialogManager.ShowMessageBox("Do you want to stop all active downloads in this container?", MessageLevel.Warning, ButtonOrder.YESNO, false) == MessageBoxStatus.YES)
                {
                    containerViewModel.PauseAllDownload();
                }
            }
        }

        private static async Task StartContainerWithScheduleCheckAsync(ContainerViewModel? containerViewModel)
        {
            if (containerViewModel == null)
                return;

            if (containerViewModel.StartConditionInfo.StartMode != ContainerStartMode.Instant || containerViewModel.IsWaitingOnSchedule)
            {
                string info = containerViewModel.ScheduleStatusText;
                if (string.IsNullOrWhiteSpace(info))
                {
                    info = containerViewModel.StartConditionInfo.StartMode == ContainerStartMode.AbsoluteTime
                        ? containerViewModel.StartConditionInfo.StartIn.ToString("g")
                        : containerViewModel.StartConditionInfo.StartAt.ToString();
                }

                var result = await DialogManager.ShowMessageBox(
                    $"This container is scheduled ({info}).\nDo you want to start all its downloads right now?",
                    MessageLevel.Warning,
                    ButtonOrder.YESNO,
                    true);
                if (result == MessageBoxStatus.YES)
                {
                    containerViewModel.StartAllDownload(ignoreCondition: true);
                }
            }
            else
            {
                containerViewModel.StartAllDownload(ignoreCondition: false);
            }
        }

        private void ContainerSettingMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem item && item.Tag is int id && ContainerManager.ContainerExist(id))
            {
                ContainerViewModel containerViewModel = ContainerManager.GetContainer(id);
                DialogManager.ShowDialog("", new ContainerSettingsView(containerViewModel));
            }
        }

        private async void ContainerRunAllMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem item && item.Tag is int id && ContainerManager.ContainerExist(id))
            {
                ContainerViewModel containerViewModel = ContainerManager.GetContainer(id);
                await StartContainerWithScheduleCheckAsync(containerViewModel);
            }
        }

        private async void ContainerPauseAllMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem item && item.Tag is int id && ContainerManager.ContainerExist(id))
            {
                if (await DialogManager.ShowMessageBox("Do you want to stop all active downloads in this container?", MessageLevel.Warning, ButtonOrder.YESNO, false) == MessageBoxStatus.YES)
                {
                    ContainerViewModel containerViewModel = ContainerManager.GetContainer(id);
                    containerViewModel.PauseAllDownload();
                }
            }
        }

        private async void ContainerRemoveMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem item && item.Tag is int id && ContainerManager.ContainerExist(id))
            {
                ContainerViewModel containerViewModel = ContainerManager.GetContainer(id);
                if (await DialogManager.ShowMessageBox("Do you want to Remove this container?\nAll Downloads inside will remove!", MessageLevel.Warning, ButtonOrder.YESNO, false) == MessageBoxStatus.YES)
                {
                    ContainerManager.RemoveContainer(containerViewModel, true);
                    if (ContainerManager.MainContainer != null)
                        SelectContainer(ContainerManager.MainContainer);
                }
            }
        }
        #endregion

        private async void DelDownload_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            await DeleteSelectedDownloadAsync();
        }

        private async Task DeleteSelectedDownloadAsync()
        {
            DownloadViewModel? viewModel = DownloadManager.GetDownloadViewModel(selected_id);
            if (viewModel == null)
                return;

            if (await DialogManager.ShowMessageBox("Do you want to Remove this Download?\nFile will be removed", MessageLevel.Warning, ButtonOrder.YESNO, false) == MessageBoxStatus.YES)
            {
                DownloadManager.Remove(viewModel);
                ClearSelection();
            }
        }
        #endregion
        #region DownloadContextEvents
        private void StartDownload_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is Label label)
            {
                int id = (int)(label.Tag);
                DownloadViewModel? viewModel = DownloadManager.GetDownloadViewModel(id);
                if (viewModel != null)
                    DownloadManager.SetStart(viewModel);
            }
        }

        private void PauseDownload_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is Label label)
            {
                int id = (int)(label.Tag);
                DownloadViewModel? viewModel = DownloadManager.GetDownloadViewModel(id);
                if (viewModel != null)
                    DownloadManager.SetStop(viewModel);
            }
        }

        private static DownloadViewModel? GetDownloadFromMenuItem(object sender)
        {
            if (sender is MenuItem item && item.Tag is int id)
                return DownloadManager.GetDownloadViewModel(id);
            return null;
        }

        private async void openFileContext_Click(object sender, RoutedEventArgs e)
        {
            DownloadViewModel? viewModel = GetDownloadFromMenuItem(sender);
            if (viewModel != null)
            {
                await OpenDownloadedFileWithFallbackAsync(viewModel);
            }
        }

        private async void showInFolderContext_Click(object sender, RoutedEventArgs e)
        {
            DownloadViewModel? viewModel = GetDownloadFromMenuItem(sender);
            if (viewModel != null && !IOUtility.ShowInFolder(viewModel.FileSavePath, viewModel.CurrentSaveFileDirectory))
            {
                await DialogManager.ShowMessageBox(
                    "The destination file or folder could not be found.",
                    MessageLevel.Warning,
                    ButtonOrder.OK,
                    false);
            }
        }

        private void downloadInfoContext_Click(object sender, RoutedEventArgs e)
        {
            DownloadViewModel? viewModel = GetDownloadFromMenuItem(sender);
            if (viewModel != null)
            {
                DialogManager.ShowDialog("Download Info", new DownloadInfoDialog(viewModel), DialogMode.InApp);
            }
        }

        private void viewDetailsContext_Click(object sender, RoutedEventArgs e)
        {
            DownloadViewModel? viewModel = GetDownloadFromMenuItem(sender);
            if (viewModel != null && !viewModel.IsSeparateWindowOpen && GlobalSupervisor.MainWindow != null)
            {
                GlobalSupervisor.MainWindow.mainFrame.Content = viewModel.GetOrCreateDetailPage();
            }
        }

        private void copyUrlContext_Click(object sender, RoutedEventArgs e)
        {
            DownloadViewModel? viewModel = GetDownloadFromMenuItem(sender);
            if (viewModel != null && !string.IsNullOrWhiteSpace(viewModel.CurrentUrl))
            {
                Clipboard.SetText(viewModel.CurrentUrl);
            }
        }

        private async void deleteDownloadContext_Click(object sender, RoutedEventArgs e)
        {
            DownloadViewModel? viewModel = GetDownloadFromMenuItem(sender);
            if (viewModel != null &&
                await DialogManager.ShowMessageBox("Do you want to Remove this Download?\nFile will be removed", MessageLevel.Warning, ButtonOrder.YESNO, false) == MessageBoxStatus.YES)
            {
                if (ReferenceEquals(selectedDownload, viewModel))
                    ClearSelection();
                DownloadManager.Remove(viewModel);
            }
        }

        private void downloadSettingsContext_Click(object sender, RoutedEventArgs e)
        {
            DownloadViewModel? downloadViewModel = GetDownloadFromMenuItem(sender);
            if (downloadViewModel != null)
            {
                var settingsPage = new DownloadSettingsView(downloadViewModel);
                DialogManager.ShowDialog("Download Settings", settingsPage, DialogMode.InApp);
            }
        }

        private void startLabelContext_Click(object sender, RoutedEventArgs e)
        {
            DownloadViewModel? viewModel = GetDownloadFromMenuItem(sender);
            if (viewModel != null)
                DownloadManager.SetStart(viewModel);
        }

        private void pauseLabelContext_Click(object sender, RoutedEventArgs e)
        {
            DownloadViewModel? viewModel = GetDownloadFromMenuItem(sender);
            if (viewModel != null)
                DownloadManager.SetStop(viewModel);
        }

        private async void StartContainer_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            ContainerViewModel? containerViewModel = ContainerManager.CurrentContainer;
            if(containerViewModel != null)
            {
                if (containerViewModel.StartConditionInfo.StartMode != ContainerStartMode.Instant)
                {
                    string info = containerViewModel.StartConditionInfo.StartMode == ContainerStartMode.AbsoluteTime ? containerViewModel.StartConditionInfo.StartIn.ToString() : containerViewModel.StartConditionInfo.StartAt.ToString();
                    var result = await DialogManager.ShowMessageBox($"this container is scheduled to start all its downloads in {info}\nDo you want to start them all now?", MessageLevel.Warning, ButtonOrder.YESNO, true);
                    if (result != null && result == MessageBoxStatus.YES)
                    {
                        containerViewModel.StartAllDownload(true);
                    }
                    else
                        containerViewModel.StartAllDownload(false);
                }
            }
        }

        private void PauseContainer_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            ContainerManager.CurrentContainer?.PauseAllDownload();
        }

        private void DownloadScroller_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            bool isItemClicked = false;
            DependencyObject? current = e.OriginalSource as DependencyObject;
            while (current != null && !ReferenceEquals(current, downloadscontainer))
            {
                if (current is ListBoxItem || (current is FrameworkElement fe && fe.DataContext is DownloadViewModel))
                {
                    isItemClicked = true;
                    break;
                }
                current = VisualTreeHelper.GetParent(current);
            }

            if (!isItemClicked)
            {
                ClearSelection();
            }
        }

        private void stateButton_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            ToggleSelectedDownloadState();
        }

        private void ToggleSelectedDownloadState()
        {
            DownloadViewModel? viewModel = DownloadManager.GetDownloadViewModel(selected_id);
            if (viewModel != null)
            {
                if (viewModel.CurrentState == DownloadState.Completed)
                {
                    stateButton.IsEnabled = false;
                    return;
                }
                if (viewModel.IsWorking)
                {
                    DownloadManager.SetStop(viewModel);
                    this.PauseButton.Visibility = Visibility.Collapsed;
                }
                else
                {
                    DownloadManager.SetStart(viewModel);
                    this.PauseButton.Visibility = Visibility.Visible;
                }
            }
        }

        private void TopGrid_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if(e.LeftButton == MouseButtonState.Pressed)
                GlobalSupervisor.MainWindow.DragMove();
        }

        private void searchDownload_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            SearchBox.Focus();
            ApplySearchAndFilter();
        }

        private void ClearSearchBtn_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            SearchBox.Text = string.Empty;
            SearchBox.Focus();
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            searchDebounceTimer.Stop();
            searchDebounceTimer.Start();
        }

        private void FilterButton_MouseLeftButtonDown(object sender, MouseButtonEventArgs? e)
        {
            if (AllFilter.Visibility == Visibility.Visible)
                Filter_MouseLeftButtonDown(AllFilter, e);
            else if (AllRunningFilter.Visibility == Visibility.Visible)
                Filter_MouseLeftButtonDown(AllRunningFilter, e);
            else if (PausedFilter.Visibility == Visibility.Visible)
                Filter_MouseLeftButtonDown(PausedFilter, e);
            else
                Filter_MouseLeftButtonDown(CompletedFilter, e);
        }

        private void ShortcutsHint_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            GlobalSupervisor.MainWindow?.ShowShortcutsDialog();
        }

        public void CycleContainerCircular()
        {
            int count = ContainerManager.Containers.Count;
            if (count == 0)
                return;

            int currentIndex = ContainerManager.CurrentContainer != null
                ? ContainerManager.Containers.IndexOf(ContainerManager.CurrentContainer)
                : 0;

            int nextIndex = KeyboardHelper.GetNextCircularIndex(currentIndex, count);
            if (nextIndex >= 0 && nextIndex < count)
            {
                SelectContainer(ContainerManager.Containers[nextIndex]);
            }
        }

        private void NavigateSelection(int delta, bool toStart = false, bool toEnd = false)
        {
            int count = downloadscontainer.Items.Count;
            if (count == 0)
                return;

            int currentIndex = selectedDownload != null
                ? downloadscontainer.Items.IndexOf(selectedDownload)
                : -1;

            int targetIndex = toStart
                ? 0
                : toEnd
                    ? count - 1
                    : KeyboardHelper.GetNextListIndex(currentIndex, count, delta);

            if (targetIndex >= 0 && targetIndex < count &&
                downloadscontainer.Items[targetIndex] is DownloadViewModel target)
            {
                SelectDownloadRow(target, scrollIntoView: true);
                FocusDownloadList();
            }
        }

        private bool TryOpenNewDownloadFromClipboard()
        {
            try
            {
                if (!Clipboard.ContainsText())
                    return false;

                string rawText = Clipboard.GetText();
                List<string> urls = KeyboardHelper.ExtractUrls(rawText);
                if (urls.Count == 0)
                    return false;

                ContainerViewModel? targetContainer = ContainerManager.CurrentContainer;
                if (targetContainer == null)
                    return false;

                NewDownloadDialog dialog = urls.Count == 1
                    ? new NewDownloadDialog(urls[0], targetContainer)
                    : new NewDownloadDialog(urls, targetContainer);

                DialogManager.ShowDialog("New Download", dialog);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public void HandleKeyDown(KeyEventArgs e)
        {
            if (KeyboardHelper.IsOpenDropDownOrMenu())
                return;

            ModifierKeys modifiers = Keyboard.Modifiers;

            if (modifiers == ModifierKeys.Control && e.Key == Key.N)
            {
                DialogManager.ShowDialog("New Download", new NewDownloadDialog());
                e.Handled = true;
                return;
            }

            if (modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.N)
            {
                DialogManager.ShowDialog("", new NewContainerDialog());
                e.Handled = true;
                return;
            }

            if (modifiers == ModifierKeys.Control && e.Key == Key.F)
            {
                SearchBox.Focus();
                SearchBox.SelectAll();
                e.Handled = true;
                return;
            }

            if (modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.F)
            {
                FilterButton_MouseLeftButtonDown(FilterButton, null);
                e.Handled = true;
                return;
            }

            if (modifiers == ModifierKeys.Control && e.Key == Key.C)
            {
                if (KeyboardHelper.HasSelectedTextInFocusedInput())
                    return;

                CycleContainerCircular();
                e.Handled = true;
                return;
            }

            if (modifiers == ModifierKeys.Control && e.Key == Key.V)
            {
                if (KeyboardHelper.IsTextInputFocused())
                    return;

                TryOpenNewDownloadFromClipboard();
                e.Handled = true;
                return;
            }

            if (SearchBox.IsKeyboardFocusWithin)
            {
                if (e.Key == Key.Escape)
                {
                    if (!string.IsNullOrEmpty(SearchBox.Text))
                        SearchBox.Text = string.Empty;
                    else
                        FocusDownloadList();
                    e.Handled = true;
                    return;
                }

                if (e.Key == Key.Down)
                {
                    NavigateSelection(+1, toStart: GetSelectedDownload() == null);
                    e.Handled = true;
                    return;
                }

                if (e.Key == Key.Enter && downloadscontainer.Items.Count > 0)
                {
                    if (GetSelectedDownload() == null)
                        NavigateSelection(0, toStart: true);
                    else
                        FocusDownloadList();
                    e.Handled = true;
                    return;
                }

                return;
            }

            if (KeyboardHelper.IsTextInputFocused())
                return;

            DownloadViewModel? selected = GetSelectedDownload();

            if (modifiers == ModifierKeys.Control && selected != null)
            {
                switch (e.Key)
                {
                    case Key.U:
                        if (!string.IsNullOrWhiteSpace(selected.CurrentUrl))
                        {
                            Clipboard.SetText(selected.CurrentUrl);
                        }
                        e.Handled = true;
                        return;
                    case Key.I:
                        DialogManager.ShowDialog("Download Info", new DownloadInfoDialog(selected), DialogMode.InApp);
                        e.Handled = true;
                        return;
                    case Key.O:
                        if (selected.IsCompleted && !IOUtility.ShowInFolder(selected.FileSavePath, selected.CurrentSaveFileDirectory))
                        {
                            _ = DialogManager.ShowMessageBox(
                                "The destination file or folder could not be found.",
                                MessageLevel.Warning,
                                ButtonOrder.OK,
                                false);
                        }
                        e.Handled = true;
                        return;
                    case Key.E:
                        if (!selected.IsCompleted)
                        {
                            var settingsPage = new DownloadSettingsView(selected);
                            DialogManager.ShowDialog("Download Settings", settingsPage, DialogMode.InApp);
                        }
                        e.Handled = true;
                        return;
                }
            }

            if (modifiers == ModifierKeys.Alt && e.SystemKey == Key.Enter && selected != null)
            {
                DialogManager.ShowDialog("Download Info", new DownloadInfoDialog(selected), DialogMode.InApp);
                e.Handled = true;
                return;
            }

            if (modifiers != ModifierKeys.None)
                return;

            switch (e.Key)
            {
                case Key.Up:
                    NavigateSelection(-1);
                    e.Handled = true;
                    break;
                case Key.Down:
                    NavigateSelection(+1);
                    e.Handled = true;
                    break;
                case Key.Home:
                    NavigateSelection(0, toStart: true);
                    e.Handled = true;
                    break;
                case Key.End:
                    NavigateSelection(0, toEnd: true);
                    e.Handled = true;
                    break;
                case Key.Enter:
                    if (!KeyboardHelper.IsInteractiveControlFocused() && selected != null)
                    {
                        _ = ActivateDownloadAsync(selected);
                        e.Handled = true;
                    }
                    break;
                case Key.Space:
                    if (!KeyboardHelper.IsInteractiveControlFocused() && selected != null)
                    {
                        ToggleSelectedDownloadState();
                        e.Handled = true;
                    }
                    break;
                case Key.Delete:
                    if (selected != null)
                    {
                        _ = DeleteSelectedDownloadAsync();
                        e.Handled = true;
                    }
                    break;
                case Key.Escape:
                    if (selected != null)
                    {
                        ClearSelection();
                        e.Handled = true;
                    }
                    break;
            }
        }

        private bool MatchesCurrentFilter(DownloadViewModel v)
        {
            if (AllRunningFilter.Visibility == Visibility.Visible)
            {
                if (!v.IsWorking)
                    return false;
            }
            else if (PausedFilter.Visibility == Visibility.Visible)
            {
                if (v.IsWorking || v.IsCompleted)
                    return false;
            }
            else if (CompletedFilter.Visibility == Visibility.Visible)
            {
                if (!v.IsCompleted)
                    return false;
            }

            string query = SearchBox.Text?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(query))
            {
                if (!(v.DownloadName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
                    return false;
            }

            return true;
        }

        private void ApplySearchAndFilter()
        {
            var nodes = ContainerManager.CurrentContainer?.Nodes;
            if (nodes == null)
            {
                downloadscontainer.ItemsSource = null;
                return;
            }

            if (!ReferenceEquals(downloadscontainer.ItemsSource, nodes))
            {
                downloadscontainer.ItemsSource = nodes;
            }

            ICollectionView view = CollectionViewSource.GetDefaultView(nodes);
            if (view == null)
                return;

            bool filterRunning = AllRunningFilter.Visibility == Visibility.Visible;
            bool filterPaused = PausedFilter.Visibility == Visibility.Visible;
            bool filterCompleted = CompletedFilter.Visibility == Visibility.Visible;
            string query = SearchBox.Text?.Trim() ?? string.Empty;

            if (!filterRunning && !filterPaused && !filterCompleted && string.IsNullOrEmpty(query))
            {
                view.Filter = null;
            }
            else
            {
                view.Filter = item =>
                {
                    if (item is not DownloadViewModel v)
                        return false;
                    if (filterRunning && !v.IsWorking)
                        return false;
                    if (filterPaused && (v.IsWorking || v.IsCompleted))
                        return false;
                    if (filterCompleted && !v.IsCompleted)
                        return false;
                    if (!string.IsNullOrEmpty(query) &&
                        !(v.DownloadName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
                    {
                        return false;
                    }
                    return true;
                };
            }

            if (view is ICollectionViewLiveShaping liveShaping && liveShaping.CanChangeLiveFiltering)
            {
                bool statusFilterActive = filterRunning || filterPaused || filterCompleted;
                liveShaping.LiveFilteringProperties.Clear();
                if (statusFilterActive)
                {
                    liveShaping.LiveFilteringProperties.Add(nameof(DownloadViewModel.IsWorking));
                    liveShaping.LiveFilteringProperties.Add(nameof(DownloadViewModel.IsCompleted));
                }
                liveShaping.IsLiveFiltering = statusFilterActive;
            }
        }

        private void Filter_MouseLeftButtonDown(object sender, MouseButtonEventArgs? e)
        {
            if (sender is StackPanel stack)
            {
                AllFilter.Visibility = Visibility.Collapsed;
                AllRunningFilter.Visibility = Visibility.Collapsed;
                PausedFilter.Visibility = Visibility.Collapsed;
                CompletedFilter.Visibility = Visibility.Collapsed;

                switch (stack.Name)
                {
                    case "AllFilter":
                        AllRunningFilter.Visibility = Visibility.Visible;
                        break;
                    case "AllRunningFilter":
                        PausedFilter.Visibility = Visibility.Visible;
                        break;
                    case "PausedFilter":
                        CompletedFilter.Visibility = Visibility.Visible;
                        break;
                    case "CompletedFilter":
                        AllFilter.Visibility = Visibility.Visible;
                        break;
                }

                ApplySearchAndFilter();
            }
        }
    }
    #endregion
}

