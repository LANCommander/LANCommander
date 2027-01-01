using System;
using System.Collections.Generic;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Helpers;
using LANCommander.SDK.Models;
using LANCommander.SDK.PowerShell.Debugging.Hosting;

namespace LANCommander.SDK.Tests.Helpers;

public class ScriptTaskProgressReporterTests
{
    private readonly InstallTaskProgress _task = new()
    {
        QueueItemId = Guid.NewGuid(),
        TaskId = Guid.NewGuid(),
        TaskType = InstallTaskType.RunInstallScript,
        TaskTitle = "Run install script",
        TaskStatus = InstallTaskStatus.Running,
    };

    private readonly List<InstallTaskProgress> _updates = new();

    private ScriptTaskProgressReporter Create(TimeSpan? interval = null) =>
        new(_task, _updates.Add, interval ?? TimeSpan.Zero);

    private static ScriptProgress Progress(int id, string activity, string status, int percent = -1,
        string operation = null, bool completed = false, int parentId = -1) =>
        new(id, activity, status, operation, percent, -1, completed, parentId);

    [Fact]
    public void Report_MapsRecordOntoACopyOfTheTask()
    {
        Create().Report(Progress(1, "Downloading assets", "3 of 10", 30, "asset3.zip"));

        var update = Assert.Single(_updates);

        Assert.NotSame(_task, update);
        Assert.Equal(_task.TaskId, update.TaskId);
        Assert.Equal(_task.QueueItemId, update.QueueItemId);
        Assert.Equal(InstallTaskStatus.Running, update.TaskStatus);
        Assert.Equal(0.3f, update.Progress, 3);
        Assert.False(update.Indeterminate);
        Assert.Equal("Downloading assets · 3 of 10", update.StatusText);
        Assert.Equal("asset3.zip", update.CurrentOperation);

        // The running task itself is left alone for the completion update that follows
        Assert.Null(_task.StatusText);
    }

    [Fact]
    public void Report_WithoutPercent_IsIndeterminate()
    {
        Create().Report(Progress(1, "Preparing", "Working"));

        var update = Assert.Single(_updates);

        Assert.True(update.Indeterminate);
        Assert.Equal(0, update.Progress);
    }

    [Fact]
    public void Report_WhenEveryActivityCompletes_ClearsTheStatus()
    {
        var reporter = Create();

        reporter.Report(Progress(1, "Downloading assets", "1 of 2", 50));
        reporter.Report(Progress(1, "Downloading assets", "", completed: true));

        var last = _updates[^1];

        Assert.Null(last.StatusText);
        Assert.Null(last.CurrentOperation);
        Assert.False(last.Indeterminate);
    }

    [Fact]
    public void Report_ShowsTheParentActivity_WithTheChildAsDetail()
    {
        var reporter = Create();

        reporter.Report(Progress(1, "Installing", "Step 2 of 4", 50));
        reporter.Report(Progress(2, "Downloading", "4 MB of 8 MB", 50, parentId: 1));

        var last = _updates[^1];

        Assert.Equal("Installing · Step 2 of 4", last.StatusText);
        Assert.Equal("Downloading · 4 MB of 8 MB", last.CurrentOperation);
        Assert.Equal(0.5f, last.Progress, 3);
    }

    [Fact]
    public void Report_ChildWhoseParentIsNotActive_IsShownItself()
    {
        var reporter = Create();

        reporter.Report(Progress(2, "Downloading", "1 of 3", 33, parentId: 1));

        Assert.Equal("Downloading · 1 of 3", _updates[^1].StatusText);
    }

    [Fact]
    public void Report_ThrottlesRapidUpdates_ButNeverDropsTheFinalOne()
    {
        var reporter = Create(TimeSpan.FromHours(1));

        for (var i = 1; i <= 100; i++)
            reporter.Report(Progress(1, "Downloading assets", $"{i} of 100", i));

        // The first update and the one that reaches 100%
        Assert.Equal(2, _updates.Count);
        Assert.Equal("Downloading assets · 100 of 100", _updates[^1].StatusText);
        Assert.Equal(1f, _updates[^1].Progress);
    }

    [Fact]
    public void Report_SwitchingActivity_IsNotThrottled()
    {
        var reporter = Create(TimeSpan.FromHours(1));

        reporter.Report(Progress(1, "Downloading", "1 of 2", 50));
        reporter.Report(Progress(1, "Downloading", "1 of 2", 51));
        reporter.Report(Progress(3, "Extracting", "Working", 10));

        Assert.Equal(2, _updates.Count);
        Assert.Equal("Extracting · Working", _updates[^1].StatusText);
    }
}
