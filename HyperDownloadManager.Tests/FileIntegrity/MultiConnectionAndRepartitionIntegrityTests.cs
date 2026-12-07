using System;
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
    [Trait("Subcategory", "MultiConnectionAndRepartition")]
    public sealed class MultiConnectionAndRepartitionIntegrityTests
    {
        private readonly DownloadTestEnvironment env;

        public MultiConnectionAndRepartitionIntegrityTests(DownloadTestEnvironment env)
        {
            this.env = env;
        }

        [Fact]
        public async Task MultiConnection_MidStreamSocketDrops_ResumesAndMatchesSha256()
        {
            await using var server = new FaultInjectingHttpServer(1024 * 1024 + 513);
            int dropCounter = 0;
            // Force abrupt mid-stream TCP aborts on the first 10 GET requests.
            server.FaultPolicy = (_, _) =>
            {
                int n = Interlocked.Increment(ref dropCounter);
                return n <= 10 ? (null, 24576, 0) : (null, null, 0);
            };

            string dir = env.CreateCaseDirectory(nameof(MultiConnection_MidStreamSocketDrops_ResumesAndMatchesSha256));
            string savePath = Path.Combine(dir, "socket_drops.bin");
            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                server.FileUrl, savePath, server.Payload.Length, resumable: true, connections: 8);

            await model.Supervisor!.StartAsync(ignoreCondition: true);
            DownloadState finalState = await DownloadTestEnvironment.WaitUntilTerminalAsync(model, TimeSpan.FromSeconds(30));

            Assert.Equal(DownloadState.Completed, finalState);
            Assert.True(File.Exists(savePath));
            Assert.Equal(server.ExpectedSha256, FaultInjectingHttpServer.ComputeFileSha256(savePath));
        }

        [Fact]
        public async Task MultiConnection_DynamicRepartition_4To12To24_MatchesSha256()
        {
            await using var server = new FaultInjectingHttpServer(1536 * 1024 + 97);
            string dir = env.CreateCaseDirectory(nameof(MultiConnection_DynamicRepartition_4To12To24_MatchesSha256));
            string savePath = Path.Combine(dir, "repartition.bin");

            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                server.FileUrl, savePath, server.Payload.Length, resumable: true, connections: 4);
            var io = new IOCore(model);
            IDownloadCore core = CoreFactory.CreateDownloadCore(model.ConfigViewModel, DownloadType.HttpDownload)!;
            core.ResumeSupport = true;

            io.PrepareOrRepartitionSections(4, out _);

            // Download asymmetric slices on 4 sections (section 0 full, section 1 partial, section 2 partial, section 3 untouched).
            await DownloadSectionPortionAsync(core, io, model.Sections[0], server.Payload.Length, 4, model.Sections[0].TotalBytes);
            await DownloadSectionPortionAsync(core, io, model.Sections[1], server.Payload.Length, 4, 45000);
            await DownloadSectionPortionAsync(core, io, model.Sections[2], server.Payload.Length, 4, 90000);

            // Repartition 4 -> 12 connections.
            io.PrepareOrRepartitionSections(12, out bool repart1);
            Assert.True(repart1);
            Assert.True(SectionPartitioner.CoversRangeCompletely(model.Sections, server.Payload.Length));

            // Download partial bytes from a couple of the newly split sections, then repartition 12 -> 24.
            DownloadSection firstIncomplete = model.Sections.First(s => !s.IsCompleted);
            await DownloadSectionPortionAsync(core, io, firstIncomplete, server.Payload.Length, 12, Math.Min(firstIncomplete.TotalBytes, firstIncomplete.DownloadedBytes + 12000));

            io.PrepareOrRepartitionSections(24, out bool repart2);
            Assert.True(repart2);
            Assert.True(SectionPartitioner.CoversRangeCompletely(model.Sections, server.Payload.Length));

            // Finish all remaining sections and merge.
            await Task.WhenAll(model.Sections.Where(s => !s.IsCompleted).Select(async sec =>
            {
                var st = io.OpenSectionStream(sec, 24);
                SectionDownloadResult res = await core.DownloadSectionAsync(sec, server.Payload.Length, st, null, null, CancellationToken.None);
                Assert.Equal(SectionDownloadStatus.Completed, res.Status);
                io.CloseSectionStream(sec.Index);
            }));

            await io.MergeSectionsAsync();
            Assert.Equal(server.ExpectedSha256, FaultInjectingHttpServer.ComputeFileSha256(savePath));
        }

        [Fact]
        public async Task MultiConnection_TrailingCompletedSection_RepartitionPreservesTailAndMatchesSha256()
        {
            await using var server = new FaultInjectingHttpServer(512 * 1024 + 17);
            string dir = env.CreateCaseDirectory(nameof(MultiConnection_TrailingCompletedSection_RepartitionPreservesTailAndMatchesSha256));
            string savePath = Path.Combine(dir, "trailing_done.bin");

            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                server.FileUrl, savePath, server.Payload.Length, resumable: true, connections: 4);
            var io = new IOCore(model);
            IDownloadCore core = CoreFactory.CreateDownloadCore(model.ConfigViewModel, DownloadType.HttpDownload)!;
            core.ResumeSupport = true;

            io.PrepareOrRepartitionSections(4, out _);

            // Complete trailing section #3 and partial section #1 while leaving #0 and #2 empty.
            await DownloadSectionPortionAsync(core, io, model.Sections[3], server.Payload.Length, 4, model.Sections[3].TotalBytes);
            await DownloadSectionPortionAsync(core, io, model.Sections[1], server.Payload.Length, 4, 25000);

            io.PrepareOrRepartitionSections(8, out bool repartitioned);
            Assert.True(repartitioned);
            Assert.True(SectionPartitioner.CoversRangeCompletely(model.Sections, server.Payload.Length));

            await Task.WhenAll(model.Sections.Where(s => !s.IsCompleted).Select(async sec =>
            {
                var st = io.OpenSectionStream(sec, 8);
                SectionDownloadResult res = await core.DownloadSectionAsync(sec, server.Payload.Length, st, null, null, CancellationToken.None);
                Assert.Equal(SectionDownloadStatus.Completed, res.Status);
                io.CloseSectionStream(sec.Index);
            }));

            await io.MergeSectionsAsync();
            Assert.Equal(server.ExpectedSha256, FaultInjectingHttpServer.ComputeFileSha256(savePath));
        }

        [Fact]
        public async Task MultiConnection_TinyFileSmallerThanConnections_MatchesSha256()
        {
            await using var server = new FaultInjectingHttpServer(payloadSizeBytes: 7);
            string dir = env.CreateCaseDirectory(nameof(MultiConnection_TinyFileSmallerThanConnections_MatchesSha256));
            string savePath = Path.Combine(dir, "tiny.bin");

            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                server.FileUrl, savePath, server.Payload.Length, resumable: true, connections: 30);

            await model.Supervisor!.StartAsync(ignoreCondition: true);
            DownloadState finalState = await DownloadTestEnvironment.WaitUntilTerminalAsync(model, TimeSpan.FromSeconds(15));

            Assert.Equal(DownloadState.Completed, finalState);
            Assert.Equal(server.ExpectedSha256, FaultInjectingHttpServer.ComputeFileSha256(savePath));
        }

        private static async Task DownloadSectionPortionAsync(
            IDownloadCore core,
            IOCore io,
            DownloadSection section,
            long totalFileSize,
            int workers,
            long targetBytes)
        {
            var st = io.OpenSectionStream(section, workers);
            using var cts = new CancellationTokenSource();
            await core.DownloadSectionAsync(
                section,
                totalFileSize,
                st,
                canContinue: next =>
                {
                    if (section.DownloadedBytes + next > targetBytes)
                    {
                        cts.Cancel();
                        return false;
                    }
                    return true;
                },
                onBytesWritten: null,
                cts.Token);
            io.CloseSectionStream(section.Index);
        }
    }
}
