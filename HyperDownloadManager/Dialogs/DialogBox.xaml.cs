using System.Windows;
using HyperDownloadManager.Utils;

namespace HyperDownloadManager.Dialogs
{
    /// <summary>
    /// Interaction logic for DialogBox.xaml
    /// </summary>
    public partial class DialogBox : Window
    {
        public DialogBox(string title)
        {
            InitializeComponent();
            DwmHelper.Attach(this);
            this.Title = title;
        }
    }
}
