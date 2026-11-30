using Avalonia.Markup.Xaml;

namespace LANCommander.Launcher.Localization;

/// <summary>
/// Puts a localized string from <c>Resources/Strings.resx</c> into XAML:
/// <c>Text="{Localize Settings.Title}"</c>. The string is resolved once, when the view is created,
/// in the culture the launcher started with.
/// </summary>
/// <remarks>
/// The build checks every key given to it against Strings.resx (the project sets
/// <c>LocalizationMarkupExtension</c> for the resource keys generator), so a misspelled key fails
/// the build rather than showing on screen.
/// </remarks>
public class LocalizeExtension : MarkupExtension
{
    public LocalizeExtension()
    {
    }

    public LocalizeExtension(string key)
    {
        Key = key;
    }

    /// <summary>The resource name in <c>Strings.resx</c>.</summary>
    public string Key { get; set; } = string.Empty;

    public override object ProvideValue(IServiceProvider serviceProvider) => Localizer.Localize(Key);
}
