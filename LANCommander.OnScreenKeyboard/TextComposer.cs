using System.Text;

namespace LANCommander.OnScreenKeyboard;

/// <summary>
/// Where the keyboard's text goes: a text box in the launcher, or keystrokes sent to a game. Edits are
/// made where the caret is, as a keyboard's would be.
/// </summary>
public interface IKeyboardTarget
{
    void Insert(string text);

    void Backspace(int count = 1);

    /// <summary>Moves the caret <paramref name="delta"/> characters, left for negative.</summary>
    void MoveCaret(int delta);

    /// <summary>Enter: send a chat line, confirm a field.</summary>
    void Submit();

    void Tab();
}

/// <summary>
/// Turns what's typed into text, for layouts where a key doesn't simply type itself: a dead key waits
/// for the letter it accents, a kana voicing mark changes the kana before it, Hangul jamo build up a
/// syllable. Text it's still working on is already in the target and is replaced as it changes, so
/// it shows as it's typed, in a text box or a game.
/// </summary>
public abstract class TextComposer
{
    public static TextComposer For(KeyboardLayout layout) => layout.Composition switch
    {
        Composition.Hangul => new HangulComposer(),
        _ => new StandardComposer(layout.DeadKeys),
    };

    /// <summary>Types <paramref name="text"/>, a key's output.</summary>
    public abstract void Type(string text, IKeyboardTarget target);

    /// <summary>Removes the last thing typed: a jamo from a syllable being built, otherwise a character.</summary>
    public abstract void Backspace(IKeyboardTarget target);

    /// <summary>Settles what's being built as it is: the caret moved, Enter, a layout switch.</summary>
    public abstract void Commit(IKeyboardTarget target);

    /// <summary>A dead key waiting for its letter, for the keyboard to show it held; null when none.</summary>
    public virtual string? Pending => null;
}

/// <summary>Dead keys (´ then e types é) and kana voicing (か then ゛ types が).</summary>
internal sealed class StandardComposer(string deadKeys) : TextComposer
{
    private string? _pending;
    private string? _last;

    // Each dead key's combining mark
    private static readonly Dictionary<string, char> Marks = new()
    {
        ["´"] = '́', ["`"] = '̀', ["^"] = '̂', ["¨"] = '̈', ["~"] = '̃',
    };

    // The kana voicing marks, typed on their own, and the combining marks they stand for
    private static readonly Dictionary<string, char> KanaMarks = new()
    {
        ["゛"] = '゙', ["゜"] = '゚',
    };

    public override string? Pending => _pending;

    public override void Type(string text, IKeyboardTarget target)
    {
        if (deadKeys.Contains(text, StringComparison.Ordinal) && Marks.ContainsKey(text))
        {
            // A second dead key: the first types as itself
            if (_pending != null)
                Emit(_pending, target);

            _pending = text;
            return;
        }

        if (_pending != null)
        {
            var dead = _pending;
            _pending = null;

            // A space after a dead key types the accent alone
            if (text == " ")
            {
                Emit(dead, target);
                return;
            }

            if (Combine(text, Marks[dead]) is { } combined)
            {
                Emit(combined, target);
                return;
            }

            Emit(dead, target);
        }

        if (KanaMarks.TryGetValue(text, out var kanaMark) && _last != null && Combine(_last, kanaMark) is { } voiced)
        {
            target.Backspace();
            Emit(voiced, target);
            return;
        }

        Emit(text, target);
    }

    public override void Backspace(IKeyboardTarget target)
    {
        if (_pending != null)
        {
            _pending = null;
            return;
        }

        _last = null;
        target.Backspace();
    }

    public override void Commit(IKeyboardTarget target)
    {
        if (_pending != null)
            Emit(_pending, target);

        _pending = null;
        _last = null;
    }

    private void Emit(string text, IKeyboardTarget target)
    {
        target.Insert(text);
        _last = text;
    }

    /// <summary><paramref name="text"/> with <paramref name="mark"/> as one character, or null when there's no such character.</summary>
    internal static string? Combine(string text, char mark)
    {
        var combined = (text + mark).Normalize(NormalizationForm.FormC);

        return combined.Length == text.Length ? combined : null;
    }
}

/// <summary>
/// Hangul on Dubeolsik: an initial consonant, a vowel and a final consonant make a syllable as they're
/// typed. A vowel after a final takes it as the next syllable's initial (각 then ㅏ is 가가), two
/// vowels or two finals that pair make one (ㅗ ㅏ is ㅘ, ㄹ ㄱ is ㄺ), and Backspace takes a syllable
/// apart a jamo at a time.
/// </summary>
internal sealed class HangulComposer : TextComposer
{
    private const string Initials = "ㄱㄲㄴㄷㄸㄹㅁㅂㅃㅅㅆㅇㅈㅉㅊㅋㅌㅍㅎ";
    private const string Medials = "ㅏㅐㅑㅒㅓㅔㅕㅖㅗㅘㅙㅚㅛㅜㅝㅞㅟㅠㅡㅢㅣ";
    private const string Finals = "\0ㄱㄲㄳㄴㄵㄶㄷㄹㄺㄻㄼㄽㄾㄿㅀㅁㅂㅄㅅㅆㅇㅈㅊㅋㅌㅍㅎ";

    private static readonly Dictionary<(char, char), char> PairedMedials = new()
    {
        [('ㅗ', 'ㅏ')] = 'ㅘ', [('ㅗ', 'ㅐ')] = 'ㅙ', [('ㅗ', 'ㅣ')] = 'ㅚ',
        [('ㅜ', 'ㅓ')] = 'ㅝ', [('ㅜ', 'ㅔ')] = 'ㅞ', [('ㅜ', 'ㅣ')] = 'ㅟ',
        [('ㅡ', 'ㅣ')] = 'ㅢ',
    };

    private static readonly Dictionary<(char, char), char> PairedFinals = new()
    {
        [('ㄱ', 'ㅅ')] = 'ㄳ', [('ㄴ', 'ㅈ')] = 'ㄵ', [('ㄴ', 'ㅎ')] = 'ㄶ',
        [('ㄹ', 'ㄱ')] = 'ㄺ', [('ㄹ', 'ㅁ')] = 'ㄻ', [('ㄹ', 'ㅂ')] = 'ㄼ', [('ㄹ', 'ㅅ')] = 'ㄽ',
        [('ㄹ', 'ㅌ')] = 'ㄾ', [('ㄹ', 'ㅍ')] = 'ㄿ', [('ㄹ', 'ㅎ')] = 'ㅀ', [('ㅂ', 'ㅅ')] = 'ㅄ',
    };

    /// <summary>The syllable being built: each step of it, so Backspace can go back one.</summary>
    private readonly List<Syllable> _steps = new();

    private readonly record struct Syllable(char? Initial, char? Medial, char? Final)
    {
        public string Text
        {
            get
            {
                if (Initial is { } i && Medial is { } m)
                {
                    var final = Final is { } f ? Finals.IndexOf(f) : 0;
                    return ((char)(0xAC00 + (Initials.IndexOf(i) * 21 + Medials.IndexOf(m)) * 28 + final)).ToString();
                }

                return (Initial ?? Medial)?.ToString() ?? string.Empty;
            }
        }
    }

    private Syllable? Current => _steps.Count > 0 ? _steps[^1] : null;

    public override void Type(string text, IKeyboardTarget target)
    {
        if (text.Length != 1 || !IsJamo(text[0]))
        {
            Commit(target);
            target.Insert(text);
            return;
        }

        var jamo = text[0];
        var current = Current;
        var shown = current?.Text;

        if (Medials.Contains(jamo))
            Vowel(jamo, current, target, shown);
        else
            Consonant(jamo, current, target, shown);
    }

    private void Consonant(char jamo, Syllable? current, IKeyboardTarget target, string? shown)
    {
        if (current is { Initial: not null, Medial: not null } s)
        {
            if (s.Final == null && Finals.Contains(jamo))
            {
                Replace(target, shown, s with { Final = jamo });
                return;
            }

            if (s.Final is { } final && PairedFinals.TryGetValue((final, jamo), out var paired))
            {
                Replace(target, shown, s with { Final = paired });
                return;
            }
        }

        Start(target, new Syllable(jamo, null, null));
    }

    private void Vowel(char jamo, Syllable? current, IKeyboardTarget target, string? shown)
    {
        switch (current)
        {
            case { Initial: not null, Medial: null } s:
                Replace(target, shown, s with { Medial = jamo });
                return;

            case { Medial: { } medial, Final: null } s when PairedMedials.TryGetValue((medial, jamo), out var paired):
                Replace(target, shown, s with { Medial = paired });
                return;

            case { Initial: not null, Medial: not null, Final: { } final } s:
            {
                // The final moves on to start the next syllable; a paired final gives up its second half
                var split = PairedFinals.FirstOrDefault(p => p.Value == final);
                var (kept, moved) = split.Value == final ? (split.Key.Item1, split.Key.Item2) : ((char?)null, final);

                var settled = s with { Final = kept };
                target.Backspace(shown!.Length);
                target.Insert(settled.Text);

                _steps.Clear();
                _steps.Add(new Syllable(moved, null, null));
                Replace(target, null, new Syllable(moved, jamo, null));
                return;
            }
        }

        Start(target, new Syllable(null, jamo, null));
    }

    /// <summary>Settles the syllable being built and starts another with <paramref name="first"/>.</summary>
    private void Start(IKeyboardTarget target, Syllable first)
    {
        _steps.Clear();
        Replace(target, null, first);
    }

    private void Replace(IKeyboardTarget target, string? shown, Syllable next)
    {
        if (!string.IsNullOrEmpty(shown))
            target.Backspace(shown.Length);

        _steps.Add(next);
        target.Insert(next.Text);
    }

    public override void Backspace(IKeyboardTarget target)
    {
        if (Current is not { } current)
        {
            target.Backspace();
            return;
        }

        target.Backspace(current.Text.Length);
        _steps.RemoveAt(_steps.Count - 1);

        if (Current is { } previous)
            target.Insert(previous.Text);
    }

    public override void Commit(IKeyboardTarget target) => _steps.Clear();

    private static bool IsJamo(char c) => c is >= 'ㄱ' and <= 'ㅣ';
}
