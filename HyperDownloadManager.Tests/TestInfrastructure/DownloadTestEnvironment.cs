using System;
using System.IO;
using System.Threading.Tasks;
using HyperDownloadManager.Dialogs;
using HyperDownloadManager.Dialogs.MessageBoxDialog;
using HyperDownloadManager.ViewModels.DataUnit;
using HyperDownloadManager.ViewModels.Download;

namespace HyperDownloadManager.Tests.TestInfrastructure
{
    [CollectionDefinition("FileIntegrity", DisableParallelization = true)]
    public sealed class FileIntegrityCollection : ICollectionFixture<DownloadTestEnvironment>
    {
    }

    public sealed class DownloadTestEnvironment : IDisposable
    {
        public string RootDir { get; }

        public DownloadTestEnvironment()
        {
            RootDir = Path.Combine(Path.GetTempPath(), "HDM_IntegrityTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(RootDir);
            Directory.CreateDirectory(Path.Combine(RootDir, "Logs"));
            Directory.CreateDirectory(Path.Combine(RootDir, "DataBase"));

            PathManager.ApplicationPath = RootDir;
            HyperDownloadManager.Log.LogManager.Load_Logs(Path.Combine(RootDir, "Logs"));
            DialogManager.HeadlessHandler = (_, _, _) => MessageBoxStatus.OK;

            GlobalSupervisor.NetworkSettingsViewModel.ResumeAfterError = true;
            GlobalSupervisor.NetworkSettingsViewModel.EnsureSiteReturn200 = true;
            GlobalSupervisor.NetworkSettingsViewModel.BufferSize = 65536;
        }

        public string CreateCaseDirectory(string testName)
        {
            string dir = Path.Combine(RootDir, testName + "_" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(dir);
            return dir;
        }

        public static DownloadViewModel CreateModel(
            string url,
            string savePath,
            long fileSize,
            bool resumable,
            int connections,
            long speedLimitKb = 0,
            string? etag = null)
        {
            var config = new ConfigViewModel
            {
                Connections = (uint)connections,
                SpeedLimit = speedLimitKb,
                MaxFileSize = 0,
                ShowFinalDialog = false,
                UseGlobalConnections = false
            };

            var model = new DownloadViewModel
            {
                Id = Random.Shared.Next(1, int.MaxValue),
                CurrentUrl = url,
                FileSavePath = savePath,
                FileSize = new UnitValue(fileSize),
                ResumeSupport = resumable,
                ETag = etag,
                ConfigViewModel = config
            };
            config.BindToDownload(model);
            model.Supervisor = new DownloadSupervisor(model);
            return model;
        }

        public static async Task<DownloadState> WaitUntilTerminalAsync(DownloadViewModel model, TimeSpan timeout)
        {
            DateTime deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                if (model.CurrentState == DownloadState.Completed ||
                    model.CurrentState == DownloadState.Error)
                {
                    if (!model.IsWorking)
                        return model.CurrentState;
                }

                await Task.Delay(50);
            }

            throw new TimeoutException(
                $"Download did not reach terminal state within {timeout.TotalSeconds}s. CurrentState={model.CurrentState}, IsWorking={model.IsWorking}, Error={model.ErrorMessage}");
        }

        public void Dispose()
        {
            DialogManager.HeadlessHandler = null;
            try
            {
                HyperDownloadManager.Log.LogManager.CurrentLogStream?.Dispose();
                HyperDownloadManager.Log.LogManager.CurrentLogStream = null;
            }
            catch { }
            try
            {
                if (Directory.Exists(RootDir))
                    Directory.Delete(RootDir, recursive: true);
            }
            catch { }
        }
    }
}
