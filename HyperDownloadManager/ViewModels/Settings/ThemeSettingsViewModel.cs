using System;
using System.Windows;
using HyperDownloadManager.Dialogs;
using HyperDownloadManager.Utils;
using LiteDB;

namespace HyperDownloadManager.ViewModels.Settings
{
    public class ThemeSettingsViewModel : ViewModel
    {
        private HDMTheme theme = HDMTheme.Dark;

        public static event EventHandler? OnThemeChanged;

        public ThemeSettingsViewModel()
        {
            this.ThemeMode = HDMTheme.Dark;
            this.Id = new BsonValue(Guid.NewGuid());
        }

        public HDMTheme ThemeMode
        {
            get { return theme; }
            set { theme = value; OnPropertyChanged(); }
        }

        [BsonId]
        public BsonValue? Id { get; set; }

        public async void ApplyTheme()
        {
            try
            {
                var targetSource = this.ThemeMode == HDMTheme.Light
                    ? new Uri("Themes/LightTheme.xaml", UriKind.Relative)
                    : new Uri("Themes/DarkTheme.xaml", UriKind.Relative);

                var merged = Application.Current.Resources.MergedDictionaries;

                // Replace existing theme dictionary cleanly instead of stacking duplicates
                for (int i = merged.Count - 1; i >= 0; i--)
                {
                    var src = merged[i].Source?.OriginalString ?? string.Empty;
                    if (src.Contains("Themes/DarkTheme.xaml", StringComparison.OrdinalIgnoreCase) ||
                        src.Contains("Themes/LightTheme.xaml", StringComparison.OrdinalIgnoreCase))
                    {
                        merged.RemoveAt(i);
                    }
                }

                // Insert right after Colors.xaml (or at index 0) so control styles can resolve theme brushes
                int insertIndex = Math.Min(1, merged.Count);
                merged.Insert(insertIndex, new ResourceDictionary { Source = targetSource });

                DwmHelper.ApplyToAllWindows();
                OnThemeChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                await DialogManager.ShowMessageBox($"Cannot change theme: {ex.Message}", Dialogs.MessageBoxDialog.MessageLevel.Error, Dialogs.MessageBoxDialog.ButtonOrder.OK, true);
            }
        }
    }
}
