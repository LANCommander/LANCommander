using System.Globalization;
using System.Text;

namespace LANCommander.Server.Services.Storage;

/// <summary>
/// Renders naming schemes such as <c>Uploads/{Game.Title}/{Game.Version}/{Archive.Version}.zip</c>
/// into object keys: storage-relative paths that always use <c>/</c> as the separator.
/// </summary>
/// <remarks>
/// A token is <c>{Name}</c> or <c>{Name:format}</c>, where the format is a .NET format string applied to
/// dates and numbers. Names are case-insensitive. <c>{{</c> and <c>}}</c> write literal braces. Token values
/// are made safe to use as part of a single file or folder name, so a value can never add a folder or
/// climb out of the storage location. Folders that come out empty (a token with no value) are dropped.
/// </remarks>
public static class ObjectKeyTemplate
{
    /// <summary>Characters that aren't allowed in a file or folder name on any platform LANCommander runs on.</summary>
    static readonly char[] InvalidNameChars = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>The longest key a scheme may produce; keeps full paths under common filesystem limits.</summary>
    public const int MaxKeyLength = 400;

    /// <summary>The longest a single token value may be once rendered.</summary>
    public const int MaxTokenValueLength = 120;

    /// <summary>
    /// Renders <paramref name="template"/>. Tokens missing from <paramref name="tokens"/>, or with a null
    /// value, render as nothing.
    /// </summary>
    /// <exception cref="FormatException">The template is malformed; see <see cref="Validate"/>.</exception>
    public static string Render(string template, IReadOnlyDictionary<string, object?> tokens)
    {
        var errors = Validate(template, knownTokens: null);

        if (errors.Count > 0)
            throw new FormatException(errors[0]);

        var lookup = new Dictionary<string, object?>(tokens, StringComparer.OrdinalIgnoreCase);

        var rendered = new StringBuilder();

        foreach (var part in Parse(template))
        {
            if (part.Token == null)
            {
                rendered.Append(part.Literal!.Replace('\\', '/'));
                continue;
            }

            lookup.TryGetValue(part.Token, out var value);

            rendered.Append(SanitizeValue(FormatValue(value, part.Format)));
        }

        return NormalizeKey(rendered.ToString());
    }

    /// <summary>
    /// Problems with <paramref name="template"/>, in the order they were found. Empty when it can be used.
    /// When <paramref name="knownTokens"/> is given, tokens not in it are reported too.
    /// </summary>
    public static IReadOnlyList<string> Validate(string? template, IEnumerable<string>? knownTokens)
    {
        var errors = new List<string>();

        if (String.IsNullOrWhiteSpace(template))
            return errors;

        var known = knownTokens == null ? null : new HashSet<string>(knownTokens, StringComparer.OrdinalIgnoreCase);

        List<Part> parts;

        try
        {
            parts = Parse(template);
        }
        catch (FormatException ex)
        {
            errors.Add(ex.Message);
            return errors;
        }

        var trimmed = template.TrimStart();

        if (trimmed.StartsWith('/') || trimmed.StartsWith('\\') || (trimmed.Length > 1 && trimmed[1] == ':'))
            errors.Add("The naming scheme must be relative to the storage location; remove the leading slash or drive.");

        var literalText = String.Concat(parts.Select(p => p.Token == null ? p.Literal : "x"));

        foreach (var segment in literalText.Replace('\\', '/').Split('/'))
        {
            if (segment.Trim() is "." or "..")
            {
                errors.Add("The naming scheme can't contain \".\" or \"..\" folders.");
                break;
            }
        }

        foreach (var literal in parts.Where(p => p.Token == null).Select(p => p.Literal!))
        {
            var invalid = literal.FirstOrDefault(c => c != '/' && c != '\\' && (Array.IndexOf(InvalidNameChars, c) >= 0 || Char.IsControl(c)));

            if (invalid != default)
            {
                errors.Add($"The naming scheme contains a character that isn't allowed in file names: '{invalid}'.");
                break;
            }
        }

        if (known != null)
        {
            foreach (var token in parts.Where(p => p.Token != null).Select(p => p.Token!).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!known.Contains(token))
                    errors.Add($"Unknown token {{{token}}}.");
            }
        }

        if (!parts.Any(p => p.Token != null))
            errors.Add("The naming scheme needs at least one token, or every file would get the same name.");

        return errors;
    }

    /// <summary>
    /// Whether <paramref name="template"/> names every file after something that's different for every
    /// record (the given identity tokens), so two records can never be given the same key.
    /// </summary>
    public static bool IsUnique(string template, IEnumerable<string> identityTokens)
    {
        var identities = new HashSet<string>(identityTokens, StringComparer.OrdinalIgnoreCase);

        try
        {
            return Parse(template).Any(p => p.Token != null && identities.Contains(p.Token));
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// Adds " (2)", " (3)" and so on in front of the key's extension, for picking a key that isn't taken.
    /// <paramref name="attempt"/> 1 returns the key unchanged.
    /// </summary>
    public static string WithSuffix(string key, int attempt)
    {
        if (attempt <= 1)
            return key;

        var slash = key.LastIndexOf('/');
        var name = key[(slash + 1)..];
        var dot = name.LastIndexOf('.');

        var stem = dot > 0 ? name[..dot] : name;
        var extension = dot > 0 ? name[dot..] : "";

        return $"{key[..(slash + 1)]}{stem} ({attempt}){extension}";
    }

    /// <summary>
    /// Turns <paramref name="key"/> into a path inside <paramref name="root"/>. Keys use <c>/</c> between
    /// folders, whatever the platform.
    /// </summary>
    /// <exception cref="InvalidOperationException">The key points outside of the root.</exception>
    public static string ResolvePath(string root, string key)
    {
        var relative = key.Replace('\\', '/').Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);

        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var fullPath = Path.GetFullPath(Path.Combine(fullRoot, relative));

        if (!fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"The object key \"{key}\" points outside of its storage location.");

        return fullPath;
    }

    static string FormatValue(object? value, string? format)
    {
        return value switch
        {
            null => "",
            string s => s,
            IFormattable formattable when !String.IsNullOrEmpty(format) => formattable.ToString(format, CultureInfo.InvariantCulture),
            DateTime date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? "",
        };
    }

    /// <summary>Makes a token's value safe to use as (part of) one file or folder name.</summary>
    internal static string SanitizeValue(string value)
    {
        if (String.IsNullOrEmpty(value))
            return "";

        var sanitized = new StringBuilder(value.Length);

        foreach (var c in value)
        {
            if (Char.IsControl(c))
                continue;

            sanitized.Append(Array.IndexOf(InvalidNameChars, c) >= 0 ? '_' : c);
        }

        var result = sanitized.ToString().Trim();

        // A value made only of dots would otherwise be read as the current or parent folder
        if (result.Trim('.').Length == 0)
            return "";

        if (result.Length > MaxTokenValueLength)
            result = result[..MaxTokenValueLength].TrimEnd();

        return result;
    }

    /// <summary>Drops empty folders and tidies each folder name so every filesystem accepts it.</summary>
    static string NormalizeKey(string key)
    {
        var segments = new List<string>();

        foreach (var raw in key.Split('/'))
        {
            // Windows drops trailing dots and spaces, which would make two different keys the same file
            var segment = raw.Trim().TrimEnd('.', ' ');

            if (segment.Length == 0 || segment == "." || segment == "..")
                continue;

            var stem = segment.Split('.')[0];

            if (ReservedNames.Contains(stem))
                segment = "_" + segment;

            segments.Add(segment);
        }

        var normalized = String.Join('/', segments);

        if (normalized.Length > MaxKeyLength)
            throw new FormatException($"The naming scheme produced a key longer than {MaxKeyLength} characters.");

        return normalized;
    }

    sealed record Part(string? Literal, string? Token, string? Format);

    static List<Part> Parse(string template)
    {
        var parts = new List<Part>();
        var literal = new StringBuilder();

        for (var i = 0; i < template.Length; i++)
        {
            var c = template[i];

            if (c == '{')
            {
                if (i + 1 < template.Length && template[i + 1] == '{')
                {
                    literal.Append('{');
                    i++;
                    continue;
                }

                var end = template.IndexOf('}', i + 1);

                if (end < 0)
                    throw new FormatException($"The token starting at position {i + 1} is missing its closing '}}'.");

                var body = template[(i + 1)..end];

                if (body.Contains('{'))
                    throw new FormatException($"The token starting at position {i + 1} is missing its closing '}}'.");

                var colon = body.IndexOf(':');
                var name = (colon >= 0 ? body[..colon] : body).Trim();
                var format = colon >= 0 ? body[(colon + 1)..] : null;

                if (name.Length == 0)
                    throw new FormatException($"The token at position {i + 1} has no name.");

                if (literal.Length > 0)
                {
                    parts.Add(new Part(literal.ToString(), null, null));
                    literal.Clear();
                }

                parts.Add(new Part(null, name, format));
                i = end;
            }
            else if (c == '}')
            {
                if (i + 1 < template.Length && template[i + 1] == '}')
                {
                    literal.Append('}');
                    i++;
                    continue;
                }

                throw new FormatException($"Unexpected '}}' at position {i + 1}; write '}}}}' for a literal brace.");
            }
            else
            {
                literal.Append(c);
            }
        }

        if (literal.Length > 0)
            parts.Add(new Part(literal.ToString(), null, null));

        return parts;
    }
}
