using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LANCommander.Launcher.Plugins.Extensions;
using LANCommander.Launcher.Services;
using LANCommander.Launcher.ViewModels;
using LANCommander.Launcher.ViewModels.Components;
using Microsoft.Extensions.DependencyInjection;

namespace LANCommander.Launcher.Controls;

/// <summary>
/// Builds the consolidated, state-driven game menu and exposes it both as a flyout for the
/// action bar split buttons and as a right-click / gamepad context menu on game covers and
/// list rows.
///
/// The menu items bind against a <see cref="GameActionBarViewModel"/> via an explicit
/// <see cref="Binding.Source"/>, so the same definition works regardless of the host control's
/// own DataContext (a <see cref="GameItemViewModel"/> in grids and lists).
///
/// Attached-behavior usage: <c>controls:GameContextMenu.IsEnabled="True"</c> on a focusable
/// game cover or list row.
/// </summary>
public static class GameContextMenu
{
    private static readonly IValueConverter Invert = new FuncValueConverter<bool, bool>(b => !b);

    // Keeps each flyout's secondary-action subscription alive for the flyout's lifetime and
    // allows callers to detach it explicitly when the flyout is discarded.
    private static readonly ConditionalWeakTable<MenuFlyout, SecondaryActionsBinder> Binders = new();

    // ── Attached behavior ───────────────────────────────────────────────────────────────────

    public static readonly AttachedProperty<bool> IsEnabledProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("IsEnabled", typeof(GameContextMenu));

    static GameContextMenu()
    {
        IsEnabledProperty.Changed.AddClassHandler<Control>(OnIsEnabledChanged);
    }

    public static bool GetIsEnabled(Control control)
        => control.GetValue(IsEnabledProperty);
    
    public static void SetIsEnabled(Control control, bool value)
        => control.SetValue(IsEnabledProperty, value);

    private static void OnIsEnabledChanged(Control control, AvaloniaPropertyChangedEventArgs e)
    {
        control.ContextRequested -= OnContextRequested;
        control.KeyDown -= OnKeyDown;

        if (e.NewValue is true)
        {
            control.ContextRequested += OnContextRequested;
            control.KeyDown += OnKeyDown;
        }
    }

    private static void OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is Control control && OpenMenu(control, atPointer: true))
            e.Handled = true;
    }

    private static void OnKeyDown(object? sender, KeyEventArgs e)
    {
        // The gamepad service maps the North (Y) button to Key.Apps on the focused element.
        if (e.Key == Key.Apps && sender is Control control && OpenMenu(control, atPointer: false))
            e.Handled = true;
    }

    private static bool OpenMenu(Control control, bool atPointer)
    {
        if (control.DataContext is not GameItemViewModel item)
            return false;
        
        if (App.Services is not { } serviceProvider)
            return false;

        var vm = new GameActionBarViewModel(serviceProvider);

        // Load asynchronously, then show. Disposed on close so no timers leak (LoadForMenuAsync
        // doesn't start any, but the VM owns disposable timers in other code paths).
        _ = ShowAsync();
        
        return true;

        async System.Threading.Tasks.Task ShowAsync()
        {
            try
            {
                await vm.LoadForMenuAsync(item);
            }
            catch
            {
                vm.Dispose();
                return;
            }

            var flyout = CreateFlyout(vm);

            void OnLibraryChanged(object? s, System.EventArgs e) => RefreshHost(control);

            void OnClosed(object? s, System.EventArgs e)
            {
                flyout.Closed -= OnClosed;
                DetachBinder(flyout);

                // Don't unsubscribe LibraryChanged/InstallRequested here: clicking a menu item
                // closes the flyout immediately, but the backing command (e.g. Remove from
                // Library) runs asynchronously and only raises these events after its await. We
                // must stay subscribed so the host grid/list still refreshes once it completes.
                // Disposing is safe (it only stops running-check timers, which the menu path
                // never starts) and the VM is collected once the in-flight command finishes.
                vm.Dispose();
            }

            vm.LibraryChanged += OnLibraryChanged;
            vm.InstallRequested += OnLibraryChanged;
            flyout.Closed += OnClosed;

            flyout.ShowAt(control, atPointer);
        }
    }

    /// <summary>
    /// Refreshes the nearest ancestor games collection so library/install changes made from the
    /// menu (add/remove, install, uninstall) are reflected in the grid or list immediately.
    /// </summary>
    private static void RefreshHost(Control control)
    {
        Visual? current = control;
        
        while (current != null)
        {
            if (current is StyledElement { DataContext: GamesCollectionViewModel collection })
            {
                _ = collection.LoadGamesAsync();
                return;
            }
            
            current = current.GetVisualParent();
        }
    }

    // ── Flyout factory ──────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Creates a consolidated game menu bound to the given view model. The caller owns the
    /// returned flyout; call <see cref="DetachBinder"/> when it is discarded.
    /// </summary>
    public static MenuFlyout CreateFlyout(GameActionBarViewModel vm)
    {
        var flyout = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };

        Populate(flyout, vm);
        Binders.AddOrUpdate(flyout, new SecondaryActionsBinder(flyout, vm));

        return flyout;
    }

    /// <summary>
    /// Stops keeping the flyout's secondary-action subscription so the flyout and its view model
    /// can be collected.
    /// </summary>
    public static void DetachBinder(MenuFlyout flyout)
    {
        if (Binders.TryGetValue(flyout, out var binder))
        {
            binder.Detach();
            Binders.Remove(flyout);
        }
    }

    private static void Populate(MenuFlyout flyout, GameActionBarViewModel vm)
    {
        var items = new List<Control>
        {
            // Primary action (state-driven)
            Item(Localize(Strings.Common.Actions.Install), vm, "InstallCommand", visiblePath: "IsInstalled", visibleInvert: true, enabledPath: "CanInstall"),
            Item(Localize(Strings.Common.Actions.Play), vm, "PlayCommand", visiblePath: "IsInstalled", enabledPath: "CanPlay"),
            Item(Localize(Strings.Game.Actions.Update), vm, "UpdateGameCommand", visiblePath: "ShowUpdateLabel"),
            Item(Localize(Strings.Game.Actions.PlayWithoutUpdating), vm, "PlayCommand", visiblePath: "IsUpdateAvailable", enabledPath: "CanPlay"),
        };

        // Dynamic, game-defined secondary actions
        foreach (var action in vm.SecondaryActions)
            items.Add(new MenuItem { Header = action.Name, Command = action.RunCommand });

        // Config actions, kept apart from the ways to play
        if (vm.ConfigActions.Count > 0)
        {
            items.Add(new Separator());
            items.Add(GroupHeading(Localize(Strings.Game.Actions.Configure)));

            foreach (var action in vm.ConfigActions)
                items.Add(new MenuItem { Header = action.Name, Command = action.RunCommand });
        }

        items.Add(Separator(vm, "IsInstalled"));
        items.Add(Item(Localize(Strings.Game.Actions.BrowseFiles), vm, "BrowseFilesCommand", visiblePath: "IsInstalled"));
        items.Add(Item(Localize(Strings.Game.Actions.CreateDesktopShortcut), vm, "CreateDesktopShortcutCommand", visiblePath: "IsInstalled"));
        items.Add(Item(Localize(Strings.Game.Actions.ViewManual), vm, "OpenFirstManualCommand", visiblePath: "HasManuals"));
        items.Add(Item(Localize(Strings.Game.Actions.Manage), vm, "ManageCommand", visiblePath: "CanManage"));
        items.Add(Item(Localize(Strings.Game.Actions.DebugScripts), vm, "OpenScriptDebuggerCommand", visiblePath: "IsScriptDebuggingEnabled"));
        items.Add(Item(Localize(Strings.Game.Actions.ReportIssue), vm, "ReportIssueCommand"));
        items.Add(Separator(vm, "IsInstalled"));
        items.Add(Item(Localize(Strings.Game.Actions.VerifyFiles), vm, "VerifyFilesCommand", visiblePath: "IsInstalled", enabledPath: "IsVerifyingFiles", enabledInvert: true));
        items.Add(Destructive(Item(Localize(Strings.Game.Actions.Uninstall), vm, "UninstallCommand", visiblePath: "IsInstalled", enabledPath: "CanUninstall")));
        items.Add(Item(Localize(Strings.Game.Actions.AddToLibrary), vm, "AddToLibraryCommand", visiblePath: "IsInLibrary", visibleInvert: true));
        items.Add(Destructive(Item(Localize(Strings.Game.Actions.RemoveFromLibrary), vm, "RemoveFromLibraryCommand", enabledPath: "IsInLibrary")));

        AppendOverlayToggle(items, vm.GameId);
        AppendPluginItems(items, vm.GameId);

        flyout.Items.Clear();
        
        foreach (var item in items)
            flyout.Items.Add(item);
    }

    /// <summary>
    /// Appends a checkable "In-Game Overlay" item that toggles the overlay for this game only,
    /// shown when the overlay feature is enabled globally. Lets the user turn the overlay off for
    /// titles it destabilises (e.g. old games run through dgVoodoo) without disabling it everywhere.
    /// </summary>
    private static void AppendOverlayToggle(List<Control> items, Guid gameId)
    {
        var overlay = App.Services?.GetService<OverlayService>();

        if (overlay is null || !overlay.OverlayFeatureEnabled)
            return;

        var item = new MenuItem
        {
            Header = "In-Game Overlay",
            ToggleType = MenuItemToggleType.CheckBox,
            IsChecked = overlay.IsEnabledForGame(gameId),
        };

        item.Click += (_, _) =>
        {
            // Compute from the persisted state (the source of truth) so this is correct regardless
            // of whether the CheckBox item also auto-toggled IsChecked on click.
            var enabled = !overlay.IsEnabledForGame(gameId);
            overlay.SetEnabledForGame(gameId, enabled);
            item.IsChecked = enabled;
        };

        items.Add(new Separator());
        items.Add(item);
    }

    /// <summary>
    /// Appends items added by plugins (via <see cref="IContextMenuExtension"/>) after the
    /// built-in items, separated by a divider. A failing extension is skipped so the core menu
    /// still renders.
    /// </summary>
    private static void AppendPluginItems(List<Control> items, Guid gameId)
    {
        var extensions = App.Services?
            .GetServices<IContextMenuExtension>()
            .OrderBy(c => c.Order)
            .ToList();

        if (extensions == null || extensions.Count == 0)
            return;

        var added = false;

        foreach (var extension in extensions)
        {
            IEnumerable<Control>? extensionItems;

            try
            {
                extensionItems = extension.BuildMenuItems(gameId);
            }
            catch
            {
                continue;
            }

            if (extensionItems == null)
                continue;

            foreach (var control in extensionItems)
            {
                if (control == null)
                    continue;

                if (!added)
                {
                    items.Add(new Separator());
                    added = true;
                }

                items.Add(control);
            }
        }
    }

    private static MenuItem Item(
        string header,
        GameActionBarViewModel vm,
        string commandPath,
        string? visiblePath = null,
        bool visibleInvert = false,
        string? enabledPath = null,
        bool enabledInvert = false)
    {
        var item = new MenuItem { Header = header };

        item.Bind(MenuItem.CommandProperty, new Binding(commandPath) { Source = vm });

        if (visiblePath != null)
            item.Bind(Visual.IsVisibleProperty, new Binding(visiblePath)
            {
                Source = vm,
                Converter = visibleInvert ? Invert : null,
            });

        if (enabledPath != null)
            item.Bind(InputElement.IsEnabledProperty, new Binding(enabledPath)
            {
                Source = vm,
                Converter = enabledInvert ? Invert : null,
            });

        return item;
    }

    /// <summary>A label over a group of rows. Not a command, so it takes neither clicks nor focus.</summary>
    private static MenuItem GroupHeading(string text) => new()
    {
        Header = text,
        IsEnabled = false,
        Focusable = false,
        IsHitTestVisible = false,
    };

    /// <summary>Marks a row that removes something; the theme gives these the error colour.</summary>
    private static MenuItem Destructive(MenuItem item)
    {
        item.Classes.Add("Destructive");
        return item;
    }

    private static Separator Separator(GameActionBarViewModel vm, string visiblePath)
    {
        var separator = new Separator();
        
        separator.Bind(Visual.IsVisibleProperty, new Binding(visiblePath) { Source = vm });
        
        return separator;
    }

    /// <summary>
    /// Keeps the dynamic secondary actions in the flyout in sync with the view model, which may
    /// populate them asynchronously after the flyout is created.
    /// </summary>
    private sealed class SecondaryActionsBinder
    {
        private readonly MenuFlyout _flyout;
        private readonly GameActionBarViewModel _vm;

        public SecondaryActionsBinder(MenuFlyout flyout, GameActionBarViewModel vm)
        {
            _flyout = flyout;
            _vm = vm;
            _vm.SecondaryActions.CollectionChanged += OnChanged;
            _vm.ConfigActions.CollectionChanged += OnChanged;
        }

        private void OnChanged(object? sender, NotifyCollectionChangedEventArgs e)
            => Dispatcher.UIThread.Post(() => Populate(_flyout, _vm));

        public void Detach()
        {
            _vm.SecondaryActions.CollectionChanged -= OnChanged;
            _vm.ConfigActions.CollectionChanged -= OnChanged;
        }
    }
}
