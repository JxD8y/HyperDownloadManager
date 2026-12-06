using HyperDownloadManager.Dialogs;
using HyperDownloadManager.Dialogs.DownloadDialog;
using HyperDownloadManager.Dialogs.MessageBoxDialog;
using HyperDownloadManager.Log;
using HyperDownloadManager.Utils;
using HyperDownloadManager.ViewModels.DataUnit;
using HyperDownloadManager.ViewModels.Download.Conditions;
using HyperDownloadManager.ViewModels.Download.DownloadCore;
using HyperDownloadManager.ViewModels.Download.DownloadIO;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Timers;
using Timer = System.Timers.Timer;

namespace HyperDownloadManager.ViewModels.Download
{
    public class DownloadSupervisor
    {
        #region Properties

        public StartCondition? StartCondition { get; set; }
        public IOCore IOCore = new IOCore();
        public IDownloadCore? DownloadCore = null;
        private DownloadViewModel model = new DownloadViewModel();

        private bool _isWorking;
        private bool isWorking
        {
            get { return _isWorking; }
            set { if (this.model != null) { this.model.IsWorking = value; } _isWorking = value; }
        }

        private bool _isCompleted;
        private bool isCompleted
        {
            get { return _isCompleted; }
            set { if (this.model != null) { this.model.IsCompleted = value; } _isCompleted = value; }
        }

        private Timer UnitMaxCheck = new Timer();
        private Timer SpeedTimer = new Timer(1000);
        private Stopwatch ElapsedStopWatch = new Stopwatch();

        private CancellationTokenSource ConditionCancelToken = new CancellationTokenSource();
        private CancellationTokenSource? sessionCts;
        private CancellationTokenSource? retryCts;
        private Task? activeWorkersTask;
        private readonly SemaphoreSlim lifecycleLock = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim configChangeLock = new SemaphoreSlim(1, 1);
        private long sessionGeneration = 0;
        private volatile bool stopRequested = false;
        private int stallRestartInProgress = 0;

        private long totalBytesCounter = 0;
        private long lastUiProgressTick = 0;
        private long AgoReceivedBytes = 0;
        private long ReceivedBytes = 0;
        private long LastReceivedBytes = 0;
        private long currentSpeed = 0;
        private bool timersStarted = false;
        private int UnitCheckerInterval = 5;
        private bool speedOn = false;
        private int speedLockTimes = 0;
        private DateTime End;
        private int retryCounter = 0;

        #endregion

        public DownloadSupervisor() { }

        public DownloadSupervisor(DownloadViewModel? downloadView)
        {
            if (downloadView == null)
                throw new NullReferenceException("downloadViewModel was null");

            IOCore = new IOCore(downloadView);
            this.model = downloadView;
            UnitMaxCheck.Elapsed += UnitMax_Elapsed;
            UnitMaxCheck.Interval = UnitCheckerInterval * 1000;
            DownloadCore = new HttpDownloadCore(downloadView.ConfigViewModel);
            if (this.model.ConfigViewModel == null)
                throw new NullReferenceException("ConfigViewModel was null");

            this.model.ConfigViewModel.ConfigUpdated += ConfigViewModel_ConfigUpdated;
            this.isWorking = false;
            this.isCompleted = downloadView.IsCompleted;
        }

        #region EventHandlers
        private async void ConfigViewModel_ConfigUpdated(object? sender, List<object> e)
        {
            await HandleConfigChangeAsync();
        }

        public async Task HandleConfigChangeAsync()
        {
            if (this.model == null || this.model.IsCompleted)
                return;

            await configChangeLock.WaitAsync();
            try
            {
                if (this.model.IsCompleted || this.model.CurrentState == DownloadState.MergingSections)
                    return;

                bool wasWorking = this.isWorking ||
                                  this.model.CurrentState == DownloadState.Downloading ||
                                  this.model.CurrentState == DownloadState.Verifying;

                if (wasWorking)
                {
                    await this.StopAsync();
                }

                if (this.model.ResumeSupport && this.model.FileSize.OriginData > 0)
                {
                    await lifecycleLock.WaitAsync();
                    try
                    {
                        int targetConnections = (int)Math.Max(1u, this.model.ConfigViewModel?.Connections ?? 1u);
                        bool hasProgressOrSections = this.model.GetSectionsSnapshot().Count > 0 || this.model.DownloadedSize.OriginData > 0;
                        if (hasProgressOrSections || this.model.PartitionedConnections != targetConnections)
                        {
                            DownloadManager.SetState(this.model, DownloadState.Repartitioning);
                            IOCore.PrepareOrRepartitionSections(targetConnections, out _);
                            DownloadManager.UpdateDownload(this.model);
                            DownloadManager.SetState(this.model, DownloadState.Paused);
                            this.model.NotifySectionsChanged();
                        }
                    }
                    catch (Exception ex)
                    {
                        AlertUser($"Failed to repartition download: {ex.Message}", MessageLevel.Error, true);
                        DownloadManager.SetState(this.model, DownloadState.Error);
                        return;
                    }
                    finally
                    {
                        lifecycleLock.Release();
                    }
                }

                this.DownloadCore = null;

                if (wasWorking)
                {
                    await this.StartAsync(true);
                }
            }
            finally
            {
                configChangeLock.Release();
            }
        }
        #endregion

        #region DownloadControls
        private async Task DoCondition()
        {
            if (this.model is DownloadViewModel)
            {
                DownloadState downloadState = this.model.CurrentState;
                DownloadManager.SetState(this.model, DownloadState.AwaitingOnCondition);
                await Task.Run(WaitUntilConditionFinish, this.ConditionCancelToken.Token);
                this.model.ConfigViewModel.StartConditionInfo = new StartConditionInfo();
                DownloadManager.SetState(this.model, downloadState);
                DownloadManager.UpdateDownload(this.model);
            }
        }

        public async void Start(bool IgnoreCondition = false)
        {
            await StartAsync(IgnoreCondition);
        }

        public async Task StartAsync(bool ignoreCondition = false)
        {
            if (this.model == null)
                return;

            if (this.model.IsCompleted ||
                this.model.CurrentState == DownloadState.MergingSections ||
                this.model.CurrentState == DownloadState.Repartitioning ||
                this.model.CurrentState == DownloadState.Verifying ||
                this.model.CurrentState == DownloadState.Downloading ||
                this.isWorking)
            {
                return;
            }

            if (this.model.IsErrorOccurred)
            {
                if (!this.ProcessError())
                    return;

                this.model.IsErrorOccurred = false;
                this.model.ErrorMessage = "";
            }

            if (this.model.CurrentState == DownloadState.AwaitingOnCondition)
            {
                if (await PromptUser("This download is scheduled to run.\nDo you want to start it now?"))
                {
                    ConditionCancelToken.Cancel();
                    this.model.ConfigViewModel.StartConditionInfo = new StartConditionInfo();
                    ignoreCondition = true;
                    ConditionCancelToken = new CancellationTokenSource();
                }
                else
                {
                    return;
                }
            }

            stopRequested = false;
            try { Interlocked.Exchange(ref retryCts, null)?.Cancel(); } catch (ObjectDisposedException) { }
            long startGen = Interlocked.Read(ref sessionGeneration);

            this.model.StartTime = DateTime.Now;
            if (!ignoreCondition && this.model.ConfigViewModel?.StartConditionInfo.ConditionType != AutoStartConditionType.Instant)
            {
                await this.DoCondition();
                if (ConditionCancelToken.IsCancellationRequested || stopRequested || Interlocked.Read(ref sessionGeneration) != startGen)
                    return;
            }
            this.model.StartTime = DateTime.Now;

            await lifecycleLock.WaitAsync();
            try
            {
                if (this.isWorking ||
                    this.model.IsCompleted ||
                    stopRequested ||
                    Interlocked.Read(ref sessionGeneration) != startGen)
                {
                    return;
                }

                bool migratedLegacyFolder = IOCore.MigrateLegacyTempFolderIfNeeded();
                if (migratedLegacyFolder)
                    DownloadManager.UpdateDownload(this.model);

                // Check if final file is already complete on disk (with no temp folder left).
                if (!IOCore.TempFolderExists() &&
                    !string.IsNullOrWhiteSpace(this.model.FileSavePath) &&
                    File.Exists(this.model.FileSavePath) &&
                    this.model.FileSize.OriginData > 0 &&
                    new FileInfo(this.model.FileSavePath).Length == this.model.FileSize.OriginData)
                {
                    this.model.ClearSections();
                    this.isCompleted = true;
                    this.model.DownloadedSize = this.model.FileSize;
                    this.model.CurrentPercent = 100f;
                    DownloadManager.SetState(this.model, DownloadState.Completed);
                    DownloadManager.UpdateDownload(this.model);
                    if (await PromptUser("This download already completed.\nWant to see?"))
                    {
                        IOUtility.OpenExplorer(this.model.FileSavePath);
                    }
                    return;
                }

                DownloadManager.SetState(this.model, DownloadState.Verifying);

                int targetConnections = (int)Math.Max(1u, this.model.ConfigViewModel?.Connections ?? 1u);
                if (!this.model.ResumeSupport || this.model.FileSize.OriginData <= 0)
                {
                    targetConnections = 1;
                    if (this.model.ConfigViewModel != null)
                        this.model.ConfigViewModel.Connections = 1;
                }

                bool willRepartition = this.model.Sections.Count > 0 &&
                                      this.model.PartitionedConnections != targetConnections &&
                                      this.model.ResumeSupport &&
                                      this.model.FileSize.OriginData > 0;
                if (willRepartition)
                    DownloadManager.SetState(this.model, DownloadState.Repartitioning);

                IOCore.PrepareOrRepartitionSections(targetConnections, out bool repartitioned);
                if (repartitioned)
                    DownloadManager.UpdateDownload(this.model);
                this.model.NotifySectionsChanged();

                if (stopRequested || Interlocked.Read(ref sessionGeneration) != startGen)
                {
                    DownloadManager.SetState(this.model, DownloadState.Paused);
                    return;
                }

                // If all sections are already downloaded (e.g. crash right before merge), merge right away.
                List<DownloadSection> snapshot = this.model.GetSectionsSnapshot();
                if (this.model.FileSize.OriginData > 0 &&
                    SectionPartitioner.CoversRangeCompletely(snapshot, this.model.FileSize.OriginData) &&
                    snapshot.All(s => s.IsCompleted))
                {
                    activeWorkersTask = Task.Run(() => FinalizeAndMergeAsync());
                    return;
                }

                LaunchCoreAndWorkers(startGen);
            }
            catch (Exception ex)
            {
                this.AlertUser(ex.Message, MessageLevel.Error, true);
                DownloadManager.SetState(this.model, DownloadState.Error);
                this.isWorking = false;
            }
            finally
            {
                lifecycleLock.Release();
            }
        }

        private void LaunchCoreAndWorkers(long expectedGen)
        {
            if (stopRequested || Interlocked.Read(ref sessionGeneration) != expectedGen)
                return;

            if (DownloadCore != null)
            {
                DownloadCore.Pause();
            }

            DownloadCore = CoreFactory.CreateDownloadCore(this.model.ConfigViewModel, this.model.DownloadType);
            if (DownloadCore == null)
            {
                AlertUser("Fail to create download core. Aborting...", MessageLevel.Error);
                DownloadManager.SetState(this.model, DownloadState.Error);
                return;
            }

            if (this.model.DownloadType != DownloadType.HttpDownload || DownloadCore is not HttpDownloadCore httpCore)
            {
                AlertUser("Unsupported download protocol.", MessageLevel.Error);
                DownloadManager.SetState(this.model, DownloadState.Error);
                return;
            }

            httpCore.ResumeSupport = this.model.ResumeSupport;

            long syncedTotal = IOCore.SyncSectionsFromDisk();
            Interlocked.Exchange(ref totalBytesCounter, syncedTotal);
            ReceivedBytes = syncedTotal;
            AgoReceivedBytes = syncedTotal;
            speedLockTimes = 0;

            var cts = new CancellationTokenSource();
            Interlocked.Exchange(ref sessionCts, cts)?.Cancel();

            this.isWorking = true;
            DownloadManager.SetState(this.model, DownloadState.Downloading);
            this.StartTimers();
            _ = Task.Run(() => RefreshServerPing());

            activeWorkersTask = Task.Run(() => RunWorkersAsync(httpCore, cts, expectedGen));
        }

        private async Task RunWorkersAsync(HttpDownloadCore core, CancellationTokenSource cts, long expectedGen)
        {
            try
            {
                List<DownloadSection> pendingSections;
                lock (this.model.SectionsLock)
                {
                    pendingSections = this.model.Sections
                        .Where(s => !s.IsCompleted)
                        .OrderBy(s => s.StartOffset)
                        .ToList();
                }

                if (pendingSections.Count == 0)
                {
                    if (!cts.IsCancellationRequested && !stopRequested)
                        await FinalizeAndMergeAsync();
                    return;
                }

                int maxParallel = (this.model.ResumeSupport && this.model.FileSize.OriginData > 0)
                    ? Math.Max(1, this.model.PartitionedConnections)
                    : 1;

                long maxFileSizeBytes = UnitConverter.ConvertToByte(Unit.Gb, this.model.ConfigViewModel?.MaxFileSize ?? 0);
                bool maxFileSizeHit = false;
                SectionDownloadResult? firstFailure = null;

                using var workerPool = new SemaphoreSlim(maxParallel, maxParallel);
                var workerTasks = new List<Task>(pendingSections.Count);

                foreach (DownloadSection section in pendingSections)
                {
                    workerTasks.Add(Task.Run(async () =>
                    {
                        bool acquired = false;
                        try
                        {
                            await workerPool.WaitAsync(cts.Token);
                            acquired = true;
                            if (cts.IsCancellationRequested)
                                return;

                            section.IsActive = true;
                            this.model.NotifySectionsChanged();
                            ThrottledStream stream = IOCore.OpenSectionStream(section, maxParallel);

                            SectionDownloadResult result = await core.DownloadSectionAsync(
                                section,
                                this.model.FileSize.OriginData,
                                stream,
                                canContinue: nextBytes =>
                                {
                                    if (maxFileSizeBytes > 0 && Interlocked.Read(ref totalBytesCounter) + nextBytes > maxFileSizeBytes)
                                    {
                                        maxFileSizeHit = true;
                                        cts.Cancel();
                                        return false;
                                    }
                                    return !cts.IsCancellationRequested;
                                },
                                onBytesWritten: written =>
                                {
                                    long total = Interlocked.Add(ref totalBytesCounter, written);
                                    ReceivedBytes = total;

                                    long now = Environment.TickCount64;
                                    long prev = Interlocked.Read(ref lastUiProgressTick);
                                    if (now - prev >= 100 && Interlocked.CompareExchange(ref lastUiProgressTick, now, prev) == prev)
                                    {
                                        this.model.DownloadedSize = new UnitValue(total);
                                        if (this.model.FileSize.OriginData > 0)
                                        {
                                            this.model.CurrentPercent = Math.Min(
                                                100f,
                                                IOUtility.CalculatePercent(total, this.model.FileSize.OriginData));
                                        }
                                        this.model.NotifySectionsChanged();
                                    }
                                },
                                cts.Token);

                            if (result.Status == SectionDownloadStatus.Error)
                            {
                                Interlocked.CompareExchange(ref firstFailure, result, null);
                                cts.Cancel();
                            }
                        }
                        catch (OperationCanceledException) when (cts.IsCancellationRequested)
                        {
                        }
                        catch (Exception ex)
                        {
                            var failure = new SectionDownloadResult(
                                SectionDownloadStatus.Error,
                                0,
                                ex.Message,
                                SectionDownloadFailureKind.NetworkOrIo);
                            Interlocked.CompareExchange(ref firstFailure, failure, null);
                            cts.Cancel();
                        }
                        finally
                        {
                            section.IsActive = false;
                            IOCore.CloseSectionStream(section.Index);
                            this.model.NotifySectionsChanged();
                            if (acquired)
                                workerPool.Release();
                        }
                    }));
                }

                await Task.WhenAll(workerTasks);

                IOCore.CloseAllSectionStreams();
                long finalSyncedTotal = IOCore.SyncSectionsFromDisk();
                Interlocked.Exchange(ref totalBytesCounter, finalSyncedTotal);
                ReceivedBytes = finalSyncedTotal;
                DownloadManager.UpdateDownload(this.model);

                if (maxFileSizeHit)
                {
                    StopTimers();
                    this.isWorking = false;
                    this.model.CurrentSpeed = new UnitValue(0);
                    DownloadManager.SetState(this.model, DownloadState.Paused);
                    AlertUser("Download reached its maximum file size.", MessageLevel.Info);
                    return;
                }

                if (stopRequested || Interlocked.Read(ref sessionGeneration) != expectedGen)
                {
                    // Paused or cancelled externally; StopAsync handles state transition.
                    return;
                }

                if (firstFailure != null)
                {
                    StopTimers();
                    this.isWorking = false;
                    this.model.CurrentSpeed = new UnitValue(0);
                    string errMsg = firstFailure.ErrorMessage ?? "Download error.";

                    if (firstFailure.FailureKind == SectionDownloadFailureKind.RemoteFileChanged)
                    {
                        DownloadManager.SetState(this.model, DownloadState.Error);
                        AlertUser($"Cannot safely resume: {errMsg}", MessageLevel.Error);
                        return;
                    }

                    if (firstFailure.FailureKind == SectionDownloadFailureKind.RangeIgnored)
                    {
                        if (finalSyncedTotal == 0 && this.model.ResumeSupport)
                        {
                            this.model.ResumeSupport = false;
                            if (this.model.ConfigViewModel != null)
                                this.model.ConfigViewModel.Connections = 1;
                            DownloadManager.UpdateDownload(this.model);
                            LogManager.Log(MessageLevel.Warning, LogSection.Download, $"Server ignored Range header for {this.model.DownloadName}; falling back to single non-resumable connection.", true);
                            DownloadManager.SetState(this.model, DownloadState.Paused);
                            ScheduleRetryAfterDelay(expectedGen, 250);
                        }
                        else
                        {
                            DownloadManager.SetState(this.model, DownloadState.Error);
                            AlertUser($"Server ignored Range resume header after {finalSyncedTotal} bytes were already downloaded; stopped to prevent corruption.", MessageLevel.Error);
                        }
                        return;
                    }

                    bool autoResume = GlobalSupervisor.NetworkSettingsViewModel?.ResumeAfterError ?? true;
                    if (autoResume && this.model.ResumeSupport && retryCounter < 20)
                    {
                        retryCounter++;
                        this.model.ErrorMessage = errMsg;
                        LogManager.Log(MessageLevel.Warning, LogSection.Download, $"Download '{this.model.DownloadName}' error (retry {retryCounter}/20): {errMsg}", true);
                        DownloadManager.SetState(this.model, DownloadState.Paused);
                        ScheduleRetryAfterDelay(expectedGen, 500);
                    }
                    else
                    {
                        DownloadManager.SetState(this.model, DownloadState.Error);
                        AlertUser(
                            autoResume
                                ? $"Couldn't solve error after {retryCounter} tries: {errMsg}"
                                : $"An error occurred during download: {errMsg}",
                            MessageLevel.Error);
                    }
                    return;
                }

                if (cts.IsCancellationRequested)
                {
                    return;
                }

                retryCounter = 0;
                await FinalizeAndMergeAsync();
            }
            catch (Exception ex)
            {
                IOCore.CloseAllSectionStreams();
                IOCore.SyncSectionsFromDisk();
                StopTimers();
                this.isWorking = false;
                this.model.CurrentSpeed = new UnitValue(0);
                if (!stopRequested)
                {
                    DownloadManager.SetState(this.model, DownloadState.Error);
                    AlertUser($"Unexpected worker error: {ex.Message}", MessageLevel.Error);
                }
            }
        }

        private void ScheduleRetryAfterDelay(long expectedGen, int delayMs)
        {
            var localCts = new CancellationTokenSource();
            try { Interlocked.Exchange(ref retryCts, localCts)?.Cancel(); } catch (ObjectDisposedException) { }

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delayMs, localCts.Token);
                    if (stopRequested || Interlocked.Read(ref sessionGeneration) != expectedGen)
                        return;
                    await StartAsync(true);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    LogManager.Log(MessageLevel.Error, LogSection.Download, $"Auto-retry failed: {ex.Message}");
                }
                finally
                {
                    Interlocked.CompareExchange(ref retryCts, null, localCts);
                    localCts.Dispose();
                }
            });
        }

        private async Task FinalizeAndMergeAsync()
        {
            if (this.model == null)
                return;

            StopTimers();
            this.model.CurrentSpeed = new UnitValue(0);
            this.model.RemainingTime = TimeSpan.Zero;
            this.isWorking = true;
            DownloadManager.SetState(this.model, DownloadState.MergingSections);
            this.model.NotifySectionsChanged();

            try
            {
                await Task.Run(() => IOCore.MergeSectionsAsync());

                this.model.ClearSections();
                this.isWorking = false;
                this.isCompleted = true;
                this.model.CurrentPercent = 100f;
                DownloadManager.SetState(this.model, DownloadState.Completed);
                this.model.NotifySectionsChanged();
                DownloadManager.UpdateDownload(this.model);

                switch (this.model.ConfigViewModel.CompleteType)
                {
                    case FinishType.None:
                        if (this.model.ConfigViewModel.ShowFinalDialog)
                            ShowDialog();
                        break;
                    case FinishType.Shutdown:
                        Shutdown();
                        break;
                }
            }
            catch (Exception ex)
            {
                this.isWorking = false;
                DownloadManager.SetState(this.model, DownloadState.Error);
                AlertUser($"Error occurred while merging sections: {ex.Message}", MessageLevel.Error, true);
            }
        }

        public async void Stop()
        {
            await StopAsync();
        }

        public async Task StopAsync()
        {
            if (this.model == null)
                return;

            Interlocked.Increment(ref sessionGeneration);
            stopRequested = true;

            try { Interlocked.Exchange(ref retryCts, null)?.Cancel(); } catch (ObjectDisposedException) { }

            if (this.model.CurrentState == DownloadState.AwaitingOnCondition &&
                this.model.ConfigViewModel?.StartConditionInfo.ConditionType != AutoStartConditionType.Instant)
            {
                try { ConditionCancelToken.Cancel(); } catch (ObjectDisposedException) { }
            }

            try { Interlocked.Exchange(ref sessionCts, null)?.Cancel(); } catch (ObjectDisposedException) { }
            DownloadCore?.Pause();

            Task? workers = null;
            await lifecycleLock.WaitAsync();
            try
            {
                workers = activeWorkersTask;
                activeWorkersTask = null;
            }
            finally
            {
                lifecycleLock.Release();
            }

            if (workers != null)
            {
                try { await workers; } catch { }
            }

            await lifecycleLock.WaitAsync();
            try
            {
                if (this.isCompleted || this.model.CurrentState == DownloadState.Completed)
                    return;

                if (activeWorkersTask == null &&
                    (this.model.CurrentState == DownloadState.Downloading ||
                     this.model.CurrentState == DownloadState.Verifying ||
                     this.model.CurrentState == DownloadState.Repartitioning ||
                     this.isWorking ||
                     workers != null))
                {
                    IOCore.CloseAllSectionStreams();
                    IOCore.SyncSectionsFromDisk();
                    StopTimers();
                    this.isWorking = false;
                    this.model.CurrentSpeed = new UnitValue(0);
                    DownloadManager.SetState(this.model, DownloadState.Paused);
                    this.model.NotifySectionsChanged();
                    DownloadManager.UpdateDownload(this.model);
                }
            }
            finally
            {
                lifecycleLock.Release();
            }
        }

        public void WaitUntilConditionFinish()
        {
            try
            {
                switch (this.model.ConfigViewModel?.StartConditionInfo.ConditionType)
                {
                    case AutoStartConditionType.Instant:
                        return;
                    case AutoStartConditionType.AbsoluteTime:
                        StartCondition = new AbsoluteTimeStartCondition(this.model)
                        {
                            StartAt = this.model.ConfigViewModel.StartConditionInfo.StartAt
                        };
                        StartCondition.WaitUntilDone(this.model, ConditionCancelToken.Token);
                        break;
                    case AutoStartConditionType.RelativeTime:
                        StartCondition = new RelativeTimeStartCondition(this.model)
                        {
                            StartIn = this.model.ConfigViewModel.StartConditionInfo.StartIn
                        };
                        StartCondition.WaitUntilDone(this.model, ConditionCancelToken.Token);
                        break;
                    case AutoStartConditionType.DownloadStateChange:
                        DownloadViewModel? viewModel = DownloadManager.GetDownloadViewModel(this.model.ConfigViewModel.StartConditionInfo.DownloadId);
                        if (viewModel != null)
                        {
                            StartCondition = new DownloadCompletedCondition(this.model)
                            {
                                DownloadView = viewModel,
                                dlState = DownloadState.Completed
                            };
                            StartCondition.WaitUntilDone(this.model, ConditionCancelToken.Token);
                        }
                        else
                            return;
                        break;
                }
            }
            catch { }
            finally
            {
                this.model.ConfigViewModel.StartConditionInfo = new StartConditionInfo();
            }
        }
        #endregion

        #region VerifyingAndErrorProcessing
        private bool ProcessError()
        {
            return true;
        }
        #endregion

        #region EndDownloadTriggers
        private void ShowDialog()
        {
            GlobalSupervisor.DownloadPage?.Dispatcher.Invoke(() =>
            {
                DownloadFinishedDialog endDialog = new DownloadFinishedDialog(this.model);
                DialogManager.ShowDialog($"Finished: {this.model.DownloadName}", endDialog, DialogMode.Window);
            });
        }

        private async void Shutdown()
        {
            if (DownloadManager.GetRunningsCount() == 0)
            {
                await DialogManager.ShowMessageBox("Your computer will shutdown in 1 Minutes.", MessageLevel.Warning, ButtonOrder.OK, true);
                Process.Start("shutdown", "/s /t 60");
            }
            else
            {
                LogManager.Log(MessageLevel.Warning, LogSection.Download, $"Cannot shutdown: Running Downloads.");
            }
        }
        #endregion

        #region TimerCallbacks
        public void StartTimers()
        {
            if (!timersStarted)
            {
                SpeedTimer.Elapsed += SpeedTimer_Elapsed;
                SpeedTimer.Start();
                ElapsedStopWatch.Start();
                UnitMaxCheck.Start();
                timersStarted = true;
            }
        }

        public void StopTimers()
        {
            if (timersStarted)
            {
                SpeedTimer.Elapsed -= SpeedTimer_Elapsed;
                SpeedTimer.Stop();
                ElapsedStopWatch.Stop();
                UnitMaxCheck.Stop();
                timersStarted = false;
            }
        }

        private void RefreshServerPing()
        {
            try
            {
                string host = this.model.ServerName;
                int port = 443;
                if (Uri.TryCreate(this.model.CurrentUrl, UriKind.Absolute, out Uri? parsed))
                {
                    host = parsed.Host;
                    port = parsed.Port > 0 ? parsed.Port : (string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ? 80 : 443);
                }

                if (!string.IsNullOrWhiteSpace(host))
                {
                    long measured = NetworkUtility.GetServerPing(host, port);
                    if (measured >= 0)
                        this.model.Ping = measured;
                }
            }
            catch { }
        }

        private void UnitMax_Elapsed(object? sender, ElapsedEventArgs e)
        {
            try
            {
                if (this.model.CurrentState != DownloadState.Downloading)
                    return;

                if (this.model.CurrentSpeed.OriginData > 0 || (this.model.CurrentSpeed.OriginData - LastReceivedBytes) > 100)
                {
                    speedOn = true;
                }
                LastReceivedBytes = this.model.CurrentSpeed.OriginData;
                RefreshServerPing();
            }
            catch { }
        }

        private void SpeedTimer_Elapsed(object? sender, ElapsedEventArgs e)
        {
            try
            {
                if (this.model.CurrentState != DownloadState.Downloading)
                    return;

                long currentTotal = Interlocked.Read(ref totalBytesCounter);
                long bytesDelta = Math.Max(0L, currentTotal - AgoReceivedBytes);
                long _speed = GlobalSupervisor.GeneralSettingsViewModel.UseBit ? bytesDelta * 8 : bytesDelta;

                this.model.DownloadedSize = new UnitValue(currentTotal);
                if (this.model.FileSize.OriginData > 0)
                {
                    this.model.CurrentPercent = Math.Min(
                        100f,
                        IOUtility.CalculatePercent(currentTotal, this.model.FileSize.OriginData));
                }

                if (bytesDelta == 0)
                {
                    int stalledTicks = Interlocked.Increment(ref speedLockTimes);
                    if (stalledTicks >= 20 && this.model.ResumeSupport && !stopRequested)
                    {
                        Interlocked.Exchange(ref speedLockTimes, 0);
                        if (Interlocked.CompareExchange(ref stallRestartInProgress, 1, 0) == 0)
                        {
                            long expectedGen = Interlocked.Read(ref sessionGeneration);
                            _ = RestartStalledDownloadAsync(expectedGen);
                        }
                        return;
                    }
                }
                else
                {
                    Interlocked.Exchange(ref speedLockTimes, 0);
                }

                currentSpeed = _speed;
                AgoReceivedBytes = currentTotal;
                this.model.ElapsedTime = ElapsedStopWatch.Elapsed;
                this.model.CurrentSpeed = new UnitValue(currentSpeed);

                if (bytesDelta > 0 && this.model.FileSize.OriginData > currentTotal)
                {
                    long remainingBytes = this.model.FileSize.OriginData - currentTotal;
                    int remainSeconds = (int)Math.Ceiling((double)remainingBytes / bytesDelta);
                    if (speedOn)
                    {
                        End = DateTime.UtcNow.AddSeconds(remainSeconds);
                    }
                    TimeSpan remainingTime = End - DateTime.UtcNow;
                    if (remainingTime >= TimeSpan.Zero)
                    {
                        this.model.RemainingTime = remainingTime;
                    }
                }

                this.model.DetailPage?.ChartUpdate();
                this.model.NotifySectionsChanged();
            }
            catch { }
        }
        private async Task RestartStalledDownloadAsync(long expectedGen)
        {
            try
            {
                if (stopRequested || Interlocked.Read(ref sessionGeneration) != expectedGen)
                    return;

                await this.StopAsync();
                // StopAsync increments sessionGeneration by 1; if another StopAsync or StartAsync ran concurrently,
                // sessionGeneration will differ from expectedGen + 1.
                if (Interlocked.Read(ref sessionGeneration) == expectedGen + 1 && !this.model.IsCompleted)
                {
                    await this.StartAsync(true);
                }
            }
            catch (Exception ex)
            {
                LogManager.Log(MessageLevel.Error, LogSection.Download, $"Stall recovery error: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref stallRestartInProgress, 0);
            }
        }
        #endregion

        #region Notifications
        public async void AlertUser(string message, MessageLevel level, bool notify = false, bool log = true)
        {
            string Message = $"{level}, Download name: {this.model.DownloadName}, {message}";
            if (level == MessageLevel.Error)
            {
                this.model.IsErrorOccurred = true;
                this.model.ErrorMessage = message;
            }
            if (notify)
                await DialogManager.ShowMessageBox(Message, level, ButtonOrder.OK);
            if (log)
                LogManager.Log(level, LogSection.Download, message, true);
        }

        public async Task<bool> PromptUser(string message)
        {
            return (await DialogManager.ShowMessageBox(message, MessageLevel.Info, ButtonOrder.YESNO) == MessageBoxStatus.YES);
        }
        #endregion
    }
}
