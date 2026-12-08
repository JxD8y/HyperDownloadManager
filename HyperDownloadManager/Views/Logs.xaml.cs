using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms;
using System.Windows.Input;
using HyperDownloadManager.Dialogs;
using HyperDownloadManager.Dialogs.MessageBoxDialog;
using HyperDownloadManager.Log;

namespace HyperDownloadManager.Views
{
    /// <summary>
    /// Interaction logic for Logs.xaml
    /// </summary>
    public partial class Logs : Page
    {
        private readonly ObservableCollection<LogViewModel> logItems = new ObservableCollection<LogViewModel>();
        private readonly object pendingLock = new object();
        private readonly List<LogViewModel> pendingUiLogs = new List<LogViewModel>();
        private int uiFlushQueued = 0;

        public Logs()
        {
            InitializeComponent();
            Loglist.ItemsSource = logItems;
            Loaded += Logs_Loaded;
            Unloaded += Logs_Unloaded;
        }

        private void Logs_Loaded(object sender, RoutedEventArgs e)
        {
            LogManager.OnLogAdd -= LogViewer_Updater;
            LogManager.OnLogAdd += LogViewer_Updater;

            lock (pendingLock)
            {
                pendingUiLogs.Clear();
            }
            Interlocked.Exchange(ref uiFlushQueued, 0);

            logItems.Clear();
            foreach (LogViewModel entry in LogManager.GetLogsSnapshot())
            {
                logItems.Add(entry);
            }
        }

        private void Logs_Unloaded(object sender, RoutedEventArgs e)
        {
            LogManager.OnLogAdd -= LogViewer_Updater;
            lock (pendingLock)
            {
                pendingUiLogs.Clear();
            }
            Interlocked.Exchange(ref uiFlushQueued, 0);
            logItems.Clear();
        }

        public void LogViewer_Updater(LogViewModel lv)
        {
            lock (pendingLock)
            {
                pendingUiLogs.Add(lv);
            }

            if (Interlocked.CompareExchange(ref uiFlushQueued, 1, 0) != 0)
                return;

            var dispatcher = this.Dispatcher;
            if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                return;

            dispatcher.BeginInvoke(() =>
            {
                Interlocked.Exchange(ref uiFlushQueued, 0);
                if (!IsLoaded)
                {
                    lock (pendingLock)
                    {
                        pendingUiLogs.Clear();
                    }
                    return;
                }

                List<LogViewModel> batch;
                lock (pendingLock)
                {
                    if (pendingUiLogs.Count == 0)
                        return;
                    batch = new List<LogViewModel>(pendingUiLogs);
                    pendingUiLogs.Clear();
                }

                foreach (LogViewModel item in batch)
                {
                    logItems.Add(item);
                }

                const int maxVisible = 5000;
                while (logItems.Count > maxVisible)
                {
                    logItems.RemoveAt(0);
                }
            }, System.Windows.Threading.DispatcherPriority.Background);
        }

        private async void DeleteCurrentLog_Click(object sender, RoutedEventArgs e)
        {
            if (await DialogManager.ShowMessageBox("Do you want to clear all logs?", MessageLevel.Warning, ButtonOrder.YESNO, true) == MessageBoxStatus.YES)
            {
                if (LogManager.GetLogsSnapshot().Count == 0)
                {
                    await DialogManager.ShowMessageBox("No log to remove.", MessageLevel.Info, ButtonOrder.OK, true);
                    return;
                }

                bool cleared = await LogManager.ClearAllLogsAsync();
                lock (pendingLock)
                {
                    pendingUiLogs.Clear();
                }
                logItems.Clear();

                if (!cleared)
                {
                    System.Windows.MessageBox.Show("Fail to Remove Log File", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }

        private async void SaveLogs_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                SaveFileDialog _ps = new SaveFileDialog
                {
                    Title = "Save Logs into File",
                    Filter = "CSV / Log Files (*.csv;*.log;*.txt)|*.csv;*.log;*.txt|All Files (*.*)|*.*"
                };

                if (_ps.ShowDialog() == DialogResult.OK)
                {
                    List<LogViewModel> snapshot = LogManager.GetLogsSnapshot();
                    string filePath = _ps.FileName;
                    await Task.Run(() =>
                    {
                        using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.Read);
                        using var writer = new StreamWriter(fs, Encoding.UTF8);
                        foreach (LogViewModel lvm in snapshot)
                        {
                            writer.WriteLine($"{lvm.logLevel},{lvm.logsection},{lvm.AccureTime:O},{lvm.Log}");
                        }
                    });
                }
            }
            catch (Exception ex)
            {
                await DialogManager.ShowMessageBox($"LogSave Error:\n{ex.Message}", MessageLevel.Info, ButtonOrder.OK, true);
            }
        }

        private void CloseButton_Click(object sender, MouseButtonEventArgs e)
        {
            GlobalSupervisor.MainWindow?.CloseDialog();
        }
    }
}
