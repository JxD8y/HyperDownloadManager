using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace HyperDownloadManager.Dialogs
{
    public partial class ShortcutsDialog : Page
    {
        public ShortcutsDialog()
        {
            InitializeComponent();
        }

        private void CloseButton_Click(object sender, MouseButtonEventArgs e)
        {
            GlobalSupervisor.MainWindow?.CloseDialog();
        }

        private void CloseBtn_Click(object sender, RoutedEventArgs e)
        {
            GlobalSupervisor.MainWindow?.CloseDialog();
        }
    }
}
