using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace HyperDownloadManager.Converters
{
    public class PingToBrush : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            long ping = 0;
            if (value is long l)
                ping = l;
            else if (value is int i)
                ping = i;

            if (ping <= 0)
                return ResolveBrush("MutedForegroundBrush", Color.FromRgb(148, 163, 184));

            if (ping < 100)
                return ResolveBrush("SuccessBrush", Color.FromRgb(16, 185, 129));

            if (ping < 250)
                return ResolveBrush("WarningBrush", Color.FromRgb(245, 158, 11));

            return ResolveBrush("DangerBrush", Color.FromRgb(239, 68, 68));
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotImplementedException();
        }

        private static Brush ResolveBrush(string key, Color fallback)
        {
            if (Application.Current?.TryFindResource(key) is Brush brush)
                return brush;
            return new SolidColorBrush(fallback);
        }
    }
}
