using System;
using System.Collections.Generic;

namespace HyperDownloadManager.ViewModels.DataUnit
{
    /// <summary>
    /// Provides discrete stepped slider scales and human-readable formatting for
    /// speed limits (KB/s), container total size caps (GB), and concurrent download counts.
    /// </summary>
    public static class SliderScaleHelper
    {
        public const int MaxConcurrentSliderMaxIndex = 21; // 1..20 = exact count, 21 = All (0)

        private static readonly long[] DefaultSpeedStepsKb =
        {
            0,
            50, 100, 150, 200, 250, 300, 400, 500, 600, 700, 800, 900,
            1024, 1536, 2048, 2560, 3072, 4096, 5120,
            6144, 7168, 8192, 10240, 12288, 15360, 20480, 25600, 30720, 40960,
            51200, 65536, 81920, 102400
        };

        private static readonly int[] DefaultSizeStepsGb =
        {
            0,
            1, 2, 3, 4, 5, 8, 10, 15, 20, 25, 30, 40, 50,
            75, 100, 150, 200, 250, 300, 400, 500, 750, 1000
        };

        public static IReadOnlyList<long> BuildSpeedStepsKb(long currentKb, long? containerCapKb = null)
        {
            var set = new SortedSet<long>();
            long cap = containerCapKb.HasValue && containerCapKb.Value > 0 ? containerCapKb.Value : 0;

            if (cap > 0)
            {
                foreach (long step in DefaultSpeedStepsKb)
                {
                    if (step > 0 && step <= cap)
                        set.Add(step);
                }
                set.Add(cap);
                if (currentKb > 0 && currentKb <= cap)
                    set.Add(currentKb);
            }
            else
            {
                foreach (long step in DefaultSpeedStepsKb)
                    set.Add(step);
                if (currentKb > 0)
                    set.Add(currentKb);
            }

            return new List<long>(set);
        }

        public static IReadOnlyList<int> BuildSizeStepsGb(int currentGb)
        {
            var set = new SortedSet<int>(DefaultSizeStepsGb);
            if (currentGb > 0)
                set.Add(currentGb);
            return new List<int>(set);
        }

        public static int FindStepIndex(IReadOnlyList<long> steps, long value)
        {
            if (steps.Count == 0)
                return 0;

            int bestIdx = 0;
            long bestDiff = Math.Abs(steps[0] - value);
            for (int i = 1; i < steps.Count; i++)
            {
                long diff = Math.Abs(steps[i] - value);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    bestIdx = i;
                }
            }
            return bestIdx;
        }

        public static int FindStepIndex(IReadOnlyList<int> steps, int value)
        {
            if (steps.Count == 0)
                return 0;

            int bestIdx = 0;
            int bestDiff = Math.Abs(steps[0] - value);
            for (int i = 1; i < steps.Count; i++)
            {
                int diff = Math.Abs(steps[i] - value);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    bestIdx = i;
                }
            }
            return bestIdx;
        }

        public static int ConcurrentCountToSliderIndex(int maxConcurrent)
        {
            return maxConcurrent <= 0 ? MaxConcurrentSliderMaxIndex : Math.Clamp(maxConcurrent, 1, 20);
        }

        public static int SliderIndexToConcurrentCount(int sliderIndex)
        {
            return sliderIndex >= MaxConcurrentSliderMaxIndex ? 0 : Math.Clamp(sliderIndex, 1, 20);
        }

        public static string FormatSpeedLimit(long kbPerSec)
        {
            if (kbPerSec <= 0)
                return "Unlimited";
            if (kbPerSec >= 1024)
                return $"{kbPerSec / 1024.0:0.##} MB/s";
            return $"{kbPerSec} KB/s";
        }

        public static string FormatSizeLimitGb(int gb)
        {
            return gb <= 0 ? "Unlimited" : $"{gb} GB";
        }

        public static string FormatConcurrentDownloads(int maxConcurrent)
        {
            if (maxConcurrent <= 0)
                return "All (Unlimited)";
            if (maxConcurrent == 1)
                return "1 (Sequential)";
            return $"{maxConcurrent} parallel";
        }
    }
}
