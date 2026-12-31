using System;
using System.Threading.Tasks;
using LANCommander.SDK.SaveSync;
using LANCommander.SDK.Providers;
using LANCommander.Launcher.Views;
using Microsoft.Extensions.DependencyInjection;

namespace LANCommander.Launcher.Services;

/// <summary>Asks the player which save to keep, when they've turned that on.</summary>
public class SaveConflictResolver(IServiceProvider serviceProvider) : ISaveConflictResolver
{
    public bool IsEnabled
    {
        get
        {
            using var scope = serviceProvider.CreateScope();

            return scope.ServiceProvider.GetRequiredService<SettingsProvider<Settings.Settings>>().CurrentValue.AskOnSaveConflict;
        }
    }

    public Task<SaveConflictChoice> ResolveAsync(SaveConflict conflict) => SaveConflictOverlay.ShowAsync(conflict);
}
