using System;
using LANCommander.SDK.Enums;

namespace LANCommander.SDK.Models
{
    public class InstallTaskProgress
    {
        public Guid QueueItemId { get; set; }
        public Guid TaskId { get; set; }
        public InstallTaskType TaskType { get; set; }
        public string TaskTitle { get; set; }
        public InstallTaskStatus TaskStatus { get; set; }
        public float Progress { get; set; }
        public long BytesTransferred { get; set; }
        public long TotalBytes { get; set; }
        public long TransferSpeed { get; set; }
        public TimeSpan TimeRemaining { get; set; }
        public bool Indeterminate { get; set; }
        public string ErrorMessage { get; set; }

        /// <summary>
        /// What the task is doing right now, e.g. "Downloading assets · 3 of 10" from a script's
        /// <c>Write-Progress</c>. Null when the task has nothing beyond its title to report.
        /// </summary>
        public string StatusText { get; set; }

        /// <summary>A finer-grained detail under <see cref="StatusText"/>, e.g. the file being fetched.</summary>
        public string CurrentOperation { get; set; }

        public InstallTaskProgress Clone() => (InstallTaskProgress)MemberwiseClone();
    }
}
