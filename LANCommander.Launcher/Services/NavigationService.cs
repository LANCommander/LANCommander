using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using LANCommander.Launcher.ViewModels;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.Services;

public record NavigationEntry(ViewModelBase ViewModel);

/// <summary>
/// Navigations overlap whenever a view takes a while to load and the user clicks on. Each request (navigate, back,
/// replace) takes a number; only the latest one may change the view, the history or the loading flag, so the view
/// the user asked for last is the one they end up on, and the overlay stays up until that one has loaded.
/// </summary>
public partial class NavigationService(ILogger<NavigationService>? logger = null) : ObservableObject, INavigationService
{
    private const int MaxHistoryDepth = 20;

    private readonly Stack<NavigationEntry> _history = new();

    /// <summary>Number of the latest request. Only touched on the UI thread.</summary>
    private int _latest;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoBack))]
    private ViewModelBase? _currentView;

    [ObservableProperty]
    private bool _isNavigating;

    public bool CanGoBack => _history.Count > 0;

    public void NavigateTo(ViewModelBase viewModel, bool clearHistory = false, Func<Task>? initializeAsync = null, bool replaceCurrent = false)
        => _ = NavigateToAsync(viewModel, clearHistory, initializeAsync, replaceCurrent);

    /// <summary>Completes once this navigation has shown its view, or found itself overtaken by a later one. Never throws.</summary>
    internal async Task NavigateToAsync(ViewModelBase viewModel, bool clearHistory = false, Func<Task>? initializeAsync = null, bool replaceCurrent = false)
    {
        var id = ++_latest;

        try
        {
            // Show the loading overlay and yield so the UI thread can paint it
            // over the CURRENT view before we do any heavy work.
            IsNavigating = true;
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render).GetTask();

            // Overtaken before it started loading: the view won't be shown, so don't load it
            if (id != _latest)
                return;

            if (initializeAsync != null)
            {
                try
                {
                    await initializeAsync();
                }
                catch (Exception ex)
                {
                    // Still go to the view so navigation isn't left stuck; it shows whatever it managed to load
                    logger?.LogError(ex, "Could not load {View} while navigating to it", viewModel.GetType().Name);
                }
            }

            if (id != _latest)
                return;

            // History changes only when the view does, from the view actually shown at that moment
            Show(viewModel, clearHistory, replaceCurrent);

            // Yield again so the new view finishes layout/render
            // before we hide the overlay.
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background).GetTask();
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Navigation to {View} failed", viewModel.GetType().Name);
        }
        finally
        {
            // An earlier navigation finishing must not hide the overlay of the one still loading
            if (id == _latest)
                IsNavigating = false;
        }
    }

    private void Show(ViewModelBase viewModel, bool clearHistory, bool replaceCurrent)
    {
        if (clearHistory)
        {
            _history.Clear();
        }
        // Navigating to the view already shown reloads it in place. Pushing it would make Back
        // return to the same instance, which by then shows the new content.
        else if (!replaceCurrent && CurrentView != null && !ReferenceEquals(CurrentView, viewModel))
        {
            _history.Push(new NavigationEntry(CurrentView));

            // Trim oldest entries if we exceed the cap
            if (_history.Count > MaxHistoryDepth)
            {
                var items = _history.ToArray();
                _history.Clear();
                for (int i = MaxHistoryDepth - 1; i >= 0; i--)
                    _history.Push(items[i]);
            }
        }

        CurrentView = viewModel;
        OnPropertyChanged(nameof(CanGoBack));
    }

    public bool IsInHistory(ViewModelBase viewModel) =>
        _history.Any(entry => ReferenceEquals(entry.ViewModel, viewModel));

    public void GoBack() => _ = GoBackAsync();

    /// <summary>
    /// Back overtakes a navigation still loading, returning from the view on screen. Never throws, even when
    /// something emptied the history before the overlay was painted.
    /// </summary>
    internal async Task GoBackAsync()
    {
        if (_history.Count == 0)
            return;

        var id = ++_latest;

        IsNavigating = true;

        try
        {
            // Let the overlay paint first, then yield after layout to hide it
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background).GetTask();

            if (id != _latest || !_history.TryPop(out var entry))
                return;

            CurrentView = entry.ViewModel;
            OnPropertyChanged(nameof(CanGoBack));

            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background).GetTask();
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Navigating back failed");
        }
        finally
        {
            if (id == _latest)
                IsNavigating = false;
        }
    }

    public void ReplaceCurrent(ViewModelBase viewModel)
    {
        // Counts as the latest request: a navigation still loading must not cover it afterwards
        ++_latest;

        CurrentView = viewModel;
        IsNavigating = false;
    }
}
