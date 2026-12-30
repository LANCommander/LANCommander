using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using LANCommander.Launcher.Services.ScriptDebugging;
using LANCommander.Launcher.ViewModels.ScriptDebugger;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Helpers;
using LANCommander.SDK.PowerShell.Debugging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>
/// An installed game's debugger also lists the scripts of addons, redistributables and tools that aren't
/// installed, from the server, and drafts of those wait to be written in when they are. The notice about
/// drafts saved before the game was installed counts only the installed scripts' drafts, so its Discard must
/// leave the others alone.
/// </summary>
public sealed class ScriptDebuggerPendingDraftsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lc-pending-drafts-{Guid.NewGuid():N}");
    private readonly string? _previousDrafts = ScriptDrafts.RootDirectory;
    private readonly Guid _gameId = Guid.NewGuid();
    private readonly Guid _redistributableId = Guid.NewGuid();
    private readonly ServiceProvider _services;

    public ScriptDebuggerPendingDraftsTests()
    {
        ScriptDrafts.RootDirectory = Path.Combine(_root, "Drafts");

        _services = new ServiceCollection()
            .AddLogging()
            // Only its draft lookup is used, which reads nothing but the workspace and the files.
            .AddSingleton((ScriptDebugWorkspaceService)RuntimeHelpers.GetUninitializedObject(typeof(ScriptDebugWorkspaceService)))
            .BuildServiceProvider();
    }

    public void Dispose()
    {
        _services.Dispose();
        ScriptDrafts.RootDirectory = _previousDrafts;

        try { Directory.Delete(_root, recursive: true); }
        catch (Exception) { }
    }

    [AvaloniaFact]
    public async Task Discarding_TheNoticesDrafts_KeepsTheDraftsOfScriptsNotInstalled()
    {
        var installDirectory = Path.Combine(_root, "Game");
        var installedPath = ScriptHelper.GetScriptFilePath(installDirectory, _gameId, ScriptType.Install);

        Directory.CreateDirectory(Path.GetDirectoryName(installedPath)!);
        File.WriteAllText(installedPath, "Write-Host 'installed'");

        var installedKey = new ScriptKey(_gameId, ScriptType.Install);
        var waitingKey = new ScriptKey(_redistributableId, ScriptType.Install);

        await ScriptDrafts.SaveAsync(_gameId, installedKey, "Write-Host 'saved before the install'");
        await ScriptDrafts.SaveAsync(_gameId, waitingKey, "Write-Host 'waits for the redistributable'");

        var workspace = new ScriptWorkspace(_gameId, "Test Game", installDirectory, true,
        [
            new ScriptOwnerNode(ScriptOwnerKind.Game, _gameId, "Test Game", false,
            [
                new ScriptEntry
                {
                    Key = installedKey, OwnerKind = ScriptOwnerKind.Game, OwnerName = "Test Game", Name = "Install",
                    Source = ScriptSource.Installed, LocalPath = installedPath, DraftPath = ScriptDrafts.GetPath(_gameId, installedKey),
                },
            ]),
            new ScriptOwnerNode(ScriptOwnerKind.Redistributable, _redistributableId, "Runtime", false,
            [
                new ScriptEntry
                {
                    Key = waitingKey, OwnerKind = ScriptOwnerKind.Redistributable, OwnerName = "Runtime", Name = "Install",
                    Source = ScriptSource.Draft, DraftPath = ScriptDrafts.GetPath(_gameId, waitingKey), ServerContents = "Write-Host 'server'",
                },
            ]),
        ]);

        using var debugger = new ScriptDebuggerWindowViewModel(_services, _gameId);

        debugger.ReadWorkspace = () => Task.FromResult(new ScriptDebuggerWindowViewModel.LoadedWorkspace(workspace, 1, false));

        await debugger.LoadAsync();

        Assert.Equal(1, debugger.PendingDraftCount);

        debugger.DiscardPendingDraftsCommand.Execute(null);

        Assert.False(ScriptDrafts.Exists(_gameId, installedKey));
        Assert.True(ScriptDrafts.Exists(_gameId, waitingKey));
        Assert.Equal(0, debugger.PendingDraftCount);

        // The redistributable's script still opens as its draft, which is what will be written in.
        debugger.SelectedTreeItem = debugger.Owners.Single(o => o.Node.Id == _redistributableId).Scripts.Single();

        Assert.True(debugger.CanDiscardDraft);
        Assert.Equal("Write-Host 'waits for the redistributable'", debugger.SelectedDocument!.Document.Text);
    }
}
