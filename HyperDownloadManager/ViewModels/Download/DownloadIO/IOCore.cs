using System;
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
        /// Migrates a partial single-file download (either at FileSavePath or legacy .hdmTemp)
        /// into the forced temp-folder partition structure without losing downloaded bytes.
        /// </summary>
        public bool MigrateLegacySingleFileIfNeeded()
        {
            if (model == null || model.IsCompleted || model.Sections.Count > 0)
                return false;

            string? finalPath = model.FileSavePath;
            string? tempFolder = GetTempFolderPath();
            if (string.IsNullOrWhiteSpace(finalPath) || string.IsNullOrWhiteSpace(tempFolder))
                return false;

            string legacyTempPath = finalPath + "." + IOUtility.TempExtension;
            string? legacySource = null;

            if (File.Exists(finalPath))
                legacySource = finalPath;
            else if (File.Exists(legacyTempPath))
                legacySource = legacyTempPath;

            if (legacySource == null)
                return false;

            long existingLength = new FileInfo(legacySource).Length;
            long totalSize = model.FileSize.OriginData;
            if (existingLength <= 0)
            {
                try { File.Delete(legacySource); } catch { }
                return false;
            }

            if (totalSize > 0 && existingLength > totalSize)
                existingLength = totalSize;

            // Move the file out of the way first in case legacySource == tempFolder path.
            string migratingPath = finalPath + ".hdmMigrating";
            if (File.Exists(migratingPath))
                File.Delete(migratingPath);

            File.Move(legacySource, migratingPath);
            Directory.CreateDirectory(tempFolder);

            string part0Path = GetPartFilePath(0);
            if (File.Exists(part0Path))
                File.Delete(part0Path);

            File.Move(migratingPath, part0Path);
            if (new FileInfo(part0Path).Length > existingLength)
            {
                using var fs = new FileStream(part0Path, FileMode.Open, FileAccess.Write, FileShare.None);
                fs.SetLength(existingLength);
            }

            model.Sections = new List<DownloadSection>
            {
                new DownloadSection
                {
                    Index = 0,
                    StartOffset = 0,
                    EndOffset = totalSize > 0 ? Math.Min(existingLength - 1, totalSize - 1) : existingLength - 1,
                    DownloadedBytes = existingLength,
                    PartFilePath = part0Path
                }
            };
            model.PartitionedConnections = 1;
            return true;
        }

        public long SyncSectionsFromDisk()
        {
            if (model == null)
                return 0;

            long total = 0;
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
            int minAllowedConnections = Math.Max(
                1,
                Math.Max(model.PartitionedConnections, model.Sections.Count(s => !s.IsCompleted)));

            int clampedRequested = Math.Clamp(targetConnections, minAllowedConnections, SectionPartitioner.MaxConnections);
            int effectiveConnections = (model.ResumeSupport && fileSize > 0)
                ? (int)Math.Clamp(clampedRequested, 1, Math.Min(SectionPartitioner.MaxConnections, fileSize))
                : 1;

            if (model.ResumeSupport && fileSize > 0 && model.ConfigViewModel != null && model.ConfigViewModel.Connections != (uint)clampedRequested)
            {
                model.ConfigViewModel.Connections = (uint)clampedRequested;
            }

            if (!model.ResumeSupport || fileSize <= 0)
            {
                // Cannot resume or split unknown-size / non-resumable download.
                DeletePartFilesOnly();
                model.Sections = SectionPartitioner.CreateInitialSections(fileSize, 1, GetPartFilePath);
                model.PartitionedConnections = 1;
                repartitioned = true;
                SyncSectionsFromDisk();
                return true;
            }

            if (model.Sections.Count == 0 ||
                (!migrated && !SectionPartitioner.CoversRangeCompletely(model.Sections, fileSize)))
            {
                DeletePartFilesOnly();
                model.Sections = SectionPartitioner.CreateInitialSections(fileSize, effectiveConnections, GetPartFilePath);
                model.PartitionedConnections = effectiveConnections;
                repartitioned = true;
                SyncSectionsFromDisk();
                return true;
            }

            bool allCompleted = SectionPartitioner.CoversRangeCompletely(model.Sections, fileSize) &&
                                model.Sections.All(s => s.IsCompleted);
            if (allCompleted)
                return true;

            bool needsRepartition =
                migrated ||
                model.PartitionedConnections != effectiveConnections ||
                (model.Sections.Count == 1 && !model.Sections[0].IsCompleted && effectiveConnections > 1) ||
                !SectionPartitioner.CoversRangeCompletely(model.Sections, fileSize);

            if (needsRepartition)
            {
                SectionRepartitionResult plan = SectionPartitioner.RepartitionWithMergePlan(
                    model.Sections,
                    fileSize,
                    effectiveConnections,
                    GetPartFilePath);

                MaterializeRepartitionedFiles(tempFolder, plan);
                model.Sections = plan.Sections;
                model.PartitionedConnections = effectiveConnections;
                repartitioned = true;
                SyncSectionsFromDisk();
            }

            return true;
        }

        private static void MaterializeRepartitionedFiles(string tempFolder, SectionRepartitionResult plan)
        {
            var keptInPlace = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var stagedToFinal = new List<(string StagePath, string FinalPath)>();
            var sectionByIndex = plan.Sections.ToDictionary(s => s.Index);

            // Phase 1: Stage any merged or relocated source slices into .hdmRepartStage files.
            foreach (var kvp in plan.MergeSourcesBySectionIndex)
            {
                if (!sectionByIndex.TryGetValue(kvp.Key, out DownloadSection? targetSection))
                    continue;

                List<SectionSourceSlice> slices = kvp.Value;
                if (slices.Count == 0)
                    continue;

                string finalPath = targetSection.PartFilePath;

                if (slices.Count == 1 &&
                    string.Equals(slices[0].SourcePath, finalPath, StringComparison.OrdinalIgnoreCase))
                {
                    if (File.Exists(finalPath))
                    {
                        var fi = new FileInfo(finalPath);
                        if (fi.Length > slices[0].ByteCount)
                        {
                            using var trimFs = new FileStream(finalPath, FileMode.Open, FileAccess.Write, FileShare.None);
                            trimFs.SetLength(slices[0].ByteCount);
                        }
                        keptInPlace.Add(finalPath);
                    }
                    continue;
                }

                string stagePath = finalPath + ".hdmRepartStage";
                if (File.Exists(stagePath))
                    File.Delete(stagePath);

                SectionSourceSlice first = slices[0];
                if (File.Exists(first.SourcePath))
                {
                    File.Move(first.SourcePath, stagePath, overwrite: true);
                    var fi = new FileInfo(stagePath);
                    if (fi.Length > first.ByteCount)
                    {
                        using var trimFs = new FileStream(stagePath, FileMode.Open, FileAccess.Write, FileShare.None);
                        trimFs.SetLength(first.ByteCount);
                    }
                }

                if (slices.Count > 1)
                {
                    const int copyBufferSize = 1048576;
                    byte[] copyBuffer = new byte[copyBufferSize];

                    using (var dst = new FileStream(stagePath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, copyBufferSize))
                    {
                        dst.Seek(0, SeekOrigin.End);
                        for (int i = 1; i < slices.Count; i++)
                        {
                            SectionSourceSlice slice = slices[i];
                            if (!File.Exists(slice.SourcePath) || slice.ByteCount <= 0)
                                continue;

                            long remaining = slice.ByteCount;
                            using (var src = new FileStream(slice.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, copyBufferSize))
                            {
                                while (remaining > 0)
                                {
                                    int toRead = (int)Math.Min(copyBuffer.Length, remaining);
                                    int read = src.Read(copyBuffer, 0, toRead);
                                    if (read == 0)
                                        break;
                                    dst.Write(copyBuffer, 0, read);
                                    remaining -= read;
                                }
                            }

                            try { File.Delete(slice.SourcePath); } catch { }
                        }
                        dst.Flush();
                    }
                }

                stagedToFinal.Add((stagePath, finalPath));
            }

            // Phase 2: Remove obsolete and unused part_*.part files before promoting staged files.
            foreach (string obsolete in plan.ObsoletePartFiles)
            {
                if (!string.IsNullOrWhiteSpace(obsolete) &&
                    !keptInPlace.Contains(obsolete) &&
                    File.Exists(obsolete))
                {
                    try { File.Delete(obsolete); } catch { }
                }
            }

            if (Directory.Exists(tempFolder))
            {
                foreach (string existingPart in Directory.GetFiles(tempFolder, "*.part"))
                {
                    if (!keptInPlace.Contains(existingPart))
                    {
                        try { File.Delete(existingPart); } catch { }
                    }
                }
            }

            // Phase 3: Promote staged files to their final part paths.
            foreach ((string stagePath, string finalPath) in stagedToFinal)
            {
                if (File.Exists(stagePath))
                    File.Move(stagePath, finalPath, overwrite: true);
            }
        }

        public ThrottledStream OpenSectionStream(DownloadSection section, int activeWorkerCount)
        {
            if (section == null)
                throw new ArgumentNullException(nameof(section));

            if (sectionStreams.TryGetValue(section.Index, out var existing))
            {
                return existing.Stream;
            }

            long speedLimitKb = model.ConfigViewModel?.SpeedLimit ?? 0;
            long speedLimitBytesPerSec = speedLimitKb > 0
                ? UnitConverter.ConvertToByte(Unit.Kb, speedLimitKb) / Math.Max(1, activeWorkerCount)
                : 0;

            ThrottledStream? stream = IOUtility.CreateStream(
                section.PartFilePath,
                speedLimitBytesPerSec,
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

        public async Task MergeSectionsAsync(CancellationToken cancellationToken = default)
        {
            CloseAllSectionStreams();

            string tempFolder = GetTempFolderPath()
                ?? throw new InvalidOperationException("Temp folder path is unavailable.");
            string finalPath = model.FileSavePath
                ?? throw new InvalidOperationException("Final file save path is null.");

            string? targetDir = Path.GetDirectoryName(finalPath);
            if (!string.IsNullOrEmpty(targetDir))
                Directory.CreateDirectory(targetDir);

            List<DownloadSection> orderedSections = model.Sections.OrderBy(s => s.StartOffset).ToList();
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

            string stagingPath = finalPath + ".hdmMergeTmp";
            if (File.Exists(stagingPath))
                File.Delete(stagingPath);

            try
            {
                const int mergeBufferSize = 1048576; // 1 MB
                byte[] mergeBuffer = new byte[mergeBufferSize];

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
                            int toRead = (int)Math.Min(mergeBuffer.Length, remainingToCopy);
                            int read = await srcStream.ReadAsync(mergeBuffer, 0, toRead, cancellationToken);
                            if (read == 0)
                                break;

                            await destStream.WriteAsync(mergeBuffer, 0, read, cancellationToken);
                            if (remainingToCopy != long.MaxValue)
                                remainingToCopy -= read;
                        }
                    }

                    await destStream.FlushAsync(cancellationToken);
                }

                // Remove the temp folder (and all part files) before moving the merged file into place,
                // since the temp folder shares the download's name in the destination folder.
                if (Directory.Exists(tempFolder))
                    Directory.Delete(tempFolder, recursive: true);

                if (File.Exists(finalPath))
                    File.Delete(finalPath);

                File.Move(stagingPath, finalPath, overwrite: true);

                if (expectedTotal <= 0)
                {
                    long finalLen = new FileInfo(finalPath).Length;
                    model.FileSize = new UnitValue(finalLen);
                    model.DownloadedSize = new UnitValue(finalLen);
                    model.CurrentPercent = 100f;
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
