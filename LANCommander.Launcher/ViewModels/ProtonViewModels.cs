using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Localization;
using LANCommander.Launcher.Services.Compatibility;
using LANCommander.Launcher.Settings;
using LANCommander.SDK.Compatibility;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.ViewModels;

/// <summary>A Proton build to choose: <see cref="Value"/> is what settings store, null for the default.</summary>
public sealed record ProtonVersionOption(string? Value, string Label);

/// <summary>A Proton build found on this host.</summary>
public sealed partial class ProtonBuildItem(ProtonBuild build, Func<ProtonBuildItem, Task> delete) : ObservableObject
{
    public ProtonBuild Build { get; } = build;

    public string Name => Build.Name;

    public string Path => Build.Path;

    public string SourceText => Build.Source switch
    {
        ProtonBuildSource.Launcher => Localize(Strings.Proton.Builds.Source.Launcher),
        ProtonBuildSource.Steam => Localize(Strings.Proton.Builds.Source.Steam),
        _ => Localize(Strings.Proton.Builds.Source.System),
    };

    /// <summary>Only builds the launcher downloaded are its to delete.</summary>
    public bool CanDelete => Build.Source == ProtonBuildSource.Launcher;

    [RelayCommand]
    private Task DeleteAsync() => delete(this);
}

/// <summary>Reads and writes environment variables as the NAME=value lines the settings show.</summary>
internal static class EnvironmentVariableText
{
    public static string Format(IReadOnlyDictionary<string, string>? variables) =>
        variables == null ? "" : String.Join(Environment.NewLine, variables.Select(v => $"{v.Key}={v.Value}"));

    public static Dictionary<string, string> Parse(string? text)
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var line in (text ?? "").Split('\n'))
        {
            var trimmed = line.Trim();

            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                continue;

            var separator = trimmed.IndexOf('=');

            if (separator <= 0)
                continue;

            variables[trimmed.Substring(0, separator).Trim()] = trimmed.Substring(separator + 1).Trim();
        }

        return variables;
    }
}

/// <summary>
/// Things to do to a WINE prefix: configure it, add to it with winetricks, stop what runs in it, or
/// delete it. Used for the shared prefix in Settings and for a game's prefix in Manage.
/// </summary>
public sealed partial class WinePrefixToolsViewModel : ObservableObject
{
    private readonly ProtonRuntimeService _runtime;
    private readonly ILogger _logger;
    private readonly Func<WineEnvironment?> _createEnvironment;

    public WinePrefixToolsViewModel(ProtonRuntimeService runtime, ILogger logger, Func<WineEnvironment?> createEnvironment)
    {
        _runtime = runtime;
        _logger = logger;
        _createEnvironment = createEnvironment;

        Refresh();
    }

    [ObservableProperty]
    private string _prefixPath = "";

    [ObservableProperty]
    private string _prefixText = "";

    [ObservableProperty]
    private string _winetricksVerbs = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenWinecfgCommand), nameof(RunWinetricksCommand), nameof(KillCommand), nameof(DeleteCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private string? _status;

    /// <summary>Takes up the prefix the settings now choose.</summary>
    public void Refresh()
    {
        var environment = _createEnvironment();

        PrefixPath = environment?.PrefixPath ?? "";
        PrefixText = Localize(Strings.Proton.Tools.Prefix, String.IsNullOrEmpty(PrefixPath) ? "—" : PrefixPath);
    }

    private bool CanRun => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task OpenWinecfgAsync() => RunAsync("winecfg", []);

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task RunWinetricksAsync()
    {
        var verbs = (WinetricksVerbs ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);

        // Without verbs winetricks opens its own window to choose them in
        return RunAsync("winetricks", verbs.Length == 0 ? [] : ["-q", .. verbs]);
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private void Kill()
    {
        Refresh();

        var killed = _runtime.KillPrefix(PrefixPath);

        Status = Localize(Strings.Proton.Tools.Killed, killed);
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task DeleteAsync()
    {
        Refresh();

        if (_runtime.IsPrefixInUse(PrefixPath))
        {
            Status = Localize(Strings.Proton.Tools.InUse);
            return;
        }

        IsBusy = true;

        try
        {
            await Task.Run(() => _runtime.DeletePrefix(PrefixPath));

            Status = Localize(Strings.Proton.Tools.Deleted);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not delete WINE prefix {Prefix}", PrefixPath);

            Status = Localize(Strings.Proton.Tools.Failed, Localize(Strings.Proton.Tools.Delete), ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void OpenFolder()
    {
        Refresh();

        try
        {
            Directory.CreateDirectory(PrefixPath);

            Process.Start(new ProcessStartInfo("xdg-open") { ArgumentList = { PrefixPath }, UseShellExecute = false });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not open WINE prefix {Prefix}", PrefixPath);
        }
    }

    private async Task RunAsync(string program, IEnumerable<string> arguments)
    {
        Refresh();

        var environment = _createEnvironment();

        if (environment == null)
        {
            Status = Localize(Strings.Proton.Tools.NoUmu);
            return;
        }

        IsBusy = true;
        Status = Localize(Strings.Proton.Tools.Running, program);

        try
        {
            var exitCode = await _runtime.RunInPrefixAsync(environment, program, arguments);

            Status = exitCode == 0
                ? Localize(Strings.Proton.Tools.Finished, program)
                : Localize(Strings.Proton.Tools.Failed, program, exitCode);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not run {Program} in WINE prefix {Prefix}", program, environment.PrefixPath);

            Status = Localize(Strings.Proton.Tools.Failed, program, ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }
}

/// <summary>The launcher's Proton settings: umu-launcher, Proton builds, and the prefix games share.</summary>
public sealed partial class ProtonSettingsViewModel : ObservableObject
{
    private readonly ProtonRuntimeService _runtime;
    private readonly ILogger _logger;

    public ProtonSettingsViewModel(ProtonRuntimeService runtime, ILogger logger)
    {
        _runtime = runtime;
        _logger = logger;

        DefaultPrefixWatermark = System.IO.Path.Combine(ProtonRuntimeService.PrefixesDirectory, "Default");

        Tools = new WinePrefixToolsViewModel(runtime, logger, () =>
            runtime.CreatePrefixEnvironment(EffectivePrefixPath, SelectedVersion?.Value));
    }

    public WinePrefixToolsViewModel Tools { get; }

    [ObservableProperty]
    private bool _enabled = true;

    [ObservableProperty]
    private string _umuRunPath = "";

    [ObservableProperty]
    private string _umuStatus = "";

    [ObservableProperty]
    private bool _isUmuFound;

    public ObservableCollection<ProtonBuildItem> Builds { get; } = new();

    public bool HasBuilds => Builds.Count > 0;

    public ObservableCollection<ProtonVersionOption> VersionOptions { get; } = new();

    [ObservableProperty]
    private ProtonVersionOption? _selectedVersion;

    [ObservableProperty]
    private string _defaultPrefixPath = "";

    public string DefaultPrefixWatermark { get; }

    private string EffectivePrefixPath => String.IsNullOrWhiteSpace(DefaultPrefixPath) ? DefaultPrefixWatermark : DefaultPrefixPath;

    [ObservableProperty]
    private string _environmentVariables = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DownloadUmuCommand), nameof(DownloadGeProtonCommand))]
    private bool _isDownloading;

    [ObservableProperty]
    private string? _downloadStatus;

    public void Load(ProtonSettings settings)
    {
        Enabled = settings.Enabled;
        UmuRunPath = settings.UmuRunPath ?? "";
        DefaultPrefixPath = settings.DefaultPrefixPath ?? "";
        EnvironmentVariables = EnvironmentVariableText.Format(settings.EnvironmentVariables);

        RefreshBuilds(settings.DefaultProtonVersion);
        _ = RefreshUmuAsync();
        Tools.Refresh();
    }

    public void Apply(ProtonSettings settings)
    {
        settings.Enabled = Enabled;
        settings.UmuRunPath = UmuRunPath?.Trim() ?? "";
        settings.DefaultProtonVersion = SelectedVersion?.Value ?? "";
        settings.DefaultPrefixPath = DefaultPrefixPath?.Trim() ?? "";
        settings.EnvironmentVariables = EnvironmentVariableText.Parse(EnvironmentVariables);
    }

    /// <summary>Refreshes what the shared prefix tools act on once the settings are saved.</summary>
    public void OnSaved()
    {
        Tools.Refresh();
        _ = RefreshUmuAsync();
    }

    private void RefreshBuilds(string? selected)
    {
        Builds.Clear();

        foreach (var build in _runtime.GetProtonBuilds())
            Builds.Add(new ProtonBuildItem(build, DeleteBuildAsync));

        OnPropertyChanged(nameof(HasBuilds));

        VersionOptions.Clear();
        FillVersionOptions(VersionOptions, Builds.Select(b => b.Name), Localize(Strings.Proton.Version.Automatic));

        SelectedVersion = SelectOption(VersionOptions, selected);
    }

    /// <summary>The builds to choose from: the default first, then GE-Proton as umu fetches it, then those found.</summary>
    internal static void FillVersionOptions(ICollection<ProtonVersionOption> options, IEnumerable<string> builds, string defaultLabel)
    {
        options.Add(new ProtonVersionOption(null, defaultLabel));
        options.Add(new ProtonVersionOption("GE-Proton", Localize(Strings.Proton.Version.LatestGe)));

        foreach (var build in builds)
            options.Add(new ProtonVersionOption(build, build));
    }

    /// <summary>The option for a stored value, adding one for a value that names nothing found, e.g. a path.</summary>
    internal static ProtonVersionOption SelectOption(ObservableCollection<ProtonVersionOption> options, string? value)
    {
        if (String.IsNullOrWhiteSpace(value))
            return options[0];

        var option = options.FirstOrDefault(o => o.Value == value);

        if (option == null)
        {
            option = new ProtonVersionOption(value, value);
            options.Add(option);
        }

        return option;
    }

    private async Task RefreshUmuAsync()
    {
        var path = String.IsNullOrWhiteSpace(UmuRunPath) ? _runtime.FindUmuRun() : (File.Exists(UmuRunPath) ? UmuRunPath : null);

        IsUmuFound = path != null;

        if (path == null)
        {
            UmuStatus = Localize(Strings.Proton.Umu.NotFound);
            return;
        }

        UmuStatus = Localize(Strings.Proton.Umu.Found, path);

        var version = await _runtime.GetUmuVersionAsync(path);

        if (!String.IsNullOrWhiteSpace(version))
            await Dispatcher.UIThread.InvokeAsync(() => UmuStatus = Localize(Strings.Proton.Umu.FoundVersion, path, version));
    }

    private bool CanDownload => !IsDownloading;

    [RelayCommand(CanExecute = nameof(CanDownload))]
    private Task DownloadUmuAsync() => DownloadAsync(async progress =>
    {
        await _runtime.DownloadUmuAsync(progress);
        await RefreshUmuAsync();
    });

    [RelayCommand(CanExecute = nameof(CanDownload))]
    private Task DownloadGeProtonAsync() => DownloadAsync(async progress =>
    {
        var build = await _runtime.DownloadGeProtonAsync(progress);

        RefreshBuilds(SelectedVersion?.Value ?? build.Name);
    });

    private async Task DownloadAsync(Func<IProgress<double>, Task> download)
    {
        IsDownloading = true;
        DownloadStatus = Localize(Strings.Proton.Downloading, 0d);

        var progress = new Progress<double>(fraction => DownloadStatus = Localize(Strings.Proton.Downloading, fraction));

        try
        {
            await download(progress);

            DownloadStatus = null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not download a Proton component");

            DownloadStatus = Localize(Strings.Proton.DownloadFailed, ex.Message);
        }
        finally
        {
            IsDownloading = false;
        }
    }

    private async Task DeleteBuildAsync(ProtonBuildItem item)
    {
        try
        {
            await Task.Run(() => _runtime.DeleteProtonBuild(item.Build));

            RefreshBuilds(SelectedVersion?.Value == item.Name ? null : SelectedVersion?.Value);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not delete Proton build {Build}", item.Name);

            DownloadStatus = Localize(Strings.Proton.DownloadFailed, ex.Message);
        }
    }
}

/// <summary>A game's own Proton settings, shown in its Manage dialog on Linux.</summary>
public sealed partial class GameProtonSettingsViewModel : ObservableObject
{
    private readonly ProtonRuntimeService _runtime;
    private readonly Guid _gameId;
    private readonly string? _installDirectory;

    public GameProtonSettingsViewModel(ProtonRuntimeService runtime, ILogger logger, Guid gameId, string? installDirectory, GameProtonOptions options, ProtonSettings launcherSettings)
    {
        _runtime = runtime;
        _gameId = gameId;
        _installDirectory = installDirectory;

        IsLauncherEnabled = launcherSettings.Enabled;

        PrefixModes =
        [
            new PrefixModeOption(WinePrefixMode.Shared, Localize(Strings.Proton.Game.Prefix.Shared)),
            new PrefixModeOption(WinePrefixMode.Game, Localize(Strings.Proton.Game.Prefix.Game)),
            new PrefixModeOption(WinePrefixMode.Custom, Localize(Strings.Proton.Game.Prefix.Custom)),
        ];

        var defaultVersion = String.IsNullOrWhiteSpace(launcherSettings.DefaultProtonVersion)
            ? Localize(Strings.Proton.Version.Automatic)
            : launcherSettings.DefaultProtonVersion;

        ProtonSettingsViewModel.FillVersionOptions(
            VersionOptions,
            runtime.GetProtonBuilds().Select(b => b.Name),
            Localize(Strings.Proton.Version.LauncherDefault, defaultVersion));

        _enabled = options.Enabled;
        _selectedPrefixMode = PrefixModes.First(m => m.Mode == options.PrefixMode);
        _customPrefixPath = options.CustomPrefixPath ?? "";
        _selectedVersion = ProtonSettingsViewModel.SelectOption(VersionOptions, options.ProtonVersion);
        _environmentVariables = EnvironmentVariableText.Format(options.EnvironmentVariables);

        Tools = new WinePrefixToolsViewModel(runtime, logger, () =>
            runtime.CreatePrefixEnvironment(runtime.GetPrefixPath(_gameId, _installDirectory, Collect()), SelectedVersion?.Value));
    }

    public sealed record PrefixModeOption(WinePrefixMode Mode, string Label);

    /// <summary>Whether Proton is on in Settings; the game's own switch does nothing while it is off.</summary>
    public bool IsLauncherEnabled { get; }

    public WinePrefixToolsViewModel Tools { get; }

    [ObservableProperty]
    private bool _enabled;

    public IReadOnlyList<PrefixModeOption> PrefixModes { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustomPrefix), nameof(IsSharedPrefix), nameof(IsGamePrefix))]
    private PrefixModeOption _selectedPrefixMode;

    public bool IsCustomPrefix => SelectedPrefixMode.Mode == WinePrefixMode.Custom;

    public bool IsSharedPrefix => SelectedPrefixMode.Mode == WinePrefixMode.Shared;

    public bool IsGamePrefix => SelectedPrefixMode.Mode == WinePrefixMode.Game;

    [ObservableProperty]
    private string _customPrefixPath;

    public ObservableCollection<ProtonVersionOption> VersionOptions { get; } = new();

    [ObservableProperty]
    private ProtonVersionOption? _selectedVersion;

    [ObservableProperty]
    private string _environmentVariables;

    partial void OnSelectedPrefixModeChanged(PrefixModeOption value) => Tools.Refresh();

    partial void OnCustomPrefixPathChanged(string value) => Tools.Refresh();

    public GameProtonOptions Collect() => new()
    {
        Enabled = Enabled,
        PrefixMode = SelectedPrefixMode.Mode,
        CustomPrefixPath = String.IsNullOrWhiteSpace(CustomPrefixPath) ? null : CustomPrefixPath.Trim(),
        ProtonVersion = SelectedVersion?.Value,
        EnvironmentVariables = EnvironmentVariableText.Parse(EnvironmentVariables),
    };
}
