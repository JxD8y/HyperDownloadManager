using System;

namespace HyperDownloadManager.ViewModels.Download.Container.Condition
{
    public class AbsoluteTimeContainerStartCondition : ContainerStartCondition
    {
        public DateTime StartAt { get; set; }

        public AbsoluteTimeContainerStartCondition(DateTime startAt)
        {
            StartAt = startAt;
        }

        public override DateTime? GetTargetTriggerTime() => StartAt;

        public override bool Ready(ContainerViewModel viewModel)
        {
            return DateTime.Now >= StartAt;
        }
    }
}
