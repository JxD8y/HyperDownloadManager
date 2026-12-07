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
        public DownloadViewModel model { get; private set; } = new DownloadViewModel();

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
            this.Title = title;
        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            try
            {
                if (this.model.DetailPage is DownloadDetailView)
                {
                    this.model.IsSeparateWindowOpen = false;
                    this.model.DetailPage.NewWindow.Visibility = Visibility.Visible;
                    this.model.DetailPage.BackToMain.Visibility = Visibility.Visible;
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
