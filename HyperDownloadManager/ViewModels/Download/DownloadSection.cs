using System;
using LiteDB;

namespace HyperDownloadManager.ViewModels.Download
{
    public class DownloadSection
    {
        public int Index { get; set; }
        public long StartOffset { get; set; }
        public long EndOffset { get; set; }
        public long DownloadedBytes { get; set; }
        public string PartFilePath { get; set; } = string.Empty;

        [BsonIgnore]
        public long TotalBytes => EndOffset >= StartOffset ? (EndOffset - StartOffset + 1) : 0;

        [BsonIgnore]
        public long CurrentOffset => StartOffset + DownloadedBytes;

        [BsonIgnore]
        public long RemainingBytes => EndOffset >= StartOffset ? Math.Max(0, TotalBytes - DownloadedBytes) : 0;

        [BsonIgnore]
        public bool IsCompleted => EndOffset >= StartOffset && DownloadedBytes >= TotalBytes;

        [BsonIgnore]
        public bool IsActive { get; set; }
    }
}
