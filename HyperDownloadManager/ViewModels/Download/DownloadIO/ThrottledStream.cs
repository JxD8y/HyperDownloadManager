using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reactive.Concurrency;
using System.Text;
using System.Threading.Tasks;

namespace HyperDownloadManager.ViewModels.Download.DownloadIO
{
    public class ThrottledStream : Stream
    {
        private readonly Stream parent;
        public readonly long maxBytesPerSecond;
        public readonly long maxFileSize;
        private readonly SharedRateLimiter? sharedLimiter;
        private SharedRateLimiter? secondaryLimiter;
        private readonly IScheduler scheduler;
        private readonly IStopwatch stopwatch;
        public bool Disposed { get; set; }
        private long processed;
        private bool throttle = true;
        private bool checkFileSize = true;
        private CancellationTokenSource cancellationTokenSource = new CancellationTokenSource();
        public string FilePath { get; set; }
        private EventHandler<StreamEventArgs>? _onMaxFile = null;
        public event EventHandler<StreamEventArgs> OnMaxFile
        {
            add
            {
                _onMaxFile = null;
                _onMaxFile = value;
            }
            remove
            {
                _onMaxFile -= value;
            }
        }
        private EventHandler<StreamEventArgs>? _onStreamTermination = null;
        public event EventHandler<StreamEventArgs> OnStreamTermination
        {
            add
            {
                _onStreamTermination = null;
                _onStreamTermination += value;
            }
            remove
            {
                _onStreamTermination -= value;
            }
        }
        public ThrottledStream(Stream parent, long maxBytesPerSecond, long maxFile, string filePath, IScheduler scheduler)
        {
            this.FilePath = filePath;
            this.maxBytesPerSecond = maxBytesPerSecond;
            if (maxBytesPerSecond == 0)
            {
                this.throttle = false;
            }
            this.maxFileSize = maxFile;
            if (this.maxFileSize <= 0)
            {
                this.checkFileSize = false;
            }

            this.parent = parent;
            this.scheduler = scheduler;
            stopwatch = scheduler.StartStopwatch();
            processed = 0;
        }

        public ThrottledStream(Stream parent, long maxBytesPerSecond, long maxFile, string filePath)
            : this(parent, maxBytesPerSecond, maxFile, filePath, Scheduler.Default)
        {
        }

        public ThrottledStream(Stream parent, SharedRateLimiter? sharedLimiter, long maxFile, string filePath)
            : this(parent, sharedLimiter?.BytesPerSecond ?? 0, maxFile, filePath, Scheduler.Default)
        {
            this.sharedLimiter = sharedLimiter;
            this.throttle = sharedLimiter != null;
        }
        public void SetSecondaryRateLimiter(SharedRateLimiter? limiter)
        {
            Volatile.Write(ref secondaryLimiter, limiter);
        }

        protected void Throttle(int bytes)
        {
            if (Disposed || cancellationTokenSource.IsCancellationRequested)
                return;

            if (sharedLimiter != null)
            {
                sharedLimiter.Throttle(bytes, cancellationTokenSource.Token);
                Volatile.Read(ref secondaryLimiter)?.Throttle(bytes, cancellationTokenSource.Token);
                return;
            }

            if (throttle)
            {
                processed += bytes;
                var targetTime = TimeSpan.FromSeconds((double)processed / maxBytesPerSecond);
                var actualTime = stopwatch.Elapsed;
                var sleep = targetTime - actualTime;
                if (sleep > TimeSpan.Zero)
                {
                    using (var waitHandle = new AutoResetEvent(initialState: false))
                    {
                        scheduler.Sleep(sleep, cancellationTokenSource.Token).GetAwaiter().OnCompleted(() => waitHandle.Set());
                        waitHandle.WaitOne();
                    }
                }
            }
            Volatile.Read(ref secondaryLimiter)?.Throttle(bytes, cancellationTokenSource.Token);
        }

        protected async ValueTask ThrottleAsync(int bytes, CancellationToken cancellationToken)
        {
            if (Disposed)
                return;

            var sec = Volatile.Read(ref secondaryLimiter);
            if (sharedLimiter != null)
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, cancellationTokenSource.Token);
                await sharedLimiter.ThrottleAsync(bytes, linked.Token).ConfigureAwait(false);
                if (sec != null)
                    await sec.ThrottleAsync(bytes, linked.Token).ConfigureAwait(false);
                return;
            }

            if (throttle)
            {
                processed += bytes;
                var targetTime = TimeSpan.FromSeconds((double)processed / maxBytesPerSecond);
                var actualTime = stopwatch.Elapsed;
                var sleep = targetTime - actualTime;
                if (sleep > TimeSpan.Zero)
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, cancellationTokenSource.Token);
                    await Task.Delay(sleep, linked.Token).ConfigureAwait(false);
                }
            }

            if (sec != null)
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, cancellationTokenSource.Token);
                await sec.ThrottleAsync(bytes, linked.Token).ConfigureAwait(false);
            }
        }
        public void Terminate()
        {
            this.cancellationTokenSource.Cancel();
            parent.Flush();
            this.cancellationTokenSource = new CancellationTokenSource();
            _onStreamTermination?.Invoke(this, new StreamEventArgs(0, 0));
        }
        public bool Validate()
        {
            //validate function should check on the Throttlers and the cancel token and the users
            if (this.parent != null)
                return true;
            else
                return false;
        }
        public override bool CanRead
        {
            get { return parent.CanRead; }
        }

        public override bool CanSeek
        {
            get { return parent.CanSeek; }
        }

        public override bool CanWrite
        {
            get { return parent.CanWrite; }
        }

        public override void Flush()
        {
            parent.Flush();
        }

        public override long Length
        {
            get { return parent.Length; }
        }

        public override long Position
        {
            get
            {
                return parent.Position;
            }
            set
            {
                parent.Position = value;
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = parent.Read(buffer, offset, count);
            return read;
        }
        public override void Close()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected override void Dispose(bool disposing)
        {
            if (!Disposed)
            {
                Disposed = true;
                try { cancellationTokenSource.Cancel(); } catch { }
                if (disposing)
                {
                    try
                    {
                        parent?.Flush();
                        parent?.Close();
                    }
                    catch { }
                }
            }
            base.Dispose(disposing);
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            return parent.Seek(offset, origin);
        }

        public override void SetLength(long value)
        {
            parent.SetLength(value);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Throttle(count);
            if (Length <= maxFileSize || !checkFileSize)
            {
                parent.Write(buffer, offset, count);
            }
            else
            {
                if (_onMaxFile != null)
                {
                    _onMaxFile(this, new StreamEventArgs(0, parent.Length));
                }
            }
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await WriteAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await ThrottleAsync(buffer.Length, cancellationToken).ConfigureAwait(false);
            if (Length <= maxFileSize || !checkFileSize)
            {
                await parent.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                _onMaxFile?.Invoke(this, new StreamEventArgs(0, parent.Length));
            }
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            return parent.FlushAsync(cancellationToken);
        }
    }
}
