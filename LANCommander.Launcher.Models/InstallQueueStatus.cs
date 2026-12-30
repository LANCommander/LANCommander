using LANCommander.SDK.Enums;

namespace LANCommander.Launcher.Models
{
    /// <summary>
    /// The one reading of a queue item's status that every check shares: whether it is still waiting, under way, or
    /// done with. Checks that each listed their own statuses disagreed (a game being moved counted as neither queued
    /// nor active, so it could be queued again).
    /// </summary>
    public static class InstallQueueStatus
    {
        /// <summary>Done with, one way or another: nothing more will happen to the item.</summary>
        public static bool IsFinished(this InstallStatus status) =>
            status is InstallStatus.Complete or InstallStatus.Failed or InstallStatus.Canceled;

        /// <summary>Picked up by the queue and not finished: starting, moving, downloading, verifying and so on.</summary>
        public static bool IsUnderway(this InstallStatus status) =>
            status != InstallStatus.Queued && !status.IsFinished();
    }
}
