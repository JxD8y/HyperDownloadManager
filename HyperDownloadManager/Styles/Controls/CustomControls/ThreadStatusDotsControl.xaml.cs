using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using HyperDownloadManager.ViewModels.Download;

namespace HyperDownloadManager.Styles.Controls.CustomControls
{
    public partial class ThreadStatusDotsControl : UserControl
    {
        private sealed class DotVisual
        {
            public Ellipse Shape { get; init; } = null!;
            public bool IsBlinking { get; set; }
            public double BaseOpacity { get; set; } = 1.0;
        }

        private readonly List<DotVisual> dotVisuals = new List<DotVisual>();

        public ThreadStatusDotsControl()
        {
            InitializeComponent();
            Loaded += ThreadStatusDotsControl_Loaded;
            Unloaded += ThreadStatusDotsControl_Unloaded;
        }

        private void ThreadStatusDotsControl_Loaded(object sender, RoutedEventArgs e)
        {
            for (int i = 0; i < dotVisuals.Count; i++)
            {
                if (dotVisuals[i].IsBlinking)
                    StartBlinkAnimation(dotVisuals[i].Shape, i);
            }
        }

        private void ThreadStatusDotsControl_Unloaded(object sender, RoutedEventArgs e)
        {
            foreach (DotVisual dot in dotVisuals)
            {
                dot.Shape.BeginAnimation(OpacityProperty, null);
                dot.Shape.Opacity = dot.BaseOpacity;
            }
        }

        public void Reset()
        {
            foreach (DotVisual dot in dotVisuals)
            {
                dot.Shape.BeginAnimation(OpacityProperty, null);
            }
            dotVisuals.Clear();
            DotsPanel.Children.Clear();
        }

        public void UpdateThreads(
            IReadOnlyList<DownloadSection> sections,
            int configuredConnections,
            DownloadState state,
            bool isCompleted)
        {
            Brush primaryBrush = ResolveBrush("PrimaryBrush", Color.FromRgb(59, 130, 246));
            Brush successBrush = ResolveBrush("SuccessBrush", Color.FromRgb(16, 185, 129));
            Brush warningBrush = ResolveBrush("WarningBrush", Color.FromRgb(245, 158, 11));
            Brush infoBrush = ResolveBrush("InfoBrush", Color.FromRgb(59, 130, 246));
            Brush mergeBrush = ResolveBrush("MergeBrush", Color.FromRgb(168, 85, 247));
            Brush verifyBrush = ResolveBrush("VerifyBrush", Color.FromRgb(139, 92, 246));
            Brush dangerBrush = ResolveBrush("DangerBrush", Color.FromRgb(239, 68, 68));
            Brush mutedBrush = ResolveBrush("MutedForegroundBrush", Color.FromRgb(148, 163, 184));

            var descriptors = new List<(Brush Fill, bool Blink, double BaseOpacity, string Tooltip)>();

            if (sections != null && sections.Count > 0)
            {
                for (int i = 0; i < sections.Count; i++)
                {
                    DownloadSection sec = sections[i];
                    double pct = sec.TotalBytes > 0
                        ? Math.Clamp((sec.DownloadedBytes / (double)sec.TotalBytes) * 100.0, 0.0, 100.0)
                        : (isCompleted ? 100.0 : 0.0);

                    if (isCompleted || state == DownloadState.Completed || sec.IsCompleted)
                    {
                        descriptors.Add((primaryBrush, false, 1.0, $"Thread #{sec.Index + 1}: Completed (100%)"));
                    }
                    else if (state == DownloadState.MergingSections)
                    {
                        descriptors.Add((mergeBrush, true, 1.0, $"Thread #{sec.Index + 1}: Merging"));
                    }
                    else if (state == DownloadState.Repartitioning || state == DownloadState.Verifying)
                    {
                        descriptors.Add((verifyBrush, true, 1.0, $"Thread #{sec.Index + 1}: Verifying"));
                    }
                    else if (sec.IsActive && state == DownloadState.Downloading)
                    {
                        descriptors.Add((successBrush, true, 1.0, $"Thread #{sec.Index + 1}: Downloading ({pct:0.0}%)"));
                    }
                    else if (state == DownloadState.Error)
                    {
                        descriptors.Add((dangerBrush, false, 1.0, $"Thread #{sec.Index + 1}: Error"));
                    }
                    else if (state == DownloadState.Paused)
                    {
                        descriptors.Add((warningBrush, false, 0.9, $"Thread #{sec.Index + 1}: Paused ({pct:0.0}%)"));
                    }
                    else
                    {
                        descriptors.Add((mutedBrush, false, 0.5, $"Thread #{sec.Index + 1}: Queued"));
                    }
                }
            }
            else
            {
                int fallbackCount = (!isCompleted && state == DownloadState.Downloading)
                    ? 1
                    : Math.Clamp(configuredConnections, 1, 32);

                for (int i = 0; i < fallbackCount; i++)
                {
                    if (isCompleted || state == DownloadState.Completed)
                    {
                        descriptors.Add((primaryBrush, false, 1.0, $"Thread #{i + 1}: Completed"));
                    }
                    else if (state == DownloadState.Downloading)
                    {
                        descriptors.Add((successBrush, true, 1.0, $"Thread #{i + 1}: Downloading"));
                    }
                    else if (state == DownloadState.Error)
                    {
                        descriptors.Add((dangerBrush, false, 1.0, $"Thread #{i + 1}: Error"));
                    }
                    else if (state == DownloadState.Paused)
                    {
                        descriptors.Add((warningBrush, false, 0.9, $"Thread #{i + 1}: Paused"));
                    }
                    else
                    {
                        descriptors.Add((mutedBrush, false, 0.5, $"Thread #{i + 1}: Queued"));
                    }
                }
            }

            EnsureDotCount(descriptors.Count);

            double dotSize = descriptors.Count > 16 ? 5.5 : 6.5;
            Thickness dotMargin = descriptors.Count > 16
                ? new Thickness(0, 0, 2.5, 2.5)
                : new Thickness(0, 0, 3.5, 3);

            for (int i = 0; i < descriptors.Count; i++)
            {
                var (fill, blink, baseOpacity, tooltip) = descriptors[i];
                DotVisual dot = dotVisuals[i];

                dot.Shape.Width = dotSize;
                dot.Shape.Height = dotSize;
                dot.Shape.Margin = dotMargin;
                dot.Shape.Fill = fill;
                dot.Shape.ToolTip = tooltip;
                dot.BaseOpacity = baseOpacity;

                if (blink != dot.IsBlinking)
                {
                    dot.IsBlinking = blink;
                    if (blink && IsLoaded)
                    {
                        StartBlinkAnimation(dot.Shape, i);
                    }
                    else
                    {
                        dot.Shape.BeginAnimation(OpacityProperty, null);
                        dot.Shape.Opacity = baseOpacity;
                    }
                }
                else if (!blink)
                {
                    dot.Shape.Opacity = baseOpacity;
                }
            }
        }

        private void EnsureDotCount(int count)
        {
            while (dotVisuals.Count > count)
            {
                int last = dotVisuals.Count - 1;
                dotVisuals[last].Shape.BeginAnimation(OpacityProperty, null);
                DotsPanel.Children.RemoveAt(last);
                dotVisuals.RemoveAt(last);
            }

            while (dotVisuals.Count < count)
            {
                var shape = new Ellipse
                {
                    Width = 6.5,
                    Height = 6.5,
                    Margin = new Thickness(0, 0, 3.5, 3),
                    SnapsToDevicePixels = true
                };
                DotsPanel.Children.Add(shape);
                dotVisuals.Add(new DotVisual { Shape = shape });
            }
        }

        private static void StartBlinkAnimation(Ellipse shape, int index)
        {
            var anim = new DoubleAnimation
            {
                From = 1.0,
                To = 0.22,
                Duration = TimeSpan.FromMilliseconds(550),
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                BeginTime = TimeSpan.FromMilliseconds((index % 5) * 110)
            };
            shape.BeginAnimation(OpacityProperty, anim);
        }

        private static Brush ResolveBrush(string key, Color fallback)
        {
            if (Application.Current?.TryFindResource(key) is Brush brush)
                return brush;
            return new SolidColorBrush(fallback);
        }
    }
}
