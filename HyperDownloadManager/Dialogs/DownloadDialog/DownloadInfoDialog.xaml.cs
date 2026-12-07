using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using HyperDownloadManager.Dialogs.MessageBoxDialog;
using HyperDownloadManager.Utils;
using HyperDownloadManager.ViewModels.Download;

namespace HyperDownloadManager.Dialogs.DownloadDialog
{
    public partial class DownloadInfoDialog : Page
    {
        private readonly DownloadViewModel model;

        public DownloadInfoDialog(DownloadViewModel viewModel)
        {
            model = viewModel;
            InitializeComponent();
            DataContext = model;

            FileIcon.Source = model.Icon;
            FileNameText.Text = string.IsNullOrWhiteSpace(model.CurrentFileName)
                ? "Unknown file"
                : model.CurrentFileName;
            UrlBox.Text = model.CurrentUrl;
            PathBox.Text = model.FileSavePath ?? string.Empty;
            CreatedDateText.Text = model.CreationDate.ToString("yyyy-MM-dd HH:mm");

            FileSizeText.Text = model.FileSize.OriginData > 0
                ? $"{model.FileSize.DataValue:0.00} {model.FileSize.DataUnit}"
                : "Unknown";
        }

        private void CopyUrlBtn_Click(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrWhiteSpace(model.CurrentUrl))
            {
                Clipboard.SetText(model.CurrentUrl);
                CopyUrlLabel.Text = "Copied";
            }
        }

        private async void ShowInFolderBtn_Click(object sender, RoutedEventArgs e)
        {
            if (!IOUtility.ShowInFolder(model.FileSavePath, model.CurrentSaveFileDirectory))
            {
                await DialogManager.ShowMessageBox(
                    "The destination file or folder could not be found.",
                    MessageLevel.Warning,
                    ButtonOrder.OK,
                    false);
            }
        }

        private async void OpenFileBtn_Click(object sender, RoutedEventArgs e)
        {
            if (!IOUtility.OpenFile(model.FileSavePath))
            {
                MessageBoxStatus? res = await DialogManager.ShowMessageBox(
                    "File not found at the saved location.\nOpen containing folder instead?",
                    MessageLevel.Warning,
                    ButtonOrder.YESNO,
                    false);
                if (res == MessageBoxStatus.YES)
                {
                    IOUtility.ShowInFolder(model.FileSavePath, model.CurrentSaveFileDirectory);
                }
            }
        }

        private void CloseBtn_Click(object sender, RoutedEventArgs e)
        {
            DialogManager.Close();
        }
    }
}
