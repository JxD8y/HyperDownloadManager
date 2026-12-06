
namespace HyperDownloadManager.ViewModels.Download
{
    public enum DownloadState
    {
        Completed,
        Downloading,
        Paused,
        Verifying,
        Repartitioning,
        MergingSections,
        Error,
        AwaitingOnCondition
    }
}
