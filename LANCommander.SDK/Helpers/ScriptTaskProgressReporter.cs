#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using LANCommander.SDK.Models;
using LANCommander.SDK.PowerShell.Debugging.Hosting;

namespace LANCommander.SDK.Helpers;

/// <summary>
/// Turns a script's <c>Write-Progress</c> records into progress for the install task running it.
/// <para>
/// A script may have several activities open at once (nested with <c>-ParentId</c>, or simply
/// interleaved). The task shows the most recently updated top-level one, since that is the script's
/// overall progress; an active child fills in the detail line when the parent has none of its own.
/// </para>
/// <para>
/// Scripts can call Write-Progress thousands of times in a tight loop, so updates are throttled. A
/// change of activity, a completion or reaching 100% always gets through, so the last thing shown is
/// never stale.
/// </para>
/// </summary>
public sealed class ScriptTaskProgressReporter
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMilliseconds(100);

    private readonly InstallTaskProgress _task;
    private readonly Action<InstallTaskProgress> _emit;
    private readonly TimeSpan _interval;
    private readonly object _lock = new();
    private readonly Dictionary<int, (ScriptProgress Progress, long Sequence)> _active = new();

    private long _sequence;
    private long _lastEmitTimestamp;
    private bool _hasEmitted;
    private int? _lastShownActivityId;

    /// <param name="task">The running task. It is not modified: each update is a copy of it.</param>
    /// <param name="emit">Receives each update, on the script's pipeline thread.</param>
    /// <param name="interval">The minimum time between ordinary updates.</param>
    public ScriptTaskProgressReporter(InstallTaskProgress task, Action<InstallTaskProgress> emit, TimeSpan? interval = null)
    {
        _task = task;
        _emit = emit;
        _interval = interval ?? DefaultInterval;
    }

    /// <summary>
    /// Sends progress from scripts started until the returned scope is disposed to <paramref name="emit"/>
    /// as updates of <paramref name="task"/>.
    /// </summary>
    public static IDisposable Begin(InstallTaskProgress task, Action<InstallTaskProgress> emit) =>
        PowerShell.ScriptProgressScope.Begin(new ScriptTaskProgressReporter(task, emit).Report);

    public void Report(ScriptProgress progress)
    {
        InstallTaskProgress update;

        lock (_lock)
        {
            if (progress.IsCompleted)
                _active.Remove(progress.ActivityId);
            else
                _active[progress.ActivityId] = (progress, ++_sequence);

            var shown = SelectShown();
            var now = Stopwatch.GetTimestamp();

            var mustEmit = !_hasEmitted
                || progress.IsCompleted
                || progress.PercentComplete >= 100
                || shown?.ActivityId != _lastShownActivityId;

            if (!mustEmit && Stopwatch.GetElapsedTime(_lastEmitTimestamp, now) < _interval)
                return;

            _hasEmitted = true;
            _lastEmitTimestamp = now;
            _lastShownActivityId = shown?.ActivityId;

            update = Build(shown);
        }

        _emit(update);
    }

    private ScriptProgress? SelectShown() => _active.Values
        .Where(v => v.Progress.ParentActivityId < 0 || !_active.ContainsKey(v.Progress.ParentActivityId))
        .OrderByDescending(v => v.Sequence)
        .Select(v => v.Progress)
        .FirstOrDefault();

    private ScriptProgress? SelectChildOf(int activityId) => _active.Values
        .Where(v => v.Progress.ParentActivityId == activityId)
        .OrderByDescending(v => v.Sequence)
        .Select(v => v.Progress)
        .FirstOrDefault();

    private InstallTaskProgress Build(ScriptProgress? shown)
    {
        var update = _task.Clone();

        if (shown is null)
        {
            // Every activity has completed; the script carries on with nothing to report
            update.Progress = 0;
            update.Indeterminate = false;
            update.StatusText = null;
            update.CurrentOperation = null;
            update.TimeRemaining = TimeSpan.Zero;

            return update;
        }

        var hasPercent = shown.PercentComplete >= 0;

        update.Progress = hasPercent ? Math.Min(shown.PercentComplete, 100) / 100f : 0;
        update.Indeterminate = !hasPercent;
        update.StatusText = Join(shown.Activity, shown.StatusDescription);
        update.TimeRemaining = shown.SecondsRemaining >= 0 ? TimeSpan.FromSeconds(shown.SecondsRemaining) : TimeSpan.Zero;

        if (!string.IsNullOrWhiteSpace(shown.CurrentOperation))
            update.CurrentOperation = shown.CurrentOperation;
        else if (SelectChildOf(shown.ActivityId) is { } child)
            update.CurrentOperation = Join(child.Activity, child.StatusDescription);
        else
            update.CurrentOperation = null;

        return update;
    }

    private static string? Join(params string?[] parts)
    {
        var text = string.Join(" · ", parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()));

        return text.Length == 0 ? null : text;
    }
}
