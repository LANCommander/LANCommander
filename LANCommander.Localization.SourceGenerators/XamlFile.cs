using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace LANCommander.Localization.SourceGenerators;

/// <summary>A key a XAML file looks up through the localization markup extension, and where.</summary>
internal sealed record XamlReference(string Key, int Start, int Length, int Line, int Column, int EndLine, int EndColumn);

/// <summary>The keys one XAML file looks up: <c>{Localize Key}</c> or <c>{Localize Key=Key}</c>.</summary>
internal sealed record XamlFile(string Path, EquatableArray<XamlReference> References)
{
    public static XamlFile Read(AdditionalText file, string markupExtension, CancellationToken cancellationToken)
    {
        if (markupExtension.Length == 0)
            return new XamlFile(file.Path, default);

        var text = file.GetText(cancellationToken);

        if (text is null)
            return new XamlFile(file.Path, default);

        // An optional XML namespace prefix, and the extension's class name with or without its suffix
        var pattern = new Regex(
            @"\{\s*(?:\w+:)?" + Regex.Escape(markupExtension) + @"(?:Extension)?\s+(?:Key\s*=\s*)?(?<key>[^\s,}]+)\s*\}",
            RegexOptions.CultureInvariant);

        var references = new List<XamlReference>();

        foreach (Match match in pattern.Matches(text.ToString()))
        {
            var key = match.Groups["key"];
            var span = text.Lines.GetLinePositionSpan(new TextSpan(key.Index, key.Length));

            references.Add(new XamlReference(key.Value, key.Index, key.Length,
                span.Start.Line, span.Start.Character, span.End.Line, span.End.Character));
        }

        return new XamlFile(file.Path, new([.. references]));
    }

    public Location LocationOf(XamlReference reference) =>
        Location.Create(Path, new TextSpan(reference.Start, reference.Length),
            new LinePositionSpan(new LinePosition(reference.Line, reference.Column), new LinePosition(reference.EndLine, reference.EndColumn)));
}
