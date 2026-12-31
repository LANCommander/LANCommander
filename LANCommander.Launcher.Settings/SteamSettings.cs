namespace LANCommander.Launcher.Settings
{
    public class SteamSettings
    {
        /// <summary>Whether games are added to Steam when installed and removed from it when uninstalled.</summary>
        public bool AutoSync { get; set; } = false;

        /// <summary>Games to add to Steam once it is closed.</summary>
        public Guid[] PendingAdd { get; set; } = [];

        /// <summary>Games to remove from Steam once it is closed.</summary>
        public Guid[] PendingRemove { get; set; } = [];
    }
}
