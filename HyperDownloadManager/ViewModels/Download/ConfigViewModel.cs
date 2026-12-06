using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using HyperDownloadManager.ViewModels.Download.Conditions;
using HyperDownloadManager.ViewModels.Proxy;
using HyperDownloadManager.ViewModels.Settings;
using LiteDB;

namespace HyperDownloadManager.ViewModels.Download
{
    public class ConfigViewModel : ViewModel
    {
        public const uint MinConnectionsLimit = 1;
        public const uint MaxConnectionsLimit = 30;

        private string authUser = "", authPass = "", headers = "";
        private long maxFileSize, speedLimit;
        private uint connections;
        private FinishType finishType;
        private bool showFinalDialog;
        private bool useGlobalConnections = true;
        [BsonIgnore]
        public DownloadViewModel model { get; set; } = new DownloadViewModel();
        public StartConditionInfo StartConditionInfo { get; set; } = new StartConditionInfo();
        public ProxyViewModel? ProxyViewModel = new ProxyViewModel();
        public event EventHandler<List<object>>? ConfigUpdated;
        public ConfigViewModel()
        {
            if (GlobalSupervisor.NetworkSettingsViewModel is NetworkSettingsViewModel)
            {
                ProxyViewModel = GlobalSupervisor.NetworkSettingsViewModel.ProxyViewModel;
                Headers = GlobalSupervisor.NetworkSettingsViewModel.Headers;
                connections = Math.Clamp(GlobalSupervisor.NetworkSettingsViewModel.MaxConnectionsPreServer, MinConnectionsLimit, MaxConnectionsLimit);
            }
            else
            {
                ProxyViewModel = null;
                Headers = "";
                connections = 1;
            }
            MaxFileSize = 100;
            SpeedLimit = 0;
            CompleteType = FinishType.None;
            ShowFinalDialog = true;
            UseGlobalConnections = true;
        }
        public ConfigViewModel(DownloadViewModel downloadViewModel)
        {
            if (downloadViewModel == null)
                throw new ArgumentNullException("DownloadViewModel was null");
            this.model = downloadViewModel;
            if (GlobalSupervisor.NetworkSettingsViewModel is NetworkSettingsViewModel)
            {
                ProxyViewModel = GlobalSupervisor.NetworkSettingsViewModel.ProxyViewModel;
                Headers = GlobalSupervisor.NetworkSettingsViewModel.Headers;
                connections = Math.Clamp(GlobalSupervisor.NetworkSettingsViewModel.MaxConnectionsPreServer, MinConnectionsLimit, MaxConnectionsLimit);
            }
            else
            {
                ProxyViewModel = null;
                Headers = "";
                connections = 1;
            }
            MaxFileSize = 0;
            SpeedLimit = 0;
            CompleteType = FinishType.None;
            ShowFinalDialog = true;
            UseGlobalConnections = true;
            SettingSupervisor.OnSettingsChanged += SettingSupervisor_OnSettingsChanged;
        }

        public void BindToDownload(DownloadViewModel downloadViewModel)
        {
            if (downloadViewModel == null)
                return;
            this.model = downloadViewModel;
            SettingSupervisor.OnSettingsChanged -= SettingSupervisor_OnSettingsChanged;
            SettingSupervisor.OnSettingsChanged += SettingSupervisor_OnSettingsChanged;
        }

        private async void SettingSupervisor_OnSettingsChanged(object? sender, EventArgs? e)
        {
            if (sender is NetworkSettingsViewModel netSettings && this.model != null && !this.model.IsCompleted)
            {
                bool connectionChanged = false;
                if (this.UseGlobalConnections && this.model.ResumeSupport && this.model.FileSize.OriginData > 0)
                {
                    uint targetConn = Math.Clamp(netSettings.MaxConnectionsPreServer, GetMinimumAllowedConnections(), MaxConnectionsLimit);
                    if (targetConn > this.Connections)
                    {
                        this.Connections = targetConn;
                        connectionChanged = true;
                    }
                }

                if (connectionChanged || (this.model.IsWorking && this.model.ResumeSupport))
                {
                    if (this.model.Supervisor != null)
                        await this.model.Supervisor.HandleConfigChangeAsync();
                }
            }
        }
        public string AuthUser { get { return authUser; } set { authUser = value; OnPropertyChanged(); } }
        public string AuthPass { get { return authPass; } set { authPass = value; OnPropertyChanged(); } }
        public string Headers { get { return headers; } set { headers = value; OnPropertyChanged(); } }
        public long MaxFileSize { get { return maxFileSize; } set { maxFileSize = value; OnPropertyChanged(); } }
        public long SpeedLimit { get { return speedLimit; } set { speedLimit = value; OnPropertyChanged(); } }
        public uint GetMinimumAllowedConnections()
        {
            if (this.model == null || !this.model.ResumeSupport)
                return MinConnectionsLimit;

            long fileSize = this.model.FileSize.OriginData;
            uint maxAllowedForSize = fileSize > 0
                ? (uint)Math.Clamp(fileSize, MinConnectionsLimit, MaxConnectionsLimit)
                : MaxConnectionsLimit;

            bool hasDownloadedBytes;
            uint activeSections;
            lock (this.model.SectionsLock)
            {
                hasDownloadedBytes = this.model.Sections.Any(s => s.DownloadedBytes > 0) ||
                                     this.model.DownloadedSize.OriginData > 0;
                activeSections = (uint)this.model.Sections.Count(s => !s.IsCompleted);
            }

            if (!hasDownloadedBytes)
                return MinConnectionsLimit;

            uint min = Math.Max(MinConnectionsLimit, activeSections);
            return Math.Min(min, maxAllowedForSize);
        }

        public uint Connections
        {
            get { return connections; }
            set
            {
                uint minAllowed = (this.model != null && this.model.ResumeSupport && (this.model.PartitionedConnections > 0 || this.model.Sections.Count > 0))
                    ? GetMinimumAllowedConnections()
                    : MinConnectionsLimit;
                connections = Math.Clamp(value, minAllowed, MaxConnectionsLimit);
                OnPropertyChanged();
            }
        }
        public bool UseGlobalConnections { get { return useGlobalConnections; } set { useGlobalConnections = value; OnPropertyChanged(); } }
        public FinishType CompleteType { get { return finishType; } set { finishType = value; OnPropertyChanged(); } }
        public bool ShowFinalDialog { get { return showFinalDialog; } set { showFinalDialog = value; OnPropertyChanged(); } }

        public ConfigViewModel Clone()
        {
            return new ConfigViewModel
            {
                AuthUser = this.AuthUser,
                AuthPass = this.AuthPass,
                Headers = this.Headers,
                MaxFileSize = this.MaxFileSize,
                SpeedLimit = this.SpeedLimit,
                Connections = this.Connections,
                UseGlobalConnections = this.UseGlobalConnections,
                CompleteType = this.CompleteType,
                ShowFinalDialog = this.ShowFinalDialog,
                StartConditionInfo = new StartConditionInfo
                {
                    ConditionType = this.StartConditionInfo.ConditionType,
                    StartAt = this.StartConditionInfo.StartAt,
                    StartIn = this.StartConditionInfo.StartIn,
                    DownloadId = this.StartConditionInfo.DownloadId,
                    ContainerId = this.StartConditionInfo.ContainerId,
                    DownloadState = this.StartConditionInfo.DownloadState
                },
                ProxyViewModel = this.ProxyViewModel is null ? null : new ProxyViewModel
                {
                    ProxyType = this.ProxyViewModel.ProxyType,
                    ProxyAddress = this.ProxyViewModel.ProxyAddress,
                    Port = this.ProxyViewModel.Port,
                    User = this.ProxyViewModel.User,
                    Pass = this.ProxyViewModel.Pass
                }
            };
        }
        #region Functions
        public bool IsValid()
        {
            return this.ValidateStartUpSettings() && connections != 0;
        }
        public bool ValidateStartUpSettings()
        {
            switch (StartConditionInfo?.ConditionType)
            {
                case AutoStartConditionType.Instant:
                    return true;
                case AutoStartConditionType.AbsoluteTime:
                    if (StartConditionInfo.StartAt > DateTime.Now)
                        return true; break;
                case AutoStartConditionType.RelativeTime:
                    return true;
                case AutoStartConditionType.DownloadStateChange:
                    if (DownloadManager.Exist(StartConditionInfo.DownloadId))
                        return true;
                    break;
                case AutoStartConditionType.AllDownloadFinish:
                    return true;
            }
            return false;
        }
        public static List<object> operator ^(ConfigViewModel old, ConfigViewModel New)//Delta Operation
        {
            List<object> DeltaList = new List<object>();
            if (old.authPass != New.authPass)
                DeltaList.Add(old.authPass);
            if (old.authUser != New.authUser)
                DeltaList.Add(old.authUser);
            if (old.Headers != New.headers)
                DeltaList.Add(old.headers);
            if (old.Connections != New.connections)
                DeltaList.Add(old.connections);
            if (old.maxFileSize != New.maxFileSize)
                DeltaList.Add(old.maxFileSize);
            if (old.speedLimit != New.speedLimit)
                DeltaList.Add(old.speedLimit);
            if (old.finishType != New.finishType)
                DeltaList.Add(old.finishType);
            if (old.showFinalDialog != New.showFinalDialog)
                DeltaList.Add(old.showFinalDialog);
            if (old.StartConditionInfo != New.StartConditionInfo)
                DeltaList.Add(old.StartConditionInfo);
            return DeltaList;
        }
        public bool UpdateSettingValue(ConfigViewModel newConfig)
        {
            List<object> delta = this ^ newConfig;

            this.AuthUser = newConfig.AuthUser;
            this.AuthPass = newConfig.AuthPass;
            this.Headers = newConfig.Headers;
            this.MaxFileSize = newConfig.MaxFileSize;
            this.SpeedLimit = newConfig.SpeedLimit;

            uint targetConn = (this.model != null && !this.model.ResumeSupport)
                ? MinConnectionsLimit
                : Math.Clamp(newConfig.Connections, GetMinimumAllowedConnections(), MaxConnectionsLimit);
            this.Connections = targetConn;

            uint globalMax = Math.Clamp(GlobalSupervisor.NetworkSettingsViewModel?.MaxConnectionsPreServer ?? 1u, MinConnectionsLimit, MaxConnectionsLimit);
            this.UseGlobalConnections = (this.Connections == globalMax);
            this.StartConditionInfo = newConfig.StartConditionInfo;
            this.CompleteType = newConfig.CompleteType;
            this.ShowFinalDialog = newConfig.ShowFinalDialog;
            this.ProxyViewModel = newConfig.ProxyViewModel;
            DownloadManager.UpdateDownload(this.model);

            ConfigUpdated?.Invoke(this, delta);
            return true;
        }
        #endregion
    }
}
