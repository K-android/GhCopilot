using System;
using System.Runtime.InteropServices;
using GhCopilot.Core.Host;
using GhCopilot.Gh2.Host;
using Grasshopper2.Framework;

[assembly: Guid("9C6F2A41-8E13-4B75-A2D9-4F1E8B3C6D92")]

namespace GhCopilot.Gh2
{
    /// <summary>
    /// Grasshopper 2 plugin entry point for Rhino 9. Registers <see cref="Grasshopper2HostBridge"/>
    /// with <see cref="CopilotHostRegistry"/> so standalone and Mantis headless sessions can control GH2 canvases.
    /// Plugin identity (Id, Name, Info, Version) is sourced from assembly attributes / csproj metadata.
    /// </summary>
    public sealed class Gh2CopilotPlugin : Plugin
    {
        public override void OnLoaded()
        {
            base.OnLoaded();
            try
            {
                if (CopilotHostRegistry.Grasshopper2Bridge is null)
                {
                    CopilotHostRegistry.RegisterGrasshopper2Bridge(new Grasshopper2HostBridge());
                }
            }
            catch (Exception ex)
            {
                StartupDiagnostics.Write("GH2 bridge registration failed in OnLoaded.", ex);
            }
        }
    }
}
