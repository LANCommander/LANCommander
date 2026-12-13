using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security;
using System.Text;
using LANCommander.SDK;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace LANCommander.Launcher.Services.Protocol;

/// <summary>
/// Puts a shortcut on the user's desktop that plays a game through its <c>lancommander://game/{id}/play</c>
/// link, so it works the same way whether the launcher is running or not.
/// <list type="bullet">
/// <item>Windows: an Internet Shortcut (<c>.url</c>) with the game's icon.</item>
/// <item>Linux: a launchable desktop entry (<c>.desktop</c>) that starts the launcher with the link.</item>
/// <item>macOS: a web location file (<c>.webloc</c>).</item>
/// </list>
/// </summary>
public static class DesktopShortcut
{
    private const int MaxIconSize = 256;

    public static string GetPlayUrl(Guid gameId) => $"{ProtocolRequest.Scheme}://game/{gameId}/play";

    /// <summary>
    /// Creates (or refreshes) the game's play shortcut on the desktop and returns its path.
    /// </summary>
    /// <param name="iconImagePath">The game's cached icon image, if it has one; any format Skia decodes.</param>
    public static string Create(Guid gameId, string title, string? iconImagePath, ILogger logger)
    {
        var desktop = GetDesktopDirectory();

        Directory.CreateDirectory(desktop);

        var url = GetPlayUrl(gameId);
        var extension = OperatingSystem.IsWindows() ? ".url" : OperatingSystem.IsLinux() ? ".desktop" : ".webloc";
        var path = GetAvailablePath(desktop, SanitizeFileName(title), extension, url);

        string contents;

        if (OperatingSystem.IsWindows())
        {
            var icon = TryWriteIcon(gameId, iconImagePath, ".ico", logger) ?? Environment.ProcessPath;

            contents = BuildWindowsShortcut(url, icon);
        }
        else if (OperatingSystem.IsLinux())
        {
            var command = ProtocolHandlerRegistration.GetLaunchCommand()
                ?? throw new InvalidOperationException("Could not determine the launcher's path.");

            var exec = string.Join(' ', ProtocolHandlerRegistration.GetLaunchArguments(command, AppPaths.GetConfigDirectory())
                .Append(url)
                .Select(ProtocolHandlerRegistration.QuoteDesktopExecArgument));

            var icon = TryWriteIcon(gameId, iconImagePath, ".png", logger) ?? "lancommander";

            contents = BuildLinuxShortcut(title, exec, icon);
        }
        else
        {
            contents = BuildMacShortcut(url);
        }

        File.WriteAllText(path, contents, new UTF8Encoding(false));

        if (OperatingSystem.IsLinux())
            MakeLaunchable(path, logger);

        return path;
    }

    internal static string BuildWindowsShortcut(string url, string? iconFile)
    {
        var builder = new StringBuilder()
            .Append("[InternetShortcut]\r\n")
            .Append($"URL={url}\r\n");

        if (!string.IsNullOrWhiteSpace(iconFile))
            builder
                .Append($"IconFile={iconFile}\r\n")
                .Append("IconIndex=0\r\n");

        return builder.ToString();
    }

    internal static string BuildLinuxShortcut(string title, string exec, string icon) =>
        "[Desktop Entry]\n" +
        "Type=Application\n" +
        $"Name={EscapeDesktopString(title)}\n" +
        $"Comment={EscapeDesktopString($"Play {title} with LANCommander")}\n" +
        $"Exec={exec}\n" +
        $"Icon={EscapeDesktopString(icon)}\n" +
        "Terminal=false\n" +
        "Categories=Game;\n";

    internal static string BuildMacShortcut(string url) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
        "<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n" +
        "<plist version=\"1.0\">\n" +
        "<dict>\n" +
        "\t<key>URL</key>\n" +
        $"\t<string>{SecurityElement.Escape(url)}</string>\n" +
        "</dict>\n" +
        "</plist>\n";

    /// <summary>
    /// A file name made from the game's title: characters no platform allows are dropped, and a title
    /// with nothing usable left falls back to "Game".
    /// </summary>
    internal static string SanitizeFileName(string? title)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(new[] { '<', '>', ':', '"', '/', '\\', '|', '?', '*' }).ToHashSet();

        var name = new string((title ?? string.Empty).Where(c => !invalid.Contains(c) && !char.IsControl(c)).ToArray())
            .Trim()
            .TrimEnd('.');

        return string.IsNullOrWhiteSpace(name) ? "Game" : name;
    }

    /// <summary>
    /// Where to write the shortcut: the game's existing shortcut is replaced, but a different file that
    /// happens to share the title is kept, and the new shortcut takes a numbered name instead.
    /// </summary>
    internal static string GetAvailablePath(string directory, string name, string extension, string url)
    {
        for (var attempt = 1; ; attempt++)
        {
            var fileName = attempt == 1 ? name + extension : $"{name} ({attempt}){extension}";
            var path = Path.Combine(directory, fileName);

            if (!File.Exists(path) || IsShortcutFor(path, url))
                return path;
        }
    }

    private static bool IsShortcutFor(string path, string url)
    {
        try
        {
            return File.ReadAllText(path).Contains(url, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string GetDesktopDirectory()
    {
        if (OperatingSystem.IsLinux())
        {
            var xdgDesktop = TryRun("xdg-user-dir", "DESKTOP");

            if (!string.IsNullOrWhiteSpace(xdgDesktop))
                return xdgDesktop;
        }

        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

        return string.IsNullOrWhiteSpace(desktop)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop")
            : desktop;
    }

    /// <summary>
    /// Converts the game's cached icon into a file the desktop can show (Windows only reads icons from
    /// <c>.ico</c> files and executables) and keeps it with the launcher's data, since the media cache
    /// names its files by content and replaces them when the icon changes.
    /// </summary>
    private static string? TryWriteIcon(Guid gameId, string? iconImagePath, string extension, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(iconImagePath) || !File.Exists(iconImagePath))
            return null;

        try
        {
            using var source = SKBitmap.Decode(iconImagePath);

            if (source == null)
                return null;

            var size = Math.Min(MaxIconSize, Math.Max(source.Width, source.Height));
            var info = new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Premul);

            using var surface = SKSurface.Create(info);

            surface.Canvas.Clear(SKColors.Transparent);

            // Fit the icon into a square without stretching it
            var scale = (float)size / Math.Max(source.Width, source.Height);
            var width = source.Width * scale;
            var height = source.Height * scale;
            var destination = SKRect.Create((size - width) / 2, (size - height) / 2, width, height);

            using (var paint = new SKPaint { FilterQuality = SKFilterQuality.High, IsAntialias = true })
                surface.Canvas.DrawBitmap(source, destination, paint);

            using var snapshot = surface.Snapshot();
            using var png = snapshot.Encode(SKEncodedImageFormat.Png, 100);

            var directory = AppPaths.GetConfigPath("Shortcuts");

            Directory.CreateDirectory(directory);

            var path = Path.Combine(directory, gameId + extension);
            var bytes = png.ToArray();

            File.WriteAllBytes(path, extension == ".ico" ? WrapPngInIco(bytes, size) : bytes);

            return path;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not convert the icon for game {GameId}; the shortcut will use the launcher's icon", gameId);
            return null;
        }
    }

    /// <summary>
    /// An <c>.ico</c> holding one PNG-compressed image, which Windows has read since Vista.
    /// </summary>
    internal static byte[] WrapPngInIco(byte[] png, int size)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);

        // ICONDIR
        writer.Write((ushort)0);    // Reserved
        writer.Write((ushort)1);    // Type: icon
        writer.Write((ushort)1);    // Image count

        // ICONDIRENTRY: a size of 256 is written as 0
        writer.Write((byte)(size >= 256 ? 0 : size));
        writer.Write((byte)(size >= 256 ? 0 : size));
        writer.Write((byte)0);      // Palette colours
        writer.Write((byte)0);      // Reserved
        writer.Write((ushort)1);    // Colour planes
        writer.Write((ushort)32);   // Bits per pixel
        writer.Write((uint)png.Length);
        writer.Write((uint)(6 + 16)); // Image data follows the header and the single entry

        writer.Write(png);
        writer.Flush();

        return stream.ToArray();
    }

    /// <summary>
    /// Desktop entries on the desktop only launch when executable, and GNOME also wants them marked
    /// trusted; without either the user is asked (or refused) on first launch.
    /// </summary>
    private static void MakeLaunchable(string path, ILogger logger)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, File.GetUnixFileMode(path)
                    | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not mark {Path} executable", path);
        }

        TryRun("gio", "set", path, "metadata::trusted", "true");
    }

    private static string EscapeDesktopString(string value) =>
        value.Replace("\\", "\\\\").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t");

    private static string? TryRun(string fileName, params string[] arguments)
    {
        try
        {
            var startInfo = new ProcessStartInfo(fileName)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            foreach (var argument in arguments)
                startInfo.ArgumentList.Add(argument);

            using var process = Process.Start(startInfo);

            if (process == null)
                return null;

            var output = process.StandardOutput.ReadToEndAsync();

            if (!process.WaitForExit(5000))
            {
                process.Kill();
                return null;
            }

            return process.ExitCode == 0 ? output.Result.Trim() : null;
        }
        catch
        {
            return null;
        }
    }
}
