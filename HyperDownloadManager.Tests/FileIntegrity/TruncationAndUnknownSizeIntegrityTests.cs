using System;
using System.IO;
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
    [Trait("Subcategory", "TruncationAndUnknownSize")]
    public sealed class TruncationAndUnknownSizeIntegrityTests
    {
        private readonly DownloadTestEnvironment env;

        public TruncationAndUnknownSizeIntegrityTests(DownloadTestEnvironment env)
        {
            this.env = env;
        }

        [Fact]
        public async Task Http503And429BurstErrors_AutoRetriesAndMatchesSha256()
        {
            await using var server = new FaultInjectingHttpServer(512 * 1024 + 41);
            int counter = 0;
            server.FaultPolicy = (_, _) =>
            {
                int c = Interlocked.Increment(ref counter);
                if (c <= 3) return (503, null, 0);
                if (c <= 6) return (429, null, 0);
                return (null, null, 0);
            };

            string dir = env.CreateCaseDirectory(nameof(Http503And429BurstErrors_AutoRetriesAndMatchesSha256));
            string savePath = Path.Combine(dir, "burst_503_429.bin");

            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                server.FileUrl, savePath, server.Payload.Length, resumable: true, connections: 4);

            await model.Supervisor!.StartAsync(ignoreCondition: true);
            DownloadState state = await DownloadTestEnvironment.WaitUntilTerminalAsync(model, TimeSpan.FromSeconds(25));

            Assert.Equal(DownloadState.Completed, state);
            Assert.Equal(server.ExpectedSha256, FaultInjectingHttpServer.ComputeFileSha256(savePath));
        }

        [Fact]
        public async Task UnknownSize_PrematureEofWithContentLength_RejectedAsTruncatedThenRecovers()
        {
            await using var server = new FaultInjectingHttpServer(128 * 1024 + 9);
            server.Mode = ServerFaultMode.TruncateWithContentLength;

            string dir = env.CreateCaseDirectory(nameof(UnknownSize_PrematureEofWithContentLength_RejectedAsTruncatedThenRecovers));
            string savePath = Path.Combine(dir, "truncated_unknown.bin");

            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                server.FileUrl, savePath, fileSize: 0, resumable: false, connections: 1);
            var io = new IOCore(model);
            IDownloadCore core = CoreFactory.CreateDownloadCore(model.ConfigViewModel, DownloadType.HttpDownload)!;
            core.ResumeSupport = false;
            io.PrepareOrRepartitionSections(1, out _);

            var st = io.OpenSectionStream(model.Sections[0], 1);
            SectionDownloadResult truncatedRes = await core.DownloadSectionAsync(model.Sections[0], 0, st, null, null, CancellationToken.None);
            io.CloseAllSectionStreams();

            Assert.Equal(SectionDownloadStatus.Error, truncatedRes.Status);
            Assert.True(
                truncatedRes.FailureKind == SectionDownloadFailureKind.StreamTruncated ||
                truncatedRes.FailureKind == SectionDownloadFailureKind.NetworkOrIo,
                $"Unexpected failure kind: {truncatedRes.FailureKind}");

            // Server stops truncating; clean single-stream download must produce exact SHA-256.
            server.Mode = ServerFaultMode.Normal;
            await model.Supervisor!.StartAsync(ignoreCondition: true);
            DownloadState state = await DownloadTestEnvironment.WaitUntilTerminalAsync(model, TimeSpan.FromSeconds(15));

            Assert.Equal(DownloadState.Completed, state);
            Assert.Equal(server.ExpectedSha256, FaultInjectingHttpServer.ComputeFileSha256(savePath));
        }

        [Fact]
        public async Task UnknownSize_Resumable_PauseResumePreservesProgressAndMatchesSha256()
        {
            await using var server = new FaultInjectingHttpServer(256 * 1024 + 88);
            server.Mode = ServerFaultMode.UnknownTotalSizeResumable;

            string dir = env.CreateCaseDirectory(nameof(UnknownSize_Resumable_PauseResumePreservesProgressAndMatchesSha256));
            string savePath = Path.Combine(dir, "unknown_resumable.bin");

            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                server.FileUrl, savePath, fileSize: 0, resumable: true, connections: 1);
            var io = new IOCore(model);
            IDownloadCore core = CoreFactory.CreateDownloadCore(model.ConfigViewModel, DownloadType.HttpDownload)!;
            core.ResumeSupport = true;
            io.PrepareOrRepartitionSections(1, out _);

            // Download first 100 KB and pause.
            var st1 = io.OpenSectionStream(model.Sections[0], 1);
            using (var cts = new CancellationTokenSource())
            {
                await core.DownloadSectionAsync(
                    model.Sections[0], 0, st1,
                    next => { if (model.Sections[0].DownloadedBytes + next > 100_000) { cts.Cancel(); return false; } return true; },
                    null, cts.Token);
            }
            io.CloseAllSectionStreams();
            long progressAfterPause = model.Sections[0].DownloadedBytes;
            Assert.True(progressAfterPause > 0 && progressAfterPause < server.Payload.Length);

            // PrepareOrRepartitionSections on resume MUST NOT delete the partial file for resumable unknown-size downloads.
            io.PrepareOrRepartitionSections(1, out _);
            Assert.Equal(progressAfterPause, model.Sections[0].DownloadedBytes);

            await model.Supervisor!.StartAsync(ignoreCondition: true);
            DownloadState state = await DownloadTestEnvironment.WaitUntilTerminalAsync(model, TimeSpan.FromSeconds(15));

            Assert.Equal(DownloadState.Completed, state);
            Assert.Equal(server.ExpectedSha256, FaultInjectingHttpServer.ComputeFileSha256(savePath));
        }

        [Fact]
        public async Task ZeroByteFile_DownloadsAndMatchesSha256()
        {
            await using var server = new FaultInjectingHttpServer(payloadSizeBytes: 0);
            string dir = env.CreateCaseDirectory(nameof(ZeroByteFile_DownloadsAndMatchesSha256));
            string savePath = Path.Combine(dir, "empty.bin");

            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                server.FileUrl, savePath, fileSize: 0, resumable: false, connections: 1);
            model.HasKnownSize = true;

            await model.Supervisor!.StartAsync(ignoreCondition: true);
            DownloadState state = await DownloadTestEnvironment.WaitUntilTerminalAsync(model, TimeSpan.FromSeconds(15));

            Assert.Equal(DownloadState.Completed, state);
            Assert.True(File.Exists(savePath));
            Assert.Equal(0, new FileInfo(savePath).Length);
            Assert.Equal(server.ExpectedSha256, FaultInjectingHttpServer.ComputeFileSha256(savePath));
        }
    }
}
