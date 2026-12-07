using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using HyperDownloadManager.ViewModels.Download;

namespace HyperDownloadManager.Converters
{
    public class DownloadStatetoBrush : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is DownloadState state)
            {
                return state switch
                {
                    DownloadState.Paused => FindBrush("WarningBrush", Colors.Orange),
                    DownloadState.Downloading => FindBrush("SuccessBrush", Colors.SeaGreen),
                    DownloadState.Completed => FindBrush("AccentBrush", Colors.RoyalBlue),
                    DownloadState.AwaitingOnCondition => FindBrush("AccentBrush", Colors.RoyalBlue),
                    DownloadState.Verifying => FindBrush("VerifyBrush", Colors.MediumPurple),
                    DownloadState.Repartitioning => FindBrush("VerifyBrush", Colors.MediumPurple),
                    DownloadState.MergingSections => FindBrush("MergeBrush", Color.FromRgb(168, 85, 247)),
                    _ => FindBrush("DangerBrush", Colors.IndianRed)
                };
            }
            return FindBrush("AccentBrush", Colors.RoyalBlue);
        }

        private static Brush FindBrush(string key, Color fallback)
        {
            if (Application.Current?.TryFindResource(key) is Brush brush)
                return brush;
            return new SolidColorBrush(fallback);
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotImplementedException();
        }
    }
}
