using System;
using System.IO;
using System.Threading.Tasks;
using HyperDownloadManager.Tests.TestInfrastructure;
using HyperDownloadManager.ViewModels.Download;

namespace HyperDownloadManager.Tests.FileIntegrity
{
    [Collection("FileIntegrity")]
    [Trait("Category", "FileIntegrity")]
    [Trait("Subcategory", "ConcurrencyAndLifecycleRaces")]
    public sealed class ConcurrencyAndLifecycleRaceIntegrityTests
    {
        private readonly DownloadTestEnvironment env;

        public ConcurrencyAndLifecycleRaceIntegrityTests(DownloadTestEnvironment env)
        {
            this.env = env;
        }

        [Fact]
        public async Task Supervisor_RapidPauseResumeCyclesUnderLoad_CompletesWithExactSha256()
        {
            await using var server = new FaultInjectingHttpServer(1024 * 1024 + 211);
            server.FaultPolicy = (_, _) => (null, null, 15);

            string dir = env.CreateCaseDirectory(nameof(Supervisor_RapidPauseResumeCyclesUnderLoad_CompletesWithExactSha256));
            string savePath = Path.Combine(dir, "rapid_pause_resume.bin");

            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                server.FileUrl, savePath, server.Payload.Length, resumable: true, connections: 8);

            // Rapidly start/stop multiple times mid-transfer to exercise lifecycle locks and stream cleanup.
            for (int cycle = 0; cycle < 4; cycle++)
            {
                await model.Supervisor!.StartAsync(ignoreCondition: true);
                await Task.Delay(80 + cycle * 20);
                if (!model.IsCompleted)
                    await model.Supervisor.StopAsync();
            }

            server.FaultPolicy = null;
            if (!model.IsCompleted)
                await model.Supervisor!.StartAsync(ignoreCondition: true);

            DownloadState state = await DownloadTestEnvironment.WaitUntilTerminalAsync(model, TimeSpan.FromSeconds(30));

            Assert.Equal(DownloadState.Completed, state);
            Assert.Equal(server.ExpectedSha256, FaultInjectingHttpServer.ComputeFileSha256(savePath));
        }

        [Fact]
        public async Task Supervisor_LiveConnectionCountChangeMidDownload_RepartitionsAndMatchesSha256()
        {
            await using var server = new FaultInjectingHttpServer(1024 * 1024 + 333);
            server.FaultPolicy = (_, _) => (null, null, 20);

            string dir = env.CreateCaseDirectory(nameof(Supervisor_LiveConnectionCountChangeMidDownload_RepartitionsAndMatchesSha256));
            string savePath = Path.Combine(dir, "live_conn_change.bin");

            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                server.FileUrl, savePath, server.Payload.Length, resumable: true, connections: 2);

            await model.Supervisor!.StartAsync(ignoreCondition: true);
            await Task.Delay(150);

            if (!model.IsCompleted)
            {
                model.ConfigViewModel!.Connections = 6;
                await model.Supervisor.HandleConfigChangeAsync();
                await Task.Delay(150);
            }

            if (!model.IsCompleted)
            {
                server.FaultPolicy = null;
                model.ConfigViewModel!.Connections = 12;
                await model.Supervisor.HandleConfigChangeAsync();
            }

            DownloadState state = await DownloadTestEnvironment.WaitUntilTerminalAsync(model, TimeSpan.FromSeconds(30));

            Assert.Equal(DownloadState.Completed, state);
            Assert.Equal(server.ExpectedSha256, FaultInjectingHttpServer.ComputeFileSha256(savePath));
        }

        [Fact]
        public async Task Supervisor_ThrottledDownloadPauseAndResume_DoesNotCorruptOrHangAndMatchesSha256()
        {
            await using var server = new FaultInjectingHttpServer(512 * 1024 + 19);
            string dir = env.CreateCaseDirectory(nameof(Supervisor_ThrottledDownloadPauseAndResume_DoesNotCorruptOrHangAndMatchesSha256));
            string savePath = Path.Combine(dir, "throttled_pause.bin");

            // Throttle to 64 KB/s across 4 connections (16 KB/s each) then stop quickly.
            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                server.FileUrl, savePath, server.Payload.Length, resumable: true, connections: 4, speedLimitKb: 64);

            await model.Supervisor!.StartAsync(ignoreCondition: true);
            await Task.Delay(250);

            // StopAsync must return promptly despite active ThrottledStream throttling.
            Task stopTask = model.Supervisor.StopAsync();
            Task completed = await Task.WhenAny(stopTask, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.Same(stopTask, completed);

            // Unthrottle and finish download.
            model.ConfigViewModel!.SpeedLimit = 0;
            await model.Supervisor.StartAsync(ignoreCondition: true);
            DownloadState state = await DownloadTestEnvironment.WaitUntilTerminalAsync(model, TimeSpan.FromSeconds(20));

            Assert.Equal(DownloadState.Completed, state);
            Assert.Equal(server.ExpectedSha256, FaultInjectingHttpServer.ComputeFileSha256(savePath));
        }
    }
}
