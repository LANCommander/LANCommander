namespace LANCommander.Launcher.Settings
{
    /// <summary>
    /// How Windows games run on Linux: through Proton, started by umu-launcher, in a WINE prefix. Games
    /// can override the Proton build and prefix in their own Proton settings.
    /// </summary>
    public class ProtonSettings
    {
        /// <summary>Whether Windows games can be played on Linux at all. Each game can opt out on its own.</summary>
        public bool Enabled { get; set; } = true;

        /// <summary>The umu-run to use. Empty finds one: the launcher's own download, then one on the PATH.</summary>
        public string UmuRunPath { get; set; } = "";

        /// <summary>
        /// The Proton build games use unless they choose their own: the name of a build the launcher
        /// found, a Proton directory, or a name umu resolves itself such as "GE-Proton". Empty lets umu
        /// use its default, the latest UMU-Proton.
        /// </summary>
        public string DefaultProtonVersion { get; set; } = "";

        /// <summary>The prefix games share unless they have their own. Empty uses one in the launcher's data directory.</summary>
        public string DefaultPrefixPath { get; set; } = "";

        /// <summary>Extra environment variables for every game run through Proton, e.g. PROTON_ENABLE_WAYLAND=1.</summary>
        public Dictionary<string, string> EnvironmentVariables { get; set; } = new();
    }
}
