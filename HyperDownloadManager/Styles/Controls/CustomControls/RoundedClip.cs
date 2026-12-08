using System;
using System.Windows;
using System.Windows.Media;

namespace HyperDownloadManager.Styles.Controls.CustomControls
{
    public static class RoundedClip
    {
        public static readonly DependencyProperty RadiusProperty =
            DependencyProperty.RegisterAttached(
                "Radius",
                typeof(double),
                typeof(RoundedClip),
                new PropertyMetadata(0.0, OnRadiusChanged));

        public static double GetRadius(DependencyObject obj) => (double)obj.GetValue(RadiusProperty);
        public static void SetRadius(DependencyObject obj, double value) => obj.SetValue(RadiusProperty, value);

        private static void OnRadiusChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is FrameworkElement element)
            {
                element.SizeChanged -= Element_SizeChanged;
                if ((double)e.NewValue > 0)
                {
                    element.SizeChanged += Element_SizeChanged;
                    UpdateClip(element, (double)e.NewValue);
                }
                else
                {
                    element.Clip = null;
                }
            }
        }

        private static void Element_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (sender is FrameworkElement element)
            {
                UpdateClip(element, GetRadius(element));
            }
        }

        private static void UpdateClip(FrameworkElement element, double radius)
        {
            double width = element.ActualWidth;
            double height = element.ActualHeight;
            if (width <= 0 || height <= 0 || radius <= 0)
                return;

            var geometry = new RectangleGeometry(new Rect(0, 0, width, height), radius, radius);
            geometry.Freeze();
            element.Clip = geometry;
        }
    }
}
