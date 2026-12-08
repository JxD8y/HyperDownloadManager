using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HyperDownloadManager.Dialogs;
using HyperDownloadManager.Dialogs.DownloadDialog;
using HyperDownloadManager.Dialogs.MessageBoxDialog;
using HyperDownloadManager.Log;
using HyperDownloadManager.Utils;
using HyperDownloadManager.ViewModels.Download;
using HyperDownloadManager.ViewModels.Download.Container;

namespace HyperDownloadManager
{
    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// </summary>
    public partial class MainWindow : Window
    {
        ContainerViewModel? containerView;
        public MainWindow()
        {
            InitializeComponent();
            DwmHelper.Attach(this);

            LogManager.OnLogAdd += LogManager_OnLogAdd;
            GlobalSupervisor.MainWindow = this;
            GlobalSupervisor.ThemeSettingsViewModel?.ApplyTheme();
            this.mainFrame.Content = GlobalSupervisor.DownloadPage;

            if (!GlobalSupervisor.UnderDebug)
            {
                if (GlobalSupervisor.GeneralSettingsViewModel.RunInBack)
                {
                    HDMNotifyIcon.Visibility = Visibility.Visible;
                }
                else
                {
                    HDMNotifyIcon.Visibility = Visibility.Collapsed;
                }
            }

            NetworkUtility.OnNetworkConnectivityChanged += NetworkWatchDog_OnNetworkConnectivityChanged;
            NetworkUtility.StartNetworkConnectivityObservation();
            this.DataContext = GlobalSupervisor.MainViewModel;
            this.Topmost = GlobalSupervisor.GeneralSettingsViewModel.TopMost;
            this.AllowDrop = GlobalSupervisor.GeneralSettingsViewModel.AllowDrag;
        }

        private LogViewModel? latestPendingLog;
        private int logTickerQueued = 0;

        private void LogManager_OnLogAdd(LogViewModel lvm)
        {
            if (!GlobalSupervisor.GeneralSettingsViewModel.LogInMain)
                return;

            System.Threading.Volatile.Write(ref latestPendingLog, lvm);
            if (System.Threading.Interlocked.CompareExchange(ref logTickerQueued, 1, 0) != 0)
                return;

            var dispatcher = this.Dispatcher;
            if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                return;

            dispatcher.BeginInvoke(() =>
            {
                System.Threading.Interlocked.Exchange(ref logTickerQueued, 0);
                LogViewModel? latest = System.Threading.Volatile.Read(ref latestPendingLog);
                if (latest != null && GlobalSupervisor.GeneralSettingsViewModel.LogInMain)
                    LastLoglabel.Content = $"{latest.AccureTime}: {latest.Log}";
            }, System.Windows.Threading.DispatcherPriority.Background);
        }

        #region NotifyIcon
        private void HDMNotifyIcon_TrayMouseDoubleClick(object sender, RoutedEventArgs e)
        {
            this.Show();
        }

        private void NotifyIconContext_Opened(object sender, RoutedEventArgs e)
        {
            HDMNotifyIcon.ContextMenu.Items.Clear();
            int shown = 0;
            foreach (var itm in DownloadManager.Running)
            {
                if (itm.IsWorking && !itm.IsCompleted)
                {
                    MenuItem menuItem = new MenuItem();
                    menuItem.Header = $"{itm.CurrentPercent:0.0}% {itm.CurrentFileName}";
                    menuItem.Tag = itm.Id;
                    menuItem.Click += DownloadMenuItem_Click;
                    HDMNotifyIcon.ContextMenu.Items.Add(menuItem);
                    if (++shown >= 25)
                        break;
                }
            }
            MenuItem closeMenuItem = new MenuItem();
            closeMenuItem.Header = "Close App";
            closeMenuItem.Click += AppCloseItem_Click;
            Separator sp = new Separator();
            HDMNotifyIcon.ContextMenu.Items.Add(sp);
            HDMNotifyIcon.ContextMenu.Items.Add(closeMenuItem);
        }

        private async void AppCloseItem_Click(object sender, RoutedEventArgs e)
        {
            string NonResume = "";
            int nonResumeCount = 0;
            bool running = false;
            foreach (DownloadViewModel viewModel in DownloadManager.Running)
            {
                if (!viewModel.IsWorking)
                    continue;
                running = true;
                if (!viewModel.ResumeSupport)
                {
                    nonResumeCount++;
                    if (nonResumeCount <= 10)
                        NonResume += viewModel.DownloadName + "\n";
                }
            }
            if (nonResumeCount > 10)
                NonResume += $"...and {nonResumeCount - 10} more\n";

            this.Show();

            if (NonResume != "")
            {
                MessageBoxStatus? result = await DialogManager.ShowMessageBox($"these downloads cannot be resumed again: {NonResume}\nAre you sure to close the application?", Dialogs.MessageBoxDialog.MessageLevel.Warning, Dialogs.MessageBoxDialog.ButtonOrder.YESNO, true);
                if (result != null && result == MessageBoxStatus.YES)
                {
                    System.Windows.Application.Current.Shutdown(0);
                }
            }
            else if (running)
            {
                MessageBoxStatus? result = await DialogManager.ShowMessageBox("There are some downloads running\nare you sure to close the application?", Dialogs.MessageBoxDialog.MessageLevel.Warning, Dialogs.MessageBoxDialog.ButtonOrder.YESNO, true);
                if (result != null && result == MessageBoxStatus.YES)
                {
                    System.Windows.Application.Current.Shutdown(0);
                }
            }
            else
            {
                MessageBoxStatus? result = await DialogManager.ShowMessageBox("Are you sure to close the application?", Dialogs.MessageBoxDialog.MessageLevel.Warning, Dialogs.MessageBoxDialog.ButtonOrder.YESNO, true);
                if (result != null && result == MessageBoxStatus.YES)
                {
                    System.Windows.Application.Current.Shutdown(0);
                }
            }
        }

        private void DownloadMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem item)
            {
                int id = (int)(item.Tag);
                DownloadViewModel? downloadViewModel = DownloadManager.GetDownloadViewModel(id);
                if (downloadViewModel != null && !downloadViewModel.IsSeparateWindowOpen)
                {
                    var detailPage = downloadViewModel.GetOrCreateDetailPage();
                    DownloadWindow sp = new DownloadWindow(downloadViewModel);
                    sp.MainFrame.Content = detailPage;
                    detailPage.NewWindow.Visibility = Visibility.Collapsed;
                    detailPage.BackToMain.Visibility = Visibility.Collapsed;
                    downloadViewModel.IsSeparateWindowOpen = true;
                    downloadViewModel.DownloadWindow = sp;
                    sp.Show();
                }
            }
        }

        private void NetworkWatchDog_OnNetworkConnectivityChanged(object? sender, bool e)
        {
            if (GlobalSupervisor.GeneralSettingsViewModel.NotifyOnState)
            {
                this.Dispatcher.Invoke(() =>
                {
                    if (e)
                        netoff.Visibility = Visibility.Collapsed;
                    else
                        netoff.Visibility = Visibility.Visible;
                });
            }
        }
        #endregion

        public void ShowDialog(Page? Dialog)
        {
            if (Dialog != null)
            {
                ItemContainer.Visibility = Visibility.Visible;
                mainframelayer.Visibility = Visibility.Visible;
                mainFrame.Opacity = 0.45;
                mainFrame.IsEnabled = false;
                ItemContainer.Content = Dialog;
                Dispatcher.BeginInvoke(() =>
                {
                    if (ItemContainer.Visibility == Visibility.Visible)
                    {
                        Dialog.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
                    }
                }, System.Windows.Threading.DispatcherPriority.Input);
            }
        }

        public void ShowShortcutsDialog()
        {
            ShowDialog(new ShortcutsDialog());
        }

        private bool isClosingDialog;

        public void CloseDialog()
        {
            CloseDialog(this, null);
        }

        public void CloseDialog(object sender, MouseButtonEventArgs? e)
        {
            if (isClosingDialog)
                return;

            isClosingDialog = true;
            try
            {
                if (ItemContainer.Content is MessageBoxDialogView msgBox &&
                    msgBox.DialogViewModel != null &&
                    msgBox.DialogViewModel.messageBoxStatus == MessageBoxStatus.NONE)
                {
                    msgBox.HandleCancelOrClose();
                }

                if (DialogManager.CurrentDialog != null &&
                    DialogManager.CurrentDialog.DialogContent == ItemContainer.Content)
                {
                    DialogManager.CurrentDialog = null;
                }

                ItemContainer.Visibility = Visibility.Collapsed;
                mainframelayer.Visibility = Visibility.Collapsed;
                ItemContainer.Content = null;
                mainFrame.Opacity = 1;
                mainFrame.IsEnabled = true;

                RestoreMainPageFocus();
            }
            finally
            {
                isClosingDialog = false;
            }
        }

        private void RestoreMainPageFocus()
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (ItemContainer.Visibility == Visibility.Visible)
                    return;

                if (mainFrame.Content is Views.Downloads downloadsPage)
                {
                    downloadsPage.FocusDownloadList();
                }
                else if (mainFrame.Content is Page activePage)
                {
                    activePage.Focus();
                }
            }, System.Windows.Threading.DispatcherPriority.Input);
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            RestoreMainPageFocus();
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (ItemContainer.Visibility == Visibility.Visible)
            {
                if (e.Key == Key.Escape && !KeyboardHelper.IsOpenDropDownOrMenu())
                {
                    if (ItemContainer.Content is MessageBoxDialogView msgBox)
                        msgBox.HandleCancelOrClose();
                    else
                        CloseDialog();

                    e.Handled = true;
                }
                return;
            }

            if (e.Key == Key.F1)
            {
                ShowShortcutsDialog();
                e.Handled = true;
                return;
            }

            ModifierKeys modifiers = Keyboard.Modifiers;
            if (modifiers == ModifierKeys.Control)
            {
                if (e.Key == Key.OemComma)
                {
                    ShowDialog(GlobalSupervisor.SettingsPage);
                    e.Handled = true;
                    return;
                }
                if (e.Key == Key.L)
                {
                    ShowDialog(GlobalSupervisor.LogPage);
                    e.Handled = true;
                    return;
                }
            }

            if (mainFrame.Content is Views.Downloads downloadsPage)
            {
                downloadsPage.HandleKeyDown(e);
            }
            else if (mainFrame.Content is Views.Pages.Download.DownloadDetailView detailView)
            {
                detailView.HandleKeyDown(e);
            }
        }

        private void InfoMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem menu)
            {
                switch (menu.Name)
                {
                    case "SettingMenuItem":
                        ShowDialog(GlobalSupervisor.SettingsPage);
                        break;
                    case "LogsMenuItem":
                        ShowDialog(GlobalSupervisor.LogPage);
                        break;
                    case "ShortcutsMenuItem":
                        ShowShortcutsDialog();
                        break;
                    case "AboutMenuItem":
                        ShowDialog(GlobalSupervisor.InfoPage);
                        break;
                }
            }
        }

        private void QuickNavButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn)
            {
                switch (btn.Name)
                {
                    case "QuickSettingsButton":
                        ShowDialog(GlobalSupervisor.SettingsPage);
                        break;
                    case "QuickLogsButton":
                        ShowDialog(GlobalSupervisor.LogPage);
                        break;
                    case "QuickShortcutsButton":
                        ShowShortcutsDialog();
                        break;
                    case "QuickInfoButton":
                        ShowDialog(GlobalSupervisor.InfoPage);
                        break;
                }
            }
        }

        #region DragDrop
        bool prevIsEmpty = false;

        private void Window_DragEnter(object sender, DragEventArgs e)
        {
            containerView = ContainerManager.CurrentContainer;
            if (containerView != null)
            {
                prevIsEmpty = ContainerManager.CurrentContainer?.IsEmpty ?? false;
                if (GlobalSupervisor.GeneralSettingsViewModel.AllowDrag && mainFrame.IsEnabled)
                {
                    if (e.Data.GetDataPresent(typeof(string)))
                    {
                        if (ContainerManager.CurrentContainer != null)
                            ContainerManager.CurrentContainer.IsEmpty = false;
                        e.Effects = DragDropEffects.Link;
                        DragNotifier.Visibility = Visibility.Visible;
                        this.dragContainerName.Content = containerView.Name;
                    }
                }
            }
        }

        private void Window_Drop(object sender, DragEventArgs e)
        {
            if (GlobalSupervisor.GeneralSettingsViewModel.AllowDrag && containerView != null && mainFrame.IsEnabled)
            {
                if (e.Data.GetDataPresent(typeof(string)))
                {
                    if (ContainerManager.CurrentContainer != null)
                        ContainerManager.CurrentContainer.IsEmpty = prevIsEmpty;
                    e.Effects = DragDropEffects.Link;
                    string Url = (string)e.Data.GetData(typeof(string));
                    DragNotifier.Visibility = Visibility.Collapsed;
                    if (NetworkUtility.isUrl(Url))
                        DialogManager.ShowDialog("New Download", new NewDownloadDialog(Url, containerView));
                }
            }
        }

        private void Window_DragLeave(object sender, DragEventArgs e)
        {
            if (GlobalSupervisor.GeneralSettingsViewModel.AllowDrag && mainFrame.IsEnabled)
            {
                if (sender is Window)
                {
                    if (ContainerManager.CurrentContainer != null)
                        ContainerManager.CurrentContainer.IsEmpty = prevIsEmpty;
                    e.Effects = DragDropEffects.None;
                    DragNotifier.Visibility = Visibility.Collapsed;
                }
            }
        }
        #endregion

        private async void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (!GlobalSupervisor.GeneralSettingsViewModel.RunInBack)
            {
                string NonResume = "";
                int nonResumeCount = 0;
                bool running = false;
                foreach (DownloadViewModel viewModel in DownloadManager.Running)
                {
                    if (!viewModel.IsWorking)
                        continue;
                    running = true;
                    if (!viewModel.ResumeSupport)
                    {
                        nonResumeCount++;
                        if (nonResumeCount <= 10)
                            NonResume += viewModel.DownloadName + "\n";
                    }
                }
                if (nonResumeCount > 10)
                    NonResume += $"...and {nonResumeCount - 10} more\n";

                if (NonResume != "")
                {
                    MessageBoxStatus? result = await DialogManager.ShowMessageBox($"these downloads cannot be resumed again: {NonResume}\nAre you sure to close the application?", Dialogs.MessageBoxDialog.MessageLevel.Warning, Dialogs.MessageBoxDialog.ButtonOrder.YESNO, true);
                    if (result != null && result == MessageBoxStatus.YES)
                    {
                        System.Windows.Application.Current.Shutdown(0);
                    }
                }
                else if (running)
                {
                    MessageBoxStatus? result = await DialogManager.ShowMessageBox("There are some downloads running\nare you sure to close the application?", Dialogs.MessageBoxDialog.MessageLevel.Warning, Dialogs.MessageBoxDialog.ButtonOrder.YESNO, true);
                    if (result != null && result == MessageBoxStatus.YES)
                    {
                        System.Windows.Application.Current.Shutdown(0);
                    }
                }
                else
                {
                    MessageBoxStatus? result = await DialogManager.ShowMessageBox("Are you sure to close the application?", Dialogs.MessageBoxDialog.MessageLevel.Warning, Dialogs.MessageBoxDialog.ButtonOrder.YESNO, true);
                    if (result != null && result == MessageBoxStatus.YES)
                    {
                        System.Windows.Application.Current.Shutdown(0);
                    }
                }
                e.Cancel = true;
            }
            else if (this.HDMNotifyIcon.Visibility != Visibility.Collapsed)
            {
                this.Hide();
                e.Cancel = true;
            }
            else
            {
                System.Windows.Application.Current.Shutdown(0);
            }
        }
    }
}
