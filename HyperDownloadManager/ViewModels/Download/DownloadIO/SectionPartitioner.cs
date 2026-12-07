using System;
using System.Collections.Generic;
using System.Linq;

namespace HyperDownloadManager.ViewModels.Download.DownloadIO
{
    public sealed record SectionSourceSlice(string SourcePath, long ByteCount, long SourceOffset = 0);

    public sealed class SectionRepartitionResult
    {
        public List<DownloadSection> Sections { get; init; } = new List<DownloadSection>();
        public Dictionary<int, List<SectionSourceSlice>> MergeSourcesBySectionIndex { get; init; } =
            new Dictionary<int, List<SectionSourceSlice>>();
        public List<string> ObsoletePartFiles { get; init; } = new List<string>();
    }

    public static class SectionPartitioner
    {
        public const int MaxConnections = 30;

        private readonly record struct ByteRange(long Start, long End)
        {
            public long Length => End >= Start ? (End - Start + 1) : 0;
        }

        private sealed class DownloadedRun
        {
            public long Start { get; set; }
            public long End { get; set; }
            public long Length => End >= Start ? (End - Start + 1) : 0;
            public List<SectionSourceSlice> Sources { get; } = new List<SectionSourceSlice>();
        }

        public static List<DownloadSection> CreateInitialSections(
            long fileSize,
            int connectionCount,
            Func<int, string> partPathResolver)
        {
            if (partPathResolver == null)
                throw new ArgumentNullException(nameof(partPathResolver));
            if (connectionCount < 1 || connectionCount > MaxConnections)
                throw new ArgumentOutOfRangeException(nameof(connectionCount), $"Connection count must be between 1 and {MaxConnections}.");

            if (fileSize <= 0)
            {
                return new List<DownloadSection>
                {
                    new DownloadSection
                    {
                        Index = 0,
                        StartOffset = 0,
                        EndOffset = -1,
                        DownloadedBytes = 0,
                        PartFilePath = partPathResolver(0)
                    }
                };
            }

            int count = (int)Math.Clamp(connectionCount, 1, Math.Min(MaxConnections, fileSize));
            return SplitRange(0, fileSize - 1, count, startIndex: 0, partPathResolver);
        }

        public static SectionRepartitionResult RepartitionWithMergePlan(
            IReadOnlyList<DownloadSection> existingSections,
            long totalFileSize,
            int targetConnections,
            Func<int, string> partPathResolver)
        {
            if (partPathResolver == null)
                throw new ArgumentNullException(nameof(partPathResolver));
            if (targetConnections < 1 || targetConnections > MaxConnections)
                throw new ArgumentOutOfRangeException(nameof(targetConnections), $"Connection count must be between 1 and {MaxConnections}.");

            var result = new SectionRepartitionResult();

            if (totalFileSize <= 0)
            {
                if (existingSections != null && existingSections.Count > 0)
                {
                    result.Sections.AddRange(existingSections);
                }
                else
                {
                    result.Sections.AddRange(CreateInitialSections(totalFileSize, 1, partPathResolver));
                }
                return result;
            }

            int existingIncompleteCount = existingSections?.Count(s => !s.IsCompleted && s.DownloadedBytes > 0) ?? 0;
            if (existingIncompleteCount > 0 && targetConnections < existingIncompleteCount)
            {
                throw new InvalidOperationException(
                    $"Cannot reduce connection count ({targetConnections}) below active sections ({existingIncompleteCount}).");
            }

            // Collect valid downloaded slices in byte order and coalesce contiguous runs.
            var runs = new List<DownloadedRun>();
            if (existingSections != null)
            {
                long cursor = 0;
                foreach (DownloadSection section in existingSections.OrderBy(s => s.StartOffset))
                {
                    if (section.EndOffset < section.StartOffset || section.DownloadedBytes <= 0)
                    {
                        if (!string.IsNullOrWhiteSpace(section.PartFilePath))
                            result.ObsoletePartFiles.Add(section.PartFilePath);
                        continue;
                    }

                    long clampedStart = Math.Max(cursor, section.StartOffset);
                    if (clampedStart > section.EndOffset || clampedStart >= totalFileSize)
                    {
                        if (!string.IsNullOrWhiteSpace(section.PartFilePath))
                            result.ObsoletePartFiles.Add(section.PartFilePath);
                        continue;
                    }

                    long validBytes = Math.Min(section.DownloadedBytes, section.EndOffset - section.StartOffset + 1);
                    long runEnd = Math.Min(totalFileSize - 1, section.StartOffset + validBytes - 1);
                    if (runEnd < clampedStart)
                    {
                        if (!string.IsNullOrWhiteSpace(section.PartFilePath))
                            result.ObsoletePartFiles.Add(section.PartFilePath);
                        continue;
                    }

                    // Only keep exact contiguous non-overlapping bytes from [clampedStart .. runEnd]
                    long sourceOffset = clampedStart - section.StartOffset;
                    long usedBytes = runEnd - clampedStart + 1;
                    var slice = new SectionSourceSlice(section.PartFilePath, usedBytes, sourceOffset);

                    if (runs.Count > 0 && runs[^1].End + 1 == clampedStart)
                    {
                        runs[^1].End = runEnd;
                        runs[^1].Sources.Add(slice);
                    }
                    else
                    {
                        var run = new DownloadedRun { Start = clampedStart, End = runEnd };
                        run.Sources.Add(slice);
                        runs.Add(run);
                    }

                    cursor = runEnd + 1;
                }
            }

            // Compute un-downloaded gaps across [0 .. totalFileSize - 1].
            List<ByteRange> gaps = ComputeUncoveredGaps(runs, totalFileSize);
            if (gaps.Count == 0)
            {
                // Entire file is already downloaded; coalesce into 1 completed section if needed.
                if (runs.Count == 1)
                {
                    var onlyRun = runs[0];
                    string partPath = partPathResolver(0);
                    result.Sections.Add(new DownloadSection
                    {
                        Index = 0,
                        StartOffset = onlyRun.Start,
                        EndOffset = onlyRun.End,
                        DownloadedBytes = onlyRun.Length,
                        PartFilePath = partPath
                    });
                    result.MergeSourcesBySectionIndex[0] = new List<SectionSourceSlice>(onlyRun.Sources);
                }
                else
                {
                    for (int i = 0; i < runs.Count; i++)
                    {
                        string partPath = partPathResolver(i);
                        result.Sections.Add(new DownloadSection
                        {
                            Index = i,
                            StartOffset = runs[i].Start,
                            EndOffset = runs[i].End,
                            DownloadedBytes = runs[i].Length,
                            PartFilePath = partPath
                        });
                        result.MergeSourcesBySectionIndex[i] = new List<SectionSourceSlice>(runs[i].Sources);
                    }
                }
                return result;
            }

            // A downloaded run that has an un-downloaded gap immediately after it (run.End + 1 == gap.Start)
            // merges directly as the already-downloaded prefix of the first section covering that gap!
            var runBeforeGap = new Dictionary<int, DownloadedRun>();
            var trailingCompletedRuns = new List<DownloadedRun>();

            foreach (DownloadedRun run in runs)
            {
                int gapIdx = gaps.FindIndex(g => g.Start == run.End + 1);
                if (gapIdx >= 0)
                {
                    runBeforeGap[gapIdx] = run;
                }
                else
                {
                    // Trailing completed block at the very end of the file (run.End == totalFileSize - 1)
                    // has no un-downloaded gap after it.
                    trailingCompletedRuns.Add(run);
                }
            }

            int activeBudget = targetConnections;
            long totalRemaining = gaps.Sum(g => g.Length);
            int targetActiveSections = (int)Math.Min(activeBudget, totalRemaining);
            int[] slotsPerGap = AllocateSlots(gaps, targetActiveSections);

            int nextIndex = 0;
            for (int i = 0; i < gaps.Count; i++)
            {
                List<DownloadSection> split = SplitRange(
                    gaps[i].Start,
                    gaps[i].End,
                    slotsPerGap[i],
                    nextIndex,
                    partPathResolver);

                if (runBeforeGap.TryGetValue(i, out DownloadedRun? prefixRun) && split.Count > 0)
                {
                    // Merge the previously downloaded run directly into the first new section covering this gap.
                    DownloadSection firstSec = split[0];
                    firstSec.StartOffset = prefixRun.Start;
                    firstSec.DownloadedBytes = prefixRun.Length;
                    result.MergeSourcesBySectionIndex[firstSec.Index] = new List<SectionSourceSlice>(prefixRun.Sources);
                }

                result.Sections.AddRange(split);
                nextIndex += split.Count;
            }

            foreach (DownloadedRun tailRun in trailingCompletedRuns)
            {
                int tailIdx = nextIndex++;
                result.Sections.Add(new DownloadSection
                {
                    Index = tailIdx,
                    StartOffset = tailRun.Start,
                    EndOffset = tailRun.End,
                    DownloadedBytes = tailRun.Length,
                    PartFilePath = partPathResolver(tailIdx)
                });
                result.MergeSourcesBySectionIndex[tailIdx] = new List<SectionSourceSlice>(tailRun.Sources);
            }

            return result;
        }

        public static List<DownloadSection> Repartition(
            IReadOnlyList<DownloadSection> existingSections,
            long totalFileSize,
            int targetConnections,
            Func<int, string> partPathResolver,
            out List<string> obsoletePartFiles)
        {
            SectionRepartitionResult plan = RepartitionWithMergePlan(
                existingSections,
                totalFileSize,
                targetConnections,
                partPathResolver);
            obsoletePartFiles = plan.ObsoletePartFiles;
            return plan.Sections;
        }

        public static bool CoversRangeCompletely(IReadOnlyList<DownloadSection>? sections, long totalFileSize)
        {
            if (sections == null || sections.Count == 0 || totalFileSize <= 0)
                return false;

            var seenIndices = new HashSet<int>();
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            long expectedStart = 0;
            foreach (DownloadSection section in sections.OrderBy(s => s.StartOffset))
            {
                if (section.StartOffset != expectedStart || section.EndOffset < section.StartOffset)
                    return false;

                if (!seenIndices.Add(section.Index))
                    return false;

                if (string.IsNullOrWhiteSpace(section.PartFilePath) || !seenPaths.Add(section.PartFilePath))
                    return false;

                expectedStart = section.EndOffset + 1;
            }

            return expectedStart == totalFileSize;
        }

        private static List<ByteRange> ComputeUncoveredGaps(List<DownloadedRun> runs, long totalFileSize)
        {
            var gaps = new List<ByteRange>();
            long cursor = 0;

            foreach (DownloadedRun run in runs.OrderBy(x => x.Start))
            {
                if (run.Start > cursor)
                {
                    gaps.Add(new ByteRange(cursor, run.Start - 1));
                }
                cursor = Math.Max(cursor, run.End + 1);
            }

            if (cursor < totalFileSize)
            {
                gaps.Add(new ByteRange(cursor, totalFileSize - 1));
            }

            return gaps;
        }

        private static int[] AllocateSlots(List<ByteRange> gaps, int totalSlots)
        {
            int[] slots = new int[gaps.Count];
            if (gaps.Count >= totalSlots)
            {
                for (int i = 0; i < gaps.Count; i++)
                    slots[i] = 1;
                return slots;
            }

            for (int i = 0; i < gaps.Count; i++)
                slots[i] = 1;

            int remainingSlots = totalSlots - gaps.Count;
            long totalExtraCapacity = gaps.Sum(g => Math.Max(0, g.Length - 1));
            if (totalExtraCapacity <= 0)
                return slots;

            var remainders = new (int Index, double Fraction)[gaps.Count];
            int assignedExtra = 0;

            for (int i = 0; i < gaps.Count; i++)
            {
                long cap = Math.Max(0, gaps[i].Length - 1);
                double exact = (double)remainingSlots * cap / totalExtraCapacity;
                int floor = (int)Math.Min(cap, Math.Floor(exact));
                slots[i] += floor;
                assignedExtra += floor;
                remainders[i] = (i, exact - floor);
            }

            int leftover = remainingSlots - assignedExtra;
            foreach (var item in remainders.OrderByDescending(r => r.Fraction))
            {
                if (leftover <= 0)
                    break;

                if (slots[item.Index] < gaps[item.Index].Length)
                {
                    slots[item.Index]++;
                    leftover--;
                }
            }

            return slots;
        }

        private static List<DownloadSection> SplitRange(
            long rangeStart,
            long rangeEnd,
            int count,
            int startIndex,
            Func<int, string> partPathResolver)
        {
            long length = rangeEnd - rangeStart + 1;
            int actualCount = (int)Math.Clamp(count, 1, Math.Min(int.MaxValue, length));
            long baseSize = length / actualCount;
            long remainder = length % actualCount;

            var sections = new List<DownloadSection>(actualCount);
            long cursor = rangeStart;

            for (int i = 0; i < actualCount; i++)
            {
                long partLength = baseSize + (i < remainder ? 1 : 0);
                long end = cursor + partLength - 1;
                int idx = startIndex + i;

                sections.Add(new DownloadSection
                {
                    Index = idx,
                    StartOffset = cursor,
                    EndOffset = end,
                    DownloadedBytes = 0,
                    PartFilePath = partPathResolver(idx)
                });

                cursor = end + 1;
            }

            return sections;
        }
    }
}
