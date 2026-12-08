using System.Globalization;

namespace LANCommander.OnScreenKeyboard;

/// <summary>What a key does.</summary>
public enum KeyKind
{
    /// <summary>Types its legend for the current level.</summary>
    Character,
    Backspace,
    Tab,
    CapsLock,
    Shift,
    Enter,
    Space,
    /// <summary>The third level: €, @, { on European layouts.</summary>
    AltGr,
    /// <summary>The next of the keyboard's layouts: Latin from Ukrainian, kana from 英数.</summary>
    Layout,
    CaretLeft,
    CaretRight,
}

/// <summary>Which hand types a key, for the dual-stick mode: each stick has its own half.</summary>
public enum KeyHand { Left, Right, Both }

/// <summary>The shape of a physical keyboard: where its rows start and end, and which keys it has.</summary>
public enum PhysicalLayout
{
    /// <summary>US: a wide left Shift, a one-row Enter, backslash above it.</summary>
    Ansi,
    /// <summary>Europe: a short left Shift with an extra key beside it, a two-row Enter.</summary>
    Iso,
    /// <summary>Japan: ¥ and _ keys, a two-row Enter, 半角/全角 where Esc's neighbour is.</summary>
    Jis,
    /// <summary>Brazil: ISO with a further key beside the right Shift.</summary>
    Abnt2,
}

/// <summary>What a character key types at each level. A level the key doesn't have is null.</summary>
public sealed record KeyLegend(string Normal, string? Shifted, string? AltGr = null, string? AltGrShifted = null)
{
    /// <summary>A letter: Caps Lock types its shifted form, and the cap shows only the capital.</summary>
    public bool IsLetter => Shifted != null && Shifted != Normal && Shifted == Normal.ToUpperInvariant() && char.IsLetter(Normal, 0);
}

/// <summary>A key on the keyboard, in key units (1 is a letter key's width) from the top left.</summary>
public sealed class KeyboardKey
{
    internal KeyboardKey(KeyKind kind, int row, double x, double width, KeyLegend? legend = null, int rowSpan = 1)
    {
        Kind = kind;
        Row = row;
        X = x;
        Width = width;
        Legend = legend;
        RowSpan = rowSpan;
    }

    public KeyKind Kind { get; }

    public KeyLegend? Legend { get; }

    /// <summary>The row it's on, the number row being 0.</summary>
    public int Row { get; }

    /// <summary>Rows it covers: 2 for the ISO and JIS Enter.</summary>
    public int RowSpan { get; }

    public double X { get; }

    public double Width { get; }

    /// <summary>For the two-row Enter: its upper part reaches further left, by this much.</summary>
    public double UpperOverhang { get; internal set; }

    public KeyHand Hand { get; internal set; }

    /// <summary>Its position in the layout's list of keys.</summary>
    public int Index { get; internal set; }

    public double Right => X + Width;

    public double CenterX => X + Width / 2;

    public bool CoversRow(int row) => row >= Row && row < Row + RowSpan;

    /// <summary>The left edge on <paramref name="row"/>, for a key whose rows differ in width.</summary>
    public double LeftOn(int row) => row == Row && UpperOverhang > 0 ? X - UpperOverhang : X;

    public override string ToString() => Kind == KeyKind.Character ? Legend!.Normal : Kind.ToString();
}

/// <summary>How a layout turns keys into text beyond typing each one.</summary>
public enum Composition
{
    /// <summary>Dead keys (´ then e is é) and kana voicing marks.</summary>
    Standard,
    /// <summary>Hangul: jamo assembled into syllables as they're typed.</summary>
    Hangul,
}

/// <summary>
/// A keyboard layout: a physical shape and the legends on its keys. The same physical keyboard can
/// carry more than one (Ukrainian and Latin, kana and 英数), and the keyboard switches among them.
/// </summary>
public sealed class KeyboardLayout
{
    internal KeyboardLayout(string id, string name, string shortName, CultureInfo culture, PhysicalLayout physical,
        IReadOnlyList<KeyboardKey> keys, string deadKeys, Composition composition)
    {
        Id = id;
        Name = name;
        ShortName = shortName;
        Culture = culture;
        Physical = physical;
        Keys = keys;
        DeadKeys = deadKeys;
        Composition = composition;
        HasAltGr = keys.Any(k => k.Kind == KeyKind.AltGr);

        for (var i = 0; i < keys.Count; i++)
            keys[i].Index = i;
    }

    /// <summary>A stable name: "de-DE", "ja-JP-kana".</summary>
    public string Id { get; }

    /// <summary>In its own language, for the space bar: "Deutsch", "日本語 (かな)".</summary>
    public string Name { get; }

    /// <summary>For the key that switches to it: "DE", "かな", "한".</summary>
    public string ShortName { get; }

    public CultureInfo Culture { get; }

    public PhysicalLayout Physical { get; }

    public IReadOnlyList<KeyboardKey> Keys { get; }

    /// <summary>Characters that wait for the next key to combine with (´ ` ^ ¨ ~).</summary>
    public string DeadKeys { get; }

    public Composition Composition { get; }

    public bool HasAltGr { get; }

    /// <summary>How many key units wide, and how many rows tall.</summary>
    public double Width => Keys.Max(k => k.Right);

    public int Rows => Keys.Max(k => k.Row + k.RowSpan);

    public override string ToString() => Id;
}
