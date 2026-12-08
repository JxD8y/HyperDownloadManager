using System;
using System.Threading;
using System.Threading.Tasks;

namespace HyperDownloadManager.ViewModels.Download.Container.Condition
{
    public abstract class ContainerStartCondition
    {
        public virtual bool Ready(ContainerViewModel viewModel)
        {
            return true;
        }

        public virtual DateTime? GetTargetTriggerTime() => null;

        public void Wait(ContainerViewModel viewModel, CancellationToken cancelToken)
        {
            while (!Ready(viewModel))
            {
                cancelToken.ThrowIfCancellationRequested();
                Task.Delay(500, cancelToken).GetAwaiter().GetResult();
            }
        }

        public async Task WaitAsync(ContainerViewModel viewModel, CancellationToken cancelToken)
        {
            while (!Ready(viewModel))
            {
                cancelToken.ThrowIfCancellationRequested();
                await Task.Delay(500, cancelToken).ConfigureAwait(false);
            }
        }
    }
}
