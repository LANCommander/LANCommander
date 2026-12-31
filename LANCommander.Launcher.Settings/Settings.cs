namespace LANCommander.Launcher.Settings
{
    public class Settings : SDK.Models.Settings
    {
        public int LaunchCount { get; set; } = 0;

        /// <summary>Ask which save to keep when the local and server saves differ.</summary>
        public bool AskOnSaveConflict { get; set; } = false;

        public DatabaseSettings Database { get; set; } = new();
        public FilterSettings Filter { get; set; } = new();
        public NotificationSettings Notifications { get; set; } = new();
        public PluginSettings Plugins { get; set; } = new();
        public WindowSettings Window { get; set; } = new();
    }
}
