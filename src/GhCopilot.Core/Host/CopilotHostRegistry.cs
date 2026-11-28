using System;
using System.Runtime.InteropServices;
using System.Text;
using GhCopilot.Core.Llm;

namespace GhCopilot.Core.Host
{
    /// <summary>
    /// Thread-safe in-process registry connecting the Rhino (.rhp) and Grasshopper (.gha) host plugins.
    /// </summary>
    public static class CopilotHostRegistry
    {
        private static readonly object SyncLock = new object();
        private static IGrasshopperHostBridge? _grasshopperBridge;
        private static IGrasshopperHostBridge? _grasshopper2Bridge;
        private static IRhinoHostBridge? _rhinoBridge;

        /// <summary>
        /// Unified conversation session shared across Rhino Direct and Grasshopper hosts
        /// so planning, schematic approvals, and follow-up edits preserve full context.
        /// </summary>
        public static ChatSession SharedSession { get; } = new ChatSession();

        /// <summary>
        /// Raised after the Grasshopper host bridge registers during PriorityLoad.
        /// </summary>
        public static event EventHandler? GrasshopperBridgeRegistered;

        /// <summary>
        /// Raised after the Grasshopper 2 host bridge registers during plugin OnLoaded.
        /// </summary>
        public static event EventHandler? Grasshopper2BridgeRegistered;

        /// <summary>
        /// Raised after the Rhino direct host bridge registers.
        /// </summary>
        public static event EventHandler? RhinoBridgeRegistered;

        /// <summary>
        /// Gets the registered Grasshopper host bridge, or null if Grasshopper has not loaded yet.
        /// </summary>
        public static IGrasshopperHostBridge? GrasshopperBridge
        {
            get
            {
                lock (SyncLock)
                {
                    return _grasshopperBridge;
                }
            }
        }

        /// <summary>
        /// Gets the registered Grasshopper 2 host bridge, or null if Grasshopper 2 has not loaded yet.
        /// </summary>
        public static IGrasshopperHostBridge? Grasshopper2Bridge
        {
            get
            {
                lock (SyncLock)
                {
                    return _grasshopper2Bridge;
                }
            }
        }

        /// <summary>
        /// Gets the registered Rhino direct host bridge, or null if not registered yet.
        /// </summary>
        public static IRhinoHostBridge? RhinoBridge
        {
            get
            {
                lock (SyncLock)
                {
                    return _rhinoBridge;
                }
            }
        }

        /// <summary>
        /// Registers the Grasshopper host bridge instance created during PriorityLoad.
        /// </summary>
        public static void RegisterGrasshopperBridge(IGrasshopperHostBridge bridge)
        {
            if (bridge is null)
            {
                throw new ArgumentNullException(nameof(bridge));
            }

            lock (SyncLock)
            {
                _grasshopperBridge = bridge;
            }

            GrasshopperBridgeRegistered?.Invoke(null, EventArgs.Empty);
        }

        /// <summary>
        /// Registers the Grasshopper 2 host bridge instance created during GH2 plugin load.
        /// </summary>
        public static void RegisterGrasshopper2Bridge(IGrasshopperHostBridge bridge)
        {
            if (bridge is null)
            {
                throw new ArgumentNullException(nameof(bridge));
            }

            lock (SyncLock)
            {
                _grasshopper2Bridge = bridge;
            }

            Grasshopper2BridgeRegistered?.Invoke(null, EventArgs.Empty);
        }

        /// <summary>
        /// Registers the direct Rhino host bridge instance created during plug-in initialization.
        /// </summary>
        public static void RegisterRhinoBridge(IRhinoHostBridge bridge)
        {
            if (bridge is null)
            {
                throw new ArgumentNullException(nameof(bridge));
            }

            lock (SyncLock)
            {
                _rhinoBridge = bridge;
            }

            RhinoBridgeRegistered?.Invoke(null, EventArgs.Empty);
        }

        internal static void ResetForTests()
        {
            lock (SyncLock)
            {
                _grasshopperBridge = null;
                _grasshopper2Bridge = null;
                _rhinoBridge = null;
            }
            SharedSession.Clear();
        }

        /// <summary>
        /// Builds a diagnostic status string for Phase 0 load verification.
        /// </summary>
        public static string GetDiagnosticReport()
        {
            IGrasshopperHostBridge? bridge = GrasshopperBridge;
            IGrasshopperHostBridge? bridge2 = Grasshopper2Bridge;
            IRhinoHostBridge? rhinoBridge = RhinoBridge;
            var sb = new StringBuilder();
            sb.AppendLine($"{PluginConstants.ProductName} v{PluginConstants.Version}");
            sb.AppendLine($"Runtime: {RuntimeInformation.FrameworkDescription}");
            sb.AppendLine($"OS: {RuntimeInformation.OSDescription}");

            if (rhinoBridge is null)
            {
                sb.AppendLine("Rhino Direct bridge: Not registered");
            }
            else
            {
                sb.AppendLine("Rhino Direct bridge: Registered");
                sb.AppendLine($"Rhino summary: {rhinoBridge.GetRhinoStatusSummary()}");
            }

            if (bridge is null)
            {
                sb.AppendLine("Grasshopper bridge: Not registered (open Grasshopper to initialize .gha bridge)");
            }
            else
            {
                sb.AppendLine("Grasshopper bridge: Registered");
                sb.AppendLine($"Canvas created: {bridge.IsCanvasCreated}");
                sb.AppendLine($"Loaded proxies: {bridge.LoadedProxyCount}");
                sb.AppendLine($"Summary: {bridge.GetRuntimeStatusSummary()}");
            }

            if (bridge2 is null)
            {
                sb.AppendLine("Grasshopper 2 bridge: Not registered (open Grasshopper 2 in Rhino 9 to initialize)");
            }
            else
            {
                sb.AppendLine("Grasshopper 2 bridge: Registered");
                sb.AppendLine($"GH2 Canvas created: {bridge2.IsCanvasCreated}");
                sb.AppendLine($"GH2 Loaded proxies: {bridge2.LoadedProxyCount}");
                sb.AppendLine($"GH2 Summary: {bridge2.GetRuntimeStatusSummary()}");
            }

            return sb.ToString().TrimEnd();
        }
    }
}
