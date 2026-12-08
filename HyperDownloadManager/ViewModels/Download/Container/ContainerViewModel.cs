using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HyperDownloadManager.Repository;
using HyperDownloadManager.ViewModels.DataUnit;
using HyperDownloadManager.ViewModels.Download.Container.Condition;
using HyperDownloadManager.ViewModels.Download.DownloadIO;
using LiteDB;

namespace HyperDownloadManager.ViewModels.Download.Container
{
    public class ContainerViewModel : ViewModel
    {
        public const int DefaultMaxConcurrentDownloads = 3;

        #region ContainerSettings
        [BsonIgnore]
        private string _name = "";
        public string Name { get { return _name; } set { _name = value; OnPropertyChanged(); } }
        [BsonIgnore]
        private string _path = "";
        public string Path { get { return _path; } set { _path = value; OnPropertyChanged(); } }
        [BsonIgnore]
        private string _description = "";
        public string Description { get { return _description; } set { _description = value; OnPropertyChanged(); } }
        [BsonIgnore]
        private int _maxCapacity;
        public int MaxCapacity { get { return _maxCapacity; } set { _maxCapacity = value; OnPropertyChanged(); } }
        [BsonIgnore]
        private int _maxOccupied;
        public int MaxOccupied { get { return _maxOccupied; } set { _maxOccupied = value; OnPropertyChanged(); } }
        [BsonIgnore]
        private int _maxConcurrentDownloads = DefaultMaxConcurrentDownloads;
        public int MaxConcurrentDownloads
        {
            get => _maxConcurrentDownloads;
            set
            {
                int sanitized = value <= 0 ? 0 : Math.Clamp(value, 1, 20);
                if (_maxConcurrentDownloads != sanitized)
                {
                    _maxConcurrentDownloads = sanitized;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(SchedulerSummaryText));
                    Scheduler?.OnSettingsChanged();
                }
            }
        }
        [BsonIgnore]
        private ContainerScheduleOrder _scheduleOrder = ContainerScheduleOrder.QueueOrder;
        public ContainerScheduleOrder ScheduleOrder
        {
            get => _scheduleOrder;
            set
            {
                if (_scheduleOrder != value)
                {
                    _scheduleOrder = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(SchedulerSummaryText));
                    Scheduler?.OnSettingsChanged();
                }
            }
        }
        [BsonIgnore]
        private long _speedLimit;
        public long SpeedLimit
        {
            get { return _speedLimit; }
            set
            {
                long sanitized = Math.Max(0L, value);
                if (_speedLimit != sanitized)
                {
                    _speedLimit = sanitized;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(HasSpeedLimit));
                    OnPropertyChanged(nameof(SpeedLimitText));
                    UpdateRateLimiter();
                    if (!IsMain)
                        ApplySpeedLimitToNodes(persistToDb: false);
                }
            }
        }

        public void ApplySpeedLimitToNodes(bool persistToDb)
        {
            if (IsMain)
                return;

            foreach (DownloadViewModel dvm in Nodes.ToList())
            {
                if (dvm.ConfigViewModel == null)
                    continue;

                if (dvm.ConfigViewModel.SpeedLimit != SpeedLimit)
                {
                    dvm.ConfigViewModel.SpeedLimit = SpeedLimit;
                    if (persistToDb)
                        DownloadManager.UpdateDownload(dvm);
                }
                else if (dvm.IsWorking && dvm.ContainerId == Id)
                {
                    dvm.Supervisor?.IOCore.RefreshRateLimit();
                }
            }
        }

        [BsonIgnore]
        public bool HasSpeedLimit => !IsMain && SpeedLimit > 0;

        [BsonIgnore]
        public string SpeedLimitText => SpeedLimit >= 1024
            ? $"{SpeedLimit / 1024.0:0.#} MB/s"
            : $"{SpeedLimit} KB/s";

        [BsonIgnore]
        public SharedRateLimiter ContainerRateLimiter { get; } = new SharedRateLimiter(0);

        public void UpdateRateLimiter()
        {
            long bytesPerSec = (!IsMain && SpeedLimit > 0)
                ? UnitConverter.ConvertToByte(Unit.Kb, SpeedLimit)
                : 0;
            ContainerRateLimiter.UpdateRate(bytesPerSec);

            foreach (DownloadViewModel dvm in Nodes.ToList())
            {
                if (dvm.IsWorking && dvm.ContainerId == Id)
                    dvm.Supervisor?.IOCore.RefreshRateLimit();
            }
        }

        private ContainerStartConditionInfo _startConditionInfo = new ContainerStartConditionInfo(ContainerStartMode.Instant);
        public ContainerStartConditionInfo StartConditionInfo
        {
            get => _startConditionInfo;
            set
            {
                _startConditionInfo = value ?? new ContainerStartConditionInfo(ContainerStartMode.Instant);
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsScheduled));
                RefreshScheduleStatusText();
            }
        }
        #endregion

        #region MainProperties
        public int Id { get; set; }
        private bool _isMain;
        public bool IsMain
        {
            get => _isMain;
            set
            {
                if (_isMain != value)
                {
                    _isMain = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(IsNonMain));
                    OnPropertyChanged(nameof(HasSpeedLimit));
                }
            }
        }

        [BsonIgnore]
        public bool IsNonMain => !IsMain;

        [BsonId]
        public BsonValue? Serialized_id { get; set; }
        [BsonIgnore]
        private bool _isHighlighted;
        [BsonIgnore]
        public bool IsHighLighted { get { return _isHighlighted; } set { _isHighlighted = value; OnPropertyChanged(); } }

        bool isEmpty = true;
        [BsonIgnore]
        public bool IsEmpty { get { return isEmpty; } set { if (isEmpty != value) { isEmpty = value; OnPropertyChanged(); } } }
        [BsonIgnore]
        public DateTime CreationTime { get; set; }
        private bool _isCurrentContainer;
        public bool IsCurrentContainer
        {
            get { return _isCurrentContainer; }
            set { if (_isCurrentContainer != value) { _isCurrentContainer = value; OnPropertyChanged(); } }
        }

        [BsonIgnore]
        private readonly object scheduleLock = new object();
        [BsonIgnore]
        private CancellationTokenSource? conditionCancelToken;
        [BsonIgnore]
        private DateTime? scheduledTriggerTime;
        [BsonIgnore]
        private bool _isWaitingOnSchedule;
        [BsonIgnore]
        public bool IsWaitingOnSchedule
        {
            get => _isWaitingOnSchedule;
            private set
            {
                if (_isWaitingOnSchedule != value)
                {
                    _isWaitingOnSchedule = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(IsScheduled));
                }
            }
        }

        [BsonIgnore]
        public bool IsScheduled => IsWaitingOnSchedule || (StartConditionInfo?.StartMode != ContainerStartMode.Instant);

        [BsonIgnore]
        private string _scheduleStatusText = string.Empty;
        [BsonIgnore]
        public string ScheduleStatusText
        {
            get => _scheduleStatusText;
            private set
            {
                if (_scheduleStatusText != value)
                {
                    _scheduleStatusText = value;
                    OnPropertyChanged();
                }
            }
        }
        #endregion

        [BsonIgnore]
        public ContainerDownloadScheduler Scheduler { get; }

        [BsonIgnore]
        public bool IsSchedulerRunning => Scheduler.IsRunning;

        [BsonIgnore]
        public int SchedulerQueuedCount => Scheduler.GetQueuedCount();

        [BsonIgnore]
        public string SchedulerStatusText
        {
            get
            {
                if (!Scheduler.IsRunning)
                    return string.Empty;
                int queued = Scheduler.GetQueuedCount();
                return queued > 0 ? $"Queue: {queued}" : "Running";
            }
        }

        [BsonIgnore]
        public string SchedulerSummaryText => MaxConcurrentDownloads <= 0
            ? "All parallel"
            : $"{MaxConcurrentDownloads} max";

        internal void NotifySchedulerChanged()
        {
            void Raise()
            {
                OnPropertyChanged(nameof(IsSchedulerRunning));
                OnPropertyChanged(nameof(SchedulerQueuedCount));
                OnPropertyChanged(nameof(SchedulerStatusText));
            }

            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess())
            {
                Raise();
            }
            else if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
            {
                dispatcher.BeginInvoke((Action)Raise);
            }
        }

        #region Constructors
        public ContainerViewModel(string name, int maxCapacity, int id, BsonValue? serialized_id)
        {
            Scheduler = new ContainerDownloadScheduler(this);
            Id = id;
            Name = name;
            MaxCapacity = maxCapacity;
            MaxOccupied = 0;
            Nodes = new ObservableCollection<DownloadViewModel>();
            if (serialized_id == null)
                serialized_id = new BsonValue(Guid.NewGuid());
            Serialized_id = serialized_id;
            this.CreationTime = DateTime.Now;
        }

        public ContainerViewModel()
        {
            Scheduler = new ContainerDownloadScheduler(this);
            Nodes = new ObservableCollection<DownloadViewModel>();
        }
        #endregion

        #region DownloadManaging
        private readonly HashSet<DownloadViewModel> nodeSet = new HashSet<DownloadViewModel>();
        private readonly object countsLock = new object();
        [BsonIgnore]
        public ObservableCollection<DownloadViewModel> Nodes { get; set; } = new ObservableCollection<DownloadViewModel>();

        int actives = 0;
        [BsonIgnore]
        public int Actives
        {
            get { return actives; }
            set
            {
                if (actives != value)
                {
                    actives = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(HasActiveDownloads));
                }
            }
        }

        [BsonIgnore]
        public bool HasActiveDownloads => actives > 0;

        int paused = 0;
        [BsonIgnore]
        public int Paused { get { return paused; } set { if (paused != value) { paused = value; OnPropertyChanged(); } } }

        [BsonIgnore]
        public int TotalCount => Nodes.Count;

        private double overallProgress;
        [BsonIgnore]
        public double OverallProgress
        {
            get => overallProgress;
            private set
            {
                if (Math.Abs(overallProgress - value) >= 0.05)
                {
                    overallProgress = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(OverallProgressText));
                }
            }
        }

        [BsonIgnore]
        public string OverallProgressText => $"{overallProgress:0.0}%";

        public bool Completed { get { return Nodes.Count > 0 && Nodes.All(d => d.CurrentState == DownloadState.Completed); } }

        public void OnNodeStateChanged(DownloadState? oldState, DownloadState? newState)
        {
            if (oldState == newState)
                return;

            lock (countsLock)
            {
                if (oldState == DownloadState.Downloading)
                    Actives = Math.Max(0, actives - 1);
                else if (oldState == DownloadState.Paused)
                    Paused = Math.Max(0, paused - 1);

                if (newState == DownloadState.Downloading)
                    Actives = actives + 1;
                else if (newState == DownloadState.Paused)
                    Paused = paused + 1;
            }
        }

        internal void NotifyNodeStateChanged(DownloadViewModel node, DownloadState? oldState, DownloadState? newState)
        {
            OnNodeStateChanged(oldState, newState);
            Scheduler.OnDownloadStateChanged(node, oldState, newState);
        }

        public void RefreshCounts()
        {
            int activeCount = 0;
            int pausedCount = 0;
            lock (countsLock)
            {
                foreach (DownloadViewModel d in Nodes)
                {
                    if (d.CurrentState == DownloadState.Downloading)
                        activeCount++;
                    else if (d.CurrentState == DownloadState.Paused)
                        pausedCount++;
                }
                Actives = activeCount;
                Paused = pausedCount;
            }
            OnPropertyChanged(nameof(TotalCount));
            RefreshProgress();
        }

        public void RefreshProgress()
        {
            int totalItems = Nodes.Count;
            if (totalItems == 0)
            {
                OverallProgress = 0.0;
                return;
            }

            long knownTotalBytes = 0;
            long knownDownloadedBytes = 0;
            int unknownIncompleteCount = 0;
            double unknownPctSum = 0.0;
            int completedCount = 0;

            for (int i = 0; i < Nodes.Count; i++)
            {
                DownloadViewModel d = Nodes[i];
                if (d.IsCompleted || d.CurrentState == DownloadState.Completed)
                {
                    completedCount++;
                    if (d.FileSize.OriginData > 0)
                    {
                        knownTotalBytes += d.FileSize.OriginData;
                        knownDownloadedBytes += d.FileSize.OriginData;
                    }
                }
                else if (d.FileSize.OriginData > 0)
                {
                    long total = d.FileSize.OriginData;
                    long dl = Math.Clamp(d.DownloadedSize.OriginData, 0L, total);
                    knownTotalBytes += total;
                    knownDownloadedBytes += dl;
                }
                else
                {
                    unknownIncompleteCount++;
                    unknownPctSum += Math.Clamp(d.CurrentPercent, 0.0, 100.0);
                }
            }

            if (completedCount == totalItems)
            {
                OverallProgress = 100.0;
                return;
            }

            if (knownTotalBytes > 0 && unknownIncompleteCount == 0)
            {
                OverallProgress = Math.Clamp(knownDownloadedBytes * 100.0 / knownTotalBytes, 0.0, 100.0);
                return;
            }

            // Fallback / mixed unknown-size items: average item completion percentage
            double sumPct = 0.0;
            for (int i = 0; i < Nodes.Count; i++)
            {
                DownloadViewModel d = Nodes[i];
                sumPct += (d.IsCompleted || d.CurrentState == DownloadState.Completed)
                    ? 100.0
                    : Math.Clamp(d.CurrentPercent, 0.0, 100.0);
            }
            OverallProgress = Math.Clamp(sumPct / totalItems, 0.0, 100.0);
        }

        public void RefreshScheduleStatusText()
        {
            if (StartConditionInfo == null || StartConditionInfo.StartMode == ContainerStartMode.Instant)
            {
                ScheduleStatusText = string.Empty;
                return;
            }

            if (IsWaitingOnSchedule && scheduledTriggerTime.HasValue)
            {
                TimeSpan remaining = scheduledTriggerTime.Value - DateTime.Now;
                if (remaining < TimeSpan.Zero)
                    remaining = TimeSpan.Zero;
                ScheduleStatusText = remaining.TotalHours >= 1
                    ? $"Starts in {(int)remaining.TotalHours:00}:{remaining.Minutes:00}:{remaining.Seconds:00}"
                    : $"Starts in {remaining:mm\\:ss}";
                return;
            }

            if (StartConditionInfo.StartMode == ContainerStartMode.AbsoluteTime)
            {
                ScheduleStatusText = $"Scheduled: {StartConditionInfo.StartIn:MMM dd HH:mm}";
            }
            else if (StartConditionInfo.StartMode == ContainerStartMode.RelativeTime)
            {
                TimeSpan delay = StartConditionInfo.StartAt;
                ScheduleStatusText = $"Delay: {delay:hh\\:mm\\:ss}";
            }
            else
            {
                ScheduleStatusText = string.Empty;
            }
        }
        #endregion

        #region ContainerNodesOperation
        public DownloadViewModel GetNode(int id)
        {
            return Nodes[id];
        }

        public bool ImportLoadedDownload(DownloadViewModel node)
        {
            if (node == null)
                return false;

            if (nodeSet.Add(node))
            {
                Nodes.Add(node);
                node.ContainerId = Id;
                this.IsEmpty = false;
                if (IsMain)
                {
                    OnNodeStateChanged(node.LastMainContainerCountState, node.CurrentState);
                    node.LastMainContainerCountState = node.CurrentState;
                }
                else
                {
                    if (SpeedLimit > 0 && node.ConfigViewModel != null &&
                        (node.ConfigViewModel.SpeedLimit <= 0 || node.ConfigViewModel.SpeedLimit > SpeedLimit))
                    {
                        node.ConfigViewModel.SpeedLimit = SpeedLimit;
                    }
                    OnNodeStateChanged(node.LastContainerCountState, node.CurrentState);
                    node.LastContainerCountState = node.CurrentState;
                }
                OnPropertyChanged(nameof(TotalCount));
                RefreshProgress();
                return true;
            }
            return false;
        }

        /// <summary>
        /// Adds a download to the special combined "All" container view without altering its owning ContainerId or writing to DB.
        /// </summary>
        internal bool AddCombinedViewNode(DownloadViewModel node)
        {
            if (node == null || !IsMain)
                return false;

            if (nodeSet.Add(node))
            {
                Nodes.Add(node);
                this.IsEmpty = false;
                OnNodeStateChanged(node.LastMainContainerCountState, node.CurrentState);
                node.LastMainContainerCountState = node.CurrentState;
                OnPropertyChanged(nameof(TotalCount));
                RefreshProgress();
                return true;
            }
            return false;
        }

        /// <summary>
        /// Removes a download from the special combined "All" container view without touching DB.
        /// </summary>
        internal bool RemoveCombinedViewNode(DownloadViewModel node)
        {
            if (node == null || !IsMain)
                return false;

            if (nodeSet.Remove(node))
            {
                Nodes.Remove(node);
                OnNodeStateChanged(node.LastMainContainerCountState, null);
                node.LastMainContainerCountState = null;
                this.IsEmpty = Nodes.Count == 0;
                OnPropertyChanged(nameof(TotalCount));
                RefreshProgress();
                return true;
            }
            return false;
        }

        [BsonIgnore]
        public long MaxOccupiedBytes => (!IsMain && MaxOccupied > 0)
            ? UnitConverter.ConvertToByte(Unit.Gb, MaxOccupied)
            : 0L;

        public long GetCurrentTotalBytes(DownloadViewModel? excludeNode = null)
        {
            long total = 0;
            foreach (DownloadViewModel d in Nodes.ToList())
            {
                if (excludeNode != null && ReferenceEquals(d, excludeNode))
                    continue;
                long sz = d.FileSize.OriginData > 0 ? d.FileSize.OriginData : d.DownloadedSize.OriginData;
                if (sz > 0)
                    total += sz;
            }
            return total;
        }

        public bool CanAcceptDownload(long incomingFileSizeBytes, out string? rejectionReason, DownloadViewModel? existingNode = null)
        {
            rejectionReason = null;
            if (IsMain)
                return true;

            if (existingNode != null && nodeSet.Contains(existingNode))
                return true;

            if (MaxCapacity > 0 && Nodes.Count >= MaxCapacity)
            {
                rejectionReason = $"Container \"{Name}\" reached its maximum download count ({MaxCapacity}).";
                return false;
            }

            if (MaxOccupied > 0)
            {
                long maxBytes = MaxOccupiedBytes;
                long currentBytes = GetCurrentTotalBytes(existingNode);
                long addedBytes = Math.Max(0L, incomingFileSizeBytes);
                if (currentBytes >= maxBytes || (addedBytes > 0 && currentBytes + addedBytes > maxBytes))
                {
                    rejectionReason = $"Adding this download exceeds container \"{Name}\" maximum total size ({MaxOccupied} GB).";
                    return false;
                }
            }

            return true;
        }

        public bool AddDownload(DownloadViewModel node, bool Move = false)
        {
            if (node == null || node.Serialized_id == null)
                return false;

            long incomingSize = node.FileSize.OriginData > 0 ? node.FileSize.OriginData : node.DownloadedSize.OriginData;
            if (!CanAcceptDownload(incomingSize, out _, existingNode: node))
                return false;

            if (node.ContainerId != -1 && node.ContainerId != Id && Move)
            {
                ContainerViewModel? previousOwner = ContainerManager.ContainerExist(node.ContainerId)
                    ? ContainerManager.GetContainer(node.ContainerId)
                    : null;
                if (previousOwner != null && !previousOwner.IsMain && previousOwner != this)
                {
                    previousOwner.DeleteDownload(node);
                }
            }

            if (nodeSet.Add(node))
            {
                Nodes.Add(node);
                node.ContainerId = Id;
                if (IsMain)
                {
                    OnNodeStateChanged(node.LastMainContainerCountState, node.CurrentState);
                    node.LastMainContainerCountState = node.CurrentState;
                }
                else
                {
                    if (SpeedLimit > 0 && node.ConfigViewModel != null)
                    {
                        node.ConfigViewModel.SpeedLimit = SpeedLimit;
                    }
                    OnNodeStateChanged(node.LastContainerCountState, node.CurrentState);
                    node.LastContainerCountState = node.CurrentState;
                    ContainerManager.MainContainer?.AddCombinedViewNode(node);
                }
                ContainerManager.UpdateContainer(this);
                DownloadManager.UpdateDownload(node);
                this.IsEmpty = false;
                OnPropertyChanged(nameof(TotalCount));
                RefreshProgress();
                Scheduler.OnDownloadAdded(node);
                return true;
            }
            return false;
        }

        public bool ClearNodes()
        {
            if (Nodes.Count == 0)
            {
                this.IsEmpty = true;
                return true;
            }

            int fallbackId = !IsMain && ContainerManager.MainContainer != null
                ? ContainerManager.MainContainer.Id
                : -1;

            using (LitedbSync.BeginBatch())
            {
                foreach (DownloadViewModel dvm in Nodes)
                {
                    dvm.ContainerId = fallbackId;
                    if (IsMain)
                        dvm.LastMainContainerCountState = null;
                    else
                        dvm.LastContainerCountState = null;
                    DownloadManager.UpdateDownload(dvm);
                }
                nodeSet.Clear();
                Nodes.Clear();
                lock (countsLock)
                {
                    Actives = 0;
                    Paused = 0;
                }
                ContainerManager.UpdateContainer(this);
            }

            this.IsEmpty = true;
            OnPropertyChanged(nameof(TotalCount));
            RefreshProgress();
            return true;
        }

        public bool DeleteDownload(DownloadViewModel node)
        {
            if (nodeSet.Remove(node))
            {
                Nodes.Remove(node);
                if (IsMain)
                {
                    node.ContainerId = -1;
                    OnNodeStateChanged(node.LastMainContainerCountState, null);
                    node.LastMainContainerCountState = null;
                }
                else
                {
                    node.ContainerId = ContainerManager.MainContainer?.Id ?? -1;
                    OnNodeStateChanged(node.LastContainerCountState, null);
                    node.LastContainerCountState = null;
                }
                DownloadManager.UpdateDownload(node);
                ContainerManager.UpdateContainer(this);
                this.IsEmpty = Nodes.Count == 0;
                OnPropertyChanged(nameof(TotalCount));
                RefreshProgress();
                return true;
            }
            return false;
        }

        public void AddRangeNodes(IEnumerable<DownloadViewModel> nodes)
        {
            using (LitedbSync.BeginBatch())
            {
                foreach (var node in nodes.ToList())
                {
                    AddDownload(node, true);
                }
                this.IsEmpty = Nodes.Count == 0;
            }
            OnPropertyChanged(nameof(TotalCount));
            RefreshProgress();
        }
        #endregion

        #region ContainerDownloadOperations
        public void CancelSchedule()
        {
            CancellationTokenSource? oldCts;
            lock (scheduleLock)
            {
                oldCts = conditionCancelToken;
                conditionCancelToken = null;
                scheduledTriggerTime = null;
                IsWaitingOnSchedule = false;
                StartConditionInfo.StartCondition = null;
                StartConditionInfo.StartMode = ContainerStartMode.Instant;
            }

            try { oldCts?.Cancel(); } catch (ObjectDisposedException) { }
            try { oldCts?.Dispose(); } catch { }

            OnPropertyChanged(nameof(IsScheduled));
            RefreshScheduleStatusText();
            ContainerManager.UpdateContainer(this);
        }

        public void ArmSchedule()
        {
            if (StartConditionInfo.StartMode == ContainerStartMode.Instant)
            {
                CancelSchedule();
                return;
            }

            _ = RunScheduledStartAsync();
        }

        private async Task RunScheduledStartAsync()
        {
            CancellationToken token;
            ContainerStartCondition condition;

            lock (scheduleLock)
            {
                try { conditionCancelToken?.Cancel(); } catch { }
                try { conditionCancelToken?.Dispose(); } catch { }
                conditionCancelToken = new CancellationTokenSource();
                token = conditionCancelToken.Token;

                if (StartConditionInfo.StartMode == ContainerStartMode.RelativeTime)
                {
                    condition = new RelativeTimeContainerStartCondition(DateTime.Now, StartConditionInfo.StartAt);
                }
                else if (StartConditionInfo.StartMode == ContainerStartMode.AbsoluteTime)
                {
                    condition = new AbsoluteTimeContainerStartCondition(StartConditionInfo.StartIn);
                }
                else
                {
                    IsWaitingOnSchedule = false;
                    return;
                }

                StartConditionInfo.StartCondition = condition;
                scheduledTriggerTime = condition.GetTargetTriggerTime();
                IsWaitingOnSchedule = true;
            }

            OnPropertyChanged(nameof(IsScheduled));
            RefreshScheduleStatusText();

            try
            {
                await condition.WaitAsync(this, token).ConfigureAwait(false);
                if (token.IsCancellationRequested)
                    return;

                lock (scheduleLock)
                {
                    StartConditionInfo.StartMode = ContainerStartMode.Instant;
                    StartConditionInfo.StartCondition = null;
                    scheduledTriggerTime = null;
                    IsWaitingOnSchedule = false;
                }

                OnPropertyChanged(nameof(IsScheduled));
                RefreshScheduleStatusText();
                ContainerManager.UpdateContainer(this);

                var dispatcher = System.Windows.Application.Current?.Dispatcher;
                if (dispatcher != null && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
                {
                    await dispatcher.InvokeAsync(StartIncompleteDownloads);
                }
                else
                {
                    StartIncompleteDownloads();
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                lock (scheduleLock)
                {
                    IsWaitingOnSchedule = false;
                    scheduledTriggerTime = null;
                }
                OnPropertyChanged(nameof(IsScheduled));
                RefreshScheduleStatusText();
            }
        }

        private void StartIncompleteDownloads()
        {
            Scheduler.StartAll(resetAttempted: true);
        }

        public async void StartAllDownload(bool ignoreCondition = false)
        {
            if (ignoreCondition)
            {
                CancelSchedule();
                StartIncompleteDownloads();
                return;
            }

            if (StartConditionInfo.StartMode != ContainerStartMode.Instant)
            {
                if (!IsWaitingOnSchedule)
                    await RunScheduledStartAsync();
                return;
            }

            StartIncompleteDownloads();
        }

        public void PauseAllDownload()
        {
            if (IsWaitingOnSchedule)
            {
                CancelSchedule();
            }

            Scheduler.Stop();

            foreach (DownloadViewModel downloadViewModel in Nodes.ToList())
            {
                if (!downloadViewModel.IsCompleted && downloadViewModel.IsWorking)
                {
                    DownloadManager.SetStop(downloadViewModel);
                }
            }
        }

        public void ResetContainer()
        {
            this.Scheduler.Stop();
            this.MaxOccupied = 0;
            this.MaxCapacity = ContainerManager.ContainerMaxCapacity;
            this.MaxConcurrentDownloads = DefaultMaxConcurrentDownloads;
            this.ScheduleOrder = ContainerScheduleOrder.QueueOrder;
            this.SpeedLimit = 0;
            this.ApplySpeedLimitToNodes(persistToDb: true);
            this.CancelSchedule();
            this.ClearNodes();
            ContainerManager.UpdateContainer(this);
        }
        #endregion

        #region Validators
        public static bool ValidateName(string name, string currentName = "")
        {
            return !string.IsNullOrEmpty(name) && !name.Contains("\"") && !name.Contains("'") && !name.Contains("\\") && (!ContainerManager.ContainerExist(name) || name == currentName);
        }
        public static bool ValidateDescription(string description)
        {
            return description.Length <= 120;
        }
        public static bool ValidatePath(string path)
        {
            return !string.IsNullOrEmpty(path) && Directory.Exists(path);
        }
        #endregion
    }
}
