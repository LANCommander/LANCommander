using System.Collections;
using System;
using System.IO;
using System.Text.RegularExpressions;
using YamlDotNet.Core.Tokens;
using static System.Environment;
using System.Collections.Generic;

namespace LANCommander.SDK.Extensions
{
    public static class StringExtensions
    {
        public static string SanitizeFilename(this string filename, string replacement = "")
        {
            var colonInTitle = new Regex(@"(\w)(: )(\w)");
            var removeInvalidChars = new Regex($"[{Regex.Escape(new string(Path.GetInvalidFileNameChars()))}]", RegexOptions.Singleline | RegexOptions.Compiled | RegexOptions.CultureInvariant);

            filename = colonInTitle.Replace(filename, "$1 - $3");
            filename = removeInvalidChars.Replace(filename, replacement);
            
            if (filename.EndsWith('.'))
                filename = filename.Substring(0, filename.Length - 1);

            return filename;
        }

        static readonly Regex LeadingArticleExpression = new Regex(@"^(?:a|an|the)\s+", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        /// <summary>
        /// Returns the key a title should be sorted by: leading whitespace and a leading English
        /// article ("The", "A", "An") are dropped, so "The Witcher" sorts under W.
        /// </summary>
        public static string ToSortableTitle(this string? title)
        {
            if (string.IsNullOrWhiteSpace(title))
                return string.Empty;

            title = title.TrimStart();

            var stripped = LeadingArticleExpression.Replace(title, "");

            // A title that is only an article ("The ", "A  ") keeps its original text
            return stripped.Length > 0 ? stripped : title.TrimEnd();
        }

        /// <summary>
        /// Picks the explicit sort title when set, otherwise the title, and normalizes it with
        /// <see cref="ToSortableTitle(string?)"/>.
        /// </summary>
        public static string ToSortableTitle(string? sortTitle, string? title)
            => (string.IsNullOrWhiteSpace(sortTitle) ? title : sortTitle).ToSortableTitle();

        internal static bool ContainsIgnoreCase(this string input, string search)
        {
            return input.IndexOf(search, StringComparison.OrdinalIgnoreCase) != -1;
        }

        public static string ExpandEnvironmentVariables(this string path, string installDirectory, bool skipSlashes = false)
        {
            path = path.Replace("{InstallDir}", installDirectory);

            if (!skipSlashes)
                path = path.Replace('/', Path.DirectorySeparatorChar);

            SpecialFolder[] supportedSpecialFolders = new SpecialFolder[]
            {
                SpecialFolder.CommonApplicationData,
                SpecialFolder.CommonDesktopDirectory,
                SpecialFolder.CommonDocuments,
                SpecialFolder.CommonMusic,
                SpecialFolder.CommonPictures,
                SpecialFolder.CommonPrograms,
                SpecialFolder.CommonStartMenu,
                SpecialFolder.CommonStartup,
                SpecialFolder.CommonVideos,
                SpecialFolder.Desktop,
                SpecialFolder.Fonts,
                SpecialFolder.MyDocuments,
                SpecialFolder.MyMusic,
                SpecialFolder.MyPictures,
                SpecialFolder.MyVideos,
                SpecialFolder.StartMenu
            };

            foreach (SpecialFolder folder in supportedSpecialFolders)
            {
                path = Regex.Replace(path, $"%{folder}%", Environment.GetFolderPath(folder));
            }

            path = Environment.ExpandEnvironmentVariables(path);

            return path.TrimEnd(Path.DirectorySeparatorChar);
        }

        /// <summary>
        /// Expands a path for a game that plays through WINE: Windows variables and special folders name
        /// folders in its prefix, drive paths name folders in the prefix, and separators are the host's.
        /// Without an environment, expands for this host.
        /// </summary>
        public static string ExpandEnvironmentVariables(this string path, string installDirectory, Compatibility.WineEnvironment wine, bool skipSlashes = false)
        {
            if (wine == null)
                return path.ExpandEnvironmentVariables(installDirectory, skipSlashes);

            if (path == null)
                return path;

            path = path.Replace("{InstallDir}", installDirectory);

            foreach (var folder in wine.GetSpecialFolders())
                path = Regex.Replace(path, Regex.Escape($"%{folder.Key}%"), folder.Value.Replace("$", "$$"), RegexOptions.IgnoreCase);

            foreach (var variable in wine.GetWindowsEnvironmentVariables())
                path = Regex.Replace(path, Regex.Escape($"%{variable.Key}%"), variable.Value.Replace("$", "$$"), RegexOptions.IgnoreCase);

            // Anything left, e.g. %HOME%, is the host's
            path = Environment.ExpandEnvironmentVariables(path);

            if (skipSlashes)
                return path;

            return wine.ToHostPath(path).TrimEnd('/');
        }

        /// <summary>
        /// The inverse of <see cref="ExpandEnvironmentVariables(string, string, Compatibility.WineEnvironment, bool)"/>:
        /// puts back the variables a path in a WINE prefix expanded from, the same ones a Windows host would,
        /// so saves move between Windows and WINE. Without an environment, deflates for this host.
        /// </summary>
        public static string DeflateEnvironmentVariables(this string path, string installDirectory, Compatibility.WineEnvironment wine)
        {
            if (wine == null)
                return path.DeflateEnvironmentVariables(installDirectory);

            path = path.Replace(installDirectory.TrimEnd(Path.DirectorySeparatorChar), "{InstallDir}");

            var specialFolders = wine.GetSpecialFolders();

            foreach (var folder in DeflatableSpecialFolders)
            {
                if (specialFolders.TryGetValue(folder, out var value))
                    path = Regex.Replace(path, Regex.Escape(value), $"%{folder}%", RegexOptions.IgnoreCase);
            }

            var variables = wine.GetWindowsEnvironmentVariables();

            foreach (var variable in DeflatableVariables)
            {
                if (variables.TryGetValue(variable, out var value))
                    path = Regex.Replace(path, Regex.Escape(value), $"%{variable}%", RegexOptions.IgnoreCase);
            }

            return path;
        }

        private static readonly SpecialFolder[] DeflatableSpecialFolders =
        {
            SpecialFolder.CommonApplicationData,
            SpecialFolder.CommonDesktopDirectory,
            SpecialFolder.CommonDocuments,
            SpecialFolder.CommonMusic,
            SpecialFolder.CommonPictures,
            SpecialFolder.CommonPrograms,
            SpecialFolder.CommonStartMenu,
            SpecialFolder.CommonStartup,
            SpecialFolder.CommonVideos,
            SpecialFolder.Desktop,
            SpecialFolder.Fonts,
            SpecialFolder.MyDocuments,
            SpecialFolder.MyMusic,
            SpecialFolder.MyPictures,
            SpecialFolder.MyVideos,
            SpecialFolder.StartMenu
        };

        // The variables DeflateEnvironmentVariables puts back on Windows, most specific first. USERNAME is
        // left out: in a prefix it is steamuser, which would be put back inside paths that merely contain it
        private static readonly string[] DeflatableVariables =
        {
            "TEMP",
            "TMP",
            "LOCALAPPDATA",
            "APPDATA",
            "USERPROFILE",
            "PUBLIC",
            "ProgramData",
            "CommonProgramFiles(x86)",
            "CommonProgramFiles",
            "ProgramFiles(x86)",
            "ProgramFiles",
            "SystemRoot",
            "windir",
            "SystemDrive"
        };

        public static string DeflateEnvironmentVariables(this string path, string installDirectory)
        {
            path = path.Replace(installDirectory.TrimEnd(Path.DirectorySeparatorChar), "{InstallDir}");

            SpecialFolder[] supportedSpecialFolders = new SpecialFolder[]
            {
                SpecialFolder.CommonApplicationData,
                SpecialFolder.CommonDesktopDirectory,
                SpecialFolder.CommonDocuments,
                SpecialFolder.CommonMusic,
                SpecialFolder.CommonPictures,
                SpecialFolder.CommonPrograms,
                SpecialFolder.CommonStartMenu,
                SpecialFolder.CommonStartup,
                SpecialFolder.CommonVideos,
                SpecialFolder.Desktop,
                SpecialFolder.Fonts,
                SpecialFolder.MyDocuments,
                SpecialFolder.MyMusic,
                SpecialFolder.MyPictures,
                SpecialFolder.MyVideos,
                SpecialFolder.StartMenu
            };

            foreach (SpecialFolder folder in supportedSpecialFolders)
            {
                var value = (string)(Environment.GetFolderPath(folder));

                // Folders that don't exist on this platform (most of them on Linux) resolve to an empty string
                if (string.IsNullOrEmpty(value))
                    continue;

                path = Regex.Replace(path, Regex.Escape(value), $"%{folder}%", RegexOptions.IgnoreCase);
            }

            // These are the ones we're going to support. They are ordered in likeliness they'll be used.
            // These paths get complicated, but we'll do our best.
            string[] supportedVariables = new string[]
            {
                "TEMP",
                "TMP",
                "LOCALAPPDATA",
                "APPDATA",
                "USERPROFILE",
                "PUBLIC",
                "ProgramData",
                "CommonProgramFiles(x86)",
                "CommonProgramFiles",
                "ProgramFiles(x86)",
                "ProgramFiles",
                "SystemRoot",
                "windir",
                "USERNAME",
                "SystemDrive"
            };

            foreach (var variable in supportedVariables)
            {
                var value = (string)(Environment.GetEnvironmentVariable(variable));

                // Unset outside of Windows, and Regex.Escape throws on null
                if (string.IsNullOrEmpty(value))
                    continue;

                path = Regex.Replace(path, Regex.Escape(value), $"%{variable}%", RegexOptions.IgnoreCase);
            }

            return path;
        }

        public static string FastReverse(this string input)
        {
            return string.Create(input.Length, input, (chars, state) => {
                var pos = 0;
                for (int i = state.Length -1 ; i >=0 ; i--)
                {
                    chars[pos++] = state[i];
                }
            });
        }
    }
}
