using System.Collections.Generic;
using System.Linq;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Fixtures;
using LANCommander.Launcher.Input;
using LANCommander.Launcher.Services.Platform;
using LANCommander.Launcher.Services.Sound;
using LANCommander.Launcher.ViewModels.BigScreen;
using LANCommander.Launcher.Views.BigScreen;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>Big screen mode: controller glyphs and player order, the hint bar's buttons, and the platform parsers behind its settings.</summary>
public class BigScreenTests
{
    // ── Glyphs ──────────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(ControllerFamily.Xbox, GamepadButton.South, "A")]
    [InlineData(ControllerFamily.Xbox, GamepadButton.North, "Y")]
    [InlineData(ControllerFamily.Generic, GamepadButton.West, "X")]
    [InlineData(ControllerFamily.PlayStation, GamepadButton.South, "✕")]
    [InlineData(ControllerFamily.PlayStation, GamepadButton.East, "○")]
    [InlineData(ControllerFamily.PlayStation, GamepadButton.LeftShoulder, "L1")]
    [InlineData(ControllerFamily.PlayStation, GamepadButton.Menu, "OPTIONS")]
    // Nintendo's labels are positional: the south button is B, where Xbox has A
    [InlineData(ControllerFamily.Nintendo, GamepadButton.South, "B")]
    [InlineData(ControllerFamily.Nintendo, GamepadButton.East, "A")]
    [InlineData(ControllerFamily.Nintendo, GamepadButton.Menu, "+")]
    public void GlyphsFollowTheControllerFamily(ControllerFamily family, GamepadButton button, string label) =>
        Assert.Equal(label, ButtonGlyphs.Label(family, button));

    [Fact]
    public void WordGlyphsAreDrawnWide()
    {
        Assert.True(ButtonGlyphs.IsWide(ControllerFamily.Xbox, GamepadButton.Menu));
        Assert.False(ButtonGlyphs.IsWide(ControllerFamily.Xbox, GamepadButton.LeftShoulder));
        Assert.False(ButtonGlyphs.IsWide(ControllerFamily.PlayStation, GamepadButton.North));
    }

    // ── Player order ────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void AReconnectedControllerKeepsItsPlayerNumber()
    {
        var order = new List<string> { "pad-a", "pad-b" };

        Assert.Equal(1, PlayerOrder.Assign(order, "pad-b", new HashSet<string> { "pad-a" }));
        Assert.Equal(["pad-a", "pad-b"], order);
    }

    [Fact]
    public void ANewControllerTakesTheSlotOfOneThatIsNotConnected()
    {
        var order = new List<string> { "pad-a", "pad-b" };

        // pad-a is gone; pad-c takes player one
        Assert.Equal(0, PlayerOrder.Assign(order, "pad-c", new HashSet<string> { "pad-b" }));
        Assert.Equal(["pad-c", "pad-b"], order);
    }

    [Fact]
    public void ANewControllerGoesLastWhenEverySlotIsInUse()
    {
        var order = new List<string> { "pad-a" };

        Assert.Equal(1, PlayerOrder.Assign(order, "pad-b", new HashSet<string> { "pad-a" }));
        Assert.Equal(["pad-a", "pad-b"], order);
    }

    // ── Hints ───────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void APairedHintRunsTheCommandForWhicheverButtonWasPressed()
    {
        var pressed = new List<string>();
        var hint = new ButtonHint(GamepadButton.LeftShoulder, GamepadButton.RightShoulder, "Switch",
            new RelayCommand(() => pressed.Add("previous")), new RelayCommand(() => pressed.Add("next")));

        Assert.True(hint.TryInvoke(GamepadButton.RightShoulder));
        Assert.True(hint.TryInvoke(GamepadButton.LeftShoulder));
        Assert.False(hint.TryInvoke(GamepadButton.South));

        Assert.Equal(["next", "previous"], pressed);
    }

    [Fact]
    public void AHintWithoutACommandLeavesThePressToTheFocusedControl()
    {
        var hint = new ButtonHint(GamepadButton.South, "Play");

        Assert.False(hint.TryInvoke(GamepadButton.South));

        // Still clickable without throwing
        hint.ClickCommand.Execute(null);
    }

    [AvaloniaFact]
    public void MenuOpensQuickSettingsAndBClosesItBeforeGoingBack()
    {
        using var context = FixtureContext.Create();
        var shell = Shell(context);

        shell.ShowRoot(shell.Library);
        shell.NavigateTo(shell.Settings);

        Assert.True(shell.HandleButton(GamepadButton.Menu));
        Assert.True(shell.IsQuickSettingsOpen);
        Assert.Same(shell.QuickSettings.Hints, shell.Hints);

        Assert.True(shell.HandleButton(GamepadButton.East));
        Assert.False(shell.IsQuickSettingsOpen);
        Assert.Same(shell.Settings, shell.CurrentPage);

        Assert.True(shell.HandleButton(GamepadButton.East));
        Assert.Same(shell.Library, shell.CurrentPage);

        // Nothing left to go back to: B is left alone
        Assert.False(shell.HandleButton(GamepadButton.East));
    }

    [AvaloniaFact]
    public void APageThatGivesMenuAJobKeepsIt()
    {
        using var context = FixtureContext.Create();
        var shell = Shell(context);

        shell.ShowRoot(shell.Library);
        var answer = shell.AskForTextAsync("Passphrase", masked: true);
        var entry = Assert.IsType<BigScreenTextEntryViewModel>(shell.CurrentPage);

        entry.Keyboard.Text = "hunter2";

        Assert.True(shell.HandleButton(GamepadButton.Menu));
        Assert.False(shell.IsQuickSettingsOpen);
        Assert.Equal("hunter2", answer.Result);
        Assert.Same(shell.Library, shell.CurrentPage);
    }

    [AvaloniaFact]
    public void BackingOutOfTextEntryCancelsIt()
    {
        using var context = FixtureContext.Create();
        var shell = Shell(context);

        shell.ShowRoot(shell.Library);
        var answer = shell.AskForTextAsync("Passphrase");

        Assert.True(shell.HandleButton(GamepadButton.East));
        Assert.Null(answer.Result);
    }

    [AvaloniaFact]
    public void AGamepadPressReachesTheShellThroughTheWindow()
    {
        using var context = FixtureContext.Create();
        var window = FixtureHost.Show(FixtureCatalog.Get("BigScreen.Tv.Library"), context);

        try
        {
            var shell = context.Main.BigScreen;
            var focused = window.FocusManager?.GetFocusedElement() as InputElement ?? window;

            // As GamepadService raises it: on the focused element, bubbling
            var args = new GamepadButtonEventArgs(GamepadButton.Menu);
            focused.RaiseEvent(args);
            Dispatcher.UIThread.RunJobs();

            Assert.True(args.Handled);
            Assert.True(shell.IsQuickSettingsOpen);

            // And with nothing focused, on the window itself
            shell.IsQuickSettingsOpen = false;
            var unfocused = new GamepadButtonEventArgs(GamepadButton.Menu);
            window.RaiseEvent(unfocused);

            Assert.True(unfocused.Handled);
            Assert.True(shell.IsQuickSettingsOpen);
            Assert.NotEmpty(window.GetVisualDescendants().OfType<BigScreenQuickSettingsView>());
        }
        finally
        {
            window.Close();
        }
    }

    private static BigScreenShellViewModel Shell(FixtureContext context)
    {
        _ = context.Shell;
        return context.Main.BigScreen;
    }

    // ── Moving around ───────────────────────────────────────────────────────────────────────────────

    [AvaloniaFact]
    public void LeftFromASettingsSectionGoesBackToItsPlaceInTheRail()
    {
        using var context = FixtureContext.Create();
        var window = FixtureHost.Show(FixtureCatalog.Get("BigScreen.Tv.Settings.Audio"), context);

        try
        {
            var settings = Assert.IsType<BigScreenSettingsViewModel>(context.Main.BigScreen.CurrentPage);
            var view = window.GetVisualDescendants().OfType<BigScreenSettingsView>().Single();
            var section = settings.SelectedSection;

            view.FocusDefault();
            Dispatcher.UIThread.RunJobs();

            // Into the section at its top, down a row, and back out
            Press(window, Key.Right);
            Assert.IsNotType<BigScreenSettingsSection>(Focused(window)?.DataContext);

            Press(window, Key.Down);
            Press(window, Key.Left);

            Assert.Same(section, settings.SelectedSection);
            Assert.Same(section, Focused(window)?.DataContext);

            // B from inside a section goes to the rail too, rather than leaving Settings
            Press(window, Key.Right);
            var back = new GamepadButtonEventArgs(GamepadButton.East);
            Focused(window)!.RaiseEvent(back);
            Dispatcher.UIThread.RunJobs();

            Assert.True(back.Handled);
            Assert.Same(settings, context.Main.BigScreen.CurrentPage);
            Assert.Same(section, Focused(window)?.DataContext);
        }
        finally
        {
            window.Close();
        }
    }

    private static Avalonia.Controls.Control? Focused(Avalonia.Controls.Window window) =>
        window.FocusManager?.GetFocusedElement() as Avalonia.Controls.Control;

    private static void Press(Avalonia.Controls.Window window, Key key)
    {
        var focused = (InputElement?)window.FocusManager?.GetFocusedElement() ?? window;
        focused.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, Source = focused });
        Dispatcher.UIThread.RunJobs();
    }

    // ── Platform parsing ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void NmcliTerseOutputUnescapesColons()
    {
        var rows = LinuxNetworkService.ParseTerse("*:hq\\:5g:72:WPA2\n:guest::\n").ToList();

        Assert.Equal(["*", "hq:5g", "72", "WPA2"], rows[0]);
        Assert.Equal(["", "guest", "", ""], rows[1]);
    }

    [Theory]
    [InlineData(0x002508u, BluetoothDeviceKind.Gamepad)]     // peripheral, gamepad
    [InlineData(0x240404u, BluetoothDeviceKind.Headset)]     // audio/video, wearable headset
    [InlineData(0x240414u, BluetoothDeviceKind.Speaker)]     // audio/video, loudspeaker
    [InlineData(0x002540u, BluetoothDeviceKind.Keyboard)]    // peripheral, keyboard
    [InlineData(0x002580u, BluetoothDeviceKind.Mouse)]       // peripheral, pointing device
    [InlineData(0x5a020cu, BluetoothDeviceKind.Phone)]
    public void BluetoothClassOfDeviceGivesTheKind(uint classOfDevice, BluetoothDeviceKind kind) =>
        Assert.Equal(kind, WindowsBluetoothService.KindOf(classOfDevice));

    [Fact]
    public void BluetoothAddressesRoundTrip()
    {
        const string address = "A0:5A:5C:01:23:EF";

        Assert.Equal(address, WindowsBluetoothService.FormatAddress(WindowsBluetoothService.ParseAddress(address)));
    }

    [Theory]
    [InlineData("192.168.1.42", 24, "192.168.1.0/24")]
    [InlineData("10.13.37.5", 16, "10.13.0.0/16")]
    [InlineData("169.254.10.2", 16, null)]
    public void SubnetsAreWrittenInCidrForm(string address, int prefix, string? subnet) =>
        Assert.Equal(subnet, NetworkMath.Subnet(address, prefix));

    [Theory]
    [InlineData(UiSound.Move, "move.wav")]
    [InlineData(UiSound.Boundary, "boundary.wav")]
    [InlineData(UiSound.Notify, "notify.wav")]
    public void SoundThemeFilesAreNamedAfterTheSound(UiSound sound, string fileName) =>
        Assert.Equal(fileName, SdlUiSoundService.FileName(sound));
}
