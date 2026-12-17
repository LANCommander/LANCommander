using LANCommander.SDK.Enums;
using LANCommander.SDK.Helpers;
using System.Management.Automation;

namespace LANCommander.SDK.PowerShell.Cmdlets
{
    /// <summary>
    /// The platform the script's game runs on: Windows for a game that plays through WINE, else the
    /// host's own.
    /// </summary>
    [Cmdlet(VerbsCommon.Get, "Runtime")]
    [OutputType(typeof(RuntimePlatform))]
    public class GetRuntimeCmdlet : PSCmdlet
    {
        [Parameter(HelpMessage = "Report the host's own platform, even for a game that plays through WINE.")]
        public SwitchParameter HostPlatform { get; set; }

        protected override void ProcessRecord()
        {
            if (!HostPlatform && WineCmdletHelper.GetWineEnvironment(this) != null)
                WriteObject(RuntimePlatform.Windows);
            else
                WriteObject(EnvironmentHelper.GetCurrentRuntime());
        }
    }
}
