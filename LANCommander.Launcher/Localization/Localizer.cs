using System.Globalization;
using System.Resources;

namespace LANCommander.Launcher.Localization;

/// <summary>
/// Looks up the launcher's user-facing strings in <c>Resources/Strings.resx</c> and its per-culture
/// satellites (<c>Strings.de.resx</c>, <c>Strings.ja.resx</c>, …). Lookups use
/// <see cref="CultureInfo.CurrentUICulture"/>, which <see cref="ApplyCulture"/> sets from the
/// launcher's settings at startup, and fall back through the culture's parents to English.
/// </summary>
/// <remarks>
/// Keys are dotted by area (<c>Authentication.Login.Password.Placeholder</c>), and a source
/// generator makes each one a constant of <see cref="Strings"/>, so code passes
/// <c>Strings.Authentication.Login.Password.Placeholder</c> rather than spelling the key out.
/// </remarks>
public static class Localizer
{
    /// <summary>The culture used when settings name none, or one that can't be resolved.</summary>
    public const string DefaultCulture = "en-US";

    /// <summary>The cultures the launcher ships translations for, in the order Settings lists them.</summary>
    public static readonly IReadOnlyList<string> SupportedCultures =
    [
        "en-US", "de", "es", "fr", "it", "pt-BR", "nl", "ja", "zh", "ko", "uk"
    ];

    public static ResourceManager ResourceManager { get; } = new(typeof(Strings));

    /// <summary>
    /// Returns the localized string for <paramref name="key"/>, one of the <see cref="Strings"/>
    /// constants, formatted with <paramref name="args"/> when any are given. A key with no resource
    /// returns the key itself, so a missing string shows up on screen rather than as a blank.
    /// </summary>
    public static string Localize(string key, params object?[] args)
    {
        var format = ResourceManager.GetString(key, CultureInfo.CurrentUICulture) ?? key;

        return args.Length == 0 ? format : string.Format(CultureInfo.CurrentCulture, format, args);
    }

    /// <summary>
    /// Makes <paramref name="cultureName"/> the culture for this process and every thread it starts.
    /// Call before any window is created; text already on screen keeps the language it was made in.
    /// </summary>
    public static CultureInfo ApplyCulture(string? cultureName)
    {
        CultureInfo culture;

        try
        {
            culture = CultureInfo.GetCultureInfo(string.IsNullOrWhiteSpace(cultureName) ? DefaultCulture : cultureName);
        }
        catch (CultureNotFoundException)
        {
            culture = CultureInfo.GetCultureInfo(DefaultCulture);
        }

        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;

        return culture;
    }
}
