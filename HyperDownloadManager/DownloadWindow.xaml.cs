using System;
using System.Windows;
using System.Windows.Input;
using HyperDownloadManager.Dialogs.MessageBoxDialog;
using HyperDownloadManager.Log;
using HyperDownloadManager.Utils;
using HyperDownloadManager.ViewModels.Download;
using HyperDownloadManager.Views.Pages.Download;

namespace HyperDownloadManager
{
    /// <summary>
    /// Interaction logic for DownloadWindow.xaml
    /// </summary>
    public partial class DownloadWindow : Window
    {
        public DownloadViewModel model { get; private set; }

        public DownloadWindow(DownloadViewModel viewModel)
        {
            if (viewModel == null)
                throw new ArgumentNullException("DownloadViewModel was null");

            InitializeComponent();
            DwmHelper.Attach(this);
            this.model = viewModel;
            if (this.model.DownloadName != null)
                this.Title = this.model.DownloadName;
        }

        public DownloadWindow(string title)
        {
            InitializeComponent();
            DwmHelper.Attach(this);
            this.model = new DownloadViewModel();
            this.Title = title;
        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            try
            {
                if (this.model.DetailPage is DownloadDetailView detailPage)
                {
                    this.model.IsSeparateWindowOpen = false;
                    this.model.DownloadWindow = null;
                    this.MainFrame.Content = null;
                    detailPage.NewWindow.Visibility = Visibility.Visible;
                    detailPage.BackToMain.Visibility = Visibility.Visible;
                    if (GlobalSupervisor.MainWindow?.mainFrame.Content != detailPage)
                    {
                        this.model.ReleaseDetailPage();
                    }
                }
            }
            catch (Exception ex)
            {
                LogManager.Log(MessageLevel.Warning, LogSection.Download, ex.Message, true);
            }
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            this.model.DetailPage?.HandleKeyDown(e);
        }
    }
}
