using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Resources;
using System.Text.RegularExpressions;
using LANCommander.Launcher.Localization;
using LANCommander.Launcher.Resources;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>
/// Keeps Resources/Strings.resx, its translations and the code that looks strings up in agreement.
/// The build checks the XAML's keys and the compiler checks the constants code passes; these cover
/// what neither can see.
/// </summary>
public partial class LocalizationTests
{
    [GeneratedRegex(@"\bLocalize\(\s*""([^""]*)""")]
    private static partial Regex LiteralKeyPattern();

    [GeneratedRegex(@"\{(\d+)(?:[,:][^}]*)?\}")]
    private static partial Regex PlaceholderPattern();

    private static Dictionary<string, string> ReadStrings(CultureInfo culture)
    {
        // The neutral strings are filed under NeutralResourcesLanguage ("en"), not the invariant culture,
        // so only the invariant lookup may fall back; a satellite must be read on its own.
        var set = Localizer.ResourceManager.GetResourceSet(culture, createIfNotExists: true,
            tryParents: Equals(culture, CultureInfo.InvariantCulture));

        Assert.NotNull(set);

        return set.Cast<DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string)e.Value!);
    }

    private static HashSet<int> Placeholders(string format) =>
        PlaceholderPattern().Matches(format).Select(m => int.Parse(m.Groups[1].Value)).ToHashSet();

    public static TheoryData<string> TranslatedCultures()
    {
        var data = new TheoryData<string>();

        foreach (var culture in Localizer.SupportedCultures.Where(c => c != Localizer.DefaultCulture))
            data.Add(culture);

        return data;
    }

    /// <summary>The generated constants, by key, with the path of nested classes each one is under.</summary>
    private static Dictionary<string, string> GeneratedConstants()
    {
        var constants = new Dictionary<string, string>();

        void Collect(Type type, string path)
        {
            foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral))
                constants[(string)field.GetRawConstantValue()!] = path + field.Name;

            foreach (var nested in type.GetNestedTypes())
                Collect(nested, path + nested.Name + ".");
        }

        Collect(typeof(Strings), string.Empty);

        return constants;
    }

    [Fact]
    public void EveryStringHasAConstantNamedAfterItsKey()
    {
        var neutral = ReadStrings(CultureInfo.InvariantCulture);
        var constants = GeneratedConstants();

        Assert.Empty(neutral.Keys.Except(constants.Keys));
        Assert.Empty(constants.Keys.Except(neutral.Keys));

        // Strings.Authentication.Login.Password.Placeholder holds "Authentication.Login.Password.Placeholder"
        Assert.All(constants, constant => Assert.Equal(constant.Key, constant.Value));
    }

    [Fact]
    public void CodePassesKeysAsConstants()
    {
        var projectDirectory = FindProjectDirectory();
        var literals = new List<string>();

        foreach (var file in Directory.EnumerateFiles(projectDirectory, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}bin") || file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
                continue;

            foreach (Match match in LiteralKeyPattern().Matches(File.ReadAllText(file)))
                literals.Add($"{Path.GetRelativePath(projectDirectory, file)}: \"{match.Groups[1].Value}\"");
        }

        Assert.True(literals.Count == 0,
            "Pass a Strings constant to Localize, so the compiler checks the key:\n" + string.Join("\n", literals));
    }

    [Theory]
    [MemberData(nameof(TranslatedCultures))]
    public void TranslationsMatchTheNeutralStrings(string cultureName)
    {
        var neutral = ReadStrings(CultureInfo.InvariantCulture);
        // A regional culture (pt-BR) is served by its parent's satellite (pt), as ResourceManager would
        var culture = CultureInfo.GetCultureInfo(cultureName);

        while (!Equals(culture.Parent, CultureInfo.InvariantCulture)
               && Localizer.ResourceManager.GetResourceSet(culture, createIfNotExists: true, tryParents: false) == null)
            culture = culture.Parent;

        var translated = ReadStrings(culture);

        var problems = new List<string>();

        foreach (var (key, value) in translated)
        {
            if (!neutral.TryGetValue(key, out var english))
                problems.Add($"{key}: not in Strings.resx");
            else if (!Placeholders(english).SetEquals(Placeholders(value)))
                problems.Add($"{key}: placeholders differ from \"{english}\"");
        }

        foreach (var key in neutral.Keys.Where(k => !translated.ContainsKey(k)))
            problems.Add($"{key}: untranslated");

        Assert.True(problems.Count == 0, $"Strings.{cultureName}.resx:\n" + string.Join("\n", problems));
    }

    [Fact]
    public void FallsBackThroughParentCultures()
    {
        var previous = CultureInfo.CurrentUICulture;

        try
        {
            // pt-BR has no satellite of its own; it should land on Strings.pt.resx, not English
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("pt-BR");
            var portuguese = Localizer.ResourceManager.GetString(Strings.Common.Actions.Cancel, CultureInfo.GetCultureInfo("pt"));

            Assert.NotEqual("Cancel", portuguese);
            Assert.Equal(portuguese, Localizer.Localize(Strings.Common.Actions.Cancel));

            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-GB");
            Assert.Equal("Cancel", Localizer.Localize(Strings.Common.Actions.Cancel));

            const string missing = "No.Such.Key";
            Assert.Equal(missing, Localizer.Localize(missing));
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    private static string FindProjectDirectory()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "LANCommander.Launcher");

            if (File.Exists(Path.Combine(candidate, "LANCommander.Launcher.csproj")))
                return candidate;
        }

        throw new DirectoryNotFoundException("Couldn't find the LANCommander.Launcher project above " + AppContext.BaseDirectory);
    }
}
