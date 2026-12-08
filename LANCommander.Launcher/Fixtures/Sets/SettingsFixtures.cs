#if DEBUG
using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;
using LANCommander.Launcher.ViewModels;

namespace LANCommander.Launcher.Fixtures.Sets;

/// <summary>The settings page.</summary>
public static class SettingsFixtures
{
    public static IReadOnlyList<ViewFixture> All { get; } =
    [
        Settings("Settings", "Settings as loaded, on the Games section", _ => { }),

        Settings("Settings.Interface", "The Interface section", settings => Select(settings, SettingsSectionItem.InterfaceKey)),

        Settings("Settings.Notifications", "The Notifications section", settings => Select(settings, SettingsSectionItem.NotificationsKey)),

        Settings("Settings.Compatibility", "The Compatibility section, on Windows only", settings => Select(settings, SettingsSectionItem.CompatibilityKey)),

        Settings("Settings.Compatibility.Everything", "The Compatibility section with an option changed and the rest of the Interposer's options open", settings =>
            {
                Select(settings, SettingsSectionItem.CompatibilityKey);

                if (settings.Interposer is { } interposer)
                {
                    if (interposer.Featured.OfType<InterposerChoiceRowViewModel>().FirstOrDefault() is { } choice)
                        choice.SelectedItem = choice.Items[1];

                    // A list set, so its editor shows
                    if (interposer.Advanced.SelectMany(g => g.Rows).OfType<InterposerListRowViewModel>().FirstOrDefault() is { } list)
                        list.IsSet = true;

                    interposer.IsAdvancedExpanded = true;
                }
            },
            // Down to where the opened options start
            prepare: window => ScrollTo(window, window.GetVisualDescendants().OfType<ToggleButton>().First(t => t.Classes.Contains("SettingDisclosure")))),

        Settings("Settings.Compatibility.Sections", "The Compatibility section's identity, relay and logging cards",
            settings => Select(settings, SettingsSectionItem.CompatibilityKey),
            prepare: window => ScrollTo(window, window.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "IDENTITY"))),

        Settings("Settings.Plugins", "The Plugins section", settings => Select(settings, SettingsSectionItem.PluginsKey)),

        Settings("Settings.Updates", "The Updates section with an update available, which also marks it in the rail", settings =>
            {
                Select(settings, SettingsSectionItem.UpdatesKey);

                settings.IsUpdateSupported = true;
                settings.IsUpdateAvailable = true;
                settings.AvailableVersion = "2.4.0";
                settings.ServerVersion = "2.4.0";
                settings.UpdateState = SettingsUpdateState.Available;
            }),

        Settings("Settings.Updates.UpToDate", "The Updates section when the launcher is the newest the server has", settings =>
            {
                Select(settings, SettingsSectionItem.UpdatesKey);

                settings.IsUpdateSupported = true;
                settings.UpdateState = SettingsUpdateState.UpToDate;
            }),

        Settings("Settings.Updates.Unsupported", "The Updates section in a build that cannot update itself", settings =>
            {
                Select(settings, SettingsSectionItem.UpdatesKey);

                settings.IsUpdateSupported = false;
                settings.UpdateState = SettingsUpdateState.Unsupported;
            }),

        Settings("Settings.Advanced", "The Advanced section", settings => Select(settings, SettingsSectionItem.AdvancedKey)),

        Settings("Settings.Saved", "Settings just after saving", settings =>
            settings.StatusMessage = "Settings saved!"),

        Settings("Settings.Saving", "Settings while saving", settings =>
        {
            settings.IsSaving = true;
            settings.StatusMessage = "Saving...";
        }),
    ];

    /// <summary>Opens a section; the Compatibility one exists only on Windows, so elsewhere this stays on Games.</summary>
    /// <summary>Scrolls the section so <paramref name="target"/> is at the top.</summary>
    private static void ScrollTo(Window window, Visual target)
    {
        var scroller = window.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Name == "SectionScroller");
        var top = target.TranslatePoint(new Point(0, 0), (Visual)scroller.Content!)!.Value.Y;

        scroller.Offset = new Vector(0, top);
        window.UpdateLayout();
    }

    private static void Select(SettingsViewModel settings, string key) =>
        settings.SelectedSection = settings.Sections.FirstOrDefault(s => s.Key == key) ?? settings.SelectedSection;

    private static ViewFixture Settings(string name, string description, Action<SettingsViewModel> configure, Action<Window>? prepare = null) =>
        new(name, description, context =>
        {
            var settings = context.Shell.SettingsViewModel;

            settings.Load();

            // The page remembers its section between visits; each fixture starts from the first
            settings.SelectedSection = settings.Sections[0];

            // The default is under the user's own data folder.
            settings.MediaStoragePath = @"D:\LANCommander\Media";

            // The real version changes with every build
            settings.CurrentVersion = "2.3.0";
            settings.ServerVersion = "2.3.0";

            // Each fixture says which update state it shows; the real check runs against no server here
            settings.UpdateState = SettingsUpdateState.UpToDate;

            configure(settings);

            return context.ShellWindow(settings);
        })
        {
            Prepare = prepare == null ? null : (_, window) => prepare(window),
        };
}
#endif
