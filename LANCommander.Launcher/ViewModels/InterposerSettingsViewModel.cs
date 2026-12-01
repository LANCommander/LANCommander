using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using LANCommander.Launcher.Services.Interposer;
using LANCommander.Launcher.Services.Platform;
using LANCommander.SDK.Models;

namespace LANCommander.Launcher.ViewModels;

/// <summary>A value the player has not set, and where it comes from.</summary>
/// <param name="Value">The value in its stored form, or null for none.</param>
/// <param name="Source">Where it was set -- "the server", "your launcher settings" -- or null when it is the built-in default.</param>
public sealed record InheritedOptionValue(string? Value, string? Source);

/// <summary>
/// Edits one layer of Interposer option values -- a game's, in its Manage dialog, or the launcher's
/// for every game, in Settings -- over whatever that layer inherits. Every option starts at Default,
/// showing what it inherits; only options the player changes are stored. The options most players
/// want come first; the rest of the schema follows, grouped as it is written, under Advanced.
/// </summary>
public partial class InterposerSettingsViewModel : ViewModelBase
{
    /// <summary>
    /// Options given names a player recognises in place of the schema's. The label and description
    /// are resource keys, looked up when the editor is built.
    /// </summary>
    private static readonly (string Key, string LabelKey, string DescriptionKey)[] NamedOptions =
    [
        ("NetworkRelay.Enabled", Strings.Interposer.Options.NetworkRelay.Label, Strings.Interposer.Options.NetworkRelay.Description),
        ("RichPresence.Discord.Enabled", Strings.Interposer.Options.DiscordPresence.Label, Strings.Interposer.Options.DiscordPresence.Description),
        ("OsVersion.Version", Strings.Interposer.Options.ReportedWindowsVersion.Label, Strings.Interposer.Options.ReportedWindowsVersion.Description),
        ("DirectInput.FixLegacyDeviceEnumeration", Strings.Interposer.Options.FixDirectInputHangs.Label, Strings.Interposer.Options.FixDirectInputHangs.Description),
    ];

    /// <summary>The options shown first, in this order.</summary>
    private static readonly string[] FeaturedOptions =
    [
        "RichPresence.Discord.Enabled",
        "DirectInput.FixLegacyDeviceEnumeration",
    ];

    /// <summary>
    /// Options gathered into sections of their own, after Devices. The title and description are
    /// resource keys. An entry ending in a dot takes a whole group; any other, one option.
    /// </summary>
    private static readonly (string TitleKey, string DescriptionKey, string[] Keys)[] SectionOptions =
    [
        (Strings.Interposer.Sections.Identity.Kicker, Strings.Interposer.Sections.Identity.Description, ["Player.ComputerName", "OsVersion."]),
        (Strings.Interposer.Sections.NetworkRelay.Kicker, Strings.Interposer.Sections.NetworkRelay.Description, ["NetworkRelay."]),
        (Strings.Interposer.Sections.Logging.Kicker, Strings.Interposer.Sections.Logging.Description, ["Logging."]),
    ];

    private static bool Matches(string pattern, string key) =>
        pattern.EndsWith('.') ? key.StartsWith(pattern, StringComparison.Ordinal) : key == pattern;

    /// <summary>
    /// Never offered here: the redistributable's install settings, what the server authors for a game
    /// (redirects, the virtual registry), and what the launcher supplies itself each launch (the
    /// player's alias, the relay session). An entry ending in a dot hides a whole group; any other, one option.
    /// </summary>
    private static readonly string[] Hidden =
    [
        "Loader.", "FileRedirects", "DnsRedirects", "Registry.", "Player.Username",
        "NetworkRelay.Server", "NetworkRelay.Port", "NetworkRelay.Network", "NetworkRelay.Ticket", "NetworkRelay.Address",

        // A dedicated server's own reporting; a player's matches go through the launcher. Only
        // MatchStatistics.Enabled, which turns reporting off, is the player's to set.
        "MatchStatistics.ServerUrl", "MatchStatistics.Token", "MatchStatistics.GameId", "MatchStatistics.ServerId",
        "MatchStatistics.ReporterKind", "MatchStatistics.ReporterName", "MatchStatistics.FlushInterval",

        // Edited as choices of this machine's devices, under Devices
        "NetworkAdapters.", "AudioDevices.", "DirectInput.DeviceFilter.",
    ];

    [ObservableProperty]
    private string? _notice;

    public bool HasNotice => !string.IsNullOrWhiteSpace(Notice);

    partial void OnNoticeChanged(string? value) => OnPropertyChanged(nameof(HasNotice));

    public ObservableCollection<InterposerOptionRowViewModel> Featured { get; } = new();

    /// <summary>Which network adapters, controllers and audio devices the game sees.</summary>
    public ObservableCollection<InterposerDeviceFilterViewModel> Devices { get; } = new();

    /// <summary>Options that belong together, each shown under a heading of its own: identity, the relay, logging.</summary>
    public ObservableCollection<InterposerOptionSectionViewModel> Sections { get; } = new();

    public ObservableCollection<InterposerOptionGroupViewModel> Advanced { get; } = new();

    /// <summary>Every option row, wherever it is shown; the device filters are not rows.</summary>
    public IEnumerable<InterposerOptionRowViewModel> AllRows =>
        Featured.Concat(Sections.SelectMany(s => s.Rows)).Concat(Advanced.SelectMany(g => g.Rows));

    /// <summary>How many options the Advanced groups hold between them.</summary>
    public int AdvancedOptionCount => Advanced.Sum(g => g.Rows.Count);

    /// <summary>The count, in words, for the row that opens the Advanced options.</summary>
    public string AdvancedOptionCountText => AdvancedOptionCount == 1
        ? Localize(Strings.Settings.Compatibility.Everything.Count.One, 1)
        : Localize(Strings.Settings.Compatibility.Everything.Count.Other, AdvancedOptionCount);

    /// <summary>Whether the Advanced options are open, where the editor folds them away.</summary>
    [ObservableProperty]
    private bool _isAdvancedExpanded;

    /// <summary>Lists this machine's devices for the filters to offer. Until then they keep what is stored.</summary>
    public Task LoadDevicesAsync(IDeviceCatalog catalog) =>
        Task.WhenAll(Devices.Select(filter => filter.LoadDevicesAsync(catalog)));

    /// <summary>
    /// Builds the editor for the layer <paramref name="values"/>, over <paramref name="inherit"/>.
    /// </summary>
    /// <param name="values">The layer being edited.</param>
    /// <param name="inherit">What an option the layer does not set comes to.</param>
    /// <param name="exclude">Options not to offer at all.</param>
    public static InterposerSettingsViewModel Build(
        IReadOnlyDictionary<string, string> values,
        Func<string, InheritedOptionValue> inherit,
        params string[] exclude)
    {
        var vm = new InterposerSettingsViewModel();
        var definitions = InterposerOptions.Definitions;

        bool Offered(string key) =>
            !exclude.Contains(key) && !Hidden.Any(hidden => Matches(hidden, key));

        bool InSection(string key) =>
            SectionOptions.Any(section => section.Keys.Any(pattern => Matches(pattern, key)));

        InterposerOptionRowViewModel Row(string key, OptionDefinition definition)
        {
            var named = NamedOptions.FirstOrDefault(n => n.Key == key);

            return named.Key != null
                ? InterposerOptionRowViewModel.Create(key, Localize(named.LabelKey), Localize(named.DescriptionKey), definition, values, inherit(key))
                : InterposerOptionRowViewModel.Create(key, Label(definition, key), definition.Description, definition, values, inherit(key));
        }

        foreach (var key in FeaturedOptions)
        {
            if (Offered(key) && definitions.TryGetValue(key, out var definition))
                vm.Featured.Add(Row(key, definition));
        }

        vm.Devices.Add(new InterposerNetworkAdapterFilterViewModel(values, inherit));
        vm.Devices.Add(new InterposerControllerFilterViewModel(values, inherit));
        vm.Devices.Add(new InterposerAudioFilterViewModel(values, inherit));

        // Each section's options in the order its entries name them, then as the schema has them
        foreach (var (titleKey, descriptionKey, patterns) in SectionOptions)
        {
            var rows = patterns
                .SelectMany(pattern => definitions.Where(d => Matches(pattern, d.Key)))
                .Where(d => !string.IsNullOrWhiteSpace(d.Value.Type) && Offered(d.Key))
                .Select(d => Row(d.Key, d.Value))
                .ToList();

            if (rows.Count > 0)
                vm.Sections.Add(new InterposerOptionSectionViewModel(Localize(titleKey), Localize(descriptionKey), rows));
        }

        // One Advanced group per top-level schema group. Options of a group nested inside it are
        // labelled with that group's name: "Device Filter: Enabled".
        foreach (var (groupKey, group) in InterposerOptions.Schema.Options)
        {
            var rows = new List<InterposerOptionRowViewModel>();

            if (!string.IsNullOrWhiteSpace(group.Type))
                AddRows(rows, group, groupKey, prefix: null);
            else
                foreach (var (childKey, child) in group.Options ?? [])
                    AddRows(rows, child, $"{groupKey}.{childKey}", prefix: null);

            if (rows.Count > 0)
                vm.Advanced.Add(new InterposerOptionGroupViewModel(Label(group, groupKey), rows));
        }

        return vm;

        void AddRows(List<InterposerOptionRowViewModel> rows, OptionDefinition definition, string key, string? prefix)
        {
            if (!string.IsNullOrWhiteSpace(definition.Type))
            {
                if (Offered(key) && !FeaturedOptions.Contains(key) && !InSection(key))
                {
                    var label = prefix == null ? Label(definition, key) : $"{prefix}: {Label(definition, key)}";
                    rows.Add(InterposerOptionRowViewModel.Create(key, label, definition.Description, definition, values, inherit(key)));
                }

                return;
            }

            var childPrefix = prefix == null ? Label(definition, key) : $"{prefix}: {Label(definition, key)}";

            foreach (var (childKey, child) in definition.Options ?? [])
                AddRows(rows, child, $"{key}.{childKey}", childPrefix);
        }
    }

    private static string Label(OptionDefinition definition, string key) =>
        !string.IsNullOrWhiteSpace(definition.DisplayName) ? definition.DisplayName : key[(key.LastIndexOf('.') + 1)..];

    /// <summary>
    /// The values the player set, by dotted key. Options left at Default are left out. A null value takes
    /// the key out of the game's config, for a setting armed by the key's presence alone -- an audio
    /// direction the player chose not to filter, where the server filters it.
    /// </summary>
    public Dictionary<string, string?> CollectValues()
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);

        foreach (var row in AllRows)
        {
            if (row.GetValue() is { } value)
                values[row.Key] = value;
        }

        foreach (var filter in Devices)
            filter.CollectInto(values);

        return values;
    }
}

/// <summary>Options shown together under a heading and a line saying what they are for.</summary>
public sealed class InterposerOptionSectionViewModel(string title, string description, IEnumerable<InterposerOptionRowViewModel> rows)
{
    public string Title { get; } = title;

    public string Description { get; } = description;

    public ObservableCollection<InterposerOptionRowViewModel> Rows { get; } = new(rows);
}

public sealed class InterposerOptionGroupViewModel(string displayName, IEnumerable<InterposerOptionRowViewModel> rows)
{
    public string DisplayName { get; } = displayName;

    public ObservableCollection<InterposerOptionRowViewModel> Rows { get; } = new(rows);
}

/// <summary>One Interposer option, at Default or set to a value of the player's.</summary>
public abstract partial class InterposerOptionRowViewModel : ViewModelBase
{
    public string Key { get; init; } = string.Empty;

    public string DisplayName { get; init; } = string.Empty;

    public string? Description { get; init; }

    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);

    /// <summary>Where the inherited value comes from, for a caption under the option; null when it is built in.</summary>
    public string? InheritedSource { get; init; }

    public string? InheritedSourceText => InheritedSource == null ? null : Localize(Strings.Interposer.Defaults.SetBy, InheritedSource);

    public bool HasInheritedSource => InheritedSource != null;

    /// <summary>Whether the player has set the option, rather than leaving it at Default.</summary>
    public bool IsChanged => GetValue() != null;

    /// <summary>Call when the value changes, so the changed marking follows it.</summary>
    protected void OnValueEdited() => OnPropertyChanged(nameof(IsChanged));

    /// <summary>The player's value in stored form, or null when the option is at Default.</summary>
    public abstract string? GetValue();

    internal static InterposerOptionRowViewModel Create(
        string key, string label, string? description, OptionDefinition definition,
        IReadOnlyDictionary<string, string> values, InheritedOptionValue inherited)
    {
        values.TryGetValue(key, out var value);

        switch ((definition.Type ?? "string").ToLowerInvariant())
        {
            case "bool":
                return new InterposerChoiceRowViewModel(
                    [new("true", Localize(Strings.Interposer.Values.On)), new("false", Localize(Strings.Interposer.Values.Off))], value, inherited, isBoolean: true)
                {
                    Key = key, DisplayName = label, Description = description, InheritedSource = inherited.Source,
                };

            case "choice":
            case "enum":
                return new InterposerChoiceRowViewModel(
                    (definition.Choices ?? []).Select(c => new InterposerChoiceItem(c.Value, c.Label)).ToList(), value, inherited, isBoolean: false)
                {
                    Key = key, DisplayName = label, Description = description, InheritedSource = inherited.Source,
                };

            case "int":
                return new InterposerNumberRowViewModel(value, inherited)
                {
                    Key = key, DisplayName = label, Description = description, InheritedSource = inherited.Source,
                };

            case "list":
                return new InterposerListRowViewModel(definition, key, value, inherited)
                {
                    Key = key, DisplayName = label, Description = description, InheritedSource = inherited.Source,
                };

            default:
                return new InterposerTextRowViewModel(value, inherited)
                {
                    Key = key, DisplayName = label, Description = description, InheritedSource = inherited.Source,
                };
        }
    }
}

/// <param name="Value">The stored value; null for the Default entry.</param>
public sealed record InterposerChoiceItem(string? Value, string Label)
{
    /// <summary>Whether this is the Default entry, drawn like an empty field's placeholder.</summary>
    public bool IsDefault => Value == null;
}

/// <summary>A switch or a choice: Default first, showing what it comes to, then each value.</summary>
public partial class InterposerChoiceRowViewModel : InterposerOptionRowViewModel
{
    public ObservableCollection<InterposerChoiceItem> Items { get; }

    [ObservableProperty]
    private InterposerChoiceItem _selectedItem;

    internal InterposerChoiceRowViewModel(IReadOnlyList<InterposerChoiceItem> choices, string? value, InheritedOptionValue inherited, bool isBoolean)
    {
        string Describe(string? stored)
        {
            if (isBoolean)
                return bool.TryParse(stored, out var on) && on ? Localize(Strings.Interposer.Values.On) : Localize(Strings.Interposer.Values.Off);

            return choices.FirstOrDefault(c => c.Value == stored)?.Label ?? (string.IsNullOrEmpty(stored) ? Localize(Strings.Interposer.Values.None) : stored);
        }

        var defaultItem = new InterposerChoiceItem(null, Localize(Strings.Interposer.Defaults.WithValue, Describe(inherited.Value)));

        Items = new ObservableCollection<InterposerChoiceItem>([defaultItem, .. choices]);

        // A stored boolean may be spelled any way bool.Parse accepts
        var stored = isBoolean && bool.TryParse(value, out var parsed) ? (parsed ? "true" : "false") : value;

        _selectedItem = Items.Skip(1).FirstOrDefault(i => i.Value == stored) ?? defaultItem;
    }

    partial void OnSelectedItemChanged(InterposerChoiceItem value) => OnValueEdited();

    public override string? GetValue() => SelectedItem?.Value;
}

/// <summary>Text: empty is Default, and the Default shows as the box's placeholder.</summary>
public partial class InterposerTextRowViewModel : InterposerOptionRowViewModel
{
    [ObservableProperty]
    private string _text;

    public string Watermark { get; }

    internal InterposerTextRowViewModel(string? value, InheritedOptionValue inherited)
    {
        _text = value ?? string.Empty;
        Watermark = string.IsNullOrEmpty(inherited.Value) ? Localize(Strings.Interposer.Defaults.Default) : Localize(Strings.Interposer.Defaults.Value, inherited.Value);
    }

    partial void OnTextChanged(string value) => OnValueEdited();

    public override string? GetValue() => string.IsNullOrEmpty(Text) ? null : Text;
}

/// <summary>A number: cleared is Default, and the Default shows as the box's placeholder.</summary>
public partial class InterposerNumberRowViewModel : InterposerOptionRowViewModel
{
    [ObservableProperty]
    private decimal? _value;

    public string Watermark { get; }

    internal InterposerNumberRowViewModel(string? value, InheritedOptionValue inherited)
    {
        if (decimal.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
            _value = number;

        Watermark = string.IsNullOrEmpty(inherited.Value) ? Localize(Strings.Interposer.Defaults.Default) : Localize(Strings.Interposer.Defaults.Value, inherited.Value);
    }

    partial void OnValueChanged(decimal? value) => OnValueEdited();

    public override string? GetValue() =>
        Value.HasValue ? ((long)Value.Value).ToString(CultureInfo.InvariantCulture) : null;
}

/// <summary>
/// A list: at Default until the player chooses to set it, then edited from the list it inherits.
/// An empty list is a value of its own -- for the device filters, "hide them all".
/// </summary>
public partial class InterposerListRowViewModel : InterposerOptionRowViewModel
{
    [ObservableProperty]
    private bool _isSet;

    public GameOptionListViewModel List { get; }

    public string InheritedSummary { get; }

    internal InterposerListRowViewModel(OptionDefinition definition, string key, string? value, InheritedOptionValue inherited)
    {
        _isSet = value != null;

        // Starts from the player's list, or else the one it inherits, so setting it begins from what applies now
        List = new GameOptionListViewModel(definition, key, string.Empty, value ?? inherited.Value);

        InheritedSummary = CountItems(inherited.Value) switch
        {
            null => Localize(Strings.Interposer.Defaults.NotSet),
            1 => Localize(Strings.Interposer.Defaults.Items.One, 1),
            var count => Localize(Strings.Interposer.Defaults.Items.Other, count),
        };
    }

    /// <summary>How many items a stored list holds, or null when there is no list at all.</summary>
    private static int? CountItems(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);

            return document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array ? document.RootElement.GetArrayLength() : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    partial void OnIsSetChanged(bool value) => OnValueEdited();

    public override string? GetValue() => IsSet ? List.GetValue() : null;
}
