using Avalonia.Controls;
using Avalonia.Layout;
using LANCommander.Launcher.Plugins.Extensions;
using LANCommander.SamplePlugin.Resources;
using Microsoft.Extensions.Localization;

namespace LANCommander.SamplePlugin;

/// <summary>
/// Adds a settings section built entirely in code (no XAML / avares assets), which is the
/// recommended authoring path for plugin views since it avoids Avalonia asset resolution across the
/// plugin's AssemblyLoadContext.
/// </summary>
/// <remarks>
/// Its text comes from Resources/Strings.resx and the translations beside it (Strings.de.resx), through
/// the <see cref="IStringLocalizer{T}"/> every host registers for plugins. Lookups follow the language
/// the user picked in the launcher's settings and fall back to the English in Strings.resx.
/// </remarks>
public sealed class SampleSettingsExtension(IStringLocalizer<Strings> localizer) : ISettingsPageExtension
{
    public string Title => localizer.GetString(Strings.Settings.Title);

    public int Order => 0;

    public Control BuildContent()
    {
        var panel = new StackPanel { Spacing = 8 };

        panel.Children.Add(new TextBlock
        {
            Text = localizer.GetString(Strings.Settings.Description),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Opacity = 0.7,
        });

        panel.Children.Add(new CheckBox
        {
            Content = localizer.GetString(Strings.Settings.EnableSampleFeature).Value,
            HorizontalAlignment = HorizontalAlignment.Left,
        });

        return panel;
    }
}
