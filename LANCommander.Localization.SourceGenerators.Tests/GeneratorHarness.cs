using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace LANCommander.Localization.SourceGenerators.Tests;

/// <summary>
/// Runs <see cref="ResourceKeysGenerator"/> over a project made of the given sources and additional
/// files, the way the compiler would for a project at <see cref="ProjectDirectory"/>.
/// </summary>
internal sealed class GeneratorHarness
{
    public static readonly string ProjectDirectory = OperatingSystem.IsWindows() ? @"C:\Source\MyPlugin\" : "/source/MyPlugin/";

    private readonly List<(string Path, string Text)> _additionalFiles = [];
    private readonly List<string> _sources = [];
    private readonly Dictionary<string, string> _properties = new()
    {
        ["build_property.RootNamespace"] = "MyPlugin",
        ["build_property.ProjectDir"] = ProjectDirectory,
    };

    public static string PathOf(string relativePath) =>
        Path.Combine(ProjectDirectory, relativePath.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>A .resx with the given strings, keyed by name.</summary>
    public static string Resx(params (string Key, string Value)[] strings)
    {
        var builder = new StringBuilder();

        builder.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
        builder.AppendLine("<root>");
        builder.AppendLine("  <resheader name=\"resmimetype\"><value>text/microsoft-resx</value></resheader>");

        foreach (var (key, value) in strings)
        {
            builder.AppendLine($"  <data name=\"{key}\" xml:space=\"preserve\">");
            builder.AppendLine($"    <value>{System.Security.SecurityElement.Escape(value)}</value>");
            builder.AppendLine("  </data>");
        }

        builder.AppendLine("</root>");

        return builder.ToString();
    }

    public GeneratorHarness WithFile(string relativePath, string text)
    {
        _additionalFiles.Add((PathOf(relativePath), text));
        return this;
    }

    public GeneratorHarness WithSource(string source)
    {
        _sources.Add(source);
        return this;
    }

    public GeneratorHarness WithProperty(string name, string value)
    {
        _properties["build_property." + name] = value;
        return this;
    }

    public GeneratorResult Run()
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path));

        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest, DocumentationMode.Diagnose);

        var compilation = CSharpCompilation.Create(
            "MyPlugin",
            _sources.Select(source => CSharpSyntaxTree.ParseText(source, parseOptions)),
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new ResourceKeysGenerator().AsSourceGenerator()],
            _additionalFiles.Select(file => (AdditionalText)new TestAdditionalText(file.Path, file.Text)),
            parseOptions,
            new TestOptionsProvider(_properties));

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);

        return new GeneratorResult(output, diagnostics, driver.GetRunResult());
    }

    private sealed class TestAdditionalText(string path, string text) : AdditionalText
    {
        public override string Path { get; } = path;

        public override SourceText GetText(CancellationToken cancellationToken = default) => SourceText.From(text);
    }

    private sealed class TestOptionsProvider(Dictionary<string, string> properties) : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new TestOptions(properties);

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => TestOptions.Empty;

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => TestOptions.Empty;
    }

    private sealed class TestOptions(Dictionary<string, string> values) : AnalyzerConfigOptions
    {
        public static readonly TestOptions Empty = new([]);

        public override bool TryGetValue(string key, out string value) => values.TryGetValue(key, out value!);
    }
}

internal sealed record GeneratorResult(Compilation Compilation, ImmutableArray<Diagnostic> GeneratorDiagnostics, GeneratorDriverRunResult RunResult)
{
    public IEnumerable<Diagnostic> CompilerErrors =>
        Compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning);

    public INamedTypeSymbol Type(string metadataName) =>
        Compilation.GetTypeByMetadataName(metadataName) ?? throw new InvalidOperationException($"No type {metadataName} was generated");

    /// <summary>The value of the constant at a dotted path under a type: "Authentication.Login.Title".</summary>
    public object? Constant(string typeName, string path)
    {
        var parts = path.Split('.');
        var type = Type(typeName + string.Concat(parts.Take(parts.Length - 1).Select(part => "+" + part)));
        var field = type.GetMembers(parts[^1]).OfType<IFieldSymbol>().Single();

        return field.IsConst ? field.ConstantValue : throw new InvalidOperationException($"{path} isn't a constant");
    }
}
