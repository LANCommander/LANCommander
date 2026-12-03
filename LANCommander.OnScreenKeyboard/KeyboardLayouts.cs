using System.Globalization;

namespace LANCommander.OnScreenKeyboard;

/// <summary>
/// The layouts the keyboard knows, as each country's physical keyboard has them: the same rows, the
/// same stagger, the same keys where people's hands expect them. <see cref="For"/> picks the ones for
/// a culture, its own first and US English second where a password or an address needs Latin.
/// </summary>
public static class KeyboardLayouts
{
    // ── Choosing ────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The layouts for <paramref name="culture"/>, the one to start on first. Languages written in
    /// another script, or typed through an input method, add a Latin layout to switch to.
    /// </summary>
    public static IReadOnlyList<KeyboardLayout> For(CultureInfo culture)
    {
        var language = culture.TwoLetterISOLanguageName;

        string[] ids = language switch
        {
            "de" => ["de-DE", "en-US"],
            "fr" => ["fr-FR", "en-US"],
            "es" => ["es-ES", "en-US"],
            "it" => ["it-IT", "en-US"],
            "pt" => ["pt-BR", "en-US"],
            "uk" => ["uk-UA", "en-US"],
            "ja" => ["ja-JP-kana", "ja-JP"],
            "ko" => ["ko-KR", "en-US"],
            _ => ["en-US"],
        };

        return Build(ids);
    }

    /// <summary>Every layout, each on its own, for a setting that lists them.</summary>
    public static IReadOnlyList<string> All { get; } =
        ["en-US", "de-DE", "fr-FR", "es-ES", "it-IT", "pt-BR", "uk-UA", "ja-JP", "ja-JP-kana", "ko-KR"];

    /// <summary>The layouts named by <paramref name="ids"/>, in order, unknown ones left out.</summary>
    public static IReadOnlyList<KeyboardLayout> Build(IReadOnlyList<string> ids)
    {
        // A key to switch layouts only when there's another to switch to
        var switchable = ids.Count > 1;

        return ids.Select(id => Create(id, switchable)).OfType<KeyboardLayout>().ToList();
    }

    private static KeyboardLayout? Create(string id, bool switchable) => id switch
    {
        "en-US" => UnitedStates(switchable),
        "de-DE" => German(switchable),
        "fr-FR" => French(switchable),
        "es-ES" => Spanish(switchable),
        "it-IT" => Italian(switchable),
        "pt-BR" => Brazilian(switchable),
        "uk-UA" => Ukrainian(switchable),
        "ja-JP" => JapaneseLatin(switchable),
        "ja-JP-kana" => JapaneseKana(switchable),
        "ko-KR" => Korean(switchable),
        _ => null,
    };

    // ── The layouts ─────────────────────────────────────────────────────────────────────────────────
    // Each row lists its character keys left to right. A key is its unshifted character then its
    // shifted one ("1!"); a single letter shifts to its capital, a single symbol to itself.

    private static KeyboardLayout UnitedStates(bool switchable) => Build(
        "en-US", "English (US)", "EN", "en-US", PhysicalLayout.Ansi, switchable,
        [
            "`~ 1! 2@ 3# 4$ 5% 6^ 7& 8* 9( 0) -_ =+",
            "q w e r t y u i o p [{ ]} \\|",
            "a s d f g h j k l ;: '\"",
            "z x c v b n m ,< .> /?",
        ]);

    private static KeyboardLayout German(bool switchable) => Build(
        "de-DE", "Deutsch", "DE", "de-DE", PhysicalLayout.Iso, switchable,
        [
            "^° 1! 2\" 3§ 4$ 5% 6& 7/ 8( 9) 0= ß? ´`",
            "q w e r t z u i o p ü +*",
            "a s d f g h j k l ö ä #'",
            "<> y x c v b n m ,; .: -_",
        ],
        altGr: "q@ e€ 2² 3³ 7{ 8[ 9] 0} ß\\ +~ <| mµ",
        deadKeys: "^´`");

    private static KeyboardLayout French(bool switchable) => Build(
        "fr-FR", "Français", "FR", "fr-FR", PhysicalLayout.Iso, switchable,
        [
            "² &1 é2 \"3 '4 (5 -6 è7 _8 ç9 à0 )° =+",
            "a z e r t y u i o p ^¨ $£",
            "q s d f g h j k l m ù% *µ",
            "<> w x c v b n ,? ;. :/ !§",
        ],
        altGr: "é~ \"# '{ ([ -| è` _\\ ç^ à@ )] =} e€ $¤",
        deadKeys: "^¨~`");

    private static KeyboardLayout Spanish(bool switchable) => Build(
        "es-ES", "Español", "ES", "es-ES", PhysicalLayout.Iso, switchable,
        [
            "ºª 1! 2\" 3· 4$ 5% 6& 7/ 8( 9) 0= '? ¡¿",
            "q w e r t y u i o p `^ +*",
            "a s d f g h j k l ñ ´¨ çÇ",
            "<> z x c v b n m ,; .: -_",
        ],
        altGr: "º\\ 1| 2@ 3# 4~ 6¬ e€ `[ +] ´{ ç}",
        deadKeys: "`^´¨~");

    private static KeyboardLayout Italian(bool switchable) => Build(
        "it-IT", "Italiano", "IT", "it-IT", PhysicalLayout.Iso, switchable,
        [
            "\\| 1! 2\" 3£ 4$ 5% 6& 7/ 8( 9) 0= '? ì^",
            "q w e r t y u i o p èé +*",
            "a s d f g h j k l òç à° ù§",
            "<> z x c v b n m ,; .: -_",
        ],
        altGr: "è[ +] ò@ à# e€",
        altGrShifted: "è{ +}");

    private static KeyboardLayout Brazilian(bool switchable) => Build(
        "pt-BR", "Português (Brasil)", "PT", "pt-BR", PhysicalLayout.Abnt2, switchable,
        [
            "'\" 1! 2@ 3# 4$ 5% 6¨ 7& 8* 9( 0) -_ =+",
            "q w e r t y u i o p ´` [{",
            "a s d f g h j k l ç ~^ ]}",
            "\\| z x c v b n m ,< .> ;: /?",
        ],
        altGr: "1¹ 2² 3³ 4£ 5¢ 6¬ =§ [ª ]º q/ w? e° /°",
        deadKeys: "´`~^¨");

    private static KeyboardLayout Ukrainian(bool switchable) => Build(
        "uk-UA", "Українська", "УКР", "uk-UA", PhysicalLayout.Iso, switchable,
        [
            "'₴ 1! 2\" 3№ 4; 5% 6: 7? 8* 9( 0) -_ =+",
            "й ц у к е н г ш щ з х ї",
            "ф і в а п р о л д ж є \\/",
            "ґ я ч с м и т ь б ю .,",
        ],
        altGr: "гґ '`");

    private static KeyboardLayout JapaneseLatin(bool switchable) => Build(
        "ja-JP", "日本語 (英数)", "英数", "ja-JP", PhysicalLayout.Jis, switchable,
        [
            "1! 2\" 3# 4$ 5% 6& 7' 8( 9) 0 -= ^~ ¥|",
            "q w e r t y u i o p @` [{",
            "a s d f g h j k l ;+ :* ]}",
            "z x c v b n m ,< .> /? \\_",
        ]);

    // Kana typed directly, the way a JIS keyboard's kana legends go: ゛ and ゜ voice the kana before
    // them (か then ゛ is が). There's no conversion to kanji; that takes an input method.
    private static KeyboardLayout JapaneseKana(bool switchable) => Build(
        "ja-JP-kana", "日本語 (かな)", "かな", "ja-JP", PhysicalLayout.Jis, switchable,
        [
            "ぬ ふ あぁ うぅ えぇ おぉ やゃ ゆゅ よょ わを ほ へ ー",
            "た て いぃ す か ん な に ら せ ゛ ゜「",
            "ち と し は き く ま の り れ け む」",
            "つっ さ そ ひ こ み も ね、 る。 め・ ろ",
        ]);

    // Dubeolsik, the standard Korean layout, on a US keyboard: consonants on the left hand, vowels on
    // the right, assembled into syllables as they're typed
    private static KeyboardLayout Korean(bool switchable) => Build(
        "ko-KR", "한국어", "한", "ko-KR", PhysicalLayout.Ansi, switchable,
        [
            "`~ 1! 2@ 3# 4$ 5% 6^ 7& 8* 9( 0) -_ =+",
            "ㅂㅃ ㅈㅉ ㄷㄸ ㄱㄲ ㅅㅆ ㅛ ㅕ ㅑ ㅐㅒ ㅔㅖ [{ ]} \\|",
            "ㅁ ㄴ ㅇ ㄹ ㅎ ㅗ ㅓ ㅏ ㅣ ;: '\"",
            "ㅋ ㅌ ㅊ ㅍ ㅠ ㅜ ㅡ ,< .> /?",
        ],
        composition: Composition.Hangul);

    // ── Building one ────────────────────────────────────────────────────────────────────────────────

    // The keys each row has, and how many of them the left hand types (touch typing's split: 6 and T,
    // G, B on the left)
    private static readonly IReadOnlyDictionary<PhysicalLayout, (int[] Counts, int[] Left)> Shapes = new Dictionary<PhysicalLayout, (int[], int[])>
    {
        [PhysicalLayout.Ansi] = ([13, 13, 11, 10], [7, 5, 5, 5]),
        [PhysicalLayout.Iso] = ([13, 12, 12, 11], [7, 5, 5, 6]),
        [PhysicalLayout.Jis] = ([13, 12, 12, 11], [6, 5, 5, 5]),
        [PhysicalLayout.Abnt2] = ([13, 12, 12, 12], [7, 5, 5, 6]),
    };

    private const double Width = 15;

    private static KeyboardLayout Build(string id, string name, string shortName, string culture, PhysicalLayout physical, bool switchable,
        string[] rows, string altGr = "", string altGrShifted = "", string deadKeys = "", Composition composition = Composition.Standard)
    {
        var cultureInfo = CultureInfo.GetCultureInfo(culture);
        var (counts, left) = Shapes[physical];
        var third = Pairs(altGr);
        var thirdShifted = Pairs(altGrShifted);

        var legends = rows.Select((row, index) =>
        {
            var keys = row.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(token => Legend(token, cultureInfo, third, thirdShifted)).ToList();

            if (keys.Count != counts[index])
                throw new InvalidOperationException($"{id} row {index} has {keys.Count} keys; a {physical} keyboard has {counts[index]}");

            return keys;
        }).ToList();

        var keysOut = new List<KeyboardKey>();

        void Add(KeyboardKey key, KeyHand hand)
        {
            key.Hand = hand;
            keysOut.Add(key);
        }

        void Characters(int row, double x, IReadOnlyList<KeyLegend> row0, double lastWidth = 1)
        {
            for (var i = 0; i < row0.Count; i++)
            {
                var width = i == row0.Count - 1 ? lastWidth : 1;
                Add(new KeyboardKey(KeyKind.Character, row, x, width, row0[i]), i < left[row] ? KeyHand.Left : KeyHand.Right);
                x += width;
            }
        }

        var twoRowEnter = physical != PhysicalLayout.Ansi;

        // Row 0: the number row. JIS starts with 半角/全角, which is the layout switch there.
        if (physical == PhysicalLayout.Jis)
        {
            if (switchable)
                Add(new KeyboardKey(KeyKind.Layout, 0, 0, 1), KeyHand.Left);

            Characters(0, 1, legends[0]);
            Add(new KeyboardKey(KeyKind.Backspace, 0, 14, 1), KeyHand.Right);
        }
        else
        {
            Characters(0, 0, legends[0]);
            Add(new KeyboardKey(KeyKind.Backspace, 0, 13, 2), KeyHand.Right);
        }

        // Row 1
        Add(new KeyboardKey(KeyKind.Tab, 1, 0, 1.5), KeyHand.Left);
        Characters(1, 1.5, legends[1], lastWidth: twoRowEnter ? 1 : 1.5);

        // Row 2, and Enter: one row on ANSI, two everywhere else (wider at the top)
        Add(new KeyboardKey(KeyKind.CapsLock, 2, 0, 1.75), KeyHand.Left);
        Characters(2, 1.75, legends[2]);

        if (twoRowEnter)
            Add(new KeyboardKey(KeyKind.Enter, 1, 13.75, 1.25, rowSpan: 2) { UpperOverhang = 0.25 }, KeyHand.Right);
        else
            Add(new KeyboardKey(KeyKind.Enter, 2, 12.75, 2.25), KeyHand.Right);

        // Row 3: the Shifts around the bottom letters
        var leftShift = physical switch
        {
            PhysicalLayout.Ansi or PhysicalLayout.Jis => 2.25,
            _ => 1.25,
        };

        Add(new KeyboardKey(KeyKind.Shift, 3, 0, leftShift), KeyHand.Left);
        Characters(3, leftShift, legends[3]);
        var rightShiftX = leftShift + legends[3].Count;
        Add(new KeyboardKey(KeyKind.Shift, 3, rightShiftX, Width - rightShiftX), KeyHand.Right);

        // Row 4: the layout switch, the space bar, AltGr where there's a third level, and the caret
        var x = 0.0;

        if (switchable && physical != PhysicalLayout.Jis)
        {
            Add(new KeyboardKey(KeyKind.Layout, 4, x, 2), KeyHand.Left);
            x += 2;
        }

        var hasAltGr = third.Count > 0;
        var space = Width - x - (hasAltGr ? 2 : 0) - 3;

        Add(new KeyboardKey(KeyKind.Space, 4, x, space), KeyHand.Both);
        x += space;

        if (hasAltGr)
        {
            Add(new KeyboardKey(KeyKind.AltGr, 4, x, 2), KeyHand.Right);
            x += 2;
        }

        Add(new KeyboardKey(KeyKind.CaretLeft, 4, x, 1.5), KeyHand.Right);
        Add(new KeyboardKey(KeyKind.CaretRight, 4, x + 1.5, 1.5), KeyHand.Right);

        return new KeyboardLayout(id, name, shortName, cultureInfo, physical, keysOut, deadKeys, composition);
    }

    private static KeyLegend Legend(string token, CultureInfo culture, IReadOnlyDictionary<string, string> altGr, IReadOnlyDictionary<string, string> altGrShifted)
    {
        var elements = TextElements(token);
        var normal = elements[0];

        var shifted = elements.Count > 1
            ? elements[1]
            : char.IsLetter(normal, 0) ? normal.ToUpper(culture) : normal;

        return new KeyLegend(normal, shifted, altGr.GetValueOrDefault(normal), altGrShifted.GetValueOrDefault(normal));
    }

    /// <summary>"q@ e€" as q → @, e → €: a key's unshifted character, then what AltGr makes it.</summary>
    private static IReadOnlyDictionary<string, string> Pairs(string spec)
    {
        var pairs = new Dictionary<string, string>();

        foreach (var token in spec.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var elements = TextElements(token);
            pairs[elements[0]] = elements[1];
        }

        return pairs;
    }

    private static List<string> TextElements(string text)
    {
        var elements = new List<string>();
        var enumerator = StringInfo.GetTextElementEnumerator(text);

        while (enumerator.MoveNext())
            elements.Add(enumerator.GetTextElement());

        return elements;
    }
}
