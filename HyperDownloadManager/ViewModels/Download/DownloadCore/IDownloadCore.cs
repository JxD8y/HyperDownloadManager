using System;
using System.IO;
using System.Net;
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

    public enum SectionDownloadFailureKind
    {
        None,
        Cancelled,
        RangeIgnored,
        RemoteFileChanged,
        HttpStatus,
        StreamTruncated,
        NetworkOrIo
    }

    public sealed record SectionDownloadResult(
        SectionDownloadStatus Status,
        long BytesWritten,
        string? ErrorMessage = null,
        SectionDownloadFailureKind FailureKind = SectionDownloadFailureKind.None,
        HttpStatusCode? HttpStatusCode = null,
        bool IsUnexpectedHtmlPage = false);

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
        public Task<SectionDownloadResult> DownloadSectionAsync(
            DownloadSection section,
            long totalFileSize,
            Stream outputStream,
            Func<long, bool>? canContinue,
            Action<int>? onBytesWritten,
            CancellationToken cancellationToken,
            int connectionSlot);
        public void RecycleConnection(int connectionSlot);
        public void DisposeClients();
        public Task<byte[]?> GetBytes(int offset, int length);
        public void TunnelBy(ProxyViewModel? proxyViewModel);
        public void Pause();
    }
}
