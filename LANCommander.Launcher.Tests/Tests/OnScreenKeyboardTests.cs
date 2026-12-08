using System;
using System.Globalization;
using System.Linq;
using System.Numerics;
using LANCommander.Launcher.Input;
using LANCommander.OnScreenKeyboard;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

public class OnScreenKeyboardTests
{
    private static (KeyboardEngine Engine, TextKeyboardTarget Text) Keyboard(params string[] layouts)
    {
        var text = new TextKeyboardTarget();
        return (new KeyboardEngine(KeyboardLayouts.Build(layouts), text), text);
    }

    private static KeyboardKey Key(KeyboardEngine engine, string normal) =>
        engine.Layout.Keys.First(k => k.Legend?.Normal == normal);

    private static KeyboardKey Key(KeyboardEngine engine, KeyKind kind) =>
        engine.Layout.Keys.First(k => k.Kind == kind);

    private static void Type(KeyboardEngine engine, string keys)
    {
        foreach (var c in keys)
            engine.Press(Key(engine, c.ToString()));
    }

    // ── Layouts ─────────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(EveryLayout))]
    public void EveryRowIsAsWideAsTheKeyboardAndNoKeysOverlap(string id)
    {
        var layout = KeyboardLayouts.Build([id, "en-US"]).First();

        Assert.Equal(5, layout.Rows);

        for (var row = 0; row < layout.Rows; row++)
        {
            var keys = layout.Keys.Where(k => k.CoversRow(row)).OrderBy(k => k.LeftOn(row)).ToList();

            Assert.Equal(0, keys[0].LeftOn(row), 3);
            Assert.Equal(15, keys[^1].Right, 3);

            for (var i = 1; i < keys.Count; i++)
                Assert.Equal(keys[i - 1].Right, keys[i].LeftOn(row), 3);
        }
    }

    public static TheoryData<string> EveryLayout() => new(KeyboardLayouts.All);

    [Theory]
    [InlineData("en-US", new[] { "en-US" })]
    [InlineData("de-DE", new[] { "de-DE", "en-US" })]
    [InlineData("fr-FR", new[] { "fr-FR", "en-US" })]
    [InlineData("pt-BR", new[] { "pt-BR", "en-US" })]
    [InlineData("uk-UA", new[] { "uk-UA", "en-US" })]
    [InlineData("ja-JP", new[] { "ja-JP-kana", "ja-JP" })]
    [InlineData("ko-KR", new[] { "ko-KR", "en-US" })]
    [InlineData("zh-CN", new[] { "en-US" })]
    public void TheKeyboardFollowsTheLanguage(string culture, string[] layouts)
    {
        var chosen = KeyboardLayouts.For(CultureInfo.GetCultureInfo(culture));

        Assert.Equal(layouts, chosen.Select(l => l.Id));

        // A key to switch layouts only when there's another
        Assert.Equal(layouts.Length > 1, chosen[0].Keys.Any(k => k.Kind == KeyKind.Layout));
    }

    [Theory]
    [InlineData("en-US", PhysicalLayout.Ansi, "q")]
    [InlineData("de-DE", PhysicalLayout.Iso, "q")]
    [InlineData("fr-FR", PhysicalLayout.Iso, "a")]
    [InlineData("uk-UA", PhysicalLayout.Iso, "й")]
    [InlineData("ja-JP", PhysicalLayout.Jis, "q")]
    [InlineData("pt-BR", PhysicalLayout.Abnt2, "q")]
    public void EachLayoutIsItsCountrysKeyboard(string id, PhysicalLayout physical, string firstLetter)
    {
        var layout = KeyboardLayouts.Build([id]).Single();

        Assert.Equal(physical, layout.Physical);
        Assert.Equal(firstLetter, layout.Keys.First(k => k.Row == 1 && k.Kind == KeyKind.Character).Legend!.Normal);

        // Enter is two rows tall everywhere but on a US keyboard
        Assert.Equal(physical == PhysicalLayout.Ansi ? 1 : 2, layout.Keys.Single(k => k.Kind == KeyKind.Enter).RowSpan);
    }

    // ── Typing ──────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ShiftIsForOneKeyCapsLockForLettersAndBackspaceDeletes()
    {
        var (keyboard, text) = Keyboard("en-US");

        Type(keyboard, "q");
        keyboard.ToggleShift();
        Type(keyboard, "w1");
        keyboard.Press(Key(keyboard, KeyKind.CapsLock));
        Type(keyboard, "e2");
        keyboard.TypeSpace();

        Assert.Equal("qW1E2 ", text.Text);

        keyboard.Backspace();
        Assert.Equal("qW1E2", text.Text);
    }

    [Fact]
    public void ShiftTwiceHoldsIt()
    {
        var (keyboard, text) = Keyboard("en-US");

        keyboard.ToggleShift();
        keyboard.ToggleShift();
        Type(keyboard, "ab");

        Assert.Equal(ModifierState.Locked, keyboard.Shift);
        Assert.Equal("AB", text.Text);
    }

    [Fact]
    public void AltGrTypesAKeysThirdCharacter()
    {
        var (keyboard, text) = Keyboard("de-DE");

        keyboard.ToggleAltGr();
        Type(keyboard, "q");
        keyboard.ToggleAltGr();
        Type(keyboard, "e");

        Assert.Equal("@€", text.Text);
        Assert.Equal(ModifierState.Off, keyboard.AltGr);
    }

    [Theory]
    [InlineData("´e", "é")]
    [InlineData("^a", "â")]
    [InlineData("´ ", "´")]
    [InlineData("^x", "^x")]
    public void ADeadKeyAccentsTheNextLetter(string keys, string typed)
    {
        var (keyboard, text) = Keyboard("de-DE");

        foreach (var c in keys)
        {
            if (c == ' ')
                keyboard.TypeSpace();
            else
                Type(keyboard, c.ToString());
        }

        Assert.Equal(typed, text.Text);
    }

    [Fact]
    public void AVoicingMarkVoicesTheKanaBeforeIt()
    {
        var (keyboard, text) = Keyboard("ja-JP-kana");

        Type(keyboard, "か゛は゜");

        Assert.Equal("がぱ", text.Text);
    }

    [Fact]
    public void JamoBuildSyllablesAsTheyreTyped()
    {
        var (keyboard, text) = Keyboard("ko-KR");

        // ㅎ ㅏ ㄴ ㄱ ㅡ ㄹ: the ㄱ after 한 starts the next syllable
        Type(keyboard, "ㅎㅏㄴㄱㅡㄹ");
        Assert.Equal("한글", text.Text);

        // Backspace takes the last syllable apart a jamo at a time
        keyboard.Backspace();
        Assert.Equal("한그", text.Text);
        keyboard.Backspace();
        Assert.Equal("한ㄱ", text.Text);
    }

    [Fact]
    public void AFinalMovesOnWhenAVowelFollows()
    {
        var (keyboard, text) = Keyboard("ko-KR");

        Type(keyboard, "ㄱㅏㄱㅏ");
        Assert.Equal("가가", text.Text);

        text.Text = string.Empty;
        keyboard.MoveCaret(0);

        // ㄹ ㄱ pair as a final; a vowel takes the ㄱ back
        Type(keyboard, "ㄷㅏㄹㄱㅣ");
        Assert.Equal("달기", text.Text);
    }

    [Fact]
    public void TheCaretMovesAndTextGoesInWhereItIs()
    {
        var (keyboard, text) = Keyboard("en-US");

        Type(keyboard, "ac");
        keyboard.MoveCaret(-1);
        Type(keyboard, "b");

        Assert.Equal("abc", text.Text);
        Assert.Equal(2, text.Caret);
    }

    [Fact]
    public void SwitchingLayoutsKeepsTheHighlightWhereItIs()
    {
        var (keyboard, _) = Keyboard("uk-UA", "en-US");

        keyboard.Point(Key(keyboard, "к"));
        keyboard.SwitchLayout();

        Assert.Equal("en-US", keyboard.Layout.Id);
        Assert.Equal("r", keyboard.Cursor.Key.Legend!.Normal);
    }

    // ── Moving ──────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void UpAndDownKeepTheColumnTheyStartedIn()
    {
        var (keyboard, _) = Keyboard("en-US");

        keyboard.Point(Key(keyboard, "t"));

        // Down to the space bar, which is wide, and back up: still over T's column, not drifted
        keyboard.Navigate(KeyDirection.Down, fromStick: false);
        keyboard.Navigate(KeyDirection.Down, fromStick: false);
        keyboard.Navigate(KeyDirection.Down, fromStick: false);
        Assert.Equal(KeyKind.Space, keyboard.Cursor.Key.Kind);

        keyboard.Navigate(KeyDirection.Up, fromStick: false);
        keyboard.Navigate(KeyDirection.Up, fromStick: false);
        keyboard.Navigate(KeyDirection.Up, fromStick: false);
        Assert.Equal("t", keyboard.Cursor.Key.Legend!.Normal);
    }

    [Fact]
    public void LeftAndRightWrapAroundARow()
    {
        var (keyboard, _) = Keyboard("en-US");

        keyboard.Point(Key(keyboard, KeyKind.Tab));
        keyboard.Navigate(KeyDirection.Left, fromStick: false);

        Assert.Equal("\\", keyboard.Cursor.Key.Legend!.Normal);
    }

    [Fact]
    public void TheTwoRowEnterIsOnBothRows()
    {
        var (keyboard, _) = Keyboard("de-DE");

        keyboard.Point(Key(keyboard, "+"));
        keyboard.Navigate(KeyDirection.Right, fromStick: false);
        Assert.Equal(KeyKind.Enter, keyboard.Cursor.Key.Kind);

        // Down stays on Enter, on its lower row, and Left from there is #
        keyboard.Navigate(KeyDirection.Down, fromStick: false);
        Assert.Equal(KeyKind.Enter, keyboard.Cursor.Key.Kind);

        keyboard.Navigate(KeyDirection.Left, fromStick: false);
        Assert.Equal("#", keyboard.Cursor.Key.Legend!.Normal);
    }

    [Fact]
    public void OffTheTopOrBottomTheHostTakesOver()
    {
        var (keyboard, _) = Keyboard("en-US");
        KeyDirection? edge = null;
        keyboard.EdgeReached += (_, direction) => edge = direction;

        keyboard.Point(Key(keyboard, "5"));
        keyboard.Navigate(KeyDirection.Up, fromStick: false);

        Assert.Equal(KeyDirection.Up, edge);
    }

    // ── Two sticks ──────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void EachHandHasARoundPointerOnItsHomeKey()
    {
        var (keyboard, _) = Keyboard("en-US");
        keyboard.SetMode(KeyboardInputMode.DualStick);

        Assert.Equal("f", keyboard.LeftHand.Key.Legend!.Normal);
        Assert.Equal("j", keyboard.RightHand.Key.Legend!.Normal);

        Assert.Equal(2, keyboard.Pointers.Count);
        Assert.Contains(keyboard.Pointers, p => p.Hand == KeyHand.Left && p.Key == keyboard.LeftHand.Key);
        Assert.Contains(keyboard.Pointers, p => p.Hand == KeyHand.Right && p.Key == keyboard.RightHand.Key);

        // Back to one cursor: no hand pointers
        keyboard.SetMode(KeyboardInputMode.Cursor);
        Assert.Empty(keyboard.Pointers);
    }

    [Fact]
    public void AStickPointsAtItsHalfLikeATouchpadAndGoesHomeWhenLetGo()
    {
        var (keyboard, _) = Keyboard("en-US");
        keyboard.SetMode(KeyboardInputMode.DualStick);

        // All the way right on the left stick: the edge of the left half, G, not into the right half
        keyboard.HandleSticks(new Vector2(1, 0), Vector2.Zero, TimeSpan.Zero);
        Assert.Equal("g", keyboard.LeftHand.Key.Legend!.Normal);

        // All the way up: the number row
        keyboard.HandleSticks(new Vector2(0, -1), Vector2.Zero, TimeSpan.Zero);
        Assert.Equal(0, keyboard.LeftHand.Row);

        // All the way left on the right stick: the right half's own left edge
        keyboard.HandleSticks(Vector2.Zero, new Vector2(-1, 0), TimeSpan.Zero);
        Assert.Equal("h", keyboard.RightHand.Key.Legend!.Normal);

        // Let go: both go home
        keyboard.HandleSticks(Vector2.Zero, Vector2.Zero, TimeSpan.Zero);
        Assert.Equal("f", keyboard.LeftHand.Key.Legend!.Normal);
        Assert.Equal("j", keyboard.RightHand.Key.Legend!.Normal);
    }

    [Fact]
    public void AStickAtRestLeavesItsHandWhereTheDPadPutIt()
    {
        var (keyboard, _) = Keyboard("en-US");
        keyboard.SetMode(KeyboardInputMode.DualStick);

        keyboard.HandleSticks(Vector2.Zero, new Vector2(0.05f, 0), TimeSpan.Zero);
        keyboard.Navigate(KeyDirection.Right, fromStick: false);
        keyboard.Navigate(KeyDirection.Down, fromStick: false);

        // The left stick moving doesn't pull the right hand back home
        keyboard.HandleSticks(new Vector2(0.5f, 0), Vector2.Zero, TimeSpan.Zero);

        var right = keyboard.Pointers.Single(p => p.Hand == KeyHand.Right);
        Assert.Equal(",", keyboard.RightHand.Key.Legend!.Normal);
        Assert.Same(keyboard.RightHand.Key, right.Key);
    }

    [Fact]
    public void AThumbRestingOnAKeysEdgeDoesntFlickerBetweenTwo()
    {
        var (keyboard, _) = Keyboard("en-US");
        keyboard.SetMode(KeyboardInputMode.DualStick);

        // Just right of the line between F and G, then just left of it
        keyboard.Touch(0, KeyHand.Left, 0.80f, 0.5f, down: true);
        Assert.Equal("g", keyboard.LeftHand.Key.Legend!.Normal);

        keyboard.Touch(0, KeyHand.Left, 0.79f, 0.5f, down: true);
        Assert.Equal("g", keyboard.LeftHand.Key.Legend!.Normal);

        // Well into F, it moves
        keyboard.Touch(0, KeyHand.Left, 0.72f, 0.5f, down: true);
        Assert.Equal("f", keyboard.LeftHand.Key.Legend!.Normal);
    }

    [Fact]
    public void EachTriggerTypesItsHandAndBothAreASpace()
    {
        var (keyboard, text) = Keyboard("en-US");
        keyboard.SetMode(KeyboardInputMode.DualStick);

        keyboard.HandleButton(PadButton.LeftTrigger, true);
        keyboard.HandleButton(PadButton.LeftTrigger, false);
        keyboard.HandleButton(PadButton.RightTrigger, true);
        keyboard.HandleButton(PadButton.RightTrigger, false);

        keyboard.HandleButton(PadButton.LeftTrigger, true);
        keyboard.HandleButton(PadButton.RightTrigger, true);
        keyboard.HandleButton(PadButton.RightTrigger, false);
        keyboard.HandleButton(PadButton.LeftTrigger, false);

        Assert.Equal("fj ", text.Text);
    }

    [Fact]
    public void BothSticksHardLeftIsBackspace()
    {
        var (keyboard, text) = Keyboard("en-US");
        text.Text = "abc";
        keyboard.SetMode(KeyboardInputMode.DualStick);

        keyboard.HandleSticks(new Vector2(-1, 0), new Vector2(-1, 0), TimeSpan.Zero);
        keyboard.HandleSticks(new Vector2(-1, 0), new Vector2(-1, 0), TimeSpan.FromMilliseconds(100));

        Assert.Equal("ab", text.Text);

        keyboard.HandleSticks(new Vector2(-1, 0), new Vector2(-1, 0), TimeSpan.FromMilliseconds(500));
        Assert.Equal("a", text.Text);
    }

    [Fact]
    public void ViewSwitchesModesAndBClosesTheKeyboard()
    {
        var (keyboard, _) = Keyboard("en-US");
        var closed = false;
        keyboard.CloseRequested += (_, _) => closed = true;

        keyboard.HandleButton(PadButton.View, true);
        Assert.Equal(KeyboardInputMode.DualStick, keyboard.Mode);

        keyboard.HandleButton(PadButton.B, true);
        Assert.True(closed);
    }

    // ── Pointers: gyro and touchpads ────────────────────────────────────────────────────────────────

    [Fact]
    public void TurningTheControllerMovesThePointerFromTheSelectedKey()
    {
        var (keyboard, _) = Keyboard("en-US");
        keyboard.Point(Key(keyboard, "g"));

        // A key's width to the left: a turn of 1/19 radian
        keyboard.AimByMotion(0, 1f / 19);

        var pointer = Assert.Single(keyboard.Pointers);
        Assert.Equal(PointerSource.Motion, pointer.Source);
        Assert.Equal("f", keyboard.Cursor.Key.Legend!.Normal);

        // Tipping it up a row
        keyboard.AimByMotion(1f / 19, 0);
        Assert.Equal("r", keyboard.Cursor.Key.Legend!.Normal);
    }

    [Fact]
    public void ThePointerStopsAtTheEdgeSoTurningBackLinesItUp()
    {
        var (keyboard, _) = Keyboard("en-US");
        keyboard.Point(Key(keyboard, "g"));

        keyboard.AimByMotion(0, 5);   // far past the left edge
        Assert.Equal(KeyKind.CapsLock, keyboard.Cursor.Key.Kind);

        keyboard.AimByMotion(0, -2f / 19);
        Assert.Equal("a", keyboard.Cursor.Key.Legend!.Normal);
    }

    [Fact]
    public void WithMotionOffTurningDoesNothing()
    {
        var (keyboard, _) = Keyboard("en-US");
        keyboard.MotionEnabled = false;
        keyboard.Point(Key(keyboard, "g"));

        keyboard.AimByMotion(0, 1);

        Assert.Empty(keyboard.Pointers);
        Assert.Equal("g", keyboard.Cursor.Key.Legend!.Normal);
    }

    [Fact]
    public void TheDPadCarriesTheMotionPointerWithIt()
    {
        var (keyboard, _) = Keyboard("en-US");
        keyboard.Point(Key(keyboard, "g"));
        keyboard.AimByMotion(0, 0.001f);

        keyboard.Navigate(KeyDirection.Right, fromStick: false);
        keyboard.AimByMotion(0, -1f / 19);

        Assert.Equal("j", keyboard.Cursor.Key.Legend!.Normal);
    }

    [Fact]
    public void OneTouchpadPointsAcrossTheWholeKeyboard()
    {
        var (keyboard, _) = Keyboard("en-US");

        keyboard.Touch(0, KeyHand.Both, 0, 0, down: true);
        Assert.Equal("`", keyboard.Cursor.Key.Legend!.Normal);

        keyboard.Touch(0, KeyHand.Both, 1, 1, down: true);
        Assert.Equal(KeyKind.CaretRight, keyboard.Cursor.Key.Kind);

        // Lifting leaves the key chosen and the pointer gone
        keyboard.Touch(0, KeyHand.Both, 1, 1, down: false);
        Assert.Empty(keyboard.Pointers);
        Assert.Equal(KeyKind.CaretRight, keyboard.Cursor.Key.Kind);
    }

    [Fact]
    public void TwoTouchpadsEachTakeAHalfAndTheTriggersTypeThem()
    {
        var (keyboard, text) = Keyboard("en-US");
        keyboard.SetMode(KeyboardInputMode.DualStick);

        // A Steam Deck's left pad at its right edge reaches only as far as the left hand's keys
        keyboard.Touch(0, KeyHand.Left, 1, 0.3f, down: true);
        keyboard.Touch(16, KeyHand.Right, 0, 0.3f, down: true);

        Assert.Equal(2, keyboard.Pointers.Count);
        Assert.Equal(KeyHand.Left, keyboard.LeftHand.Key.Hand);
        Assert.Equal("t", keyboard.LeftHand.Key.Legend!.Normal);
        Assert.Equal("y", keyboard.RightHand.Key.Legend!.Normal);

        keyboard.HandleButton(PadButton.LeftTrigger, true);
        keyboard.HandleButton(PadButton.LeftTrigger, false);
        keyboard.HandleButton(PadButton.RightTrigger, true);
        keyboard.HandleButton(PadButton.RightTrigger, false);

        Assert.Equal("ty", text.Text);
    }

    [Fact]
    public void OnePointerInTheDualStickModeChoosesForTheHandOfTheKeyUnderIt()
    {
        var (keyboard, _) = Keyboard("en-US");
        keyboard.SetMode(KeyboardInputMode.DualStick);

        keyboard.Touch(0, KeyHand.Both, 0.9f, 0.5f, down: true);

        // It moves the right hand's pointer; the left hand stays home
        Assert.Equal(KeyHand.Right, keyboard.RightHand.Key.Hand);
        Assert.NotEqual("j", keyboard.RightHand.Key.Legend?.Normal);
        Assert.Equal("f", keyboard.LeftHand.Key.Legend!.Normal);
        Assert.Equal(2, keyboard.Pointers.Count);
    }

    [Fact]
    public void PressingATouchpadTypesTheKeyUnderTheFinger()
    {
        var (keyboard, text) = Keyboard("en-US");

        keyboard.Touch(0, KeyHand.Both, 0.5f, 0.5f, down: true);
        var key = keyboard.Pointers[0].Key!;
        keyboard.HandleButton(PadButton.Touchpad, true);

        Assert.Equal(keyboard.Output(key), text.Text);
    }

    // ── The launcher's controller handling ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData(0.3f, 0f, null, null)]
    [InlineData(0.6f, 0f, null, GamepadButton.DPadRight)]
    [InlineData(0.6f, 0.65f, null, GamepadButton.DPadDown)]
    [InlineData(0.6f, 0.65f, GamepadButton.DPadRight, GamepadButton.DPadRight)]   // not a clear enough lead to turn
    [InlineData(0.4f, 0f, GamepadButton.DPadRight, GamepadButton.DPadRight)]      // held above the release point
    [InlineData(0.3f, 0f, GamepadButton.DPadRight, null)]
    public void TheStickStepsInOneDirectionWithHysteresis(float x, float y, GamepadButton? current, GamepadButton? expected)
    {
        Assert.Equal(expected, GamepadService.StickDirection(x, y, current));
    }

    [Fact]
    public void HeldDirectionsRepeatFasterTheLongerTheyreHeld()
    {
        Assert.True(GamepadService.RepeatInterval(0) > GamepadService.RepeatInterval(3));
        Assert.Equal(GamepadService.RepeatInterval(20), GamepadService.RepeatInterval(40));
    }
}
