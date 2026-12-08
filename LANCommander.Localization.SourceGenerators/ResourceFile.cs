using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace LANCommander.Localization.SourceGenerators;

/// <summary>One string in a .resx: its key, its value, and where it is, for diagnostics.</summary>
internal sealed record ResourceString(string Key, string Value, string? Comment, int Line, int Column);

/// <summary>
/// A neutral .resx file: the type its resources are embedded under, which is the type the keys are
/// generated into, and its strings.
/// </summary>
internal sealed record ResourceFile(
    string Path,
    string Namespace,
    string ClassName,
    EquatableArray<ResourceString> Strings,
    string? ReadError)
{
    public string FullName => Namespace.Length == 0 ? ClassName : $"{Namespace}.{ClassName}";

    /// <summary>
    /// Whether <paramref name="path"/> is a translation (Strings.de.resx) rather than a neutral file.
    /// The same test the build uses to decide which resources go into a satellite assembly.
    /// </summary>
    public static bool IsSatellite(string path)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(path);
        var dot = name.LastIndexOf('.');

        if (dot < 0)
            return false;

        var suffix = name.Substring(dot + 1);

        try
        {
            var culture = CultureInfo.GetCultureInfo(suffix);

            return string.Equals(culture.Name, suffix, StringComparison.OrdinalIgnoreCase)
                && !culture.Equals(CultureInfo.InvariantCulture);
        }
        catch (CultureNotFoundException)
        {
            return false;
        }
    }

    public static ResourceFile Read(AdditionalText file, AnalyzerConfigOptionsProvider options, CancellationToken cancellationToken)
    {
        var (@namespace, className) = ResourceType(file.Path, options);
        var text = file.GetText(cancellationToken);

        if (text is null)
            return new ResourceFile(file.Path, @namespace, className, default, "the file couldn't be read");

        try
        {
            var document = XDocument.Parse(text.ToString(), LoadOptions.SetLineInfo);
            var strings = new List<ResourceString>();

            foreach (var data in document.Root?.Elements("data") ?? [])
            {
                // Only strings: a resource with a type or MIME type is an image, a file or some other object
                if (data.Attribute("type") != null || data.Attribute("mimetype") != null)
                    continue;

                var key = data.Attribute("name")?.Value;

                if (string.IsNullOrEmpty(key))
                    continue;

                var lineInfo = (IXmlLineInfo)data;

                strings.Add(new ResourceString(
                    key!,
                    data.Element("value")?.Value ?? string.Empty,
                    data.Element("comment")?.Value,
                    lineInfo.HasLineInfo() ? lineInfo.LineNumber - 1 : 0,
                    lineInfo.HasLineInfo() ? lineInfo.LinePosition - 1 : 0));
            }

            return new ResourceFile(file.Path, @namespace, className, new([.. strings]), null);
        }
        catch (XmlException exception)
        {
            return new ResourceFile(file.Path, @namespace, className, default, exception.Message);
        }
    }

    /// <summary>
    /// The type the build names the embedded resources after: the project's root namespace, then
    /// the folders from the project to the file, then the file's name. Resources/Strings.resx in
    /// MyPlugin is MyPlugin.Resources.Strings.
    /// </summary>
    private static (string Namespace, string ClassName) ResourceType(string path, AnalyzerConfigOptionsProvider options)
    {
        options.GlobalOptions.TryGetValue("build_property.RootNamespace", out var rootNamespace);
        options.GlobalOptions.TryGetValue("build_property.ProjectDir", out var projectDirectory);

        var parts = new List<string>();

        if (!string.IsNullOrWhiteSpace(rootNamespace))
            parts.Add(rootNamespace!.Trim());

        var directory = System.IO.Path.GetDirectoryName(path) ?? string.Empty;

        if (!string.IsNullOrEmpty(projectDirectory))
        {
            // Both are absolute already; only their separators might differ
            var root = projectDirectory!.Replace('\\', '/').TrimEnd('/');
            var full = directory.Replace('\\', '/').TrimEnd('/');

            if (full.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var folder in full.Substring(root.Length).Split(['/'], StringSplitOptions.RemoveEmptyEntries))
                    parts.Add(Identifier(folder));
            }
        }

        return (string.Join(".", parts), Identifier(System.IO.Path.GetFileNameWithoutExtension(path)));
    }

    /// <summary>Makes a folder or file name into an identifier the way the build does for resource names.</summary>
    private static string Identifier(string name)
    {
        var builder = new StringBuilder(name.Length + 1);

        foreach (var character in name)
            builder.Append(char.IsLetterOrDigit(character) || character == '_' ? character : '_');

        if (builder.Length == 0 || char.IsDigit(builder[0]))
            builder.Insert(0, '_');

        return builder.ToString();
    }

    public Location LocationOf(ResourceString resource)
    {
        var position = new LinePosition(resource.Line, resource.Column);

        return Location.Create(Path, new TextSpan(0, 0), new LinePositionSpan(position, position));
    }
}
