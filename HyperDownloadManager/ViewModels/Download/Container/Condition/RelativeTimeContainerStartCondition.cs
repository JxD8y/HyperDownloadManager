using System;

namespace HyperDownloadManager.ViewModels.Download.Container.Condition
{
    public class RelativeTimeContainerStartCondition : ContainerStartCondition
    {
        public DateTime ReferenceTime { get; set; }
        public TimeSpan StartIn { get; set; }

        public RelativeTimeContainerStartCondition(DateTime referenceTime, TimeSpan startIn)
        {
            ReferenceTime = referenceTime;
            StartIn = startIn;
        }

        public override DateTime? GetTargetTriggerTime() => ReferenceTime + StartIn;

        public override bool Ready(ContainerViewModel viewModel)
        {
            return DateTime.Now >= (ReferenceTime + StartIn);
        }
    }
}
