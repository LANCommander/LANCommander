using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using LANCommander.Launcher.ViewModels;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.Services;

/// <param name="Name">What the step does, as the user would put it ("preparing the local library").</param>
public sealed record StartupStep(string Name, Func<Task> RunAsync);

/// <summary>
/// The launcher's startup, one step after another. A step that throws stops it with the reason on the splash and a
/// Retry, which carries on from that step: the ones already done (migrations, update confirmation) aren't repeated.
/// </summary>
public sealed class StartupSequence(
    IReadOnlyList<StartupStep> steps,
    SplashViewModel splash,
    Action showSplash,
    ILogger? logger = null)
{
    private int _next;

    public bool IsComplete => _next >= steps.Count;

    public async Task RunAsync()
    {
        while (_next < steps.Count)
        {
            var step = steps[_next];

            try
            {
                await step.RunAsync();
                _next++;
            }
            catch (Exception ex)
            {
                logger?.LogCritical(ex, "Startup failed while {Step}", step.Name);

                // A step may have moved on from the splash (to sign-in or the library) before failing
                showSplash();
                splash.ShowError($"The launcher couldn't finish starting while {step.Name}: {ex.Message}", RunAsync);
                return;
            }
        }
    }
}
