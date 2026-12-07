using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HyperDownloadManager.Dialogs.MessageBoxDialog;
using HyperDownloadManager.Utils;
using HyperDownloadManager.ViewModels.DataUnit;
using HyperDownloadManager.ViewModels.Download;

namespace HyperDownloadManager.Dialogs.DownloadDialog
{
    /// <summary>
    /// Interaction logic for DownloadFinishedDialog.xaml
    /// </summary>
    public partial class DownloadFinishedDialog : Page
    {
        private readonly DownloadViewModel model;

        public DownloadFinishedDialog(DownloadViewModel viewModel)
        {
            this.model = viewModel ?? new DownloadViewModel();
            InitializeComponent();

            string fullName = string.IsNullOrWhiteSpace(model.CurrentFileName)
                ? "Unknown file"
                : model.CurrentFileName;

            this.FileName.Text = fullName;
            this.FileName.ToolTip = fullName;
            this.SaveDirSummaryText.Text = string.IsNullOrWhiteSpace(model.CurrentSaveFileDirectory)
                ? string.Empty
                : model.CurrentSaveFileDirectory;
            this.SaveDirSummaryText.ToolTip = model.FileSavePath;

            this.path.Text = model.FileSavePath ?? string.Empty;
            this.Url.Text = model.CurrentUrl;
            this.FileIcon.Source = model.Icon;

            if (model.FileSize.OriginData > 0)
            {
                this.FileSize.Text = model.FileSize.DataValue.ToString("0.00");
                this.filesizeunit.Text = model.FileSize.DataUnit.ToString();
            }
            else
            {
                this.FileSize.Text = "Unknown";
                this.filesizeunit.Text = string.Empty;
            }

            this.ServerHostText.Text = string.IsNullOrWhiteSpace(model.ServerName) ? "-" : model.ServerName;
            this.ServerHostText.ToolTip = this.ServerHostText.Text;

            TimeSpan elapsed = model.ElapsedTime;
            this.ElapsedTimeText.Text = elapsed.TotalHours >= 1
                ? elapsed.ToString(@"hh\:mm\:ss")
                : elapsed.ToString(@"mm\:ss");

            if (model.FileSize.OriginData > 0 && elapsed.TotalSeconds >= 0.1)
            {
                long bytesPerSec = (long)(model.FileSize.OriginData / elapsed.TotalSeconds);
                if (GlobalSupervisor.GeneralSettingsViewModel?.UseBit == true)
                    bytesPerSec *= 8;
                var avgVal = new UnitValue(bytesPerSec);
                this.AvgSpeedText.Text = $"{avgVal.DataValue:0.00} {avgVal.DataUnit}/s";
            }
            else
            {
                this.AvgSpeedText.Text = "-";
            }
        }

        private void Page_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                CloseDialogWindow();
                e.Handled = true;
            }
        }

        private void CopyUrlBtn_Click(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrWhiteSpace(model.CurrentUrl))
            {
                Clipboard.SetText(model.CurrentUrl);
                CopyUrlLabel.Text = "Copied";
            }
        }

        private async void openFile_Click(object sender, RoutedEventArgs e)
        {
            if (!IOUtility.OpenFile(model.FileSavePath))
            {
                MessageBoxStatus? res = await DialogManager.ShowMessageBox(
                    "File not found at the saved location.\nOpen containing folder instead?",
                    MessageLevel.Warning,
                    ButtonOrder.YESNO,
                    true);
                if (res == MessageBoxStatus.YES)
                {
                    IOUtility.ShowInFolder(model.FileSavePath, model.CurrentSaveFileDirectory);
                }
            }
        }

        private async void openFolder_Click(object sender, RoutedEventArgs e)
        {
            if (!IOUtility.ShowInFolder(model.FileSavePath, model.CurrentSaveFileDirectory))
            {
                await DialogManager.ShowMessageBox(
                    "The destination file or folder could not be found.",
                    MessageLevel.Warning,
                    ButtonOrder.OK,
                    true);
            }
        }

        private void CloseBtn_Click(object sender, RoutedEventArgs e)
        {
            CloseDialogWindow();
        }

        private void CloseDialogWindow()
        {
            Window? hostWindow = Window.GetWindow(this);
            if (hostWindow is DialogBox)
                hostWindow.Close();
            else
                DialogManager.Close();
        }
    }
}
