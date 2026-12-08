using Microsoft.CodeAnalysis;
using Shouldly;
using static LANCommander.Localization.SourceGenerators.Tests.GeneratorHarness;

namespace LANCommander.Localization.SourceGenerators.Tests;

public class ResourceKeysGeneratorTests
{
    private const string StringsType = "MyPlugin.Resources.Strings";

    [Fact]
    public void GroupsKeysIntoNestedClassesByTheirDots()
    {
        var result = new GeneratorHarness()
            .WithFile("Resources/Strings.resx", Resx(
                ("Authentication.Login.Password.Placeholder", "Enter your password"),
                ("Authentication.Login.Password.Label", "Password"),
                ("Greeting", "Hello")))
            .Run();

        result.GeneratorDiagnostics.ShouldBeEmpty();
        result.CompilerErrors.ShouldBeEmpty();

        result.Constant(StringsType, "Authentication.Login.Password.Placeholder").ShouldBe("Authentication.Login.Password.Placeholder");
        result.Constant(StringsType, "Authentication.Login.Password.Label").ShouldBe("Authentication.Login.Password.Label");
        result.Constant(StringsType, "Greeting").ShouldBe("Greeting");
    }

    [Fact]
    public void NamesTheTypeTheBuildEmbedsTheResourcesUnder()
    {
        var result = new GeneratorHarness()
            .WithFile("Resources/Text/Messages.resx", Resx(("Hello", "Hello")))
            .WithFile("Strings.resx", Resx(("Hello", "Hello")))
            .Run();

        result.Type("MyPlugin.Resources.Text.Messages").ShouldNotBeNull();
        result.Type("MyPlugin.Strings").ShouldNotBeNull();
    }

    [Fact]
    public void GeneratesAPublicTypeForIStringLocalizerWhenTheProjectDeclaresNone()
    {
        var result = new GeneratorHarness()
            .WithFile("Resources/Strings.resx", Resx(("Hello", "Hello")))
            .Run();

        var type = result.Type(StringsType);

        type.DeclaredAccessibility.ShouldBe(Accessibility.Public);
        type.IsStatic.ShouldBeFalse();
        type.IsSealed.ShouldBeTrue();
    }

    [Theory]
    [InlineData("internal sealed partial class Strings;", Accessibility.Internal, false)]
    [InlineData("public static partial class Strings { }", Accessibility.Public, true)]
    public void AddsTheConstantsToATypeTheProjectDeclares(string declaration, Accessibility accessibility, bool isStatic)
    {
        var result = new GeneratorHarness()
            .WithSource($"namespace MyPlugin.Resources; {declaration}")
            .WithFile("Resources/Strings.resx", Resx(("Settings.Title", "Settings")))
            .Run();

        result.CompilerErrors.ShouldBeEmpty();

        var type = result.Type(StringsType);

        type.DeclaredAccessibility.ShouldBe(accessibility);
        type.IsStatic.ShouldBe(isStatic);
        result.Constant(StringsType, "Settings.Title").ShouldBe("Settings.Title");
    }

    [Fact]
    public void IgnoresTranslations()
    {
        var result = new GeneratorHarness()
            .WithFile("Resources/Strings.resx", Resx(("Hello", "Hello")))
            .WithFile("Resources/Strings.de.resx", Resx(("Hello", "Hallo")))
            .WithFile("Resources/Strings.pt-BR.resx", Resx(("Hello", "Olá")))
            .Run();

        result.RunResult.GeneratedTrees.Length.ShouldBe(1);
        result.CompilerErrors.ShouldBeEmpty();
    }

    [Fact]
    public void SkipsResourcesThatArentStrings()
    {
        const string resx = """
            <?xml version="1.0" encoding="utf-8"?>
            <root>
              <data name="Logo" type="System.Resources.ResXFileRef, System.Windows.Forms">
                <value>logo.png;System.Drawing.Bitmap, System.Drawing</value>
              </data>
              <data name="Title" xml:space="preserve"><value>Title</value></data>
            </root>
            """;

        var result = new GeneratorHarness().WithFile("Resources/Strings.resx", resx).Run();

        result.Type(StringsType).GetMembers("Logo").ShouldBeEmpty();
        result.Constant(StringsType, "Title").ShouldBe("Title");
    }

    [Fact]
    public void DocumentsEachConstantWithItsEnglish()
    {
        var result = new GeneratorHarness()
            .WithFile("Resources/Strings.resx", Resx(("Markup", "Use <b> & \"quotes\"\nover two lines")))
            .Run();

        // DocumentationMode.Diagnose: malformed XML in a doc comment would be a warning
        result.CompilerErrors.ShouldBeEmpty();

        var field = result.Type(StringsType).GetMembers("Markup").Single();

        field.GetDocumentationCommentXml().ShouldNotBeNull().ShouldContain("Use &lt;b&gt; &amp; \"quotes\" over two lines");
    }

    [Theory]
    [InlineData("Login..Title", "")]
    [InlineData("Login.Sign In", "Sign In")]
    [InlineData("Login.2Factor", "2Factor")]
    public void RejectsAKeyPartThatIsntAName(string key, string part)
    {
        var result = new GeneratorHarness()
            .WithFile("Resources/Strings.resx", Resx((key, "Value"), ("Fine", "Fine")))
            .Run();

        var diagnostic = result.GeneratorDiagnostics.ShouldHaveSingleItem();

        diagnostic.Id.ShouldBe("LCL0002");
        diagnostic.GetMessage().ShouldContain($"'{part}'");
        diagnostic.Location.GetLineSpan().Path.ShouldBe(PathOf("Resources/Strings.resx"));
        diagnostic.Location.GetLineSpan().StartLinePosition.Line.ShouldBe(3);

        result.CompilerErrors.ShouldBeEmpty();
        result.Constant(StringsType, "Fine").ShouldBe("Fine");
    }

    [Fact]
    public void RejectsAKeyThatIsAlsoAGroup()
    {
        var result = new GeneratorHarness()
            .WithFile("Resources/Strings.resx", Resx(("Login.Password", "Password"), ("Login.Password.Placeholder", "Enter your password")))
            .Run();

        var diagnostic = result.GeneratorDiagnostics.ShouldHaveSingleItem();

        diagnostic.Id.ShouldBe("LCL0003");
        diagnostic.GetMessage().ShouldContain("'Login.Password'");

        result.CompilerErrors.ShouldBeEmpty();
        result.Constant(StringsType, "Login.Password.Placeholder").ShouldBe("Login.Password.Placeholder");
    }

    [Theory]
    [InlineData("Login.Login.Title", "Login")]
    [InlineData("Strings.Title", "Strings")]
    public void RejectsAKeyPartNamedAfterItsGroup(string key, string part)
    {
        var result = new GeneratorHarness()
            .WithFile("Resources/Strings.resx", Resx((key, "Value")))
            .Run();

        var diagnostic = result.GeneratorDiagnostics.ShouldHaveSingleItem();

        diagnostic.Id.ShouldBe("LCL0004");
        diagnostic.GetMessage().ShouldContain($"'{part}'");
        result.CompilerErrors.ShouldBeEmpty();
    }

    [Fact]
    public void EscapesKeyPartsThatAreKeywords()
    {
        var result = new GeneratorHarness()
            .WithFile("Resources/Strings.resx", Resx(("Filters.default", "Default"), ("event.Title", "Event")))
            .Run();

        result.CompilerErrors.ShouldBeEmpty();
        result.Constant(StringsType, "Filters.default").ShouldBe("Filters.default");
        result.Constant(StringsType, "event.Title").ShouldBe("event.Title");
    }

    [Fact]
    public void ReportsAResourceFileThatIsntXml()
    {
        var result = new GeneratorHarness()
            .WithFile("Resources/Strings.resx", "<root><data name=\"Broken\">")
            .Run();

        result.GeneratorDiagnostics.ShouldHaveSingleItem().Id.ShouldBe("LCL0001");
        result.RunResult.GeneratedTrees.ShouldBeEmpty();
    }

    [Fact]
    public void ReportsXamlKeysThatArentInTheResources()
    {
        const string xaml = """
            <UserControl xmlns="https://github.com/avaloniaui">
              <StackPanel>
                <TextBlock Text="{Localize Settings.Title}" />
                <TextBlock Text="{Localize Key=Settings.Missing}" />
                <Button Content="{l:Localize Setings.Title}" ToolTip.Tip="{Binding Tip}" />
              </StackPanel>
            </UserControl>
            """;

        var result = new GeneratorHarness()
            .WithProperty("LocalizationMarkupExtension", "Localize")
            .WithFile("Resources/Strings.resx", Resx(("Settings.Title", "Settings")))
            .WithFile("Views/SettingsView.axaml", xaml)
            .Run();

        var diagnostics = result.GeneratorDiagnostics.OrderBy(d => d.Location.GetLineSpan().StartLinePosition.Line).ToList();

        diagnostics.Select(d => d.Id).ShouldAllBe(id => id == "LCL0005");
        diagnostics.Select(d => d.GetMessage()).ShouldBe(
        [
            "There's no string named 'Settings.Missing' in Strings.resx",
            "There's no string named 'Setings.Title' in Strings.resx",
        ]);

        var span = diagnostics[0].Location.GetLineSpan();

        span.Path.ShouldBe(PathOf("Views/SettingsView.axaml"));
        span.StartLinePosition.ShouldBe(new(3, 35));
        span.EndLinePosition.ShouldBe(new(3, 51));
    }

    [Fact]
    public void LeavesXamlAloneUnlessTheProjectNamesItsMarkupExtension()
    {
        var result = new GeneratorHarness()
            .WithFile("Resources/Strings.resx", Resx(("Settings.Title", "Settings")))
            .WithFile("Views/SettingsView.axaml", "<TextBlock Text=\"{Localize Nothing.Here}\" />")
            .Run();

        result.GeneratorDiagnostics.ShouldBeEmpty();
    }
}
