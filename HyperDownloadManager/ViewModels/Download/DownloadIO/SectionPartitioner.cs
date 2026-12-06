using System;
using System.Collections.Generic;
using System.Linq;

namespace HyperDownloadManager.ViewModels.Download.DownloadIO
{
    public static class SectionPartitioner
    {
        private readonly record struct ByteRange(long Start, long End)
        {
            public long Length => End >= Start ? (End - Start + 1) : 0;
        }

        public static List<DownloadSection> CreateInitialSections(
            long fileSize,
            int connectionCount,
            Func<int, string> partPathResolver)
        {
            if (partPathResolver == null)
                throw new ArgumentNullException(nameof(partPathResolver));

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

            int count = (int)Math.Clamp(connectionCount, 1, Math.Min(int.MaxValue, fileSize));
            return SplitRange(0, fileSize - 1, count, startIndex: 0, partPathResolver);
        }

        public static List<DownloadSection> Repartition(
            IReadOnlyList<DownloadSection> existingSections,
            long totalFileSize,
            int targetConnections,
            Func<int, string> partPathResolver,
            out List<string> obsoletePartFiles)
        {
            if (partPathResolver == null)
                throw new ArgumentNullException(nameof(partPathResolver));

            obsoletePartFiles = new List<string>();

            if (totalFileSize <= 0)
            {
                if (existingSections != null && existingSections.Count > 0)
                    return existingSections.ToList();

                return CreateInitialSections(totalFileSize, 1, partPathResolver);
            }

            int effectiveConnections = (int)Math.Clamp(targetConnections, 1, Math.Min(int.MaxValue, totalFileSize));
            var sealedSections = new List<DownloadSection>();

            if (existingSections != null)
            {
                long cursor = 0;
                foreach (DownloadSection section in existingSections.OrderBy(s => s.StartOffset))
                {
                    if (section.EndOffset < section.StartOffset || section.DownloadedBytes <= 0)
                    {
                        if (!string.IsNullOrWhiteSpace(section.PartFilePath))
                            obsoletePartFiles.Add(section.PartFilePath);
                        continue;
                    }

                    long clampedStart = Math.Max(cursor, section.StartOffset);
                    if (clampedStart > section.EndOffset || clampedStart >= totalFileSize)
                    {
                        if (!string.IsNullOrWhiteSpace(section.PartFilePath))
                            obsoletePartFiles.Add(section.PartFilePath);
                        continue;
                    }

                    long validBytes = Math.Min(section.DownloadedBytes, section.EndOffset - section.StartOffset + 1);
                    long sealedEnd = Math.Min(totalFileSize - 1, section.StartOffset + validBytes - 1);

                    if (sealedEnd < clampedStart)
                    {
                        if (!string.IsNullOrWhiteSpace(section.PartFilePath))
                            obsoletePartFiles.Add(section.PartFilePath);
                        continue;
                    }

                    long sealedLength = sealedEnd - section.StartOffset + 1;
                    sealedSections.Add(new DownloadSection
                    {
                        Index = section.Index,
                        StartOffset = section.StartOffset,
                        EndOffset = sealedEnd,
                        DownloadedBytes = sealedLength,
                        PartFilePath = section.PartFilePath
                    });

                    cursor = sealedEnd + 1;
                }
            }

            List<ByteRange> gaps = ComputeUncoveredGaps(sealedSections, totalFileSize);
            if (gaps.Count == 0)
            {
                return sealedSections.OrderBy(s => s.StartOffset).ToList();
            }

            long totalRemaining = gaps.Sum(g => g.Length);
            int targetNewSections = (int)Math.Min(effectiveConnections, totalRemaining);
            int[] slotsPerGap = AllocateSlots(gaps, targetNewSections);

            int nextIndex = sealedSections.Count > 0 ? sealedSections.Max(s => s.Index) + 1 : 0;
            var result = new List<DownloadSection>(sealedSections);

            for (int i = 0; i < gaps.Count; i++)
            {
                List<DownloadSection> split = SplitRange(
                    gaps[i].Start,
                    gaps[i].End,
                    slotsPerGap[i],
                    nextIndex,
                    partPathResolver);

                result.AddRange(split);
                nextIndex += split.Count;
            }

            return result.OrderBy(s => s.StartOffset).ToList();
        }

        public static bool CoversRangeCompletely(IReadOnlyList<DownloadSection>? sections, long totalFileSize)
        {
            if (sections == null || sections.Count == 0 || totalFileSize <= 0)
                return false;

            long expectedStart = 0;
            foreach (DownloadSection section in sections.OrderBy(s => s.StartOffset))
            {
                if (section.StartOffset != expectedStart || section.EndOffset < section.StartOffset)
                    return false;

                expectedStart = section.EndOffset + 1;
            }

            return expectedStart == totalFileSize;
        }

        private static List<ByteRange> ComputeUncoveredGaps(List<DownloadSection> sealedSections, long totalFileSize)
        {
            var gaps = new List<ByteRange>();
            long cursor = 0;

            foreach (DownloadSection s in sealedSections.OrderBy(x => x.StartOffset))
            {
                if (s.StartOffset > cursor)
                {
                    gaps.Add(new ByteRange(cursor, s.StartOffset - 1));
                }
                cursor = Math.Max(cursor, s.EndOffset + 1);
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
