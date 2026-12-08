using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Serialization;
using HyperDownloadManager.Dialogs;
using HyperDownloadManager.Dialogs.MessageBoxDialog;

namespace HyperDownloadManager.Log
{
    public static class LogManager
    {
        private const long MAXSIZE = 1468006L;
        private const int MaxInMemoryLogs = 5000;
        private const int MaxBatchSize = 256;

        private static readonly byte[] XmlHeaderBytes = Encoding.UTF8.GetBytes(
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n" +
            "<LogEntries xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\">\r\n");
        private static readonly byte[] XmlFooterBytes = Encoding.UTF8.GetBytes("</LogEntries>");
        private static readonly XmlWriterSettings FragmentWriterSettings = new XmlWriterSettings
        {
            OmitXmlDeclaration = true,
            ConformanceLevel = ConformanceLevel.Fragment,
            Indent = false,
            CheckCharacters = false
        };

        public static string CurrentLogFullname = "";
        public static FileStream? CurrentLogStream = null;

        private static string? logsDirectory;
        private static int logentry_count = 0;
        private static long contentEndOffset = 0;
        private static bool streamHasHeader = false;

        private static readonly object LogLock = new object();
        private static readonly object StreamLock = new object();
        private static readonly XmlSerializer xsz = new XmlSerializer(typeof(List<LogViewModel>), new XmlRootAttribute("LogEntries"));

        private static readonly Channel<LogViewModel> logChannel = Channel.CreateUnbounded<LogViewModel>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        private static int writerStarted = 0;
        private static long enqueuedSeq = 0;
        private static long flushedSeq = 0;
        private static readonly SemaphoreSlim flushSignal = new SemaphoreSlim(0, int.MaxValue);

        public delegate void Update(LogViewModel lvm);
        public static event Update? OnLogAdd = null;

        public static List<LogViewModel> Logs { get; set; } = new List<LogViewModel>();

        public static List<LogViewModel> GetLogsSnapshot()
        {
            lock (LogLock)
            {
                return new List<LogViewModel>(Logs);
            }
        }

        public static void Load_Logs(string logs)
        {
            try
            {
                EnsureWriterStarted();

                // Drain any pending entries left over from a previous log directory (e.g. test runs).
                int drained = 0;
                while (logChannel.Reader.TryRead(out _))
                {
                    drained++;
                }
                if (drained > 0)
                {
                    Interlocked.Add(ref flushedSeq, drained);
                }

                lock (LogLock)
                {
                    Logs = new List<LogViewModel>();
                }

                lock (StreamLock)
                {
                    logsDirectory = logs;
                    CloseCurrentStreamLocked();

                    if (string.IsNullOrWhiteSpace(logs))
                        return;

                    Directory.CreateDirectory(logs);
                    CheckExistLogs_UpdateLogEntrycount(logs);

                    DirectoryInfo logn = new DirectoryInfo(logs);
                    var candidateFiles = logn.GetFiles("Log-*")
                        .Where(f => f.Length < MAXSIZE)
                        .OrderByDescending(f => ParseLogIndex(f.Name))
                        .ToList();

                    bool loaded = false;
                    foreach (FileInfo log in candidateFiles)
                    {
                        FileStream? fs = null;
                        try
                        {
                            fs = new FileStream(log.FullName, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
                            if (fs.Length == 0)
                            {
                                fs.Dispose();
                                continue;
                            }

                            if (TryDeserializeStream(fs, out List<LogViewModel>? deserialized) && deserialized != null)
                            {
                                CurrentLogStream = fs;
                                CurrentLogFullname = log.FullName;
                                contentEndOffset = FindClosingTagOffset(fs);
                                streamHasHeader = contentEndOffset >= 0;
                                if (!streamHasHeader)
                                {
                                    RewriteCurrentStreamHeaderAndEntriesLocked(deserialized);
                                }

                                lock (LogLock)
                                {
                                    Logs = deserialized.Count > MaxInMemoryLogs
                                        ? deserialized.Skip(deserialized.Count - MaxInMemoryLogs).ToList()
                                        : deserialized;
                                }

                                if (OnLogAdd != null)
                                {
                                    List<LogViewModel> snapshot = GetLogsSnapshot();
                                    foreach (LogViewModel entry in snapshot)
                                    {
                                        try { OnLogAdd(entry); } catch { }
                                    }
                                }

                                loaded = true;
                                break;
                            }

                            fs.Dispose();
                        }
                        catch
                        {
                            try { fs?.Dispose(); } catch { }
                        }
                    }

                    if (!loaded)
                    {
                        CreateNewLogEntryLocked();
                    }
                }
            }
            catch { }
        }

        private static int ParseLogIndex(string fileName)
        {
            const string prefix = "Log-";
            if (fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(fileName.AsSpan(prefix.Length), out int idx))
            {
                return idx;
            }
            return -1;
        }

        private static bool TryDeserializeStream(FileStream stream, out List<LogViewModel>? entries)
        {
            entries = null;
            try
            {
                stream.Position = 0;
                if (xsz.Deserialize(stream) is List<LogViewModel> list)
                {
                    entries = list;
                    return true;
                }
            }
            catch { }
            return false;
        }

        private static long FindClosingTagOffset(FileStream stream)
        {
            const string closingTag = "</LogEntries>";
            long len = stream.Length;
            int tailLen = (int)Math.Min(len, 512L);
            if (tailLen <= 0)
                return -1;

            byte[] tail = new byte[tailLen];
            stream.Position = len - tailLen;
            int read = stream.Read(tail, 0, tailLen);
            string tailText = Encoding.UTF8.GetString(tail, 0, read);
            int idx = tailText.LastIndexOf(closingTag, StringComparison.Ordinal);
            if (idx < 0)
                return -1;

            int bytesBeforeClosing = Encoding.UTF8.GetByteCount(tailText.AsSpan(0, idx));
            return (len - tailLen) + bytesBeforeClosing;
        }

        private static void CheckExistLogs_UpdateLogEntrycount(string logs)
        {
            int maxIndex = -1;
            int count = 0;
            DirectoryInfo logn = new DirectoryInfo(logs);
            if (logn.Exists)
            {
                foreach (FileInfo log in logn.GetFiles("Log-*"))
                {
                    count++;
                    int parsed = ParseLogIndex(log.Name);
                    if (parsed > maxIndex)
                        maxIndex = parsed;
                }
            }
            logentry_count = Math.Max(count, maxIndex + 1);
        }

        public static bool Log(MessageLevel lv, LogSection lc, string _log, bool silent = false)
        {
            if (string.IsNullOrEmpty(_log))
                return false;

            LogViewModel log = new LogViewModel
            {
                Log = _log,
                logLevel = lv,
                logsection = lc,
                AccureTime = DateTime.Now
            };

            lock (LogLock)
            {
                Logs.Add(log);
                if (Logs.Count > MaxInMemoryLogs)
                {
                    Logs.RemoveRange(0, Logs.Count - MaxInMemoryLogs);
                }
            }

            EnsureWriterStarted();
            Interlocked.Increment(ref enqueuedSeq);
            logChannel.Writer.TryWrite(log);

            Update? handlers = OnLogAdd;
            if (handlers != null)
            {
                try { handlers(log); } catch { }
            }

            if (!silent && lv == MessageLevel.Error)
            {
                _showMessage(log);
            }

            return true;
        }

        private static async void _showMessage(LogViewModel log)
        {
            try
            {
                await DialogManager.ShowMessageBox(log.Log ?? string.Empty, log.logLevel, ButtonOrder.OK, true);
            }
            catch { }
        }

        private static void EnsureWriterStarted()
        {
            if (Interlocked.CompareExchange(ref writerStarted, 1, 0) == 0)
            {
                _ = Task.Factory.StartNew(
                    ProcessLogQueueAsync,
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default);
            }
        }

        private static async Task ProcessLogQueueAsync()
        {
            var batch = new List<LogViewModel>(MaxBatchSize);

            while (await logChannel.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                batch.Clear();
                while (batch.Count < MaxBatchSize && logChannel.Reader.TryRead(out LogViewModel? item))
                {
                    batch.Add(item);
                }

                if (batch.Count > 0)
                {
                    WriteBatchToDisk(batch);
                    Interlocked.Add(ref flushedSeq, batch.Count);
                    try { flushSignal.Release(); } catch { }
                }
            }
        }

        private static void WriteBatchToDisk(List<LogViewModel> batch)
        {
            lock (StreamLock)
            {
                try
                {
                    if (CurrentLogStream == null || !CurrentLogStream.CanWrite)
                    {
                        if (string.IsNullOrWhiteSpace(logsDirectory) || !Directory.Exists(logsDirectory))
                            return;

                        if (!CreateNewLogEntryLocked())
                            return;
                    }

                    var sb = new StringBuilder(batch.Count * 140);
                    int index = 0;

                    while (index < batch.Count)
                    {
                        if (CurrentLogStream == null || !CurrentLogStream.CanWrite)
                            break;

                        if (!streamHasHeader)
                        {
                            InitializeEmptyStreamHeaderLocked(CurrentLogStream);
                        }

                        if (CurrentLogStream.Length >= MAXSIZE)
                        {
                            if (!RotateLogFileLocked())
                                break;
                        }

                        sb.Clear();
                        int batchEnd = index;
                        long projectedLength = contentEndOffset + XmlFooterBytes.Length;

                        while (batchEnd < batch.Count)
                        {
                            string xmlLine = FormatLogEntryXml(batch[batchEnd]);
                            int lineBytes = Encoding.UTF8.GetByteCount(xmlLine);
                            if (projectedLength + lineBytes > MAXSIZE)
                            {
                                if (batchEnd > index)
                                    break;

                                if (contentEndOffset > XmlHeaderBytes.Length)
                                {
                                    if (!RotateLogFileLocked())
                                        return;
                                    projectedLength = contentEndOffset + XmlFooterBytes.Length;
                                }
                            }

                            sb.Append(xmlLine);
                            projectedLength += lineBytes;
                            batchEnd++;

                            if (projectedLength >= MAXSIZE)
                                break;
                        }

                        byte[] chunkBytes = Encoding.UTF8.GetBytes(sb.ToString());
                        CurrentLogStream.Position = contentEndOffset;
                        CurrentLogStream.Write(chunkBytes, 0, chunkBytes.Length);
                        contentEndOffset += chunkBytes.Length;
                        CurrentLogStream.Write(XmlFooterBytes, 0, XmlFooterBytes.Length);
                        CurrentLogStream.SetLength(contentEndOffset + XmlFooterBytes.Length);
                        CurrentLogStream.Flush();

                        index = batchEnd;
                    }
                }
                catch (ObjectDisposedException)
                {
                    CurrentLogStream = null;
                    streamHasHeader = false;
                }
                catch
                {
                    // Never allow logging I/O failures to throttle or crash callers.
                }
            }
        }

        private static string FormatLogEntryXml(LogViewModel entry)
        {
            var sb = new StringBuilder(160);
            sb.Append("  ");
            using (var xw = XmlWriter.Create(sb, FragmentWriterSettings))
            {
                xw.WriteStartElement("Log");
                xw.WriteAttributeString("Loglv", entry.logLevel.ToString());
                xw.WriteAttributeString("Loglc", entry.logsection.ToString());
                xw.WriteAttributeString("Date", XmlConvert.ToString(entry.AccureTime, XmlDateTimeSerializationMode.RoundtripKind));
                xw.WriteString(entry.Log ?? string.Empty);
                xw.WriteEndElement();
            }
            sb.Append("\r\n");
            return sb.ToString();
        }

        private static void InitializeEmptyStreamHeaderLocked(FileStream stream)
        {
            stream.Position = 0;
            stream.Write(XmlHeaderBytes, 0, XmlHeaderBytes.Length);
            contentEndOffset = XmlHeaderBytes.Length;
            stream.Write(XmlFooterBytes, 0, XmlFooterBytes.Length);
            stream.SetLength(contentEndOffset + XmlFooterBytes.Length);
            stream.Flush();
            streamHasHeader = true;
        }

        private static void RewriteCurrentStreamHeaderAndEntriesLocked(List<LogViewModel> entries)
        {
            if (CurrentLogStream == null)
                return;

            CurrentLogStream.Position = 0;
            CurrentLogStream.Write(XmlHeaderBytes, 0, XmlHeaderBytes.Length);
            contentEndOffset = XmlHeaderBytes.Length;

            if (entries.Count > 0)
            {
                var sb = new StringBuilder(entries.Count * 128);
                foreach (LogViewModel entry in entries)
                    sb.Append(FormatLogEntryXml(entry));

                byte[] payload = Encoding.UTF8.GetBytes(sb.ToString());
                CurrentLogStream.Write(payload, 0, payload.Length);
                contentEndOffset += payload.Length;
            }

            CurrentLogStream.Write(XmlFooterBytes, 0, XmlFooterBytes.Length);
            CurrentLogStream.SetLength(contentEndOffset + XmlFooterBytes.Length);
            CurrentLogStream.Flush();
            streamHasHeader = true;
        }

        private static bool RotateLogFileLocked()
        {
            CloseCurrentStreamLocked();
            return CreateNewLogEntryLocked();
        }

        private static void CloseCurrentStreamLocked()
        {
            if (CurrentLogStream != null)
            {
                try { CurrentLogStream.Flush(); } catch { }
                try { CurrentLogStream.Dispose(); } catch { }
                CurrentLogStream = null;
            }
            streamHasHeader = false;
            contentEndOffset = 0;
        }

        public static bool CreateNewLogEntry()
        {
            lock (StreamLock)
            {
                return CreateNewLogEntryLocked();
            }
        }

        private static bool CreateNewLogEntryLocked()
        {
            try
            {
                CloseCurrentStreamLocked();

                string dir = !string.IsNullOrWhiteSpace(logsDirectory)
                    ? logsDirectory
                    : PathManager.GetPathDirectoryInfo("Logs");
                logsDirectory = dir;
                Directory.CreateDirectory(dir);

                CheckExistLogs_UpdateLogEntrycount(dir);
                string newLogPath = Path.Combine(dir, $"Log-{logentry_count++}");
                CurrentLogStream = new FileStream(newLogPath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
                CurrentLogFullname = newLogPath;
                InitializeEmptyStreamHeaderLocked(CurrentLogStream);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static async Task FlushAsync(TimeSpan? timeout = null)
        {
            long target = Interlocked.Read(ref enqueuedSeq);
            if (Interlocked.Read(ref flushedSeq) >= target)
                return;

            DateTime deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
            while (Interlocked.Read(ref flushedSeq) < target && DateTime.UtcNow < deadline)
            {
                TimeSpan remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                    break;

                await flushSignal.WaitAsync(TimeSpan.FromMilliseconds(Math.Min(50, remaining.TotalMilliseconds))).ConfigureAwait(false);
            }
        }

        public static async Task<bool> ClearAllLogsAsync()
        {
            await FlushAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);

            lock (LogLock)
            {
                Logs = new List<LogViewModel>();
            }

            lock (StreamLock)
            {
                CloseCurrentStreamLocked();

                string dir = !string.IsNullOrWhiteSpace(logsDirectory)
                    ? logsDirectory
                    : PathManager.GetPathDirectoryInfo("Logs");

                try
                {
                    if (!string.IsNullOrWhiteSpace(CurrentLogFullname) && File.Exists(CurrentLogFullname))
                        File.Delete(CurrentLogFullname);

                    if (Directory.Exists(dir))
                    {
                        foreach (string file in Directory.GetFiles(dir, "Log-*"))
                        {
                            try { File.Delete(file); } catch { }
                        }
                    }
                }
                catch
                {
                    return false;
                }

                return CreateNewLogEntryLocked();
            }
        }
    }
}
