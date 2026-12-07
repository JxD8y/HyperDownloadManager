using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using HyperDownloadManager.Utils;
using HyperDownloadManager.ViewModels.Download.DownloadCore;
using HyperDownloadManager.ViewModels.Proxy;
using LiteDB;

namespace HyperDownloadManager.ViewModels.Settings
{
    public class NetworkSettingsViewModel : ViewModel
    {

        private bool ensure200, autoResume;
        private string headers = "";
        private uint bufferSize, connections, speedLimit;
        private bool forceSeparateTcpConnections = true;
        private bool enableLowSpeedRecovery = true;
        private long lowSpeedThresholdBytesPerSec = 32 * 1024;
        private int lowSpeedCheckSeconds = 5;
        private int lowSpeedGraceMs = 4000;
        private bool enableTailSplitting = false;
        private long minTailSplitBytes = 256 * 1024;
        private bool enableAdaptiveConnections = false;
        public NetworkSettingsViewModel()
        {
            this.BufferSize = 65536;
            this.MaxConnectionsPreServer = 1;
            this.EnsureSiteReturn200 = true;
            this.ResumeAfterError = true;
            this.MaxBytePreSecond = 1;
            this.Headers = NetworkUtility.ListToString(CoreFactory.NecessaryHeaders);
            this.ProxyViewModel = new ProxyViewModel();
            this.Id = new BsonValue(Guid.NewGuid());
        }
        public ProxyViewModel ProxyViewModel { get; set; } = new ProxyViewModel();
        public string Headers { get { return headers; } set { headers = value; OnPropertyChanged(); } }
        public bool EnsureSiteReturn200 { get { return ensure200; } set { ensure200 = value; OnPropertyChanged(); } }
        public bool ResumeAfterError { get { return autoResume; } set { autoResume = value; OnPropertyChanged(); } }
        public uint BufferSize { get { return bufferSize; } set { bufferSize = value; OnPropertyChanged(); } }
        public uint MaxConnectionsPreServer
        {
            get { return connections; }
            set
            {
                connections = Math.Clamp(value, Download.ConfigViewModel.MinConnectionsLimit, Download.ConfigViewModel.MaxConnectionsLimit);
                OnPropertyChanged();
            }
        }
        public bool CustomProxy { get { return ProxyViewModel.ContainsProxy(); } }
        public uint MaxBytePreSecond { get { return speedLimit; } set { speedLimit = value; OnPropertyChanged(); } }
        public bool ForceSeparateTcpConnections { get => forceSeparateTcpConnections; set { forceSeparateTcpConnections = value; OnPropertyChanged(); } }
        public bool EnableLowSpeedRecovery { get => enableLowSpeedRecovery; set { enableLowSpeedRecovery = value; OnPropertyChanged(); } }
        public long LowSpeedThresholdBytesPerSec { get => lowSpeedThresholdBytesPerSec; set { lowSpeedThresholdBytesPerSec = Math.Max(0, value); OnPropertyChanged(); } }
        public int LowSpeedCheckSeconds { get => lowSpeedCheckSeconds; set { lowSpeedCheckSeconds = Math.Max(1, value); OnPropertyChanged(); } }
        public int LowSpeedGraceMs { get => lowSpeedGraceMs; set { lowSpeedGraceMs = Math.Max(0, value); OnPropertyChanged(); } }
        public bool EnableTailSplitting { get => enableTailSplitting; set { enableTailSplitting = value; OnPropertyChanged(); } }
        public long MinTailSplitBytes { get => minTailSplitBytes; set { minTailSplitBytes = Math.Max(65536, value); OnPropertyChanged(); } }
        public bool EnableAdaptiveConnections { get => enableAdaptiveConnections; set { enableAdaptiveConnections = value; OnPropertyChanged(); } }
        [BsonId]
        public BsonValue? Id { get; set; }

        public bool GlobalProxyExist()
        {
            return ProxyViewModel.ContainsProxy();
        }
        public void AddHeader(string header)
        {
            Headers += $"\n{header}";
        }
    }
}
