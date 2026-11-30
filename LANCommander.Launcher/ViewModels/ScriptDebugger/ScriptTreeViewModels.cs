using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using LANCommander.Launcher.Services.ScriptDebugging;
using LANCommander.SDK.Enums;
using LANCommander.SDK.PowerShell.Debugging;

namespace LANCommander.Launcher.ViewModels.ScriptDebugger;

/// <summary>A game, addon, redistributable or tool in the script tree.</summary>
public sealed class ScriptOwnerViewModel
{
    public ScriptOwnerViewModel(ScriptOwnerNode node)
    {
        Node = node;

        foreach (var entry in node.Scripts)
            Scripts.Add(new ScriptItemViewModel(entry));
    }

    public ScriptOwnerNode Node { get; }

    public string Name => Node.Name;

    public string KindLabel => Node.Kind switch
    {
        ScriptOwnerKind.Redistributable => Localize(Strings.Debugger.Owner.Redistributable),
        ScriptOwnerKind.Tool => Localize(Strings.Debugger.Owner.Tool),
        _ when Node.IsAddon => Localize(Strings.Debugger.Owner.Addon),
        _ => Localize(Strings.Debugger.Owner.Game),
    };

    public ObservableCollection<ScriptItemViewModel> Scripts { get; } = new();
}

/// <summary>One script in the tree.</summary>
public sealed partial class ScriptItemViewModel : ObservableObject
{
    public ScriptItemViewModel(ScriptEntry entry) => _entry = entry;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Name))]
    [NotifyPropertyChangedFor(nameof(TypeLabel))]
    [NotifyPropertyChangedFor(nameof(SourceLabel))]
    [NotifyPropertyChangedFor(nameof(IsOnServer))]
    [NotifyPropertyChangedFor(nameof(RequiresAdmin))]
    private ScriptEntry _entry;

    [ObservableProperty]
    private bool _isDirty;

    [ObservableProperty]
    private bool _isRunning;

    public ScriptKey Key => Entry.Key;

    public string Name => Entry.Name;

    /// <summary>The script type in words, e.g. "Before Start", shown as a badge beside the name.</summary>
    public string TypeLabel => Entry.Type switch
    {
        ScriptType.Install => Localize(Strings.Debugger.ScriptType.Install),
        ScriptType.Uninstall => Localize(Strings.Debugger.ScriptType.Uninstall),
        ScriptType.NameChange => Localize(Strings.Debugger.ScriptType.NameChange),
        ScriptType.KeyChange => Localize(Strings.Debugger.ScriptType.KeyChange),
        ScriptType.SaveUpload => Localize(Strings.Debugger.ScriptType.SaveUpload),
        ScriptType.SaveDownload => Localize(Strings.Debugger.ScriptType.SaveDownload),
        ScriptType.DetectInstall => Localize(Strings.Debugger.ScriptType.DetectInstall),
        ScriptType.BeforeStart => Localize(Strings.Debugger.ScriptType.BeforeStart),
        ScriptType.AfterStop => Localize(Strings.Debugger.ScriptType.AfterStop),
        ScriptType.GameStarted => Localize(Strings.Debugger.ScriptType.GameStarted),
        ScriptType.GameStopped => Localize(Strings.Debugger.ScriptType.GameStopped),
        ScriptType.UserRegistration => Localize(Strings.Debugger.ScriptType.UserRegistration),
        ScriptType.UserLogin => Localize(Strings.Debugger.ScriptType.UserLogin),
        ScriptType.ApplicationStart => Localize(Strings.Debugger.ScriptType.ApplicationStart),
        ScriptType.Package => Localize(Strings.Debugger.ScriptType.Package),
        ScriptType.RunWrapper => Localize(Strings.Debugger.ScriptType.RunWrapper),
        _ => WordBoundary().Replace(Entry.Type.ToString(), " "),
    };

    public bool RequiresAdmin => Entry.RequiresAdmin;

    /// <summary>Only on the server: not installed and no draft. Shown as a cloud rather than a label.</summary>
    public bool IsOnServer => Entry.Source == ScriptSource.Server;

    public string SourceLabel => Entry.Source switch
    {
        ScriptSource.Installed => Localize(Strings.Debugger.SourceTag.Installed),
        ScriptSource.Draft => Localize(Strings.Debugger.SourceTag.Draft),
        _ => Localize(Strings.Debugger.SourceTag.Server),
    };

    [GeneratedRegex("(?<=[a-z])(?=[A-Z])")]
    private static partial Regex WordBoundary();
}
