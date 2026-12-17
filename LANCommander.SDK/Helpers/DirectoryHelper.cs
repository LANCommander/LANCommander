using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

namespace LANCommander.SDK.Helpers
{
    public static class DirectoryHelper
    {
        /// <summary>
        /// Deletes the empty directories in and including <paramref name="directory"/>. Links to
        /// directories are neither followed nor deleted: a WINE prefix links its drive Z: to /.
        /// </summary>
        public static void DeleteEmptyDirectories(string directory)
        {
            if (!String.IsNullOrWhiteSpace(directory) && Directory.Exists(directory) && !IsLink(directory))
            {
                try
                {
                    foreach (var dir in Directory.EnumerateDirectories(directory))
                        if (!IsLink(dir))
                            DeleteEmptyDirectories(dir);

                    var entries = Directory.EnumerateFileSystemEntries(directory);

                    if (!entries.Any())
                    {
                        try
                        {
                            Directory.Delete(directory, true);
                        }
                        catch { }
                    }
                }
                catch { }
            }
        }
        
        /// <summary>Whether the path is a symbolic link, to a file or a directory.</summary>
        public static bool IsLink(string path)
        {
            try
            {
                return new FileInfo(path).LinkTarget != null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        /// <summary>
        /// The files under <paramref name="root"/>, through its subdirectories but never through a link to
        /// a directory, as SearchOption.AllDirectories would: a WINE prefix links its drive Z: to /, and
        /// itself to itself. Links to files are listed.
        /// </summary>
        /// <param name="skipDirectoryNames">
        /// Names of subdirectories to leave out, e.g. the WINE prefix a game keeps in its install
        /// directory. <paramref name="root"/> itself is walked whatever its name.
        /// </param>
        public static IEnumerable<string> EnumerateFilesWithoutFollowingLinks(string root, IReadOnlyCollection<string> skipDirectoryNames = null)
        {
            var (_, files, links) = GetTreeWithoutFollowingLinks(root, skipDirectoryNames);

            return files.Select(f => f.FullName)
                .Concat(links.OfType<FileInfo>().Select(l => l.FullName));
        }

        /// <summary>
        /// Everything under <paramref name="root"/>, without following links to directories: its real
        /// subdirectories, its files that aren't links, and its links, to files and directories alike.
        /// </summary>
        public static (List<string> Directories, List<FileInfo> Files, List<FileSystemInfo> Links) GetTreeWithoutFollowingLinks(string root, IReadOnlyCollection<string> skipDirectoryNames = null)
        {
            var directories = new List<string>();
            var files = new List<FileInfo>();
            var links = new List<FileSystemInfo>();

            if (String.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                return (directories, files, links);

            var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true, RecurseSubdirectories = false };
            var pending = new Stack<DirectoryInfo>();

            pending.Push(new DirectoryInfo(root));

            while (pending.Count > 0)
            {
                var directory = pending.Pop();

                IEnumerable<FileSystemInfo> entries;

                try
                {
                    entries = directory.EnumerateFileSystemInfos("*", options).ToList();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                foreach (var entry in entries)
                {
                    if (entry.LinkTarget != null)
                    {
                        links.Add(entry);
                    }
                    else if (entry is DirectoryInfo subdirectory)
                    {
                        if (skipDirectoryNames != null && skipDirectoryNames.Contains(subdirectory.Name))
                            continue;

                        directories.Add(subdirectory.FullName);
                        pending.Push(subdirectory);
                    }
                    else if (entry is FileInfo file)
                    {
                        files.Add(file);
                    }
                }
            }

            return (directories, files, links);
        }

        /// <summary>
        /// Recreates a link from under <paramref name="oldRoot"/> at the same place under
        /// <paramref name="newRoot"/>. A link to somewhere under the old root points under the new one.
        /// Where links can't be made, e.g. on Windows without the privilege, a link to a file is copied as
        /// that file.
        /// </summary>
        public static void CopyLink(FileSystemInfo link, string oldRoot, string newRoot)
        {
            var oldPrefix = Path.GetFullPath(oldRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var destination = Path.Combine(newRoot, Path.GetRelativePath(oldRoot, link.FullName));
            var target = link.LinkTarget;

            if (Path.IsPathRooted(target) && Path.GetFullPath(target).StartsWith(oldPrefix, StringComparison.Ordinal))
                target = Path.Combine(newRoot, Path.GetRelativePath(oldRoot, target));

            Directory.CreateDirectory(Path.GetDirectoryName(destination));

            try
            {
                if (link is DirectoryInfo)
                    Directory.CreateSymbolicLink(destination, target);
                else
                    File.CreateSymbolicLink(destination, target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (link is FileInfo && File.Exists(link.FullName))
                    File.Copy(link.FullName, destination, overwrite: true);
            }
        }

        public static int DeletePartialExtraction(string destination, IEnumerable<string> createdFiles, bool removeDestinationIfEmpty = false)
        {
            if (String.IsNullOrWhiteSpace(destination) || createdFiles == null)
                return 0;

            var root = NormalizeDirectory(destination);
            var deleted = 0;
            var parents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var file in createdFiles)
            {
                if (String.IsNullOrWhiteSpace(file))
                    continue;

                try
                {
                    if (!IsUnder(root, file))
                        continue;

                    if (File.Exists(file))
                    {
                        File.Delete(file);
                        deleted++;
                    }

                    var parent = Path.GetDirectoryName(file);

                    if (!String.IsNullOrWhiteSpace(parent))
                        parents.Add(parent);
                }
                catch
                {
                    // A file we cannot remove is not worth failing the cleanup over; the caller is
                    // already handling an install failure.
                }
            }

            // Deepest first, so a nested directory empties before its parent is considered.
            foreach (var parent in parents.OrderByDescending(d => d.Length))
            {
                var current = parent;

                while (!String.IsNullOrWhiteSpace(current) && IsUnder(root, current))
                {
                    try
                    {
                        if (!Directory.Exists(current) || Directory.EnumerateFileSystemEntries(current).Any())
                            break;

                        Directory.Delete(current);
                    }
                    catch
                    {
                        break;
                    }

                    current = Path.GetDirectoryName(current);
                }
            }

            if (removeDestinationIfEmpty)
            {
                try
                {
                    if (Directory.Exists(root) && !Directory.EnumerateFileSystemEntries(root).Any())
                        Directory.Delete(root);
                }
                catch
                {
                    // Leaving an empty directory behind is harmless.
                }
            }

            return deleted;
        }

        /// <summary>Whether <paramref name="path"/> sits strictly inside <paramref name="root"/>.</summary>
        private static bool IsUnder(string root, string path)
        {
            string candidate;

            try
            {
                candidate = NormalizeDirectory(path);
            }
            catch
            {
                return false;
            }

            return candidate.Length > root.Length
                   && candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                   && (candidate[root.Length] == Path.DirectorySeparatorChar
                       || candidate[root.Length] == Path.AltDirectorySeparatorChar);
        }

        private static string NormalizeDirectory(string path) =>
            Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        public static bool IsDirectoryWritable(string path)
        {
            try
            {
                Directory.CreateDirectory(path);

                var probeFile = Path.Combine(path, $".writetest.{Guid.NewGuid():N}.tmp");

                using (var fs = new FileStream(probeFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.WriteByte(0);
                }

                File.Delete(probeFile);

                return true;
            }
            catch
            {
                return false;
            }
        }

        public static void MoveContents(string source, string destination)
        {
            if (String.IsNullOrWhiteSpace(source))
                throw new ArgumentException("Source directory cannot be empty", nameof(source));
            
            if (String.IsNullOrWhiteSpace(destination))
                throw new ArgumentException("Destination directory cannot be empty", nameof(destination));

            if (!Directory.Exists(source))
                throw new DirectoryNotFoundException(source);
            
            MoveDirectoryRecursive(source, destination);
        }

        private static void MoveDirectoryRecursive(string source, string destination)
        {
            Directory.CreateDirectory(destination);

            foreach (var file in Directory.GetFiles(source))
            {
                var fileName = Path.GetFileName(file);
                var destinationFile = Path.Combine(destination, fileName);
                
                if (File.Exists(destinationFile))
                    BackupExistingFile(destinationFile);
                
                File.Move(file, destinationFile);
            }

            foreach (var directory in Directory.GetDirectories(source))
            {
                var directoryName = Path.GetFileName(directory);
                var destinationDirectory = Path.Combine(destination, directoryName);
                
                MoveDirectoryRecursive(directory, destinationDirectory);
                
                if (Directory.GetFileSystemEntries(directory).Length == 0)
                    Directory.Delete(directory, true);
            }
        }

        private static void BackupExistingFile(string destination)
        {
            var backupFile = destination + ".bak";
            
            if (File.Exists(backupFile))
                BackupExistingFile(backupFile);
            
            File.Move(destination, backupFile);
        }
    }
}
