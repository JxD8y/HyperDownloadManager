using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HyperDownloadManager.Tests.TestInfrastructure;
using HyperDownloadManager.ViewModels.Download;
using HyperDownloadManager.ViewModels.Download.DownloadCore;
using HyperDownloadManager.ViewModels.Download.DownloadIO;

namespace HyperDownloadManager.Tests.FileIntegrity
{
    [Collection("FileIntegrity")]
    [Trait("Category", "FileIntegrity")]
    [Trait("Subcategory", "SpeedRecoveryAndThroughput")]
    public sealed class SpeedRecoveryAndThroughputTests
    {
        private readonly DownloadTestEnvironment env;

        public SpeedRecoveryAndThroughputTests(DownloadTestEnvironment env)
        {
            this.env = env;
        }

        [Fact]
        public async Task LowSpeedRecovery_RecyclesSlowConnectionAndCompletesWithExactSha256()
        {
            await using var server = new FaultInjectingHttpServer(512 * 1024 + 123);
            int requestSeq = 0;
            // First connection is heavily throttled (~27 KB/s); recycled connection runs at full speed.
            server.FaultPolicy = (_, _) =>
            {
                int n = Interlocked.Increment(ref requestSeq);
                return n == 1 ? (null, null, 600) : (null, null, 0);
            };

            string dir = env.CreateCaseDirectory(nameof(LowSpeedRecovery_RecyclesSlowConnectionAndCompletesWithExactSha256));
            string savePath = Path.Combine(dir, "low_speed_recycle.bin");

            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                server.FileUrl, savePath, server.Payload.Length, resumable: true, connections: 1);

            model.Supervisor!.EnableLowSpeedRecoveryOverride = true;
            model.Supervisor.LowSpeedThresholdBytesPerSecOverride = 64 * 1024;
            model.Supervisor.LowSpeedGraceMsOverride = 500;
            model.Supervisor.LowSpeedCheckSecondsOverride = 2;
            model.Supervisor.EnableTailSplittingOverride = false;
            model.Supervisor.EnableAdaptiveConnectionsOverride = false;

            await model.Supervisor.StartAsync(ignoreCondition: true);
            DownloadState finalState = await DownloadTestEnvironment.WaitUntilTerminalAsync(model, TimeSpan.FromSeconds(20));

            Assert.Equal(DownloadState.Completed, finalState);
            Assert.True(model.Supervisor.SectionRecycleCount >= 1, $"Expected >= 1 section recycle, got {model.Supervisor.SectionRecycleCount}");
            Assert.Equal(server.ExpectedSha256, FaultInjectingHttpServer.ComputeFileSha256(savePath));
        }

        [Fact]
        public async Task TailSplitting_SlowLastSectionIsSplitAcrossIdleWorkersAndMatchesSha256()
        {
            await using var server = new FaultInjectingHttpServer(1024 * 1024 + 409);
            server.FaultPolicy = (_, rangeHeader) =>
            {
                if (!string.IsNullOrEmpty(rangeHeader) && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                {
                    string startToken = rangeHeader["bytes=".Length..].Split('-')[0];
                    if (long.TryParse(startToken, out long startOffset) && startOffset >= 700_000)
                    {
                        // Slow down the tail region so workers 0..2 finish first and steal from section 3.
                        return (null, null, 40);
                    }
                }
                return (null, null, 0);
            };

            string dir = env.CreateCaseDirectory(nameof(TailSplitting_SlowLastSectionIsSplitAcrossIdleWorkersAndMatchesSha256));
            string savePath = Path.Combine(dir, "tail_split.bin");

            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                server.FileUrl, savePath, server.Payload.Length, resumable: true, connections: 4);

            model.Supervisor!.EnableTailSplittingOverride = true;
            model.Supervisor.MinTailSplitBytesOverride = 65536;
            model.Supervisor.EnableLowSpeedRecoveryOverride = false;
            model.Supervisor.EnableAdaptiveConnectionsOverride = false;

            await model.Supervisor.StartAsync(ignoreCondition: true);
            DownloadState finalState = await DownloadTestEnvironment.WaitUntilTerminalAsync(model, TimeSpan.FromSeconds(25));

            Assert.Equal(DownloadState.Completed, finalState);
            Assert.True(model.Supervisor.TailSplitCount >= 1, $"Expected >= 1 tail split, got {model.Supervisor.TailSplitCount}");
            Assert.Equal(server.ExpectedSha256, FaultInjectingHttpServer.ComputeFileSha256(savePath));
        }

        [Fact]
        public async Task PerSlotIsolation_RecycleOneSlotLeavesSiblingSlotIntactAndMatchesSha256()
        {
            await using var server = new FaultInjectingHttpServer(512 * 1024 + 77);
            string dir = env.CreateCaseDirectory(nameof(PerSlotIsolation_RecycleOneSlotLeavesSiblingSlotIntactAndMatchesSha256));
            string savePath = Path.Combine(dir, "slot_recycle.bin");

            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                server.FileUrl, savePath, server.Payload.Length, resumable: true, connections: 2);
            var io = new IOCore(model);
            IDownloadCore core = CoreFactory.CreateDownloadCore(model.ConfigViewModel, DownloadType.HttpDownload)!;
            core.ResumeSupport = true;
            io.PrepareOrRepartitionSections(2, out _);

            DownloadSection s0 = model.Sections[0];
            DownloadSection s1 = model.Sections[1];

            // Download first 64 KB on slot 0, then recycle slot 0 while slot 1 runs concurrently.
            var st0 = io.OpenSectionStream(s0, 2);
            using (var cts0 = new CancellationTokenSource())
            {
                await core.DownloadSectionAsync(
                    s0,
                    server.Payload.Length,
                    st0,
                    canContinue: next =>
                    {
                        if (s0.DownloadedBytes + next > 65536)
                        {
                            cts0.Cancel();
                            return false;
                        }
                        return true;
                    },
                    onBytesWritten: null,
                    cts0.Token,
                    connectionSlot: 0);
            }
            io.CloseSectionStream(s0.Index);

            Task<SectionDownloadResult> t1 = Task.Run(async () =>
            {
                var st1 = io.OpenSectionStream(s1, 2);
                SectionDownloadResult r1 = await core.DownloadSectionAsync(
                    s1, server.Payload.Length, st1, null, null, CancellationToken.None, connectionSlot: 1);
                io.CloseSectionStream(s1.Index);
                return r1;
            });

            core.RecycleConnection(0);
            var st0Resumed = io.OpenSectionStream(s0, 2);
            SectionDownloadResult r0 = await core.DownloadSectionAsync(
                s0, server.Payload.Length, st0Resumed, null, null, CancellationToken.None, connectionSlot: 0);
            io.CloseSectionStream(s0.Index);

            SectionDownloadResult r1Result = await t1;
            core.DisposeClients();

            Assert.Equal(SectionDownloadStatus.Completed, r0.Status);
            Assert.Equal(SectionDownloadStatus.Completed, r1Result.Status);

            await io.MergeSectionsAsync();
            Assert.Equal(server.ExpectedSha256, FaultInjectingHttpServer.ComputeFileSha256(savePath));
        }

        [Fact]
        public async Task SpeedRecovery_DoesNotCreateNewConnections_AndRecyclesExistingConnectionsOnly()
        {
            await using var server = new FaultInjectingHttpServer(1024 * 1024 + 33);
            int requestSeq = 0;
            // First 2 connections are heavily throttled (~46 KB/s); recycled connections run at full speed.
            server.FaultPolicy = (_, _) =>
            {
                int n = Interlocked.Increment(ref requestSeq);
                return n <= 2 ? (null, null, 350) : (null, null, 0);
            };

            string dir = env.CreateCaseDirectory(nameof(SpeedRecovery_DoesNotCreateNewConnections_AndRecyclesExistingConnectionsOnly));
            string savePath = Path.Combine(dir, "no_scale_up.bin");

            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                server.FileUrl, savePath, server.Payload.Length, resumable: true, connections: 2);

            model.Supervisor!.EnableAdaptiveConnectionsOverride = true;
            model.Supervisor.EnableTailSplittingOverride = true;
            model.Supervisor.EnableLowSpeedRecoveryOverride = true;
            model.Supervisor.LowSpeedThresholdBytesPerSecOverride = 128 * 1024;
            model.Supervisor.LowSpeedGraceMsOverride = 300;
            model.Supervisor.LowSpeedCheckSecondsOverride = 1;
            model.Supervisor.MinTailSplitBytesOverride = 65536;

            await model.Supervisor.StartAsync(ignoreCondition: true);
            DownloadState finalState = await DownloadTestEnvironment.WaitUntilTerminalAsync(model, TimeSpan.FromSeconds(30));

            Assert.Equal(DownloadState.Completed, finalState);
            Assert.Equal(0, model.Supervisor.AdaptiveScaleUpCount);
            Assert.Equal(2u, model.ConfigViewModel!.Connections);
            Assert.True(model.Supervisor.SectionRecycleCount >= 1, $"Expected >= 1 section recycle, got {model.Supervisor.SectionRecycleCount}");
            Assert.Equal(server.ExpectedSha256, FaultInjectingHttpServer.ComputeFileSha256(savePath));
        }

        [Fact]
        public async Task SharedRateLimiter_ReclaimsFinishedWorkersBandwidthAndSkipsFalseRecovery()
        {
            await using var server = new FaultInjectingHttpServer(768 * 1024);
            string dir = env.CreateCaseDirectory(nameof(SharedRateLimiter_ReclaimsFinishedWorkersBandwidthAndSkipsFalseRecovery));
            string savePath = Path.Combine(dir, "shared_limiter.bin");

            // 4 connections with 256 KB/s global cap. Pre-complete sections 0..2 (576 KB) so only section 3 (192 KB) remains,
            // and keep tail-splitting off so a single section downloads 192 KB.
            // With static 256/4 = 64 KB/s, 192 KB takes >= 3.0s; with SharedRateLimiter, it reclaims all 256 KB/s (~0.75s - 1.2s).
            // Wait: use 1024 KB total -> 256 KB remaining so SpeedTimer (1s) also ticks mid-transfer (~1.0s vs >= 4.0s).
            server.ReplacePayload(1024 * 1024, seed: 55, newEtag: "\"v55\"");
            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                server.FileUrl, savePath, server.Payload.Length, resumable: true, connections: 4, speedLimitKb: 256);

            var io = model.Supervisor!.IOCore;
            io.PrepareOrRepartitionSections(4, out _);

            for (int i = 0; i < 3; i++)
            {
                DownloadSection sec = model.Sections[i];
                byte[] slice = server.Payload.AsSpan((int)sec.StartOffset, (int)sec.TotalBytes).ToArray();
                File.WriteAllBytes(sec.PartFilePath, slice);
            }
            io.SyncSectionsFromDisk();

            // Set aggressive thresholds to verify user-configured SpeedLimit prevents false recovery/scale-up.
            model.Supervisor.EnableTailSplittingOverride = false;
            model.Supervisor.EnableLowSpeedRecoveryOverride = true;
            model.Supervisor.EnableAdaptiveConnectionsOverride = true;
            model.Supervisor.LowSpeedThresholdBytesPerSecOverride = 1024 * 1024;
            model.Supervisor.LowSpeedGraceMsOverride = 100;
            model.Supervisor.LowSpeedCheckSecondsOverride = 1;

            var sw = Stopwatch.StartNew();
            await model.Supervisor.StartAsync(ignoreCondition: true);
            DownloadState finalState = await DownloadTestEnvironment.WaitUntilTerminalAsync(model, TimeSpan.FromSeconds(15));
            sw.Stop();

            Assert.Equal(DownloadState.Completed, finalState);
            Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(2500), $"Expected shared limiter to reclaim full 256 KB/s (<2.5s for 256 KB vs >=4.0s static split), took {sw.Elapsed.TotalMilliseconds:F0} ms");
            Assert.Equal(0, model.Supervisor.SectionRecycleCount);
            Assert.Equal(0, model.Supervisor.AdaptiveScaleUpCount);
            Assert.Equal(server.ExpectedSha256, FaultInjectingHttpServer.ComputeFileSha256(savePath));
        }

        [Fact]
        public async Task SpeedRecovery_InternetDropMidDownload_PreservesConnectionCountAndRecoversSha256()
        {
            await using var server = new FaultInjectingHttpServer(1024 * 1024 + 77);
            int requestSeq = 0;
            // First 10 requests simulate a sudden connection stall/drop (first chunk delayed ~4s, then normal on recycled connections).
            server.FaultPolicy = (_, _) =>
            {
                int n = Interlocked.Increment(ref requestSeq);
                if (n <= 10)
                    return (null, null, 4000);
                return (null, null, 0);
            };

            string dir = env.CreateCaseDirectory(nameof(SpeedRecovery_InternetDropMidDownload_PreservesConnectionCountAndRecoversSha256));
            string savePath = Path.Combine(dir, "internet_drop_10_conns.bin");

            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                server.FileUrl, savePath, server.Payload.Length, resumable: true, connections: 10);

            model.Supervisor!.EnableAdaptiveConnectionsOverride = true;
            model.Supervisor.EnableTailSplittingOverride = true;
            model.Supervisor.EnableLowSpeedRecoveryOverride = true;
            model.Supervisor.LowSpeedThresholdBytesPerSecOverride = 64 * 1024;
            model.Supervisor.LowSpeedGraceMsOverride = 300;
            model.Supervisor.LowSpeedCheckSecondsOverride = 1;
            model.Supervisor.MinTailSplitBytesOverride = 65536;

            await model.Supervisor.StartAsync(ignoreCondition: true);
            DownloadState finalState = await DownloadTestEnvironment.WaitUntilTerminalAsync(model, TimeSpan.FromSeconds(30));

            Assert.Equal(DownloadState.Completed, finalState);
            Assert.Equal(0, model.Supervisor.AdaptiveScaleUpCount);
            Assert.Equal(10u, model.ConfigViewModel!.Connections);
            Assert.True(model.Supervisor.SectionRecycleCount >= 1, $"Expected >= 1 recycled connection, got {model.Supervisor.SectionRecycleCount}");
            Assert.Equal(server.ExpectedSha256, FaultInjectingHttpServer.ComputeFileSha256(savePath));
        }

        [Fact]
        public void ZeroProgressMultiSection_RepartitionToSingleConnection_SucceedsWithoutThrowing()
        {
            string dir = env.CreateCaseDirectory(nameof(ZeroProgressMultiSection_RepartitionToSingleConnection_SucceedsWithoutThrowing));
            string savePath = Path.Combine(dir, "zero_progress_repart.bin");

            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                "http://127.0.0.1:1/test.bin", savePath, 1024 * 1024, resumable: true, connections: 4);
            var io = model.Supervisor!.IOCore;

            io.PrepareOrRepartitionSections(4, out _);
            Assert.Equal(4, model.Sections.Count);

            // With 0 bytes downloaded, reducing back down to 1 connection must succeed cleanly.
            io.PrepareOrRepartitionSections(1, out bool repartitioned);
            Assert.True(repartitioned);
            Assert.Single(model.Sections);
        }

        [Fact]
        public async Task DefaultSettings_AsymmetricThreadCompletion_DoesNotSplitOrIncreaseConnections()
        {
            await using var server = new FaultInjectingHttpServer(1024 * 1024 + 257);
            server.FaultPolicy = (_, rangeHeader) =>
            {
                if (!string.IsNullOrEmpty(rangeHeader) && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                {
                    string startToken = rangeHeader["bytes=".Length..].Split('-')[0];
                    if (long.TryParse(startToken, out long startOffset) && startOffset >= 750_000)
                    {
                        return (null, null, 35);
                    }
                }
                return (null, null, 0);
            };

            string dir = env.CreateCaseDirectory(nameof(DefaultSettings_AsymmetricThreadCompletion_DoesNotSplitOrIncreaseConnections));
            string savePath = Path.Combine(dir, "no_auto_split.bin");

            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                server.FileUrl, savePath, server.Payload.Length, resumable: true, connections: 4);

            int maxObservedSections = 0;
            model.SectionsChanged += (_, _) =>
            {
                int count = model.GetSectionsSnapshot().Count;
                if (count > maxObservedSections)
                    maxObservedSections = count;
            };

            await model.Supervisor!.StartAsync(ignoreCondition: true);
            DownloadState finalState = await DownloadTestEnvironment.WaitUntilTerminalAsync(model, TimeSpan.FromSeconds(25));

            Assert.Equal(DownloadState.Completed, finalState);
            Assert.Equal(0, model.Supervisor.TailSplitCount);
            Assert.Equal(0, model.Supervisor.AdaptiveScaleUpCount);
            Assert.Equal(4u, model.ConfigViewModel!.Connections);
            Assert.True(maxObservedSections <= 4, $"Expected max sections <= 4, saw {maxObservedSections}");
            Assert.Equal(server.ExpectedSha256, FaultInjectingHttpServer.ComputeFileSha256(savePath));
        }

        [Fact]
        public async Task TailSplittingEnabled_CapsTotalSectionsAndPreservesConfiguredConnections()
        {
            await using var server = new FaultInjectingHttpServer(2 * 1024 * 1024 + 99);
            server.FaultPolicy = (_, rangeHeader) =>
            {
                if (!string.IsNullOrEmpty(rangeHeader) && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                {
                    string startToken = rangeHeader["bytes=".Length..].Split('-')[0];
                    if (long.TryParse(startToken, out long startOffset) && startOffset >= 1_500_000)
                    {
                        return (null, null, 30);
                    }
                }
                return (null, null, 0);
            };

            string dir = env.CreateCaseDirectory(nameof(TailSplittingEnabled_CapsTotalSectionsAndPreservesConfiguredConnections));
            string savePath = Path.Combine(dir, "capped_tail_split.bin");

            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                server.FileUrl, savePath, server.Payload.Length, resumable: true, connections: 4);
            model.Supervisor!.EnableTailSplittingOverride = true;
            model.Supervisor.MinTailSplitBytesOverride = 65536;

            int maxObservedSections = 0;
            model.SectionsChanged += (_, _) =>
            {
                int count = model.GetSectionsSnapshot().Count;
                if (count > maxObservedSections)
                    maxObservedSections = count;
            };

            await model.Supervisor.StartAsync(ignoreCondition: true);
            DownloadState finalState = await DownloadTestEnvironment.WaitUntilTerminalAsync(model, TimeSpan.FromSeconds(25));

            Assert.Equal(DownloadState.Completed, finalState);
            Assert.Equal(4u, model.ConfigViewModel!.Connections);
            Assert.True(maxObservedSections <= 8, $"Expected max sections <= 8, saw {maxObservedSections}");
            Assert.Equal(server.ExpectedSha256, FaultInjectingHttpServer.ComputeFileSha256(savePath));
        }

        [Fact]
        public async Task OversplitLegacySectionsOverMaxConnections_RecoversWithoutIncreasingConnectionsAndMatchesSha256()
        {
            await using var server = new FaultInjectingHttpServer(512 * 1024 + 50);
            string dir = env.CreateCaseDirectory(nameof(OversplitLegacySectionsOverMaxConnections_RecoversWithoutIncreasingConnectionsAndMatchesSha256));
            string savePath = Path.Combine(dir, "oversplit_recovery.bin");

            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                server.FileUrl, savePath, server.Payload.Length, resumable: true, connections: 4);
            var io = model.Supervisor!.IOCore;

            // Simulate 50 pre-existing sections (exceeding MaxConnections = 30) with alternating completed & empty slices.
            var legacySections = new System.Collections.Generic.List<DownloadSection>();
            long chunk = server.Payload.Length / 50;
            long cursor = 0;
            Directory.CreateDirectory(model.GetTempFolderPath()!);
            for (int i = 0; i < 50; i++)
            {
                long end = (i == 49) ? server.Payload.Length - 1 : (cursor + chunk - 1);
                string partPath = io.GetPartFilePath(i);
                var sec = new DownloadSection
                {
                    Index = i,
                    StartOffset = cursor,
                    EndOffset = end,
                    PartFilePath = partPath
                };
                if (i % 2 == 0)
                {
                    byte[] slice = server.Payload.AsSpan((int)sec.StartOffset, (int)sec.TotalBytes).ToArray();
                    File.WriteAllBytes(partPath, slice);
                    sec.DownloadedBytes = sec.TotalBytes;
                }
                legacySections.Add(sec);
                cursor = end + 1;
            }
            model.ReplaceSections(legacySections, partitionedConnections: 4);

            io.PrepareOrRepartitionSections(4, out _);
            Assert.Equal(4u, model.ConfigViewModel!.Connections);

            await model.Supervisor.StartAsync(ignoreCondition: true);
            DownloadState finalState = await DownloadTestEnvironment.WaitUntilTerminalAsync(model, TimeSpan.FromSeconds(20));

            Assert.Equal(DownloadState.Completed, finalState);
            Assert.Equal(4u, model.ConfigViewModel.Connections);
            Assert.Equal(server.ExpectedSha256, FaultInjectingHttpServer.ComputeFileSha256(savePath));
        }
    }
}
