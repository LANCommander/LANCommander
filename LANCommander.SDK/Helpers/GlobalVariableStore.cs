using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using LANCommander.SDK.Models;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace LANCommander.SDK.Helpers;

/// <summary>
/// Reads and writes the global script variables file. The server keeps the authoritative copy in its
/// config directory and clients sync theirs from it, so every runspace, on either side, reads the
/// same file from <see cref="DefaultPath"/>.
/// </summary>
public static class GlobalVariableStore
{
    public const string FileName = "Variables.yml";

    private static readonly object Lock = new();

    private static readonly Regex NamePattern = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

    /// <summary>The variables file in this install's config directory.</summary>
    public static string DefaultPath => AppPaths.GetConfigPath(FileName);

    /// <summary>A name scripts can refer to as <c>$var:Name</c> without braces.</summary>
    public static bool IsValidName(string name) =>
        !String.IsNullOrWhiteSpace(name) && NamePattern.IsMatch(name);

    /// <summary>
    /// The variables in <paramref name="path"/> (the default file when null), ordered by name. A
    /// missing or unreadable file reads as none, so scripts still run without it.
    /// </summary>
    public static List<GlobalVariable> Load(string path = null)
    {
        path ??= DefaultPath;

        lock (Lock)
        {
            if (!File.Exists(path))
                return [];

            var yaml = File.ReadAllText(path);

            return Deserialize(yaml);
        }
    }

    private static readonly TimeSpan[] ReplaceRetryDelays =
        [TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(400)];

    private static readonly TimeSpan StaleTemporaryAge = TimeSpan.FromMinutes(1);

    /// <summary>Writes <paramref name="variables"/> to <paramref name="path"/> (the default file when null).</summary>
    /// <exception cref="IOException">The file stayed in use and couldn't be replaced; it keeps its previous contents.</exception>
    public static void Save(IEnumerable<GlobalVariable> variables, string path = null)
    {
        path ??= DefaultPath;

        var yaml = Serialize(variables);

        lock (Lock)
        {
            var directory = Path.GetDirectoryName(path);

            if (!String.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            RemoveStaleTemporaries(path);

            if (ReadOrNull(path) == yaml)
                return;

            // Write beside the file then swap, so a runspace reading it never sees half a file
            var temporary = $"{path}.{Guid.NewGuid():N}.tmp";

            try
            {
                File.WriteAllText(temporary, yaml);

                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        if (File.Exists(path))
                            File.Replace(temporary, path, null);
                        else
                            File.Move(temporary, path);

                        return;
                    }
                    catch (IOException) when (attempt < ReplaceRetryDelays.Length)
                    {
                        Thread.Sleep(ReplaceRetryDelays[attempt]);
                    }
                }
            }
            finally
            {
                TryDelete(temporary);
            }
        }
    }

    private static string ReadOrNull(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>Temporary files left by saves that never finished, e.g. the process ended mid-save</summary>
    private static void RemoveStaleTemporaries(string path)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;

        try
        {
            foreach (var temporary in Directory.EnumerateFiles(directory, $"{Path.GetFileName(path)}.*.tmp"))
            {
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(temporary) > StaleTemporaryAge)
                    TryDelete(temporary);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public static string Serialize(IEnumerable<GlobalVariable> variables)
    {
        var serializer = new SerializerBuilder()
            .WithNamingConvention(PascalCaseNamingConvention.Instance)
            .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull)
            .Build();

        return serializer.Serialize(Normalize(variables));
    }

    public static List<GlobalVariable> Deserialize(string yaml)
    {
        if (String.IsNullOrWhiteSpace(yaml))
            return [];

        var deserializer = new DeserializerBuilder()
            .WithNamingConvention(PascalCaseNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build();

        return Normalize(deserializer.Deserialize<List<GlobalVariable>>(yaml));
    }

    /// <summary>Drops nameless entries and later duplicates of a name, and orders by name.</summary>
    private static List<GlobalVariable> Normalize(IEnumerable<GlobalVariable> variables) =>
        (variables ?? [])
            .Where(v => v != null && !String.IsNullOrWhiteSpace(v.Name))
            .GroupBy(v => v.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var variable = g.First();

                return new GlobalVariable
                {
                    Name = g.Key,
                    Value = variable.Value ?? String.Empty,
                    Description = String.IsNullOrWhiteSpace(variable.Description) ? null : variable.Description,
                };
            })
            .OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
}
