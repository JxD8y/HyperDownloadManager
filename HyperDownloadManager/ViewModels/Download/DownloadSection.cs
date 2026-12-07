using System;
using System.Threading;
using LiteDB;

namespace HyperDownloadManager.ViewModels.Download
{
    public class DownloadSection
    {
        private long _endOffset;
        private long _downloadedBytes;
        private long _reservedOffset;

        [BsonIgnore]
        internal object SyncRoot { get; } = new object();

        public int Index { get; set; }
        public long StartOffset { get; set; }

        public long EndOffset
        {
            get => Volatile.Read(ref _endOffset);
            set => Volatile.Write(ref _endOffset, value);
        }

        public long DownloadedBytes
        {
            get => Volatile.Read(ref _downloadedBytes);
            set => Volatile.Write(ref _downloadedBytes, value);
        }

        public string PartFilePath { get; set; } = string.Empty;

        [BsonIgnore]
        public long TotalBytes
        {
            get
            {
                long end = EndOffset;
                return end >= StartOffset ? (end - StartOffset + 1) : 0;
            }
        }

        [BsonIgnore]
        public long CurrentOffset => StartOffset + DownloadedBytes;

        [BsonIgnore]
        public long RemainingBytes
        {
            get
            {
                long end = EndOffset;
                return end >= StartOffset ? Math.Max(0, (end - StartOffset + 1) - DownloadedBytes) : 0;
            }
        }

        [BsonIgnore]
        public bool IsCompleted
        {
            get
            {
                long end = EndOffset;
                return end >= StartOffset && DownloadedBytes >= (end - StartOffset + 1);
            }
        }

        private int _isActive;

        [BsonIgnore]
        public bool IsActive
        {
            get => Volatile.Read(ref _isActive) != 0;
            set => Volatile.Write(ref _isActive, value ? 1 : 0);
        }

        internal void BeginWriteSession()
        {
            lock (SyncRoot)
            {
                _reservedOffset = StartOffset + _downloadedBytes;
            }
        }

        internal int ReserveWriteBytes(int requestedBytes)
        {
            if (requestedBytes <= 0)
                return 0;

            lock (SyncRoot)
            {
                long end = _endOffset;
                long allowed = end >= 0 ? Math.Max(0L, end - _reservedOffset + 1) : long.MaxValue;
                int granted = (int)Math.Min(requestedBytes, allowed);
                _reservedOffset += granted;
                return granted;
            }
        }

        internal void CommitWriteBytes(int writtenBytes)
        {
            if (writtenBytes <= 0)
                return;

            lock (SyncRoot)
            {
                _downloadedBytes += writtenBytes;
            }
        }

        internal void ResetReservation()
        {
            lock (SyncRoot)
            {
                _reservedOffset = StartOffset + _downloadedBytes;
            }
        }

        internal long GetUnreservedRemainingBytes()
        {
            lock (SyncRoot)
            {
                if (_endOffset < StartOffset)
                    return 0;

                long floor = Math.Max(StartOffset + _downloadedBytes, _reservedOffset);
                return Math.Max(0L, _endOffset - floor + 1);
            }
        }

        internal bool TrySplitTail(
            long minRemainingToSplit,
            int newIndex,
            string newPartFilePath,
            out DownloadSection? stolenSection)
        {
            stolenSection = null;
            if (minRemainingToSplit < 2)
                minRemainingToSplit = 2;

            lock (SyncRoot)
            {
                long end = _endOffset;
                if (end < StartOffset)
                    return false;

                long floor = Math.Max(StartOffset + _downloadedBytes, _reservedOffset);
                long remaining = end - floor + 1;
                if (remaining < minRemainingToSplit)
                    return false;

                long mid = floor + (remaining / 2) - 1;
                if (mid < floor || mid >= end)
                    return false;

                _endOffset = mid;
                stolenSection = new DownloadSection
                {
                    Index = newIndex,
                    StartOffset = mid + 1,
                    EndOffset = end,
                    DownloadedBytes = 0,
                    PartFilePath = newPartFilePath
                };
                return true;
            }
        }
    }
}
