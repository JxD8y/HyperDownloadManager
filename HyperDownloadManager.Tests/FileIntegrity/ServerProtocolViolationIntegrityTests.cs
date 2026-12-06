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
    [Trait("Subcategory", "ServerProtocolViolations")]
    public sealed class ServerProtocolViolationIntegrityTests
    {
        private readonly DownloadTestEnvironment env;

        public ServerProtocolViolationIntegrityTests(DownloadTestEnvironment env)
        {
            this.env = env;
        }

        [Fact]
        public async Task ServerReturnsWrongContentRangeOffset_RejectedThenRecoversWithExactSha256()
        {
            await using var server = new FaultInjectingHttpServer(256 * 1024 + 31);
            server.Mode = ServerFaultMode.WrongContentRangeFromZero;

            string dir = env.CreateCaseDirectory(nameof(ServerReturnsWrongContentRangeOffset_RejectedThenRecoversWithExactSha256));
            string savePath = Path.Combine(dir, "wrong_range.bin");

            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                server.FileUrl, savePath, server.Payload.Length, resumable: true, connections: 2);
            var io = new IOCore(model);
            IDownloadCore core = CoreFactory.CreateDownloadCore(model.ConfigViewModel, DownloadType.HttpDownload)!;
            core.ResumeSupport = true;

            io.PrepareOrRepartitionSections(2, out _);

            // Section 1 expects offset > 0; server returns 206 with Content-Range starting at 0.
            DownloadSection sec1 = model.Sections[1];
            var st1 = io.OpenSectionStream(sec1, 2);
            SectionDownloadResult badRes = await core.DownloadSectionAsync(sec1, server.Payload.Length, st1, null, null, CancellationToken.None);
            io.CloseAllSectionStreams();

            Assert.Equal(SectionDownloadStatus.Error, badRes.Status);
            Assert.Equal(SectionDownloadFailureKind.RangeIgnored, badRes.FailureKind);
            Assert.Equal(0, sec1.DownloadedBytes);

            // Restore server behavior and verify supervisor completes with exact SHA-256.
            server.Mode = ServerFaultMode.Normal;
            await model.Supervisor!.StartAsync(ignoreCondition: true);
            DownloadState state = await DownloadTestEnvironment.WaitUntilTerminalAsync(model, TimeSpan.FromSeconds(15));

            Assert.Equal(DownloadState.Completed, state);
            Assert.Equal(server.ExpectedSha256, FaultInjectingHttpServer.ComputeFileSha256(savePath));
        }

        [Fact]
        public async Task ServerIgnoresRangeWithHttp200AtNonZeroOffset_RejectedWithoutCorruption()
        {
            await using var server = new FaultInjectingHttpServer(256 * 1024 + 19);
            string dir = env.CreateCaseDirectory(nameof(ServerIgnoresRangeWithHttp200AtNonZeroOffset_RejectedWithoutCorruption));
            string savePath = Path.Combine(dir, "ignore_range_resume.bin");

            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                server.FileUrl, savePath, server.Payload.Length, resumable: true, connections: 1);
            var io = new IOCore(model);
            IDownloadCore core = CoreFactory.CreateDownloadCore(model.ConfigViewModel, DownloadType.HttpDownload)!;
            core.ResumeSupport = true;
            io.PrepareOrRepartitionSections(1, out _);

            // Download first 64 KB validly.
            DownloadSection sec0 = model.Sections[0];
            var st0 = io.OpenSectionStream(sec0, 1);
            using (var cts = new CancellationTokenSource())
            {
                await core.DownloadSectionAsync(
                    sec0, server.Payload.Length, st0,
                    next => { if (sec0.DownloadedBytes + next > 65536) { cts.Cancel(); return false; } return true; },
                    null, cts.Token);
            }
            io.CloseAllSectionStreams();
            long bytesBeforeFault = sec0.DownloadedBytes;
            Assert.True(bytesBeforeFault > 0);

            // Server now ignores Range and returns 200 OK from byte 0; supervisor must abort rather than append byte 0 at offset 65536.
            server.Mode = ServerFaultMode.IgnoreRangeWithHttp200;
            await model.Supervisor!.StartAsync(ignoreCondition: true);
            DownloadState errorState = await DownloadTestEnvironment.WaitUntilTerminalAsync(model, TimeSpan.FromSeconds(15));

            Assert.Equal(DownloadState.Error, errorState);
            Assert.Equal(bytesBeforeFault, new FileInfo(sec0.PartFilePath).Length);

            // Once server honors Range again, resume and verify exact SHA-256.
            server.Mode = ServerFaultMode.Normal;
            await model.Supervisor.StartAsync(ignoreCondition: true);
            DownloadState finalState = await DownloadTestEnvironment.WaitUntilTerminalAsync(model, TimeSpan.FromSeconds(15));

            Assert.Equal(DownloadState.Completed, finalState);
            Assert.Equal(server.ExpectedSha256, FaultInjectingHttpServer.ComputeFileSha256(savePath));
        }

        [Fact]
        public async Task ServerAdvertisesRangeThenIgnoresAtOffsetZero_FallsBackAndMatchesSha256()
        {
            await using var server = new FaultInjectingHttpServer(256 * 1024 + 55);
            // Server ignores Range and sends 200 OK on every GET despite HEAD advertising Accept-Ranges: bytes.
            server.Mode = ServerFaultMode.IgnoreRangeWithHttp200;

            string dir = env.CreateCaseDirectory(nameof(ServerAdvertisesRangeThenIgnoresAtOffsetZero_FallsBackAndMatchesSha256));
            string savePath = Path.Combine(dir, "fallback_200.bin");

            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                server.FileUrl, savePath, server.Payload.Length, resumable: true, connections: 4);

            await model.Supervisor!.StartAsync(ignoreCondition: true);
            DownloadState finalState = await DownloadTestEnvironment.WaitUntilTerminalAsync(model, TimeSpan.FromSeconds(15));

            Assert.Equal(DownloadState.Completed, finalState);
            Assert.False(model.ResumeSupport);
            Assert.Equal(server.ExpectedSha256, FaultInjectingHttpServer.ComputeFileSha256(savePath));
        }

        [Fact]
        public async Task ServerChangesETagMidDownload_AbortsToPreventMixedFileCorruption()
        {
            await using var server = new FaultInjectingHttpServer(256 * 1024 + 77);
            string dir = env.CreateCaseDirectory(nameof(ServerChangesETagMidDownload_AbortsToPreventMixedFileCorruption));
            string savePath = Path.Combine(dir, "etag_mismatch.bin");

            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                server.FileUrl, savePath, server.Payload.Length, resumable: true, connections: 2, etag: "\"v1\"");
            var io = new IOCore(model);
            IDownloadCore core = CoreFactory.CreateDownloadCore(model.ConfigViewModel, DownloadType.HttpDownload)!;
            core.ResumeSupport = true;
            io.PrepareOrRepartitionSections(2, out _);

            // Download section 0 with ETag v1.
            var st0 = io.OpenSectionStream(model.Sections[0], 2);
            SectionDownloadResult s0Res = await core.DownloadSectionAsync(model.Sections[0], server.Payload.Length, st0, null, null, CancellationToken.None);
            io.CloseAllSectionStreams();
            Assert.Equal(SectionDownloadStatus.Completed, s0Res.Status);

            // Remote file changes to v2 (same length, different bytes and ETag).
            server.ReplacePayload(server.Payload.Length, seed: 999, newEtag: "\"v2\"");

            // Supervisor must refuse to merge v1 section 0 with v2 section 1.
            await model.Supervisor!.StartAsync(ignoreCondition: true);
            DownloadState state = await DownloadTestEnvironment.WaitUntilTerminalAsync(model, TimeSpan.FromSeconds(15));

            Assert.Equal(DownloadState.Error, state);
            Assert.False(File.Exists(savePath));

            // If user resets/restarts against v2 cleanly, final hash must equal v2 hash.
            io.DeleteTempFolder();
            model.ClearSections();
            model.ETag = "\"v2\"";
            await model.Supervisor.StartAsync(ignoreCondition: true);
            DownloadState recoveredState = await DownloadTestEnvironment.WaitUntilTerminalAsync(model, TimeSpan.FromSeconds(15));

            Assert.Equal(DownloadState.Completed, recoveredState);
            Assert.Equal(server.ExpectedSha256, FaultInjectingHttpServer.ComputeFileSha256(savePath));
        }

        [Fact]
        public async Task ServerChangesFileSizeMidDownload_AbortsToPreventMixedFileCorruption()
        {
            await using var server = new FaultInjectingHttpServer(256 * 1024 + 13);
            string dir = env.CreateCaseDirectory(nameof(ServerChangesFileSizeMidDownload_AbortsToPreventMixedFileCorruption));
            string savePath = Path.Combine(dir, "size_mismatch.bin");

            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                server.FileUrl, savePath, server.Payload.Length, resumable: true, connections: 2);
            var io = new IOCore(model);
            IDownloadCore core = CoreFactory.CreateDownloadCore(model.ConfigViewModel, DownloadType.HttpDownload)!;
            core.ResumeSupport = true;
            io.PrepareOrRepartitionSections(2, out _);

            var st0 = io.OpenSectionStream(model.Sections[0], 2);
            SectionDownloadResult s0Res = await core.DownloadSectionAsync(model.Sections[0], server.Payload.Length, st0, null, null, CancellationToken.None);
            io.CloseAllSectionStreams();
            Assert.Equal(SectionDownloadStatus.Completed, s0Res.Status);

            // Server file grows without changing ETag header (or no ETag sent); Content-Range total length differs.
            server.ETag = "";
            server.ReplacePayload(server.Payload.Length + 4096, seed: 777, newEtag: "");

            await model.Supervisor!.StartAsync(ignoreCondition: true);
            DownloadState state = await DownloadTestEnvironment.WaitUntilTerminalAsync(model, TimeSpan.FromSeconds(15));

            Assert.Equal(DownloadState.Error, state);
            Assert.False(File.Exists(savePath));
        }
    }
}
