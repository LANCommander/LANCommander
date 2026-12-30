namespace LANCommander.Launcher.Settings
{
    public class Settings : SDK.Models.Settings
    {
        public int LaunchCount { get; set; } = 0;

        public DatabaseSettings Database { get; set; } = new();
        public FilterSettings Filter { get; set; } = new();
        public NotificationSettings Notifications { get; set; } = new();
        public OverlaySettings Overlay { get; set; } = new();
        public PluginSettings Plugins { get; set; } = new();
        public WindowSettings Window { get; set; } = new();
        public BigScreenSettings BigScreen { get; set; } = new();
        public ProtonSettings Proton { get; set; } = new();
    }
}
