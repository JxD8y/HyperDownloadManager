using System;
using LiteDB;

namespace HyperDownloadManager.ViewModels.Download.Container.Condition
{
    public class ContainerStartConditionInfo
    {
        // Note: StartAt holds relative delay TimeSpan and StartIn holds absolute DateTime
        // (kept for backward compatibility with existing persisted LiteDB documents).
        public TimeSpan StartAt { get; set; }
        public DateTime StartIn { get; set; }
        public ContainerStartMode StartMode { get; set; }

        [BsonIgnore]
        public ContainerStartCondition? StartCondition { get; set; }

        [BsonIgnore]
        public TimeSpan RelativeDelay
        {
            get => StartAt;
            set => StartAt = value;
        }

        [BsonIgnore]
        public DateTime AbsoluteTargetTime
        {
            get => StartIn;
            set => StartIn = value;
        }

        [BsonCtor]
        public ContainerStartConditionInfo() { }

        public ContainerStartConditionInfo(ContainerStartMode startMode)
        {
            StartMode = startMode;
        }
    }
}
