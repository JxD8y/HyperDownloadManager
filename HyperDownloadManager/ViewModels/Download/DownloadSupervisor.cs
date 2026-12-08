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
using System.Collections.Concurrent;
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

        private Timer? UnitMaxCheck;
        private Timer? SpeedTimer;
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
        private int speedEvalInProgress = 0;
        private int pingRefreshInProgress = 0;
        private DownloadSessionContext? activeSession;

        private int sectionRecycleCount = 0;
        private int tailSplitCount = 0;
        private int adaptiveScaleUpCount = 0;

        private const int MaxSectionRecycles = 5;

        public bool? EnableLowSpeedRecoveryOverride { get; set; }
        public long? LowSpeedThresholdBytesPerSecOverride { get; set; }
        public int? LowSpeedCheckSecondsOverride { get; set; }
        public int? LowSpeedGraceMsOverride { get; set; }
        public bool? EnableTailSplittingOverride { get; set; }
        public long? MinTailSplitBytesOverride { get; set; }
        public bool? EnableAdaptiveConnectionsOverride { get; set; }

        public int SectionRecycleCount => Volatile.Read(ref sectionRecycleCount);
        public int TailSplitCount => Volatile.Read(ref tailSplitCount);
        public int AdaptiveScaleUpCount => Volatile.Read(ref adaptiveScaleUpCount);
        public bool IsAutoRetryPending => retryPending || Volatile.Read(ref retryCts) != null;

        private bool IsLowSpeedRecoveryEnabled =>
            EnableLowSpeedRecoveryOverride ?? GlobalSupervisor.NetworkSettingsViewModel?.EnableLowSpeedRecovery ?? true;
        private long EffectiveLowSpeedThreshold =>
            LowSpeedThresholdBytesPerSecOverride ?? GlobalSupervisor.NetworkSettingsViewModel?.LowSpeedThresholdBytesPerSec ?? (32L * 1024L);
        private int EffectiveLowSpeedCheckSeconds =>
            Math.Max(1, LowSpeedCheckSecondsOverride ?? GlobalSupervisor.NetworkSettingsViewModel?.LowSpeedCheckSeconds ?? 5);
        private int EffectiveLowSpeedGraceMs =>
            Math.Max(0, LowSpeedGraceMsOverride ?? GlobalSupervisor.NetworkSettingsViewModel?.LowSpeedGraceMs ?? 4000);
        private bool IsTailSplittingEnabled =>
            EnableTailSplittingOverride ?? GlobalSupervisor.NetworkSettingsViewModel?.EnableTailSplitting ?? true;
        private long EffectiveMinTailSplitBytes =>
            Math.Max(65536L, MinTailSplitBytesOverride ?? GlobalSupervisor.NetworkSettingsViewModel?.MinTailSplitBytes ?? (256L * 1024L));
        private bool IsAdaptiveConnectionsEnabled => false;

        private sealed class ActiveWorkerState
        {
            public int SlotId { get; init; }
            public DownloadSection? CurrentSection { get; set; }
            public long BytesWrittenTotal;
            public long LastSampledBytes;
            public long LastSpeedBytesPerSec;
            public long StartedTick;
            public long LastRecycleTick;
            public int LowSpeedStreak;
            public int HealthyStreak;
            public int RecycleCount;
            public volatile bool RecycleRequested;
            public CancellationTokenSource? CurrentAttemptCts;
            public readonly object AttemptLock = new object();
        }

        private sealed class DownloadSessionContext
        {
            public required HttpDownloadCore Core { get; init; }
            public required CancellationTokenSource SessionCts { get; init; }
            public long ExpectedGen { get; init; }
            public long TotalFileSize { get; init; }
            public long MaxFileSizeBytes { get; init; }
            public volatile bool MaxFileSizeHit;
            public SectionDownloadResult? FirstFailure;
            public ConcurrentQueue<DownloadSection> PendingQueue { get; } = new ConcurrentQueue<DownloadSection>();
            public ConcurrentDictionary<int, ActiveWorkerState> ActiveWorkers { get; } = new ConcurrentDictionary<int, ActiveWorkerState>();
            public List<Task> WorkerTasks { get; } = new List<Task>();
            public object WorkerSpawnLock { get; } = new object();
            public bool IsAcceptingNewWorkers = true;
            public int NextSlotId;
            public int NextSectionIndex;
            public int CurrentParallelLimit;
            public long LastAbsoluteRecycleTick;
        }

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
        private volatile bool retryPending = false;
        private bool browserHeaderRecoveryAttempted = false;

        #endregion

        public DownloadSupervisor() { }

        public DownloadSupervisor(DownloadViewModel? downloadView)
        {
            if (downloadView == null)
                throw new NullReferenceException("downloadViewModel was null");

            IOCore = new IOCore(downloadView);
            this.model = downloadView;
            if (this.model.ConfigViewModel == null)
                throw new NullReferenceException("ConfigViewModel was null");

            this.model.ConfigViewModel.ConfigUpdated += ConfigViewModel_ConfigUpdated;
            this.isWorking = false;
            this.isCompleted = downloadView.IsCompleted;
        }

        #region EventHandlers
        private async void ConfigViewModel_ConfigUpdated(object? sender, List<object> e)
        {
            try
            {
                if (sender is ConfigViewModel cfg && !cfg.LastUpdateRequiresTransportRestart)
                {
                    IOCore.RefreshRateLimit();
                    return;
                }
                await HandleConfigChangeAsync();
            }
            catch (Exception ex)
            {
                LogManager.Log(MessageLevel.Error, LogSection.Download, $"Failed to apply download config change: {ex.Message}", true);
            }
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
            try
            {
                await StartAsync(IgnoreCondition);
            }
            catch (Exception ex)
            {
                LogManager.Log(MessageLevel.Error, LogSection.Download, $"Failed to start download: {ex.Message}", true);
            }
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
                browserHeaderRecoveryAttempted = false;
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
            retryPending = false;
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
                    this.model.CurrentState == DownloadState.MergingSections ||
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
                    this.isWorking = true;
                    this.model.CurrentPercent = 0f;
                    DownloadManager.SetState(this.model, DownloadState.MergingSections);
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
            DownloadSessionContext? session = null;
            try
            {
                List<DownloadSection> pendingSections;
                int nextSectionIndex;
                lock (this.model.SectionsLock)
                {
                    pendingSections = this.model.Sections
                        .Where(s => !s.IsCompleted)
                        .OrderBy(s => s.StartOffset)
                        .ToList();
                    nextSectionIndex = this.model.Sections.Count > 0
                        ? this.model.Sections.Max(s => s.Index) + 1
                        : 0;
                }

                if (pendingSections.Count == 0)
                {
                    if (!cts.IsCancellationRequested && !stopRequested)
                        await FinalizeAndMergeAsync();
                    return;
                }

                int configuredParallel = (int)Math.Clamp(
                    this.model.ConfigViewModel?.Connections ?? 1u,
                    1u,
                    ConfigViewModel.MaxConnectionsLimit);
                int maxParallel = (this.model.ResumeSupport && this.model.FileSize.OriginData > 0)
                    ? configuredParallel
                    : 1;

                long maxFileSizeBytes = UnitConverter.ConvertToByte(Unit.Gb, this.model.ConfigViewModel?.MaxFileSize ?? 0);

                session = new DownloadSessionContext
                {
                    Core = core,
                    SessionCts = cts,
                    ExpectedGen = expectedGen,
                    TotalFileSize = this.model.FileSize.OriginData,
                    MaxFileSizeBytes = maxFileSizeBytes,
                    NextSectionIndex = nextSectionIndex,
                    CurrentParallelLimit = maxParallel
                };

                foreach (DownloadSection section in pendingSections)
                {
                    session.PendingQueue.Enqueue(section);
                }

                Interlocked.Exchange(ref activeSession, session);

                int initialWorkers = Math.Min(maxParallel, Math.Max(1, pendingSections.Count));
                // If tail-splitting is enabled, spawn up to maxParallel workers so idle slots can split large sections right away.
                if (IsTailSplittingEnabled && this.model.ResumeSupport && session.TotalFileSize > 0)
                {
                    initialWorkers = maxParallel;
                }

                TrySpawnWorkers(session, initialWorkers);

                while (true)
                {
                    Task[] batch;
                    lock (session.WorkerSpawnLock)
                    {
                        batch = session.WorkerTasks.ToArray();
                        session.WorkerTasks.Clear();
                        if (batch.Length == 0)
                        {
                            session.IsAcceptingNewWorkers = false;
                            break;
                        }
                    }

                    await Task.WhenAll(batch);
                }

                IOCore.CloseAllSectionStreams();
                long finalSyncedTotal = IOCore.SyncSectionsFromDisk();
                Interlocked.Exchange(ref totalBytesCounter, finalSyncedTotal);
                ReceivedBytes = finalSyncedTotal;
                DownloadManager.UpdateDownload(this.model);

                if (session.MaxFileSizeHit)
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

                SectionDownloadResult? firstFailure = session.FirstFailure;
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

                    if (!browserHeaderRecoveryAttempted &&
                        firstFailure.FailureKind == SectionDownloadFailureKind.HttpStatus &&
                        (firstFailure.IsUnexpectedHtmlPage ||
                         firstFailure.HttpStatusCode == System.Net.HttpStatusCode.Forbidden ||
                         firstFailure.HttpStatusCode == System.Net.HttpStatusCode.Unauthorized))
                    {
                        browserHeaderRecoveryAttempted = true;
                        if (await TryRecoverBrowserHeadersAsync())
                        {
                            this.DownloadCore = null;
                            DownloadManager.SetState(this.model, DownloadState.Paused);
                            ScheduleRetryAfterDelay(expectedGen, 100);
                            return;
                        }
                    }

                    bool autoResume = GlobalSupervisor.NetworkSettingsViewModel?.ResumeAfterError ?? true;
                    if (autoResume && this.model.ResumeSupport && retryCounter < 20)
                    {
                        retryCounter++;
                        this.model.ErrorMessage = errMsg;
                        retryPending = true;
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
                browserHeaderRecoveryAttempted = false;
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
            finally
            {
                if (session != null)
                {
                    Interlocked.CompareExchange(ref activeSession, null, session);
                }
                core.DisposeClients();
            }
        }

        private async Task<bool> TryRecoverBrowserHeadersAsync()
        {
            if (stopRequested || this.model?.ConfigViewModel == null)
                return false;

            if (!Uri.TryCreate(this.model.CurrentUrl, UriKind.Absolute, out Uri? targetUri))
                return false;

            try
            {
                using var probeTimeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                UrlProbeResult probe = await HttpDownloadCore.ProbeUrlAsync(
                    targetUri,
                    this.model.ConfigViewModel,
                    probeTimeoutCts.Token);

                if (stopRequested || probe.Info == null || string.IsNullOrWhiteSpace(probe.Info.ResolvedHeaders))
                    return false;

                string merged = CoreFactory.MergeHeaders(
                    this.model.ConfigViewModel.Headers,
                    probe.Info.ResolvedHeaders);

                if (string.Equals(merged, this.model.ConfigViewModel.Headers, StringComparison.Ordinal))
                    return false;

                this.model.ConfigViewModel.Headers = merged;
                if (probe.Info.Url != null &&
                    !string.Equals(probe.Info.Url.OriginalString, this.model.CurrentUrl, StringComparison.Ordinal))
                {
                    this.model.CurrentUrl = probe.Info.Url.OriginalString;
                }
                DownloadManager.UpdateDownload(this.model);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private bool TrySpawnWorkers(DownloadSessionContext session, int count)
        {
            if (count <= 0)
                return false;

            lock (session.WorkerSpawnLock)
            {
                if (!session.IsAcceptingNewWorkers || session.SessionCts.IsCancellationRequested)
                    return false;

                for (int i = 0; i < count; i++)
                {
                    int slotId = session.NextSlotId++;
                    session.WorkerTasks.Add(Task.Run(() => RunWorkerSlotAsync(session, slotId)));
                }
                return true;
            }
        }

        private bool TryAcquireNextWork(DownloadSessionContext session, out DownloadSection? section)
        {
            while (session.PendingQueue.TryDequeue(out DownloadSection? queued))
            {
                if (!queued.IsCompleted)
                {
                    section = queued;
                    return true;
                }
            }

            if (IsTailSplittingEnabled && this.model.ResumeSupport && session.TotalFileSize > 0)
            {
                long minSplitBytes = EffectiveMinTailSplitBytes;
                int maxTotalSections = Math.Min((int)ConfigViewModel.MaxConnectionsLimit, Math.Max(1, session.CurrentParallelLimit * 2));

                lock (this.model.SectionsLock)
                {
                    int incompleteCount = this.model.Sections.Count(s => !s.IsCompleted);
                    if (incompleteCount < session.CurrentParallelLimit && this.model.Sections.Count < maxTotalSections)
                    {
                        DownloadSection? bestCandidate = null;
                        long bestRemaining = 0;

                        foreach (DownloadSection s in this.model.Sections)
                        {
                            if (s.EndOffset < s.StartOffset || s.IsCompleted)
                                continue;

                            long unreserved = s.GetUnreservedRemainingBytes();
                            if (unreserved >= minSplitBytes && unreserved > bestRemaining)
                            {
                                bestRemaining = unreserved;
                                bestCandidate = s;
                            }
                        }

                        if (bestCandidate != null)
                        {
                            int newIdx = session.NextSectionIndex;
                            string newPath = IOCore.GetPartFilePath(newIdx);
                            if (bestCandidate.TrySplitTail(minSplitBytes, newIdx, newPath, out DownloadSection? stolen) && stolen != null)
                            {
                                session.NextSectionIndex++;
                                int insertPos = this.model.Sections.FindIndex(x => x.StartOffset > stolen.StartOffset);
                                if (insertPos >= 0)
                                    this.model.Sections.Insert(insertPos, stolen);
                                else
                                    this.model.Sections.Add(stolen);

                                Interlocked.Increment(ref tailSplitCount);
                                this.model.NotifySectionsChanged();
                                section = stolen;
                                return true;
                            }
                        }
                    }
                }
            }

            section = null;
            return false;
        }

        private async Task RunWorkerSlotAsync(DownloadSessionContext session, int slotId)
        {
            var state = new ActiveWorkerState
            {
                SlotId = slotId,
                StartedTick = Environment.TickCount64
            };
            session.ActiveWorkers[slotId] = state;

            try
            {
                while (!session.SessionCts.IsCancellationRequested)
                {
                    if (!TryAcquireNextWork(session, out DownloadSection? section) || section == null)
                        break;

                    if (section.IsCompleted)
                        continue;

                    state.CurrentSection = section;
                    state.LowSpeedStreak = 0;
                    state.RecycleRequested = false;
                    state.StartedTick = Environment.TickCount64;
                    section.IsActive = true;
                    this.model.NotifySectionsChanged();

                    try
                    {
                        while (!session.SessionCts.IsCancellationRequested && !section.IsCompleted)
                        {
                            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(session.SessionCts.Token);
                            lock (state.AttemptLock)
                            {
                                state.CurrentAttemptCts = attemptCts;
                            }

                            SectionDownloadResult result;
                            try
                            {
                                ThrottledStream stream = IOCore.OpenSectionStream(section, Math.Max(1, session.CurrentParallelLimit));

                                result = await session.Core.DownloadSectionAsync(
                                    section,
                                    session.TotalFileSize,
                                    stream,
                                    canContinue: nextBytes =>
                                    {
                                        if (session.MaxFileSizeBytes > 0 &&
                                            Interlocked.Read(ref totalBytesCounter) + nextBytes > session.MaxFileSizeBytes)
                                        {
                                            session.MaxFileSizeHit = true;
                                            session.SessionCts.Cancel();
                                            return false;
                                        }
                                        return !attemptCts.IsCancellationRequested;
                                    },
                                    onBytesWritten: written =>
                                    {
                                        Interlocked.Add(ref state.BytesWrittenTotal, written);
                                        long total = Interlocked.Add(ref totalBytesCounter, written);
                                        ReceivedBytes = total;

                                        long now = Environment.TickCount64;
                                        long prev = Interlocked.Read(ref lastUiProgressTick);
                                        if (now - prev >= 100 && Interlocked.CompareExchange(ref lastUiProgressTick, now, prev) == prev)
                                        {
                                            this.model.DownloadedSize = new UnitValue(total);
                                            if (session.TotalFileSize > 0)
                                            {
                                                this.model.CurrentPercent = Math.Min(
                                                    100f,
                                                    IOUtility.CalculatePercent(total, session.TotalFileSize));
                                            }
                                            this.model.NotifySectionsChanged();
                                        }
                                    },
                                    attemptCts.Token,
                                    slotId);
                            }
                            finally
                            {
                                lock (state.AttemptLock)
                                {
                                    state.CurrentAttemptCts = null;
                                }
                            }

                            if (result.Status == SectionDownloadStatus.Cancelled &&
                                state.RecycleRequested &&
                                !session.SessionCts.IsCancellationRequested)
                            {
                                IOCore.CloseSectionStream(section.Index);
                                session.Core.RecycleConnection(slotId);
                                state.RecycleRequested = false;
                                state.LowSpeedStreak = 0;
                                state.StartedTick = Environment.TickCount64;
                                continue;
                            }

                            if (result.Status == SectionDownloadStatus.Error)
                            {
                                Interlocked.CompareExchange(ref session.FirstFailure, result, null);
                                session.SessionCts.Cancel();
                            }

                            break;
                        }
                    }
                    catch (OperationCanceledException) when (session.SessionCts.IsCancellationRequested)
                    {
                    }
                    catch (Exception ex)
                    {
                        var failure = new SectionDownloadResult(
                            SectionDownloadStatus.Error,
                            0,
                            ex.Message,
                            SectionDownloadFailureKind.NetworkOrIo);
                        Interlocked.CompareExchange(ref session.FirstFailure, failure, null);
                        session.SessionCts.Cancel();
                    }
                    finally
                    {
                        section.IsActive = false;
                        state.CurrentSection = null;
                        IOCore.CloseSectionStream(section.Index);
                        this.model.NotifySectionsChanged();
                    }
                }
            }
            finally
            {
                session.ActiveWorkers.TryRemove(slotId, out _);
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
                    {
                        retryPending = false;
                        return;
                    }
                    retryPending = false;
                    Interlocked.CompareExchange(ref retryCts, null, localCts);
                    await StartAsync(true);
                }
                catch (OperationCanceledException)
                {
                    retryPending = false;
                }
                catch (Exception ex)
                {
                    retryPending = false;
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

            try
            {
                StopTimers();
                this.model.CurrentSpeed = new UnitValue(0);
                this.model.RemainingTime = TimeSpan.Zero;
                this.isWorking = true;
                this.model.CurrentPercent = 0f;
                DownloadManager.SetState(this.model, DownloadState.MergingSections);
                this.model.NotifySectionsChanged();

                await Task.Run(() => IOCore.MergeSectionsAsync(onMergeProgress: pct =>
                {
                    this.model.CurrentPercent = pct;
                }));

                this.model.ClearSections();
                this.model.ClearSpeedHistory();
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
                IOCore.SyncSectionsFromDisk();
                DownloadManager.SetState(this.model, DownloadState.Error);
                AlertUser($"Error occurred while merging sections: {ex.Message}", MessageLevel.Error, true);
            }
        }

        public async void Stop()
        {
            try
            {
                await StopAsync();
            }
            catch (Exception ex)
            {
                LogManager.Log(MessageLevel.Error, LogSection.Download, $"Failed to stop download: {ex.Message}", true);
            }
        }

        public async Task StopAsync()
        {
            if (this.model == null)
                return;

            Interlocked.Increment(ref sessionGeneration);
            stopRequested = true;
            retryPending = false;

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
            try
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
            catch (Exception ex)
            {
                LogManager.Log(MessageLevel.Error, LogSection.Download, $"Shutdown failed: {ex.Message}", true);
            }
        }
        #endregion

        #region TimerCallbacks
        public void StartTimers()
        {
            if (!timersStarted)
            {
                SpeedTimer = new Timer(1000);
                SpeedTimer.Elapsed += SpeedTimer_Elapsed;
                SpeedTimer.Start();
                ElapsedStopWatch.Start();
                UnitMaxCheck = new Timer(UnitCheckerInterval * 1000);
                UnitMaxCheck.Elapsed += UnitMax_Elapsed;
                UnitMaxCheck.Start();
                timersStarted = true;
            }
        }

        public void StopTimers()
        {
            if (timersStarted)
            {
                if (SpeedTimer != null)
                {
                    SpeedTimer.Elapsed -= SpeedTimer_Elapsed;
                    SpeedTimer.Stop();
                    SpeedTimer.Dispose();
                    SpeedTimer = null;
                }
                ElapsedStopWatch.Stop();
                if (UnitMaxCheck != null)
                {
                    UnitMaxCheck.Elapsed -= UnitMax_Elapsed;
                    UnitMaxCheck.Stop();
                    UnitMaxCheck.Dispose();
                    UnitMaxCheck = null;
                }
                timersStarted = false;
            }
        }

        private void RefreshServerPing()
        {
            if (Interlocked.CompareExchange(ref pingRefreshInProgress, 1, 0) != 0)
                return;

            try
            {
                if (!this.isWorking || stopRequested)
                    return;

                string host = this.model.ServerName;
                int port = 443;
                if (Uri.TryCreate(this.model.CurrentUrl, UriKind.Absolute, out Uri? parsed))
                {
                    host = parsed.Host;
                    port = parsed.Port > 0 ? parsed.Port : (string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ? 80 : 443);
                }

                if (!string.IsNullOrWhiteSpace(host))
                {
                    long measured = NetworkUtility.GetCachedServerPing(host, port);
                    if (measured >= 0 && this.isWorking && !stopRequested)
                        this.model.Ping = measured;
                }
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref pingRefreshInProgress, 0);
            }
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
                    long dlLimitKb = this.model.ConfigViewModel?.SpeedLimit ?? 0;
                    var ownerCn = this.model.Container;
                    long cnLimitKb = (ownerCn != null && !ownerCn.IsMain) ? ownerCn.SpeedLimit : 0;
                    long effectiveLimitKb = (dlLimitKb > 0 && cnLimitKb > 0)
                        ? Math.Min(dlLimitKb, cnLimitKb)
                        : Math.Max(dlLimitKb, cnLimitKb);
                    int stallLimitTicks = (effectiveLimitKb > 0 && effectiveLimitKb <= 32) ? 60 : 20;

                    int stalledTicks = Interlocked.Increment(ref speedLockTimes);
                    if (stalledTicks >= stallLimitTicks && this.model.ResumeSupport && !stopRequested)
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

                if (GlobalSupervisor.GeneralSettingsViewModel.UseChart)
                {
                    this.model.RecordSpeedSample(currentSpeed);
                    this.model.DetailPage?.ChartUpdate();
                }
                this.model.NotifySectionsChanged();

                DownloadSessionContext? session = activeSession;
                if (session != null && !stopRequested)
                {
                    EvaluateSpeedRecoveryAndScaling(session, bytesDelta);
                }
            }
            catch { }
        }

        private void EvaluateSpeedRecoveryAndScaling(DownloadSessionContext session, long aggregateBytesDelta)
        {
            if (Interlocked.CompareExchange(ref speedEvalInProgress, 1, 0) != 0)
                return;

            try
            {
                if (session.SessionCts.IsCancellationRequested || stopRequested)
                    return;

                ActiveWorkerState[] workers = session.ActiveWorkers.Values.ToArray();
                if (workers.Length == 0)
                    return;

                long downloadLimitKb = this.model.ConfigViewModel?.SpeedLimit ?? 0;
                var ownerContainer = this.model.Container;
                long containerLimitKb = (ownerContainer != null && !ownerContainer.IsMain) ? ownerContainer.SpeedLimit : 0;
                long speedLimitKb = (downloadLimitKb > 0 && containerLimitKb > 0)
                    ? Math.Min(downloadLimitKb, containerLimitKb)
                    : Math.Max(downloadLimitKb, containerLimitKb);
                long userCapBytesPerSec = speedLimitKb > 0 ? UnitConverter.ConvertToByte(Unit.Kb, speedLimitKb) : 0;

                // If the user's configured speed cap is actively throttling throughput, do not treat it as a slow server.
                if (userCapBytesPerSec > 0 && aggregateBytesDelta >= (long)(userCapBytesPerSec * 0.5))
                {
                    foreach (ActiveWorkerState w in workers)
                        w.LowSpeedStreak = 0;
                    return;
                }

                long now = Environment.TickCount64;
                int graceMs = EffectiveLowSpeedGraceMs;
                int checkSeconds = EffectiveLowSpeedCheckSeconds;
                long absThreshold = EffectiveLowSpeedThreshold;
                if (userCapBytesPerSec > 0 && absThreshold > 0)
                {
                    absThreshold = Math.Min(absThreshold, Math.Max(1024L, (userCapBytesPerSec / Math.Max(1, workers.Length)) / 2));
                }

                int pastGraceCount = 0;
                long pastGraceSpeedSum = 0;
                var workerDeltas = new (ActiveWorkerState State, long Delta, bool PastGrace)[workers.Length];

                for (int i = 0; i < workers.Length; i++)
                {
                    ActiveWorkerState state = workers[i];
                    long totalWritten = Interlocked.Read(ref state.BytesWrittenTotal);
                    long delta = Math.Max(0L, totalWritten - state.LastSampledBytes);
                    state.LastSampledBytes = totalWritten;
                    state.LastSpeedBytesPerSec = delta;

                    bool pastGrace = state.CurrentSection != null && (now - state.StartedTick) >= graceMs;
                    workerDeltas[i] = (state, delta, pastGrace);

                    if (pastGrace)
                    {
                        pastGraceCount++;
                        pastGraceSpeedSum += delta;
                    }
                }

                if (pastGraceCount == 0)
                    return;

                double avgSiblingSpeed = (double)pastGraceSpeedSum / pastGraceCount;
                bool lowSpeedRecoveryEnabled = IsLowSpeedRecoveryEnabled && this.model.ResumeSupport;

                ActiveWorkerState? slowestAbsoluteCandidate = null;
                long slowestAbsoluteDelta = long.MaxValue;

                foreach (var item in workerDeltas)
                {
                    if (!item.PastGrace)
                        continue;

                    ActiveWorkerState state = item.State;
                    long delta = item.Delta;

                    bool belowAbsolute = absThreshold > 0 && delta < absThreshold;
                    bool belowRelative = pastGraceCount >= 2 &&
                                         avgSiblingSpeed >= Math.Max(256L * 1024L, absThreshold * 4) &&
                                         delta < (long)(avgSiblingSpeed * 0.15);

                    if (belowAbsolute || belowRelative)
                    {
                        state.HealthyStreak = 0;
                        state.LowSpeedStreak++;
                        if (lowSpeedRecoveryEnabled &&
                            state.LowSpeedStreak >= checkSeconds &&
                            state.RecycleCount < MaxSectionRecycles &&
                            !state.RecycleRequested)
                        {
                            long backoffMs = 3000L << Math.Min(3, state.RecycleCount);
                            if (state.LastRecycleTick == 0 || (now - state.LastRecycleTick) >= backoffMs)
                            {
                                // Recycle stalled (delta == 0), single-connection, or lagging-sibling connections immediately.
                                // When 2+ connections are sharing a limited link, stagger pure belowAbsolute recycles (1 at a time).
                                if (pastGraceCount == 1 || delta == 0 || belowRelative)
                                {
                                    TriggerWorkerRecycle(state, now);
                                }
                                else if (delta < slowestAbsoluteDelta)
                                {
                                    slowestAbsoluteDelta = delta;
                                    slowestAbsoluteCandidate = state;
                                }
                            }
                        }
                    }
                    else
                    {
                        state.LowSpeedStreak = 0;
                        state.HealthyStreak++;
                        if (state.HealthyStreak >= checkSeconds && state.RecycleCount > 0)
                        {
                            state.RecycleCount = 0;
                        }
                    }
                }

                if (slowestAbsoluteCandidate != null)
                {
                    long staggerCooldownMs = Math.Max(3000L, checkSeconds * 1000L);
                    if (session.LastAbsoluteRecycleTick == 0 || (now - session.LastAbsoluteRecycleTick) >= staggerCooldownMs)
                    {
                        session.LastAbsoluteRecycleTick = now;
                        TriggerWorkerRecycle(slowestAbsoluteCandidate, now);
                    }
                }
            }
            finally
            {
                Interlocked.Exchange(ref speedEvalInProgress, 0);
            }
        }

        private void TriggerWorkerRecycle(ActiveWorkerState state, long now)
        {
            state.RecycleCount++;
            state.LowSpeedStreak = 0;
            state.HealthyStreak = 0;
            state.LastRecycleTick = now;
            state.RecycleRequested = true;
            Interlocked.Increment(ref sectionRecycleCount);

            lock (state.AttemptLock)
            {
                try { state.CurrentAttemptCts?.Cancel(); } catch (ObjectDisposedException) { }
            }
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
            try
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
            catch { }
        }

        public async Task<bool> PromptUser(string message)
        {
            return (await DialogManager.ShowMessageBox(message, MessageLevel.Info, ButtonOrder.YESNO) == MessageBoxStatus.YES);
        }
        #endregion
    }
}
