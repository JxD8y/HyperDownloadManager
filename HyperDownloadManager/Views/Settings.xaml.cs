using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HyperDownloadManager.Dialogs.MessageBoxDialog;
using HyperDownloadManager.Log;
using HyperDownloadManager.Views.Pages.Setting;

namespace HyperDownloadManager.Views
{
    /// <summary>
    /// Interaction logic for Settings.xaml
    /// </summary>
    public partial class Settings : Page
    {
        public Settings()
        {
            InitializeComponent();
            this.settingFrame.Content = GlobalSupervisor.GeneralSettingPage;
            UpdateLabelsColor();
            General.Foreground = (Brush)App.Current.Resources["PrimaryBrush"];
        }

        public void UpdateLabelsColor()
        {
            foreach (var child in Toppanel_stack.Children)
            {
                if (child is Label label)
                    label.Foreground = (Brush)App.Current.Resources["MutedForegroundBrush"];
            }
        }

        public void Settings_MouseLeftButtonDown(object sender, MouseButtonEventArgs? e)
        {
            try
            {
                Label sndLabel = (Label)sender;
                UpdateLabelsColor();
                sndLabel.Foreground = (Brush)App.Current.Resources["PrimaryBrush"];
                switch (sndLabel.Name)
                {
                    case "General":
                        settingFrame.Content = GlobalSupervisor.GeneralSettingPage;
                        ControlPanel.Visibility = Visibility.Visible;
                        break;
                    case "Theme":
                        settingFrame.Content = GlobalSupervisor.ThemeSettingsPage;
                        ControlPanel.Visibility = Visibility.Collapsed;
                        break;
                    case "Network":
                        settingFrame.Content = GlobalSupervisor.NetworkSettingPage;
                        ControlPanel.Visibility = Visibility.Visible;
                        break;
                }
            }
            catch
            {
                LogManager.Log(MessageLevel.Warning, LogSection.Setting, "Cannot switch pages");
            }
        }

        private void RestoreButton_Click(object sender, RoutedEventArgs e)
        {
            if (settingFrame.Content is GeneralSettingsView)
                GlobalSupervisor.GeneralSettingPage?.Restore();
            if (settingFrame.Content is NetworkSettingsView)
                GlobalSupervisor.NetworkSettingPage?.Restore();
        }

        private void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            if (settingFrame.Content is GeneralSettingsView)
                GlobalSupervisor.GeneralSettingPage?.Save();
            if (settingFrame.Content is NetworkSettingsView)
                GlobalSupervisor.NetworkSettingPage?.Save();
        }

        private void CloseButton_Click(object sender, MouseButtonEventArgs e)
        {
            GlobalSupervisor.MainWindow?.CloseDialog();
        }

        private void Page_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (Keyboard.Modifiers != ModifierKeys.Control)
                return;

            switch (e.Key)
            {
                case Key.D1:
                case Key.NumPad1:
                    Settings_MouseLeftButtonDown(General, null);
                    e.Handled = true;
                    break;
                case Key.D2:
                case Key.NumPad2:
                    Settings_MouseLeftButtonDown(Network, null);
                    e.Handled = true;
                    break;
                case Key.D3:
                case Key.NumPad3:
                    Settings_MouseLeftButtonDown(Theme, null);
                    e.Handled = true;
                    break;
                case Key.S:
                    if (ControlPanel.Visibility == Visibility.Visible)
                    {
                        SaveButton_Click(this, new RoutedEventArgs());
                        e.Handled = true;
                    }
                    break;
            }
        }
    }
}
