using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HyperDownloadManager.ViewModels.Settings;

namespace HyperDownloadManager.Views.Pages.Setting
{
    /// <summary>
    /// Interaction logic for ThemeSettingsView.xaml
    /// </summary>
    public partial class ThemeSettingsView : Page
    {
        ThemeSettingsViewModel model = new ThemeSettingsViewModel();

        public ThemeSettingsView(ThemeSettingsViewModel viewModel)
        {
            InitializeComponent();
            this.model = viewModel;
            this.DataContext = model;
            UpdateSelectionUI();
        }

        private void UpdateSelectionUI()
        {
            bool isDark = this.model.ThemeMode == HDMTheme.Dark;
            darkActiveBadge.Visibility = isDark ? Visibility.Visible : Visibility.Collapsed;
            lightActiveBadge.Visibility = isDark ? Visibility.Collapsed : Visibility.Visible;

            var accent = Application.Current?.TryFindResource("PrimaryBrush") as Brush ?? Brushes.RoyalBlue;
            var border = Application.Current?.TryFindResource("BorderBrush") as Brush ?? Brushes.Gray;

            night.BorderBrush = isDark ? accent : border;
            day.BorderBrush = isDark ? border : accent;
        }

        private void night_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            this.model.ThemeMode = HDMTheme.Dark;
            this.model.ApplyTheme();
            UpdateSelectionUI();
            SettingSupervisor.SaveThemeSettings();
        }

        private void day_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            this.model.ThemeMode = HDMTheme.Light;
            this.model.ApplyTheme();
            UpdateSelectionUI();
            SettingSupervisor.SaveThemeSettings();
        }
    }
}
