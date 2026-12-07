using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HyperDownloadManager.Repository;
using HyperDownloadManager.ViewModels.Download.Container.Condition;
using LiteDB;

namespace HyperDownloadManager.ViewModels.Download.Container
{
    public class ContainerViewModel : ViewModel
    {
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
        public ContainerStartConditionInfo StartConditionInfo { get; set; } = new ContainerStartConditionInfo(ContainerStartMode.Instant);
        #endregion
        #region MainProperties
        public int Id { get; set; }
        public bool IsMain { get; set; }
        [BsonId]
        public BsonValue? Serialized_id { get; set; }
        [BsonIgnore]
        private bool _isHighlighted;
        [BsonIgnore]
        public bool IsHighLighted { get { return _isHighlighted; } set { _isHighlighted = value; OnPropertyChanged(); } }

        bool isEmpty = true;
        [BsonIgnore]
        public bool IsEmpty { get { return isEmpty; } set { isEmpty = value; OnPropertyChanged(); } }
        [BsonIgnore]
        public DateTime CreationTime { get; set; }
        private bool _isCurrentContainer;
        public bool IsCurrentContainer { get { return _isCurrentContainer; } set { _isCurrentContainer = value; OnPropertyChanged(); } }
        [BsonIgnore]
        private CancellationTokenSource conditionCancelToken = new CancellationTokenSource();
        #endregion
        #region Constructors
        public ContainerViewModel(string name, int maxCapacity, int id, BsonValue? serialized_id)
        {
            Id = id;
            Name = name;
            MaxCapacity = maxCapacity;
            MaxOccupied = -1;
            Nodes = new ObservableCollection<DownloadViewModel>();
            if (serialized_id == null)
                serialized_id = new BsonValue(Guid.NewGuid());
            Serialized_id = serialized_id;
            this.CreationTime = DateTime.Now;
        }

        public ContainerViewModel()
        {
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
        public int Actives { get { return actives; } set { if (actives != value) { actives = value; OnPropertyChanged(); } } }

        int paused = 0;
        [BsonIgnore]
        public int Paused { get { return paused; } set { if (paused != value) { paused = value; OnPropertyChanged(); } } }
        public bool Completed { get { return Nodes.All(d => d.CurrentState == DownloadState.Completed); } }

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
                OnNodeStateChanged(node.LastContainerCountState, node.CurrentState);
                node.LastContainerCountState = node.CurrentState;
                return true;
            }
            return false;
        }

        public bool AddDownload(DownloadViewModel node, bool Move = false)
        {
            if (node.ContainerId != -1 && Move)
                ContainerManager.MoveDownload(node, this);

            bool withinCapacity = IsMain || MaxCapacity <= 0 || Nodes.Count < MaxCapacity;
            if (!nodeSet.Contains(node) && withinCapacity && node.Serialized_id != null)
            {
                nodeSet.Add(node);
                Nodes.Add(node);
                node.ContainerId = Id;
                OnNodeStateChanged(node.LastContainerCountState, node.CurrentState);
                node.LastContainerCountState = node.CurrentState;
                ContainerManager.UpdateContainer(this);
                DownloadManager.UpdateDownload(node);
                this.IsEmpty = false;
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

            using (LitedbSync.BeginBatch())
            {
                foreach (DownloadViewModel dvm in Nodes)
                {
                    dvm.ContainerId = -1;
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
            return true;
        }

        public bool DeleteDownload(DownloadViewModel node)
        {
            if (nodeSet.Remove(node))
            {
                Nodes.Remove(node);
                node.ContainerId = -1;
                OnNodeStateChanged(node.LastContainerCountState, null);
                node.LastContainerCountState = null;
                DownloadManager.UpdateDownload(node);
                ContainerManager.UpdateContainer(this);
                this.IsEmpty = Nodes.Count == 0;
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
        }
        #endregion
        #region ContainerDownloadOperations
        private void DoCondition()
        {
            try
            {
                if (this.StartConditionInfo.StartMode == ContainerStartMode.RelativeTime)
                {
                    this.StartConditionInfo.StartCondition = new RelativeTimeContainerStartCondition(DateTime.Now, this.StartConditionInfo.StartAt);
                    this.StartConditionInfo.StartCondition.Wait(this, this.conditionCancelToken.Token);
                }
                else if (this.StartConditionInfo.StartMode == ContainerStartMode.AbsoluteTime)
                {
                    this.StartConditionInfo.StartCondition = new AbsoluteTimeContainerStartCondition(this.StartConditionInfo.StartIn);
                    this.StartConditionInfo.StartCondition.Wait(this, this.conditionCancelToken.Token);
                }
            }
            catch { }
            finally
            {
                this.StartConditionInfo.StartMode = ContainerStartMode.Instant;
            }
        }

        public async void StartAllDownload(bool ignoreCondition = false)
        {
            if (!ignoreCondition)
                await Task.Run(DoCondition, this.conditionCancelToken.Token);

            foreach (DownloadViewModel downloadViewModel in Nodes.ToList())
            {
                if (downloadViewModel.CurrentState != DownloadState.Completed)
                {
                    downloadViewModel.Supervisor?.Start(true);
                }
            }
        }

        public void PauseAllDownload()
        {
            foreach (DownloadViewModel downloadViewModel in Nodes.ToList())
            {
                if (downloadViewModel.CurrentState != DownloadState.Completed)
                {
                    if (downloadViewModel.ResumeSupport)
                    {
                        DownloadManager.SetStop(downloadViewModel);
                    }
                }
            }
        }

        public void ResetContainer()
        {
            this.MaxOccupied = -1;
            this.MaxCapacity = ContainerManager.ContainerMaxCapacity;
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
