using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace HyperDownloadManager.ViewModels.Download.DownloadIO
{
    /// <summary>
    /// Thread-safe virtual-clock rate limiter shared across all active section streams of a download.
    /// Ensures the aggregate throughput respects the configured cap while allowing remaining sections
    /// to reclaim 100% of the bandwidth as other sections complete.
    /// </summary>
    public sealed class SharedRateLimiter
    {
        private readonly object sync = new object();
        private long bytesPerSecond;
        private long nextAvailableTick;

        public long BytesPerSecond => Volatile.Read(ref bytesPerSecond);

        public SharedRateLimiter(long bytesPerSecond)
        {
            UpdateRate(bytesPerSecond);
        }

        public void UpdateRate(long newBytesPerSecond)
        {
            long sanitized = Math.Max(0L, newBytesPerSecond);
            lock (sync)
            {
                if (sanitized != bytesPerSecond)
                {
                    bytesPerSecond = sanitized;
                    nextAvailableTick = Stopwatch.GetTimestamp();
                }
            }
        }

        private long ReserveDelayTicks(int bytes)
        {
            if (bytes <= 0)
                return 0;

            long rate = Volatile.Read(ref bytesPerSecond);
            if (rate <= 0)
                return 0;

            lock (sync)
            {
                rate = bytesPerSecond;
                if (rate <= 0)
                    return 0;

                long now = Stopwatch.GetTimestamp();
                // Allow a small 100 ms burst floor so idle gaps do not build unbounded credit
                // while preventing timer jitter from starving workers.
                long burstFloor = now - (long)(Stopwatch.Frequency * 0.1);
                long scheduledBase = Math.Max(nextAvailableTick, burstFloor);
                long requiredTicks = Math.Max(1L, (long)Math.Round((double)bytes * Stopwatch.Frequency / rate));
                nextAvailableTick = scheduledBase + requiredTicks;
                long delayTicks = nextAvailableTick - now;
                return delayTicks > 0 ? delayTicks : 0;
            }
        }

        public void Throttle(int bytes, CancellationToken cancellationToken)
        {
            long delayTicks = ReserveDelayTicks(bytes);
            if (delayTicks <= 0)
                return;

            double delayMs = delayTicks * 1000.0 / Stopwatch.Frequency;
            if (delayMs < 1.0)
                return;

            if (cancellationToken.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(delayMs)))
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        public async ValueTask ThrottleAsync(int bytes, CancellationToken cancellationToken)
        {
            long delayTicks = ReserveDelayTicks(bytes);
            if (delayTicks <= 0)
                return;

            double delayMs = delayTicks * 1000.0 / Stopwatch.Frequency;
            if (delayMs < 1.0)
                return;

            await Task.Delay(TimeSpan.FromMilliseconds(delayMs), cancellationToken).ConfigureAwait(false);
        }
    }
}
