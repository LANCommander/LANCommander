using Avalonia.Controls;

namespace LANCommander.Launcher.Plugins.Extensions;

/// <summary>
/// Adds an additional section to the launcher's settings page. Implementations are resolved
/// from DI and listed, ordered by <see cref="Order"/>, after the built-in sections in the settings rail.
/// The content is built the first time its section is opened.
/// </summary>
public interface ISettingsPageExtension
{
    /// <summary>The section's name in the settings rail and its heading.</summary>
    string Title { get; }

    /// <summary>Relative position among extension sections; lower values appear first.</summary>
    int Order { get; }

    /// <summary>Builds the control rendered inside the section.</summary>
    Control BuildContent();
}
