using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace HyperDownloadManager.ViewModels.Download.Container
{
    public enum ContainerScheduleOrder
    {
        QueueOrder = 0,
        SmallestFirst = 1,
        LargestFirst = 2,
        MostCompletedFirst = 3,
        FastestServerFirst = 4,
        NameAscending = 5
    }

    /// <summary>
    /// Fast, event-driven per-container download scheduler.
    /// Governs which downloads start in what order when a container runs,
    /// maintains concurrency up to MaxConcurrentDownloads without reducing
    /// per-download connections, and dispatches the next queued item immediately
    /// when a slot becomes free.
    /// </summary>
    public sealed class ContainerDownloadScheduler
    {
        private readonly ContainerViewModel container;
        private readonly object sync = new object();
        private readonly HashSet<int> activeSlotIds = new HashSet<int>();
        private readonly HashSet<int> settledInCurrentRun = new HashSet<int>();
        private bool isRunning;
        private long runGeneration;

        public ContainerDownloadScheduler(ContainerViewModel container)
        {
            this.container = container ?? throw new ArgumentNullException(nameof(container));
        }

        public bool IsRunning
        {
            get
            {
                lock (sync)
                {
                    return isRunning;
                }
            }
        }

        public int ActiveSlotCount
        {
            get
            {
                lock (sync)
                {
                    return activeSlotIds.Count;
                }
            }
        }

        public int GetQueuedCount()
        {
            List<DownloadViewModel> snapshot = container.Nodes.ToList();
            lock (sync)
            {
                if (!isRunning)
                    return 0;

                int count = 0;
                foreach (DownloadViewModel d in snapshot)
                {
                    if (!d.IsCompleted &&
                        d.CurrentState != DownloadState.Completed &&
                        !IsBusyForScheduler(d) &&
                        !activeSlotIds.Contains(d.Id) &&
                        !settledInCurrentRun.Contains(d.Id))
                    {
                        count++;
                    }
                }
                return count;
            }
        }

        public static bool IsBusyForScheduler(DownloadViewModel d)
        {
            if (d.IsWorking)
                return true;

            if (d.Supervisor?.IsAutoRetryPending ?? false)
                return true;

            return d.CurrentState == DownloadState.Downloading ||
                   d.CurrentState == DownloadState.Verifying ||
                   d.CurrentState == DownloadState.Repartitioning ||
                   d.CurrentState == DownloadState.MergingSections;
        }

        public void StartAll(bool resetAttempted = true)
        {
            lock (sync)
            {
                isRunning = true;
                runGeneration++;
                if (resetAttempted)
                    settledInCurrentRun.Clear();
            }

            container.NotifySchedulerChanged();
            Pump();
        }

        public void Stop()
        {
            lock (sync)
            {
                isRunning = false;
                runGeneration++;
                activeSlotIds.Clear();
                settledInCurrentRun.Clear();
            }

            container.NotifySchedulerChanged();
        }

        public void OnSettingsChanged()
        {
            if (IsRunning)
            {
                Pump();
            }
        }

        public void OnDownloadAdded(DownloadViewModel dvm)
        {
            if (dvm == null || !IsRunning)
                return;

            lock (sync)
            {
                if (!isRunning)
                    return;
                settledInCurrentRun.Remove(dvm.Id);
            }

            Pump();
        }

        public void OnDownloadStateChanged(DownloadViewModel dvm, DownloadState? oldState, DownloadState? newState)
        {
            if (dvm == null)
                return;

            bool shouldPump = false;
            lock (sync)
            {
                if (!isRunning)
                    return;

                if (IsBusyForScheduler(dvm))
                {
                    activeSlotIds.Add(dvm.Id);
                    return;
                }

                bool removed = activeSlotIds.Remove(dvm.Id);
                if (newState == DownloadState.Completed ||
                    newState == DownloadState.Error ||
                    newState == DownloadState.Paused)
                {
                    settledInCurrentRun.Add(dvm.Id);
                    shouldPump = true;
                }
                else if (removed)
                {
                    shouldPump = true;
                }
            }

            if (shouldPump)
            {
                Pump();
            }
        }

        public void Pump()
        {
            List<DownloadViewModel>? toStart = null;
            long capturedGen;

            lock (sync)
            {
                if (!isRunning)
                    return;

                capturedGen = runGeneration;
                List<DownloadViewModel> snapshot = container.Nodes.ToList();
                var byId = new Dictionary<int, DownloadViewModel>(snapshot.Count);
                foreach (DownloadViewModel d in snapshot)
                    byId[d.Id] = d;

                // Prune slots that are no longer in the container or no longer busy.
                activeSlotIds.RemoveWhere(id => !byId.TryGetValue(id, out DownloadViewModel? d) || !IsBusyForScheduler(d));

                // Account for any downloads already running/transitioning (e.g. started manually).
                foreach (DownloadViewModel d in snapshot)
                {
                    if (IsBusyForScheduler(d))
                        activeSlotIds.Add(d.Id);
                }

                int maxConcurrent = container.IsMain ? 0 : container.MaxConcurrentDownloads;
                int availableSlots = maxConcurrent <= 0
                    ? int.MaxValue
                    : Math.Max(0, maxConcurrent - activeSlotIds.Count);

                var pending = new List<(DownloadViewModel Item, int Index)>();
                for (int i = 0; i < snapshot.Count; i++)
                {
                    DownloadViewModel d = snapshot[i];
                    if (d.IsCompleted || d.CurrentState == DownloadState.Completed)
                        continue;
                    if (IsBusyForScheduler(d) || activeSlotIds.Contains(d.Id) || settledInCurrentRun.Contains(d.Id))
                        continue;
                    pending.Add((d, i));
                }

                if (pending.Count > 0 && availableSlots > 0)
                {
                    IEnumerable<DownloadViewModel> ordered = OrderCandidates(pending, container.ScheduleOrder);
                    toStart = new List<DownloadViewModel>();
                    foreach (DownloadViewModel candidate in ordered)
                    {
                        if (toStart.Count >= availableSlots)
                            break;
                        activeSlotIds.Add(candidate.Id);
                        toStart.Add(candidate);
                    }
                }

                if ((toStart == null || toStart.Count == 0) && activeSlotIds.Count == 0 && pending.Count == 0)
                {
                    isRunning = false;
                }
            }

            container.NotifySchedulerChanged();

            if (toStart == null || toStart.Count == 0)
                return;

            foreach (DownloadViewModel item in toStart)
            {
                LaunchDownloadSlot(item, capturedGen);
            }
        }

        private static IEnumerable<DownloadViewModel> OrderCandidates(
            List<(DownloadViewModel Item, int Index)> pending,
            ContainerScheduleOrder order)
        {
            return order switch
            {
                ContainerScheduleOrder.SmallestFirst => pending
                    .OrderBy(x => x.Item.FileSize.OriginData > 0 ? x.Item.FileSize.OriginData : long.MaxValue)
                    .ThenBy(x => x.Index)
                    .Select(x => x.Item),
                ContainerScheduleOrder.LargestFirst => pending
                    .OrderByDescending(x => x.Item.FileSize.OriginData)
                    .ThenBy(x => x.Index)
                    .Select(x => x.Item),
                ContainerScheduleOrder.MostCompletedFirst => pending
                    .OrderByDescending(x => x.Item.CurrentPercent)
                    .ThenBy(x => x.Index)
                    .Select(x => x.Item),
                ContainerScheduleOrder.FastestServerFirst => pending
                    .OrderBy(x => x.Item.Ping > 0 ? x.Item.Ping : long.MaxValue)
                    .ThenBy(x => x.Index)
                    .Select(x => x.Item),
                ContainerScheduleOrder.NameAscending => pending
                    .OrderBy(x => x.Item.DownloadName ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(x => x.Index)
                    .Select(x => x.Item),
                _ => pending
                    .OrderBy(x => x.Index)
                    .Select(x => x.Item)
            };
        }

        private void LaunchDownloadSlot(DownloadViewModel dvm, long expectedGen)
        {
            _ = Task.Run(async () =>
            {
                bool stillCurrent;
                lock (sync)
                {
                    stillCurrent = isRunning && runGeneration == expectedGen;
                    if (!stillCurrent)
                        return;
                }

                try
                {
                    if (dvm.Supervisor != null)
                    {
                        await dvm.Supervisor.StartAsync(ignoreCondition: true).ConfigureAwait(false);
                    }
                }
                catch
                {
                    // Supervisor handles error logging/state.
                }
                finally
                {
                    bool releaseSlot = false;
                    lock (sync)
                    {
                        if (isRunning && runGeneration == expectedGen && !IsBusyForScheduler(dvm))
                        {
                            activeSlotIds.Remove(dvm.Id);
                            settledInCurrentRun.Add(dvm.Id);
                            releaseSlot = true;
                        }
                    }

                    if (releaseSlot)
                    {
                        Pump();
                    }
                }
            });
        }
    }
}
