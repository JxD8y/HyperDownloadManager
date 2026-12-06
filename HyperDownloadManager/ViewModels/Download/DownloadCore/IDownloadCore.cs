using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using HyperDownloadManager.ViewModels.Proxy;

namespace HyperDownloadManager.ViewModels.Download.DownloadCore
{
    public enum SectionDownloadStatus
    {
        Completed,
        Cancelled,
        Error
    }

    public sealed record SectionDownloadResult(
        SectionDownloadStatus Status,
        long BytesWritten,
        string? ErrorMessage = null);

    public interface IDownloadCore
    {
        public event EventHandler<DataReceivedEventArgs> OnDataReceived;
        public event EventHandler<EventArgs> OnCompleted;
        public ConfigViewModel ConfigViewModel { get; set; }
        public bool IsWorking { get; set; }
        public bool Completed { get; set; }
        public bool ResumeSupport { get; set; }
        public Task<bool> GetFrom(long offset, long fileSize);
        public Task<SectionDownloadResult> DownloadSectionAsync(
            DownloadSection section,
            long totalFileSize,
            Stream outputStream,
            Func<long, bool>? canContinue,
            Action<int>? onBytesWritten,
            CancellationToken cancellationToken);
        public Task<byte[]?> GetBytes(int offset, int length);
        public void TunnelBy(ProxyViewModel? proxyViewModel);
        public void Pause();
    }
}
