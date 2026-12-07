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
        public async Task AdaptiveConnections_ScalesUpFromSingleConnectionWhenThrottledPerConnection()
        {
            await using var server = new FaultInjectingHttpServer(1024 * 1024 + 33);
            // Every connection is capped to ~46 KB/s (16 KB per 350 ms), so scaling up adds parallel sockets.
            server.FaultPolicy = (_, _) => (null, null, 350);

            string dir = env.CreateCaseDirectory(nameof(AdaptiveConnections_ScalesUpFromSingleConnectionWhenThrottledPerConnection));
            string savePath = Path.Combine(dir, "adaptive_scale.bin");

            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                server.FileUrl, savePath, server.Payload.Length, resumable: true, connections: 1);

            model.Supervisor!.EnableAdaptiveConnectionsOverride = true;
            model.Supervisor.EnableTailSplittingOverride = true;
            model.Supervisor.EnableLowSpeedRecoveryOverride = false;
            model.Supervisor.LowSpeedThresholdBytesPerSecOverride = 128 * 1024;
            model.Supervisor.LowSpeedGraceMsOverride = 500;
            model.Supervisor.LowSpeedCheckSecondsOverride = 2;
            model.Supervisor.MinTailSplitBytesOverride = 65536;

            await model.Supervisor.StartAsync(ignoreCondition: true);
            DownloadState finalState = await DownloadTestEnvironment.WaitUntilTerminalAsync(model, TimeSpan.FromSeconds(30));

            Assert.Equal(DownloadState.Completed, finalState);
            Assert.True(model.Supervisor.AdaptiveScaleUpCount >= 1, $"Expected >= 1 adaptive scale-up, got {model.Supervisor.AdaptiveScaleUpCount}");
            Assert.True(model.ConfigViewModel!.Connections > 1, $"Expected Connections > 1 after scale-up, got {model.ConfigViewModel.Connections}");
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
    }
}
