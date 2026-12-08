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
        private CancellationTokenSource rateChangedCts = new CancellationTokenSource();

        public long BytesPerSecond => Volatile.Read(ref bytesPerSecond);

        public SharedRateLimiter(long bytesPerSecond)
        {
            UpdateRate(bytesPerSecond);
        }

        public void UpdateRate(long newBytesPerSecond)
        {
            long sanitized = Math.Max(0L, newBytesPerSecond);
            CancellationTokenSource? oldCts = null;
            lock (sync)
            {
                if (sanitized != bytesPerSecond)
                {
                    bytesPerSecond = sanitized;
                    nextAvailableTick = Stopwatch.GetTimestamp();
                    oldCts = rateChangedCts;
                    rateChangedCts = new CancellationTokenSource();
                }
            }

            if (oldCts != null)
            {
                try { oldCts.Cancel(); } catch (ObjectDisposedException) { }
                try { oldCts.Dispose(); } catch { }
            }
        }

        private (double DelayMs, CancellationToken RateToken) ReserveDelay(int bytes)
        {
            if (bytes <= 0)
                return (0, CancellationToken.None);

            long rate = Volatile.Read(ref bytesPerSecond);
            if (rate <= 0)
                return (0, CancellationToken.None);

            lock (sync)
            {
                rate = bytesPerSecond;
                if (rate <= 0)
                    return (0, CancellationToken.None);

                long now = Stopwatch.GetTimestamp();
                // Allow a small 100 ms burst floor so idle gaps do not build unbounded credit
                // while preventing timer jitter from starving workers.
                long burstFloor = now - (long)(Stopwatch.Frequency * 0.1);
                long scheduledBase = Math.Max(nextAvailableTick, burstFloor);
                long requiredTicks = Math.Max(1L, (long)Math.Round((double)bytes * Stopwatch.Frequency / rate));
                nextAvailableTick = scheduledBase + requiredTicks;
                long delayTicks = nextAvailableTick - now;
                if (delayTicks <= 0)
                    return (0, CancellationToken.None);

                double delayMs = delayTicks * 1000.0 / Stopwatch.Frequency;
                return delayMs < 1.0 ? (0, CancellationToken.None) : (delayMs, rateChangedCts.Token);
            }
        }

        public void Throttle(int bytes, CancellationToken cancellationToken)
        {
            ThrottleDual(this, null, bytes, cancellationToken);
        }

        public ValueTask ThrottleAsync(int bytes, CancellationToken cancellationToken)
        {
            return ThrottleDualAsync(this, null, bytes, cancellationToken);
        }

        public static void ThrottleDual(
            SharedRateLimiter? primary,
            SharedRateLimiter? secondary,
            int bytes,
            CancellationToken cancellationToken)
        {
            if (bytes <= 0)
                return;

            var (d1, t1) = primary != null ? primary.ReserveDelay(bytes) : (0d, CancellationToken.None);
            var (d2, t2) = secondary != null ? secondary.ReserveDelay(bytes) : (0d, CancellationToken.None);
            double delayMs = Math.Max(d1, d2);
            if (delayMs < 1.0)
                return;

            using var linked = CreateLinked(cancellationToken, t1, t2);
            if (linked.Token.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(delayMs)))
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        public static async ValueTask ThrottleDualAsync(
            SharedRateLimiter? primary,
            SharedRateLimiter? secondary,
            int bytes,
            CancellationToken cancellationToken)
        {
            if (bytes <= 0)
                return;

            var (d1, t1) = primary != null ? primary.ReserveDelay(bytes) : (0d, CancellationToken.None);
            var (d2, t2) = secondary != null ? secondary.ReserveDelay(bytes) : (0d, CancellationToken.None);
            double delayMs = Math.Max(d1, d2);
            if (delayMs < 1.0)
                return;

            using var linked = CreateLinked(cancellationToken, t1, t2);
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(delayMs), linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Woken early because a rate limiter's speed limit changed; return immediately.
            }
        }

        private static CancellationTokenSource CreateLinked(
            CancellationToken callerToken,
            CancellationToken t1,
            CancellationToken t2)
        {
            if (t1.CanBeCanceled && t2.CanBeCanceled)
                return CancellationTokenSource.CreateLinkedTokenSource(callerToken, t1, t2);
            if (t1.CanBeCanceled)
                return CancellationTokenSource.CreateLinkedTokenSource(callerToken, t1);
            if (t2.CanBeCanceled)
                return CancellationTokenSource.CreateLinkedTokenSource(callerToken, t2);
            return CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        }
    }
}
