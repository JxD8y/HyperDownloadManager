using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using HyperDownloadManager.Tests.TestInfrastructure;
using HyperDownloadManager.Utils;
using HyperDownloadManager.ViewModels.Download;
using HyperDownloadManager.ViewModels.Download.DownloadIO;

namespace HyperDownloadManager.Tests.FileIntegrity
{
    [Collection("FileIntegrity")]
    [Trait("Category", "FileIntegrity")]
    [Trait("Subcategory", "DiskCrashAndMigration")]
    public sealed class DiskCrashAndMigrationIntegrityTests
    {
        private readonly DownloadTestEnvironment env;

        public DiskCrashAndMigrationIntegrityTests(DownloadTestEnvironment env)
        {
            this.env = env;
        }

        [Fact]
        public async Task CrashRecovery_LegacyFolderAtFileSavePath_MigratesResumesAndMatchesSha256()
        {
            await using var server = new FaultInjectingHttpServer(512 * 1024 + 63);
            string dir = env.CreateCaseDirectory(nameof(CrashRecovery_LegacyFolderAtFileSavePath_MigratesResumesAndMatchesSha256));
            string savePath = Path.Combine(dir, "legacy_folder.bin");

            // Simulate pre-fix temp folder located directly at FileSavePath with section 0 completed.
            Directory.CreateDirectory(savePath);
            int half = server.Payload.Length / 2;
            string legacyPart0 = Path.Combine(savePath, "part_0.part");
            File.WriteAllBytes(legacyPart0, server.Payload[..half]);

            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                server.FileUrl, savePath, server.Payload.Length, resumable: true, connections: 2);
            model.ReplaceSections(new List<DownloadSection>
            {
                new DownloadSection { Index = 0, StartOffset = 0, EndOffset = half - 1, DownloadedBytes = half, PartFilePath = legacyPart0 },
                new DownloadSection { Index = 1, StartOffset = half, EndOffset = server.Payload.Length - 1, DownloadedBytes = 0, PartFilePath = Path.Combine(savePath, "part_1.part") }
            }, 2);

            await model.Supervisor!.StartAsync(ignoreCondition: true);
            DownloadState state = await DownloadTestEnvironment.WaitUntilTerminalAsync(model, TimeSpan.FromSeconds(15));

            Assert.Equal(DownloadState.Completed, state);
            Assert.True(File.Exists(savePath));
            Assert.Equal(server.ExpectedSha256, FaultInjectingHttpServer.ComputeFileSha256(savePath));
        }

        [Fact]
        public async Task CrashRecovery_LegacySinglePartialFile_MigratesSplitsAndMatchesSha256()
        {
            await using var server = new FaultInjectingHttpServer(512 * 1024 + 29);
            string dir = env.CreateCaseDirectory(nameof(CrashRecovery_LegacySinglePartialFile_MigratesSplitsAndMatchesSha256));
            string savePath = Path.Combine(dir, "legacy_single.bin");
            string legacyHdmTemp = savePath + "." + IOUtility.TempExtension;

            int prefixLen = 100_000;
            File.WriteAllBytes(legacyHdmTemp, server.Payload[..prefixLen]);

            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                server.FileUrl, savePath, server.Payload.Length, resumable: true, connections: 4);

            await model.Supervisor!.StartAsync(ignoreCondition: true);
            DownloadState state = await DownloadTestEnvironment.WaitUntilTerminalAsync(model, TimeSpan.FromSeconds(15));

            Assert.Equal(DownloadState.Completed, state);
            Assert.False(File.Exists(legacyHdmTemp));
            Assert.Equal(server.ExpectedSha256, FaultInjectingHttpServer.ComputeFileSha256(savePath));
        }

        [Fact]
        public async Task RepartitionFailure_LockedOrShortPart_PreservesOriginalPartsAndRecoversSha256()
        {
            await using var server = new FaultInjectingHttpServer(256 * 1024 + 101);
            string dir = env.CreateCaseDirectory(nameof(RepartitionFailure_LockedOrShortPart_PreservesOriginalPartsAndRecoversSha256));
            string savePath = Path.Combine(dir, "repart_fail.bin");

            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                server.FileUrl, savePath, server.Payload.Length, resumable: true, connections: 2);
            var io = new IOCore(model);
            io.PrepareOrRepartitionSections(2, out _);

            // Populate section 0 completely and section 1 partially so repartitioning 2 -> 4 must merge part_0 + part_1 into part_0.part.hdmRepartStage.
            long s0Bytes = model.Sections[0].TotalBytes;
            long s1Bytes = 32768;
            File.WriteAllBytes(model.Sections[0].PartFilePath, server.Payload[..((int)s0Bytes)]);
            File.WriteAllBytes(
                model.Sections[1].PartFilePath,
                server.Payload.AsSpan((int)model.Sections[1].StartOffset, (int)s1Bytes).ToArray());
            io.SyncSectionsFromDisk();

            // Hold an exclusive lock on part_1.part so MaterializeRepartitionedFiles fails during Phase 1 copy.
            using (var lockHandle = new FileStream(model.Sections[1].PartFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.ThrowsAny<IOException>(() => io.PrepareOrRepartitionSections(4, out _));
            }

            // Original part_0.part and part_1.part must still be intact, and no .hdmRepartStage files left behind.
            Assert.True(File.Exists(model.Sections[0].PartFilePath));
            Assert.True(File.Exists(model.Sections[1].PartFilePath));
            Assert.Equal(s0Bytes, new FileInfo(model.Sections[0].PartFilePath).Length);
            Assert.Equal(s1Bytes, new FileInfo(model.Sections[1].PartFilePath).Length);
            Assert.Empty(Directory.GetFiles(model.GetTempFolderPath()!, "*.hdmRepartStage"));

            // Now resume with 4 connections and verify final SHA-256.
            model.ConfigViewModel!.Connections = 4;
            await model.Supervisor!.StartAsync(ignoreCondition: true);
            DownloadState state = await DownloadTestEnvironment.WaitUntilTerminalAsync(model, TimeSpan.FromSeconds(15));

            Assert.Equal(DownloadState.Completed, state);
            Assert.Equal(server.ExpectedSha256, FaultInjectingHttpServer.ComputeFileSha256(savePath));
        }

        [Fact]
        public async Task MergeFailure_LockedTarget_PreservesPartsAndRecoversSha256()
        {
            await using var server = new FaultInjectingHttpServer(256 * 1024 + 71);
            string dir = env.CreateCaseDirectory(nameof(MergeFailure_LockedTarget_PreservesPartsAndRecoversSha256));
            string savePath = Path.Combine(dir, "merge_lock.bin");

            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                server.FileUrl, savePath, server.Payload.Length, resumable: true, connections: 4);
            var io = new IOCore(model);
            io.PrepareOrRepartitionSections(4, out _);

            foreach (DownloadSection sec in model.Sections)
            {
                File.WriteAllBytes(
                    sec.PartFilePath,
                    server.Payload.AsSpan((int)sec.StartOffset, (int)sec.TotalBytes).ToArray());
            }
            io.SyncSectionsFromDisk();

            // Create and exclusively lock the target file path so File.Move(staging, finalPath) fails during merge.
            using (var targetLock = new FileStream(savePath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                await Assert.ThrowsAnyAsync<IOException>(() => io.MergeSectionsAsync());
            }

            // All .part files inside .hdmParts must STILL exist intact!
            Assert.True(Directory.Exists(model.GetTempFolderPath()!));
            foreach (DownloadSection sec in model.Sections)
            {
                Assert.True(File.Exists(sec.PartFilePath));
                Assert.Equal(sec.TotalBytes, new FileInfo(sec.PartFilePath).Length);
            }

            // Unlock and retry merge; final SHA-256 must match.
            await io.MergeSectionsAsync();
            Assert.Equal(server.ExpectedSha256, FaultInjectingHttpServer.ComputeFileSha256(savePath));
        }

        [Fact]
        public async Task OversizedPartFileOnDisk_TrimmedToExactRangeAndMatchesSha256()
        {
            await using var server = new FaultInjectingHttpServer(256 * 1024 + 45);
            string dir = env.CreateCaseDirectory(nameof(OversizedPartFileOnDisk_TrimmedToExactRangeAndMatchesSha256));
            string savePath = Path.Combine(dir, "oversized_part.bin");

            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                server.FileUrl, savePath, server.Payload.Length, resumable: true, connections: 2);
            var io = new IOCore(model);
            io.PrepareOrRepartitionSections(2, out _);

            // Write valid section 0 + 8 KB of garbage beyond section 0's EndOffset!
            DownloadSection s0 = model.Sections[0];
            byte[] withGarbage = new byte[s0.TotalBytes + 8192];
            Buffer.BlockCopy(server.Payload, 0, withGarbage, 0, (int)s0.TotalBytes);
            new Random(123).NextBytes(withGarbage.AsSpan((int)s0.TotalBytes));
            File.WriteAllBytes(s0.PartFilePath, withGarbage);
            io.SyncSectionsFromDisk();

            await model.Supervisor!.StartAsync(ignoreCondition: true);
            DownloadState state = await DownloadTestEnvironment.WaitUntilTerminalAsync(model, TimeSpan.FromSeconds(15));

            Assert.Equal(DownloadState.Completed, state);
            Assert.Equal(server.Payload.Length, new FileInfo(savePath).Length);
            Assert.Equal(server.ExpectedSha256, FaultInjectingHttpServer.ComputeFileSha256(savePath));
        }

        [Fact]
        public async Task MergeSectionsAsync_ReportsProgressFromZeroToHundred()
        {
            const int totalSize = 3 * 1024 * 1024 + 513;
            byte[] payload = new byte[totalSize];
            new Random(42).NextBytes(payload);

            string dir = env.CreateCaseDirectory(nameof(MergeSectionsAsync_ReportsProgressFromZeroToHundred));
            string savePath = Path.Combine(dir, "merged_progress.bin");

            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                "http://localhost/merged_progress.bin", savePath, totalSize, resumable: true, connections: 4);
            var io = new IOCore(model);
            io.PrepareOrRepartitionSections(4, out _);

            foreach (DownloadSection sec in model.Sections)
            {
                File.WriteAllBytes(
                    sec.PartFilePath,
                    payload.AsSpan((int)sec.StartOffset, (int)sec.TotalBytes).ToArray());
            }
            io.SyncSectionsFromDisk();

            var reported = new List<float>();
            await io.MergeSectionsAsync(onMergeProgress: pct => reported.Add(pct));

            Assert.True(reported.Count >= 2);
            Assert.Equal(0f, reported[0]);
            Assert.Equal(100f, reported[^1]);
            for (int i = 1; i < reported.Count; i++)
            {
                Assert.True(reported[i] >= reported[i - 1], $"Merge progress went backwards: {reported[i - 1]} -> {reported[i]}");
            }
            Assert.Equal(totalSize, new FileInfo(savePath).Length);
        }
    }
}
