using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using LANCommander.Launcher.Tests.Helpers;
using LANCommander.Launcher.ViewModels;
using LANCommander.SDK.Models;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>
/// The new chat picker: starting a chat takes a round trip to the server, and the user can cancel or reopen the picker
/// meanwhile. What comes back afterwards mustn't act on a picker the user has left, and a failure has to say so.
/// </summary>
public sealed class ChatWindowNewThreadTests : IDisposable
{
    private static readonly User Alice = new() { Id = Guid.NewGuid(), UserName = "alice" };
    private static readonly User Bob = new() { Id = Guid.NewGuid(), UserName = "bob" };

    private readonly FakeChatClient _chat = new();
    private readonly ServiceProvider _services;

    public ChatWindowNewThreadTests()
    {
        _services = _chat.BuildServices();
        _chat.Users = () => Task.FromResult<IEnumerable<User>>([Alice, Bob]);
    }

    public void Dispose() => _services.Dispose();

    [AvaloniaFact]
    public async Task Starting_a_chat_opens_it_and_closes_the_picker()
    {
        var window = await OpenPickerAsync();
        PickAlice(window);

        await window.StartNewThreadCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Assert.False(window.IsCreatingThread);
        Assert.Equal(3, window.Threads.Count);
        Assert.Equal(window.Threads[0], window.SelectedThread);
    }

    [AvaloniaFact]
    public async Task A_chat_cancelled_while_starting_is_listed_but_not_opened()
    {
        var window = await OpenPickerAsync();
        var open = window.Threads[1];
        window.SelectedThread = open;
        Dispatcher.UIThread.RunJobs();

        var server = new TaskCompletionSource<Guid>();
        _chat.StartThread = () => server.Task;

        PickAlice(window);
        var starting = window.StartNewThreadCommand.ExecuteAsync(null);

        window.CancelNewThreadCommand.Execute(null);
        server.SetResult(_chat.AddThread());
        await FinishAsync(starting);

        // The server made it, so it's in the list; the user went back to the conversation they had open
        Assert.Equal(3, window.Threads.Count);
        Assert.Equal(open.Thread.Id, window.SelectedThread?.Thread.Id);
        Assert.False(window.IsCreatingThread);
    }

    [AvaloniaFact]
    public async Task A_chat_cancelled_while_starting_leaves_a_reopened_picker_open()
    {
        var window = await OpenPickerAsync();

        var server = new TaskCompletionSource<Guid>();
        _chat.StartThread = () => server.Task;

        PickAlice(window);
        var starting = window.StartNewThreadCommand.ExecuteAsync(null);

        window.CancelNewThreadCommand.Execute(null);
        await window.OpenNewThreadCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        server.SetResult(_chat.AddThread());
        await FinishAsync(starting);

        Assert.True(window.IsCreatingThread);
        Assert.Null(window.SelectedThread);
    }

    [AvaloniaFact]
    public async Task A_chat_the_server_doesnt_start_leaves_the_picker_open_saying_so()
    {
        var window = await OpenPickerAsync();
        _chat.StartThread = () => Task.FromResult(Guid.Empty);

        PickAlice(window);
        await window.StartNewThreadCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        AssertFailedButRetryable(window);
    }

    [AvaloniaFact]
    public async Task A_chat_that_fails_to_start_leaves_the_picker_open_saying_so()
    {
        var window = await OpenPickerAsync();
        _chat.StartThread = () => throw new InvalidOperationException("Chat hub is not connected");

        PickAlice(window);
        await window.StartNewThreadCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        AssertFailedButRetryable(window);

        // Going back clears it
        window.CancelNewThreadCommand.Execute(null);
        Assert.False(window.HasNewThreadError);
    }

    [AvaloniaFact]
    public async Task Users_from_a_picker_that_was_cancelled_dont_replace_the_reopened_ones()
    {
        var window = await CreateWindowAsync();

        var firstLoad = new TaskCompletionSource<IEnumerable<User>>();
        _chat.Users = () => firstLoad.Task;
        var opening = window.OpenNewThreadCommand.ExecuteAsync(null);

        window.CancelNewThreadCommand.Execute(null);
        _chat.Users = () => Task.FromResult<IEnumerable<User>>([Bob]);
        await window.OpenNewThreadCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        firstLoad.SetResult([Alice, Bob]);
        await FinishAsync(opening);

        Assert.Equal([Bob.Id], window.AvailableUsers.Select(u => u.User.Id));
        Assert.True(window.IsCreatingThread);
    }

    private static void AssertFailedButRetryable(ChatWindowViewModel window)
    {
        Assert.True(window.IsCreatingThread);
        Assert.True(window.HasNewThreadError);
        Assert.False(window.IsStartingThread);
        Assert.True(window.HasSelectedUsers);
        Assert.Equal(2, window.Threads.Count);
    }

    private static void PickAlice(ChatWindowViewModel window) =>
        window.AvailableUsers.Single(u => u.User.Id == Alice.Id).IsSelected = true;

    private async Task<ChatWindowViewModel> CreateWindowAsync()
    {
        var window = new ChatWindowViewModel(_services);
        await window.InitializeAsync();
        await window.LoadThreadsAsync();
        Dispatcher.UIThread.RunJobs();

        return window;
    }

    private async Task<ChatWindowViewModel> OpenPickerAsync()
    {
        var window = await CreateWindowAsync();

        await window.OpenNewThreadCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Assert.True(window.IsCreatingThread);
        Assert.Equal(2, window.AvailableUsers.Count);

        return window;
    }

    private static async Task FinishAsync(Task task)
    {
        while (!task.IsCompleted)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }

        await task;
        Dispatcher.UIThread.RunJobs();
    }
}
