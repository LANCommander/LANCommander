using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using LANCommander.Launcher.ViewModels;
using LANCommander.Launcher.ViewModels.Components;
using LANCommander.SDK.Models;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>
/// The Edit Profile dialog is shown before its load finishes, and the alias box can be typed in meanwhile.
/// </summary>
public sealed class EditProfileLoadTests
{
    [AvaloniaFact]
    public async Task An_AliasTypedWhileLoading_IsNotOverwritten()
    {
        var (editor, alias) = Editor();

        var load = editor.LoadAsync();

        editor.Alias = "Typed";

        alias.SetResult("Stored");
        await load;

        Assert.Equal("Typed", editor.Alias);
        Assert.True(editor.IsAliasModified);
        Assert.True(editor.SaveAliasCommand.CanExecute(null));
    }

    [AvaloniaFact]
    public async Task Untouched_TheStoredAliasFillsTheBox_Trimmed()
    {
        var (editor, alias) = Editor();

        var load = editor.LoadAsync();

        alias.SetResult("  Stored ");
        await load;

        Assert.Equal("Stored", editor.Alias);
        Assert.False(editor.IsAliasModified);
    }

    [AvaloniaFact]
    public async Task Reopening_StartsFromTheStoredAlias_NotLastTimesUnsavedEdit()
    {
        var (editor, _) = Editor();

        editor.ReadStoredAlias = () => Task.FromResult<string?>("Stored");
        await editor.LoadAsync();

        editor.Alias = "Abandoned";

        // Closed without saving, then opened again.
        await editor.LoadAsync();

        Assert.Equal("Stored", editor.Alias);
        Assert.False(editor.IsAliasModified);
    }

    [AvaloniaFact]
    public async Task An_OlderLoad_FinishingLast_IsIgnored()
    {
        var (editor, older) = Editor();

        var first = editor.LoadAsync();

        var newer = new TaskCompletionSource<string?>();
        editor.ReadStoredAlias = () => newer.Task;

        var second = editor.LoadAsync();

        newer.SetResult("Newer");
        await second;

        older.SetResult("Older");
        await first;

        Assert.Equal("Newer", editor.Alias);
        Assert.False(editor.IsAliasModified);
    }

    private static (EditProfileViewModel Editor, TaskCompletionSource<string?> Alias) Editor()
    {
        var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var alias = new TaskCompletionSource<string?>();

        var editor = new EditProfileViewModel(services, new ProfileViewModel(services))
        {
            ReadStoredAlias = () => alias.Task,
            ReadEditingOptions = () => Task.FromResult(new ProfileEditingOptions { CanChangeAlias = true }),
        };

        return (editor, alias);
    }
}
