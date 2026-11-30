using Microsoft.CodeAnalysis;

namespace LANCommander.Localization.SourceGenerators;

internal static class Diagnostics
{
    private const string Category = "Localization";

    public static readonly DiagnosticDescriptor UnreadableResource = new(
        "LCL0001",
        "Resource file couldn't be read",
        "No keys were generated from {0}: {1}",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor InvalidKeyPart = new(
        "LCL0002",
        "Resource key isn't a valid name",
        "The key '{0}' can't be a constant: '{1}' isn't a valid C# name. Each part between dots has to be one.",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor KeyIsAlsoGroup = new(
        "LCL0003",
        "Resource key is also a group of keys",
        "The key '{0}' is a string, and also the start of '{1}'. Give the string a name of its own, such as '{0}.Label'.",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor KeyPartRepeatsGroup = new(
        "LCL0004",
        "Resource key repeats its group's name",
        "The key '{0}' can't be a constant: '{1}' is in a group of the same name, and C# doesn't allow a member named after its type",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor UnknownXamlKey = new(
        "LCL0005",
        "Unknown resource key in XAML",
        "There's no string named '{0}' in {1}",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);
}
