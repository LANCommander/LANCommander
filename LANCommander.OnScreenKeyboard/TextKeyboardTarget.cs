namespace LANCommander.OnScreenKeyboard;

/// <summary>A line of text with a caret, for a field the keyboard fills in: a search, a passphrase.</summary>
public sealed class TextKeyboardTarget : IKeyboardTarget
{
    private string _text = string.Empty;
    private int _caret;

    public TextKeyboardTarget(string? text = null)
    {
        _text = text ?? string.Empty;
        _caret = _text.Length;
    }

    public string Text
    {
        get => _text;
        set
        {
            _text = value ?? string.Empty;
            _caret = _text.Length;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Where the caret is, in characters from the start.</summary>
    public int Caret => _caret;

    /// <summary>The text or the caret changed.</summary>
    public event EventHandler? Changed;

    /// <summary>Enter.</summary>
    public event EventHandler? Submitted;

    public void Insert(string text)
    {
        _text = _text.Insert(_caret, text);
        _caret += text.Length;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Backspace(int count = 1)
    {
        count = Math.Min(count, _caret);

        if (count <= 0)
            return;

        _text = _text.Remove(_caret - count, count);
        _caret -= count;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void MoveCaret(int delta)
    {
        var caret = Math.Clamp(_caret + delta, 0, _text.Length);

        if (caret == _caret)
            return;

        _caret = caret;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Submit() => Submitted?.Invoke(this, EventArgs.Empty);

    /// <summary>A single line has nowhere to tab to.</summary>
    public void Tab() { }
}
