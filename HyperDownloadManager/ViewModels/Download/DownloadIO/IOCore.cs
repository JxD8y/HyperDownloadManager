using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HyperDownloadManager.Utils;
using HyperDownloadManager.ViewModels.DataUnit;

namespace HyperDownloadManager.ViewModels.Download.DownloadIO
{
    public class IOCore
    {
        #region Properties
        private int FSID = -1;
        private readonly SharedRateLimiter sharedRateLimiter = new SharedRateLimiter(0);
        private readonly ConcurrentDictionary<int, (int StreamId, ThrottledStream Stream)> sectionStreams =
            new ConcurrentDictionary<int, (int StreamId, ThrottledStream Stream)>();

        public IoState IoState { get; set; } = IoState.FileNotOpen;
        public ThrottledStream? fileStream { get; set; }
        public bool isStreamOpen { get; set; } = false;
        public DownloadViewModel model { get; set; } = new DownloadViewModel();
        public long FileSize => fileStream?.Length ?? 0;

        public event EventHandler<EventArgs>? OnFileMaxSize;
        #endregion

        public IOCore() { }

        public IOCore(DownloadViewModel? viewModel)
        {
            if (viewModel is DownloadViewModel)
            {
                this.model = viewModel;
                if (this.model.ConfigViewModel is ConfigViewModel)
                    this.model.ConfigViewModel.ConfigUpdated += ConfigViewModel_ConfigUpdated;
            }
            else
            {
                throw new ArgumentNullException(nameof(viewModel), "DownloadViewModel was null");
            }
        }

        private void ConfigViewModel_ConfigUpdated(object? sender, List<object> e)
        {
            // Handled by DownloadSupervisor (pause, repartition if needed, resume).
        }

        public string? GetTempFolderPath() => model?.GetTempFolderPath();

        public string GetPartFilePath(int sectionIndex)
        {
            string tempFolder = GetTempFolderPath()
                ?? throw new InvalidOperationException("Temp folder path is unavailable.");
            return Path.Combine(tempFolder, $"part_{sectionIndex}.part");
        }

        public bool TempFolderExists()
        {
            string? folder = GetTempFolderPath();
            return !string.IsNullOrEmpty(folder) && Directory.Exists(folder);
        }

        /// <summary>
        /// Migrates an in-progress download whose temp parts folder used the legacy FileSavePath location
        /// into the dedicated <FileSavePath>.hdmParts folder without losing any part files.
        /// </summary>
        public bool MigrateLegacyTempFolderIfNeeded()
        {
            if (model == null || model.IsCompleted)
                return false;

            string? legacyFolder = model.GetLegacyTempFolderPath();
            string? newTempFolder = GetTempFolderPath();
            if (string.IsNullOrWhiteSpace(legacyFolder) ||
                string.IsNullOrWhiteSpace(newTempFolder) ||
                string.Equals(legacyFolder, newTempFolder, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!Directory.Exists(legacyFolder))
                return false;

            string[] legacyParts = Directory.GetFiles(legacyFolder, "part_*.part");
            bool hasKnownSections;
            lock (model.SectionsLock)
            {
                hasKnownSections = model.Sections.Count > 0;
            }

            if (!hasKnownSections && legacyParts.Length == 0)
                return false;

            if (!Directory.Exists(newTempFolder))
            {
                Directory.Move(legacyFolder, newTempFolder);
            }
            else
            {
                foreach (string partFile in legacyParts)
                {
                    string destPart = Path.Combine(newTempFolder, Path.GetFileName(partFile));
                    if (!File.Exists(destPart))
                        File.Move(partFile, destPart);
                }

                try
                {
                    if (!Directory.EnumerateFileSystemEntries(legacyFolder).Any())
                        Directory.Delete(legacyFolder);
                }
                catch { }
            }

            lock (model.SectionsLock)
            {
                foreach (DownloadSection section in model.Sections)
                {
                    section.PartFilePath = GetPartFilePath(section.Index);
                }
            }

            return true;
        }

        /// <summary>
        /// Migrates a partial single-file download (either at FileSavePath or legacy .hdmTemp)
        /// into the temp-folder partition structure without losing downloaded bytes.
        /// </summary>
        public bool MigrateLegacySingleFileIfNeeded()
        {
            if (model == null || model.IsCompleted)
                return false;

            bool migratedFolder = MigrateLegacyTempFolderIfNeeded();

            lock (model.SectionsLock)
            {
                if (model.Sections.Count > 0)
                    return migratedFolder;
            }

            string? finalPath = model.FileSavePath;
            string? tempFolder = GetTempFolderPath();
            if (string.IsNullOrWhiteSpace(finalPath) || string.IsNullOrWhiteSpace(tempFolder))
                return migratedFolder;

            string legacyTempPath = finalPath + "." + IOUtility.TempExtension;
            string? legacySource = null;

            if (File.Exists(finalPath))
                legacySource = finalPath;
            else if (File.Exists(legacyTempPath))
                legacySource = legacyTempPath;

            if (legacySource == null)
                return migratedFolder;

            long existingLength = new FileInfo(legacySource).Length;
            long totalSize = model.FileSize.OriginData;
            if (existingLength <= 0)
            {
                try { File.Delete(legacySource); } catch { }
                return migratedFolder;
            }

            if (totalSize > 0 && existingLength > totalSize)
                existingLength = totalSize;

            Directory.CreateDirectory(tempFolder);

            string part0Path = GetPartFilePath(0);
            if (File.Exists(part0Path))
                File.Delete(part0Path);

            File.Move(legacySource, part0Path);
            if (new FileInfo(part0Path).Length > existingLength)
            {
                using var fs = new FileStream(part0Path, FileMode.Open, FileAccess.Write, FileShare.None);
                fs.SetLength(existingLength);
            }

            model.ReplaceSections(new List<DownloadSection>
            {
                new DownloadSection
                {
                    Index = 0,
                    StartOffset = 0,
                    EndOffset = totalSize > 0 ? Math.Min(existingLength - 1, totalSize - 1) : existingLength - 1,
                    DownloadedBytes = existingLength,
                    PartFilePath = part0Path
                }
            }, 1);
            return true;
        }

        public long SyncSectionsFromDisk()
        {
            if (model == null)
                return 0;

            long total = 0;
            lock (model.SectionsLock)
            {
                foreach (DownloadSection section in model.Sections)
                {
                    long diskLength = 0;
                    if (!string.IsNullOrWhiteSpace(section.PartFilePath) && File.Exists(section.PartFilePath))
                    {
                        diskLength = new FileInfo(section.PartFilePath).Length;
                    }

                    if (section.EndOffset >= section.StartOffset)
                    {
                        long maxSectionBytes = section.TotalBytes;
                        section.DownloadedBytes = Math.Min(diskLength, maxSectionBytes);
                    }
                    else
                    {
                        section.DownloadedBytes = diskLength;
                    }

                    total += section.DownloadedBytes;
                }
            }

            model.DownloadedSize = new UnitValue(total);
            long totalSize = model.FileSize.OriginData;
            model.CurrentPercent = totalSize > 0 ? Math.Min(100f, IOUtility.CalculatePercent(total, totalSize)) : 0f;
            return total;
        }

        public bool PrepareOrRepartitionSections(int targetConnections, out bool repartitioned)
        {
            repartitioned = false;
            if (model == null)
                return false;

            string? tempFolder = GetTempFolderPath();
            if (string.IsNullOrWhiteSpace(tempFolder))
                throw new InvalidOperationException("Invalid download save path.");

            CloseAllSectionStreams();

            bool migrated = MigrateLegacySingleFileIfNeeded();
            if (migrated)
                repartitioned = true;

            Directory.CreateDirectory(tempFolder);
            SyncSectionsFromDisk();

            long fileSize = model.FileSize.OriginData;
            List<DownloadSection> currentSections = model.GetSectionsSnapshot();

            int clampedRequested = Math.Clamp(targetConnections, 1, SectionPartitioner.MaxConnections);
            int effectiveConnections = (model.ResumeSupport && fileSize > 0)
                ? (int)Math.Clamp(clampedRequested, 1, Math.Min(SectionPartitioner.MaxConnections, fileSize))
                : 1;

            if (!model.ResumeSupport && model.ConfigViewModel != null && model.ConfigViewModel.Connections != 1)
            {
                model.ConfigViewModel.Connections = 1;
            }

            if (!model.ResumeSupport)
            {
                // Cannot resume a non-resumable download; restart cleanly from 0.
                DeletePartFilesOnly();
                model.ReplaceSections(SectionPartitioner.CreateInitialSections(fileSize, 1, GetPartFilePath), 1);
                repartitioned = true;
                SyncSectionsFromDisk();
                return true;
            }

            if (fileSize <= 0)
            {
                // Resumable unknown-size (or 0-byte) download: preserve single existing part file when valid.
                bool validSingleStream = currentSections.Count == 1 &&
                                         currentSections[0].Index == 0 &&
                                         currentSections[0].EndOffset < 0 &&
                                         string.Equals(currentSections[0].PartFilePath, GetPartFilePath(0), StringComparison.OrdinalIgnoreCase);
                if (!validSingleStream)
                {
                    DeletePartFilesOnly();
                    model.ReplaceSections(SectionPartitioner.CreateInitialSections(fileSize, 1, GetPartFilePath), 1);
                    repartitioned = true;
                }
                SyncSectionsFromDisk();
                return true;
            }

            if (currentSections.Count == 0 ||
                (!migrated && !SectionPartitioner.CoversRangeCompletely(currentSections, fileSize)))
            {
                DeletePartFilesOnly();
                model.ReplaceSections(SectionPartitioner.CreateInitialSections(fileSize, effectiveConnections, GetPartFilePath), effectiveConnections);
                repartitioned = true;
                SyncSectionsFromDisk();
                return true;
            }

            bool allCompleted = SectionPartitioner.CoversRangeCompletely(currentSections, fileSize) &&
                                currentSections.All(s => s.IsCompleted);
            if (allCompleted)
                return true;

            bool needsRepartition =
                migrated ||
                model.PartitionedConnections != effectiveConnections ||
                (currentSections.Count == 1 && !currentSections[0].IsCompleted && effectiveConnections > 1) ||
                currentSections.Count > SectionPartitioner.MaxConnections ||
                !SectionPartitioner.CoversRangeCompletely(currentSections, fileSize);

            if (needsRepartition)
            {
                SectionRepartitionResult plan = SectionPartitioner.RepartitionWithMergePlan(
                    currentSections,
                    fileSize,
                    effectiveConnections,
                    GetPartFilePath);

                MaterializeRepartitionedFiles(tempFolder, plan);
                model.ReplaceSections(plan.Sections, effectiveConnections);
                repartitioned = true;
                SyncSectionsFromDisk();
            }

            return true;
        }

        private static void MaterializeRepartitionedFiles(string tempFolder, SectionRepartitionResult plan)
        {
            var keptInPlace = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var stagedToFinal = new List<(string StagePath, string FinalPath)>();
            var sectionByIndex = plan.Sections.ToDictionary(s => s.Index);

            try
            {
                // Phase 1: Stage merged or relocated slices into .hdmRepartStage files via verified copy.
                // Original part files are NOT modified or deleted until all staged files succeed.
                const int copyBufferSize = 1048576;
                byte[] copyBuffer = ArrayPool<byte>.Shared.Rent(copyBufferSize);
                try
                {
                    foreach (var kvp in plan.MergeSourcesBySectionIndex)
                    {
                        if (!sectionByIndex.TryGetValue(kvp.Key, out DownloadSection? targetSection))
                            continue;

                        List<SectionSourceSlice> slices = kvp.Value;
                        if (slices.Count == 0)
                            continue;

                        string finalPath = targetSection.PartFilePath;

                        if (slices.Count == 1 &&
                            slices[0].SourceOffset == 0 &&
                            string.Equals(slices[0].SourcePath, finalPath, StringComparison.OrdinalIgnoreCase))
                        {
                            if (!File.Exists(finalPath) || new FileInfo(finalPath).Length < slices[0].ByteCount)
                                throw new IOException($"Source part file '{finalPath}' is missing or shorter than expected ({slices[0].ByteCount} bytes).");

                            keptInPlace[finalPath] = slices[0].ByteCount;
                            continue;
                        }

                        string stagePath = finalPath + ".hdmRepartStage";
                        if (File.Exists(stagePath))
                            File.Delete(stagePath);

                        stagedToFinal.Add((stagePath, finalPath));

                        using (var dst = new FileStream(stagePath, FileMode.Create, FileAccess.Write, FileShare.None, copyBufferSize))
                        {
                            foreach (SectionSourceSlice slice in slices)
                            {
                                if (slice.ByteCount <= 0)
                                    continue;

                                if (string.IsNullOrWhiteSpace(slice.SourcePath) || !File.Exists(slice.SourcePath))
                                    throw new FileNotFoundException($"Missing source part file during repartition: {slice.SourcePath}");

                                long remaining = slice.ByteCount;
                                using (var src = new FileStream(slice.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, copyBufferSize))
                                {
                                    if (slice.SourceOffset > 0)
                                    {
                                        if (src.Length < slice.SourceOffset + slice.ByteCount)
                                            throw new IOException($"Source part file '{slice.SourcePath}' is shorter than required range.");
                                        src.Seek(slice.SourceOffset, SeekOrigin.Begin);
                                    }

                                    while (remaining > 0)
                                    {
                                        int toRead = (int)Math.Min(copyBufferSize, remaining);
                                        int read = src.Read(copyBuffer, 0, toRead);
                                        if (read == 0)
                                            throw new EndOfStreamException($"Unexpected EOF copying '{slice.SourcePath}' ({remaining} bytes remaining).");
                                        dst.Write(copyBuffer, 0, read);
                                        remaining -= read;
                                    }
                                }
                            }

                            dst.Flush();
                        }
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(copyBuffer);
                }

                // Phase 2: All stage files are complete and verified. Trim kept-in-place files, remove unused parts, and promote stage files.
                foreach (var kept in keptInPlace)
                {
                    var fi = new FileInfo(kept.Key);
                    if (fi.Exists && fi.Length > kept.Value)
                    {
                        using var trimFs = new FileStream(kept.Key, FileMode.Open, FileAccess.Write, FileShare.None);
                        trimFs.SetLength(kept.Value);
                    }
                }

                foreach (string obsolete in plan.ObsoletePartFiles)
                {
                    if (!string.IsNullOrWhiteSpace(obsolete) &&
                        !keptInPlace.ContainsKey(obsolete) &&
                        File.Exists(obsolete))
                    {
                        try { File.Delete(obsolete); } catch { }
                    }
                }

                if (Directory.Exists(tempFolder))
                {
                    foreach (string existingPart in Directory.GetFiles(tempFolder, "*.part"))
                    {
                        if (!keptInPlace.ContainsKey(existingPart))
                        {
                            try { File.Delete(existingPart); } catch { }
                        }
                    }
                }

                foreach ((string stagePath, string finalPath) in stagedToFinal)
                {
                    if (File.Exists(stagePath))
                        File.Move(stagePath, finalPath, overwrite: true);
                }
            }
            catch
            {
                // Clean up only temporary staging files; original part files remain intact.
                foreach ((string stagePath, _) in stagedToFinal)
                {
                    try
                    {
                        if (File.Exists(stagePath))
                            File.Delete(stagePath);
                    }
                    catch { }
                }
                throw;
            }
        }

        public void RefreshRateLimit()
        {
            long speedLimitKb = model.ConfigViewModel?.SpeedLimit ?? 0;
            long speedLimitBytesPerSec = speedLimitKb > 0
                ? UnitConverter.ConvertToByte(Unit.Kb, speedLimitKb)
                : 0;
            sharedRateLimiter.UpdateRate(speedLimitBytesPerSec);

            var container = model.Container;
            var containerLimiter = (container != null && !container.IsMain && container.SpeedLimit > 0)
                ? container.ContainerRateLimiter
                : null;
            foreach (var entry in sectionStreams.Values)
            {
                entry.Stream.SetSecondaryRateLimiter(containerLimiter);
            }
        }

        public ThrottledStream OpenSectionStream(DownloadSection section, int activeWorkerCount)
        {
            if (section == null)
                throw new ArgumentNullException(nameof(section));

            RefreshRateLimit();

            if (sectionStreams.TryGetValue(section.Index, out var existing))
            {
                if (!existing.Stream.Disposed && existing.Stream.CanWrite)
                {
                    if (existing.Stream.Length > section.DownloadedBytes)
                        existing.Stream.SetLength(section.DownloadedBytes);
                    else if (existing.Stream.Length < section.DownloadedBytes)
                        section.DownloadedBytes = existing.Stream.Length;

                    existing.Stream.Position = section.DownloadedBytes;
                    var container = model.Container;
                    existing.Stream.SetSecondaryRateLimiter(
                        (container != null && !container.IsMain && container.SpeedLimit > 0)
                            ? container.ContainerRateLimiter
                            : null);
                    return existing.Stream;
                }

                CloseSectionStream(section.Index);
            }

            ThrottledStream? stream = IOUtility.CreateStream(
                section.PartFilePath,
                sharedRateLimiter,
                maxFileSize: 0,
                FileMode.OpenOrCreate);

            if (stream == null)
                throw new IOException($"Failed to open part stream at {section.PartFilePath}");

            int streamId = IOUtility.GetStreamID(stream);
            if (stream.Length > section.DownloadedBytes)
                stream.SetLength(section.DownloadedBytes);
            else if (stream.Length < section.DownloadedBytes)
                section.DownloadedBytes = stream.Length;

            stream.Position = section.DownloadedBytes;
            var ownerContainer = model.Container;
            stream.SetSecondaryRateLimiter(
                (ownerContainer != null && !ownerContainer.IsMain && ownerContainer.SpeedLimit > 0)
                    ? ownerContainer.ContainerRateLimiter
                    : null);
            sectionStreams[section.Index] = (streamId, stream);
            IoState = IoState.FileOk;
            return stream;
        }

        public void CloseSectionStream(int sectionIndex)
        {
            if (sectionStreams.TryRemove(sectionIndex, out var entry))
            {
                IOUtility.CloseStream(entry.StreamId);
            }
        }

        public void CloseAllSectionStreams()
        {
            foreach (int key in sectionStreams.Keys.ToList())
            {
                CloseSectionStream(key);
            }
            CloseFile();
        }

        public async Task MergeSectionsAsync(
            CancellationToken cancellationToken = default,
            Action<float>? onMergeProgress = null)
        {
            CloseAllSectionStreams();

            string tempFolder = GetTempFolderPath()
                ?? throw new InvalidOperationException("Temp folder path is unavailable.");
            string finalPath = model.FileSavePath
                ?? throw new InvalidOperationException("Final file save path is null.");

            string? targetDir = Path.GetDirectoryName(finalPath);
            if (!string.IsNullOrEmpty(targetDir))
                Directory.CreateDirectory(targetDir);

            List<DownloadSection> orderedSections = model.GetSectionsSnapshot();
            if (orderedSections.Count == 0)
                throw new InvalidOperationException("No download sections exist to merge.");

            long expectedTotal = model.FileSize.OriginData;
            long verifiedSize = 0;

            foreach (DownloadSection section in orderedSections)
            {
                if (string.IsNullOrWhiteSpace(section.PartFilePath) || !File.Exists(section.PartFilePath))
                    throw new FileNotFoundException($"Missing section part file: {section.PartFilePath}");

                long actualLen = new FileInfo(section.PartFilePath).Length;
                if (section.EndOffset >= section.StartOffset && actualLen < section.TotalBytes)
                {
                    throw new InvalidDataException(
                        $"Section {section.Index} is incomplete ({actualLen} / {section.TotalBytes} bytes).");
                }
                verifiedSize += section.EndOffset >= section.StartOffset ? section.TotalBytes : actualLen;
            }

            if (expectedTotal > 0 && verifiedSize != expectedTotal)
            {
                throw new InvalidDataException(
                    $"Merged size mismatch: expected {expectedTotal} bytes, got {verifiedSize} bytes.");
            }

            if (expectedTotal > 0 && !SectionPartitioner.CoversRangeCompletely(orderedSections, expectedTotal))
            {
                throw new InvalidDataException(
                    $"Download sections do not cover the expected range [0 .. {expectedTotal - 1}] contiguously.");
            }

            long totalMergeBytes = expectedTotal > 0 ? expectedTotal : verifiedSize;
            long mergedBytes = 0;
            long lastProgressTick = Environment.TickCount64;
            onMergeProgress?.Invoke(0f);

            string stagingPath = finalPath + ".hdmMergeTmp";
            if (File.Exists(stagingPath))
                File.Delete(stagingPath);

            try
            {
                const int mergeBufferSize = 1048576; // 1 MB
                byte[] mergeBuffer = ArrayPool<byte>.Shared.Rent(mergeBufferSize);
                try
                {
                    using (var destStream = new FileStream(
                        stagingPath,
                        FileMode.Create,
                        FileAccess.Write,
                        FileShare.None,
                        mergeBufferSize,
                        useAsync: true))
                    {
                        foreach (DownloadSection section in orderedSections)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            long remainingToCopy = section.EndOffset >= section.StartOffset
                                ? section.TotalBytes
                                : long.MaxValue;

                            using var srcStream = new FileStream(
                                section.PartFilePath,
                                FileMode.Open,
                                FileAccess.Read,
                                FileShare.Read,
                                mergeBufferSize,
                                useAsync: true);

                            while (remainingToCopy > 0)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                int toRead = (int)Math.Min(mergeBufferSize, remainingToCopy);
                                int read = await srcStream.ReadAsync(mergeBuffer.AsMemory(0, toRead), cancellationToken);
                                if (read == 0)
                                    break;

                                await destStream.WriteAsync(mergeBuffer.AsMemory(0, read), cancellationToken);
                                if (remainingToCopy != long.MaxValue)
                                    remainingToCopy -= read;

                                mergedBytes += read;
                                if (totalMergeBytes > 0 && onMergeProgress != null)
                                {
                                    long now = Environment.TickCount64;
                                    if (now - lastProgressTick >= 40 || mergedBytes >= totalMergeBytes)
                                    {
                                        lastProgressTick = now;
                                        float pct = Math.Min(100f, (float)(mergedBytes * 100.0 / totalMergeBytes));
                                        onMergeProgress(pct);
                                    }
                                }
                            }
                        }

                        await destStream.FlushAsync(cancellationToken);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(mergeBuffer);
                }

                onMergeProgress?.Invoke(100f);

                long stagedLength = new FileInfo(stagingPath).Length;
                if (expectedTotal > 0 && stagedLength != expectedTotal)
                {
                    throw new InvalidDataException(
                        $"Staged file size mismatch: expected {expectedTotal} bytes, got {stagedLength} bytes.");
                }

                if (File.Exists(finalPath))
                    File.Delete(finalPath);

                // Move the verified final file into place BEFORE deleting the temp parts folder
                // so a move failure never destroys the downloaded .part files.
                File.Move(stagingPath, finalPath, overwrite: true);

                if (Directory.Exists(tempFolder))
                {
                    try { Directory.Delete(tempFolder, recursive: true); } catch { }
                }

                if (expectedTotal <= 0)
                {
                    long finalLen = new FileInfo(finalPath).Length;
                    model.FileSize = new UnitValue(finalLen);
                    model.DownloadedSize = new UnitValue(finalLen);
                    model.CurrentPercent = 100f;
                }
                else
                {
                    model.DownloadedSize = new UnitValue(stagedLength);
                }
            }
            catch
            {
                try
                {
                    if (File.Exists(stagingPath))
                        File.Delete(stagingPath);
                }
                catch { }
                throw;
            }
        }

        private void DeletePartFilesOnly()
        {
            string? tempFolder = GetTempFolderPath();
            if (!string.IsNullOrEmpty(tempFolder) && Directory.Exists(tempFolder))
            {
                foreach (string file in Directory.GetFiles(tempFolder, "*.part"))
                {
                    try { File.Delete(file); } catch { }
                }
            }
        }

        public void DeleteTempFolder()
        {
            CloseAllSectionStreams();

            string? tempFolder = GetTempFolderPath();
            if (!string.IsNullOrEmpty(tempFolder) && Directory.Exists(tempFolder))
            {
                try { Directory.Delete(tempFolder, recursive: true); } catch { }
            }

            if (!string.IsNullOrWhiteSpace(model?.FileSavePath))
            {
                string stagingPath = model.FileSavePath + ".hdmMergeTmp";
                if (File.Exists(stagingPath))
                {
                    try { File.Delete(stagingPath); } catch { }
                }
                string migratingPath = model.FileSavePath + ".hdmMigrating";
                if (File.Exists(migratingPath))
                {
                    try { File.Delete(migratingPath); } catch { }
                }
            }
        }

        #region Legacy / Single-Stream Helpers
        public void ResetFileData()
        {
            CloseAllSectionStreams();
            DeletePartFilesOnly();
        }

        public void Reset()
        {
            if (isStreamOpen && fileStream is ThrottledStream)
            {
                fileStream.Position = 0L;
                fileStream.Flush();
            }
        }

        public void ClearTempFile()
        {
            CloseAllSectionStreams();
        }

        public void OpenFile()
        {
            if (this.model.FileSavePath == null)
                throw new FileNotFoundException("File not found");

            if (!isStreamOpen && File.Exists(this.model.FileSavePath))
            {
                long maxFileSize = UnitConverter.ConvertToByte(Unit.Gb, this.model.ConfigViewModel?.MaxFileSize ?? 0);
                ThrottledStream? stream = IOUtility.CreateStream(
                    this.model.FileSavePath,
                    this.model.ConfigViewModel?.SpeedLimit ?? 0,
                    maxFileSize,
                    FileMode.Open);
                if (stream != null)
                {
                    this.FSID = IOUtility.GetStreamID(stream);
                    isStreamOpen = true;
                    IoState = IoState.FileOk;
                    this.fileStream = stream;
                    this.fileStream.Position = this.fileStream.Length;
                    this.model.DownloadedSize = new UnitValue(this.fileStream.Length);
                }
            }
        }

        public void CloseFile()
        {
            if (fileStream != null && isStreamOpen)
            {
                IOUtility.CloseStream(FSID);
                this.isStreamOpen = false;
                this.IoState = IoState.FileNotOpen;
                fileStream = null;
            }
        }

        public void writeToFile(byte[]? data, int count)
        {
            if (data == null)
                throw new ArgumentNullException(nameof(data), "data is null");
            if (!isStreamOpen)
                OpenFile();
            fileStream?.Write(data, 0, count);
            fileStream?.Flush();
        }
        #endregion
    }
}
