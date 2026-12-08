using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using HyperDownloadManager.ViewModels.DataUnit;
using HyperDownloadManager.ViewModels.Download;

namespace HyperDownloadManager.Styles.Controls.CustomControls
{
    public partial class MultiSegmentProgressBar : UserControl
    {
        private sealed class SegmentVisual
        {
            public int SectionIndex { get; init; }
            public Rectangle FillRect { get; init; } = null!;
            public Rectangle HeadCursor { get; init; } = null!;
            public Rectangle? DividerLine { get; init; }
            public Rectangle HitTarget { get; init; } = null!;
        }

        private static readonly Brush HeadCursorBrush = CreateFrozenBrush(Color.FromArgb(230, 255, 255, 255));

        private static Brush CreateFrozenBrush(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        private readonly List<SegmentVisual> cachedSegments = new List<SegmentVisual>();
        private Rectangle? fallbackFillRect;
        private IReadOnlyList<DownloadSection> currentSections = Array.Empty<DownloadSection>();
        private long currentTotalSize;
        private float currentOverallPercent;
        private DownloadState currentState = DownloadState.Paused;
        private bool currentIsCompleted;
        private bool hasCustomVisuals;

        public MultiSegmentProgressBar()
        {
            InitializeComponent();
        }

        public void Reset()
        {
            currentSections = Array.Empty<DownloadSection>();
            currentTotalSize = 0;
            currentOverallPercent = 0;
            currentState = DownloadState.Paused;
            currentIsCompleted = false;
            hasCustomVisuals = false;
            fallbackFillRect = null;
            cachedSegments.Clear();
            SegmentsCanvas.Children.Clear();
        }

        public void UpdateProgress(
            IReadOnlyList<DownloadSection> sections,
            long totalSize,
            float overallPercent,
            DownloadState state,
            bool isCompleted)
        {
            currentSections = sections ?? Array.Empty<DownloadSection>();
            currentTotalSize = totalSize;
            currentOverallPercent = overallPercent;
            currentState = state;
            currentIsCompleted = isCompleted;
            RenderSegments();
        }

        private void SegmentsCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            double w = SegmentsCanvas.ActualWidth;
            double h = SegmentsCanvas.ActualHeight;
            if (w > 0 && h > 0)
            {
                var clip = new RectangleGeometry(new Rect(0, 0, w, h), 5, 5);
                clip.Freeze();
                SegmentsCanvas.Clip = clip;
            }
            RenderSegments();
        }

        private static Brush ResolveBrush(string key, Color fallback)
        {
            if (Application.Current?.TryFindResource(key) is Brush brush)
                return brush;
            return new SolidColorBrush(fallback);
        }

        private Brush GetSegmentBrush(DownloadSection section)
        {
            if (currentIsCompleted || currentState == DownloadState.Completed)
                return ResolveBrush("PrimaryBrush", Colors.RoyalBlue);

            if (currentState == DownloadState.MergingSections)
                return ResolveBrush("MergeBrush", Color.FromRgb(168, 85, 247));

            if (currentState == DownloadState.Repartitioning || currentState == DownloadState.Verifying)
                return ResolveBrush("VerifyBrush", Colors.MediumPurple);

            if (section.IsCompleted)
                return ResolveBrush("PrimaryBrush", Colors.RoyalBlue);

            if (currentState == DownloadState.Error)
                return ResolveBrush("DangerBrush", Colors.IndianRed);

            if (section.IsActive && currentState == DownloadState.Downloading)
                return ResolveBrush("SuccessBrush", Colors.SeaGreen);

            if (section.DownloadedBytes > 0)
                return ResolveBrush("WarningBrush", Colors.Orange);

            return Brushes.Transparent;
        }

        private Brush GetFallbackBrush()
        {
            if (currentIsCompleted || currentState == DownloadState.Completed)
                return ResolveBrush("PrimaryBrush", Colors.RoyalBlue);

            return currentState switch
            {
                DownloadState.Downloading => ResolveBrush("SuccessBrush", Colors.SeaGreen),
                DownloadState.Paused => ResolveBrush("WarningBrush", Colors.Orange),
                DownloadState.Verifying or DownloadState.Repartitioning => ResolveBrush("VerifyBrush", Colors.MediumPurple),
                DownloadState.MergingSections => ResolveBrush("MergeBrush", Color.FromRgb(168, 85, 247)),
                DownloadState.Error => ResolveBrush("DangerBrush", Colors.IndianRed),
                _ => ResolveBrush("AccentBrush", Colors.RoyalBlue)
            };
        }

        private void RenderSegments()
        {
            double width = SegmentsCanvas.ActualWidth;
            double height = SegmentsCanvas.ActualHeight;
            if (width <= 0 || height <= 0)
                return;

            bool canRenderMulti = !currentIsCompleted &&
                                  currentState != DownloadState.MergingSections &&
                                  currentTotalSize > 0 &&
                                  currentSections.Count > 0;

            if (!canRenderMulti)
            {
                EnsureFallbackLayout();
                double ratio = (currentIsCompleted || currentState == DownloadState.Completed)
                    ? 1.0
                    : Math.Clamp(currentOverallPercent / 100.0, 0.0, 1.0);
                if (fallbackFillRect != null)
                {
                    fallbackFillRect.Width = width * ratio;
                    fallbackFillRect.Height = height;
                    fallbackFillRect.Fill = GetFallbackBrush();
                }
                return;
            }

            if (!LayoutMatchesCache(currentSections))
            {
                RebuildSegmentVisuals(currentSections);
            }

            Brush dividerBrush = ResolveBrush("BackgroundBrush", Color.FromRgb(13, 16, 23));
            Brush headBrush = HeadCursorBrush;

            for (int i = 0; i < currentSections.Count; i++)
            {
                DownloadSection section = currentSections[i];
                SegmentVisual visual = cachedSegments[i];

                double segLeft = (section.StartOffset / (double)currentTotalSize) * width;
                double segWidth = Math.Max(0, (section.TotalBytes / (double)currentTotalSize) * width);
                double fillRatio = section.TotalBytes > 0
                    ? Math.Clamp(section.DownloadedBytes / (double)section.TotalBytes, 0.0, 1.0)
                    : 0.0;
                double fillWidth = segWidth * fillRatio;

                if (visual.DividerLine != null)
                {
                    Canvas.SetLeft(visual.DividerLine, Math.Max(0, Math.Round(segLeft)));
                    Canvas.SetTop(visual.DividerLine, 0);
                    visual.DividerLine.Width = 1;
                    visual.DividerLine.Height = height;
                    visual.DividerLine.Fill = dividerBrush;
                }

                Canvas.SetLeft(visual.FillRect, segLeft);
                Canvas.SetTop(visual.FillRect, 0);
                visual.FillRect.Width = fillWidth;
                visual.FillRect.Height = height;
                visual.FillRect.Fill = GetSegmentBrush(section);

                bool showCursor = section.IsActive &&
                                  !section.IsCompleted &&
                                  currentState == DownloadState.Downloading &&
                                  fillWidth >= 2.0;

                visual.HeadCursor.Visibility = showCursor ? Visibility.Visible : Visibility.Collapsed;
                if (showCursor)
                {
                    Canvas.SetLeft(visual.HeadCursor, Math.Max(segLeft, segLeft + fillWidth - 2.0));
                    Canvas.SetTop(visual.HeadCursor, 0);
                    visual.HeadCursor.Width = 2.0;
                    visual.HeadCursor.Height = height;
                    visual.HeadCursor.Fill = headBrush;
                }

                Canvas.SetLeft(visual.HitTarget, segLeft);
                Canvas.SetTop(visual.HitTarget, 0);
                visual.HitTarget.Width = Math.Max(1.0, segWidth);
                visual.HitTarget.Height = height;
                visual.HitTarget.Tag = section;
                visual.HitTarget.ToolTip = null;
            }
        }

        private bool LayoutMatchesCache(IReadOnlyList<DownloadSection> sections)
        {
            if (!hasCustomVisuals || cachedSegments.Count != sections.Count)
                return false;

            for (int i = 0; i < sections.Count; i++)
            {
                if (cachedSegments[i].SectionIndex != sections[i].Index)
                    return false;
            }
            return true;
        }

        private void EnsureFallbackLayout()
        {
            if (hasCustomVisuals || fallbackFillRect == null)
            {
                SegmentsCanvas.Children.Clear();
                cachedSegments.Clear();
                hasCustomVisuals = false;

                fallbackFillRect = new Rectangle
                {
                    Height = Math.Max(1, SegmentsCanvas.ActualHeight)
                };
                Canvas.SetLeft(fallbackFillRect, 0);
                Canvas.SetTop(fallbackFillRect, 0);
                SegmentsCanvas.Children.Add(fallbackFillRect);
            }
        }

        private void RebuildSegmentVisuals(IReadOnlyList<DownloadSection> sections)
        {
            SegmentsCanvas.Children.Clear();
            cachedSegments.Clear();
            fallbackFillRect = null;
            hasCustomVisuals = true;

            for (int i = 0; i < sections.Count; i++)
            {
                var fillRect = new Rectangle();
                var headCursor = new Rectangle { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
                Rectangle? divider = i > 0 ? new Rectangle { IsHitTestVisible = false, Opacity = 0.85 } : null;
                var hitTarget = new Rectangle { Fill = Brushes.Transparent };
                hitTarget.ToolTipOpening += HitTarget_ToolTipOpening;
                hitTarget.ToolTip = string.Empty;

                SegmentsCanvas.Children.Add(fillRect);
                SegmentsCanvas.Children.Add(headCursor);
                if (divider != null)
                    SegmentsCanvas.Children.Add(divider);
                SegmentsCanvas.Children.Add(hitTarget);

                cachedSegments.Add(new SegmentVisual
                {
                    SectionIndex = sections[i].Index,
                    FillRect = fillRect,
                    HeadCursor = headCursor,
                    DividerLine = divider,
                    HitTarget = hitTarget
                });
            }
        }

        private void HitTarget_ToolTipOpening(object sender, ToolTipEventArgs e)
        {
            if (sender is Rectangle rect && rect.Tag is DownloadSection section)
            {
                double fillRatio = section.TotalBytes > 0
                    ? Math.Clamp(section.DownloadedBytes / (double)section.TotalBytes, 0.0, 1.0)
                    : 0.0;
                rect.ToolTip = BuildSectionTooltip(section, fillRatio * 100.0);
            }
        }

        private string BuildSectionTooltip(DownloadSection section, double percent)
        {
            string status = currentState == DownloadState.MergingSections
                ? "Merging"
                : section.IsCompleted
                    ? "Completed"
                    : section.IsActive && currentState == DownloadState.Downloading
                        ? "Downloading"
                        : currentState == DownloadState.Paused
                            ? "Paused"
                            : "Queued";

            var dlVal = new UnitValue(section.DownloadedBytes);
            var totVal = new UnitValue(section.TotalBytes);
            var startVal = new UnitValue(section.StartOffset);
            var endVal = new UnitValue(section.EndOffset);

            return $"Part #{section.Index + 1} ({status}) — {percent:0.0}%\n" +
                   $"{dlVal.DataValue:0.00} {dlVal.DataUnit} / {totVal.DataValue:0.00} {totVal.DataUnit}\n" +
                   $"Range: {startVal.DataValue:0.00} {startVal.DataUnit} – {endVal.DataValue:0.00} {endVal.DataUnit}";
        }
    }
}
