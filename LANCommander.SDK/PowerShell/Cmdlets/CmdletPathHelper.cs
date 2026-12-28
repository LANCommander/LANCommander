using System.Management.Automation;

namespace LANCommander.SDK.PowerShell.Cmdlets
{
    internal static class CmdletPathHelper
    {
        /// <summary>
        /// The file system path a script's path names, resolved the way PowerShell's own cmdlets resolve
        /// it: relative to the script's current location rather than the launcher's, and through the
        /// session's drives, so a WINE game's C:\users\steamuser\... names the file in its prefix.
        /// A path PowerShell can't resolve is returned as it was given.
        /// </summary>
        public static string ToFileSystemPath(PSCmdlet cmdlet, string path)
        {
            if (string.IsNullOrEmpty(path))
                return path;

            try
            {
                return cmdlet.GetUnresolvedProviderPathFromPSPath(path);
            }
            catch (System.Exception ex) when (ex is ItemNotFoundException or System.Management.Automation.DriveNotFoundException
                                                 or ProviderNotFoundException or ProviderInvocationException
                                                 or PSNotSupportedException or PSArgumentException
                                                 or System.NotSupportedException)
            {
                return path;
            }
        }
    }
}
