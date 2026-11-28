using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GhCopilot.Core;
using GhCopilot.Core.Host;
using GhCopilot.Core.Llm;
using Xunit;

namespace GhCopilot.Tests
{
    public sealed class HostRegistryTests : IDisposable
    {
        public HostRegistryTests()
        {
            CopilotHostRegistry.ResetForTests();
        }

        public void Dispose()
        {
            CopilotHostRegistry.ResetForTests();
        }

        [Fact]
        public void GrasshopperBridge_InitiallyNull_AndDiagnosticReportReflectsUnregisteredState()
        {
            Assert.Null(CopilotHostRegistry.GrasshopperBridge);

            string report = CopilotHostRegistry.GetDiagnosticReport();

            Assert.Contains($"{PluginConstants.ProductName} v{PluginConstants.Version}", report);
            Assert.Contains("Grasshopper bridge: Not registered", report);
        }

        [Fact]
        public void RegisterGrasshopperBridge_ThrowsOnNull()
        {
            Assert.Throws<ArgumentNullException>(() => CopilotHostRegistry.RegisterGrasshopperBridge(null!));
        }

        [Fact]
        public void RegisterGrasshopperBridge_StoresBridgeAndPopulatesDiagnosticReport()
        {
            var fake = new FakeGrasshopperBridge(
                isCanvasCreated: true,
                loadedProxyCount: 42,
                summary: "Test GH session ready");

            CopilotHostRegistry.RegisterGrasshopperBridge(fake);

            Assert.Same(fake, CopilotHostRegistry.GrasshopperBridge);

            string report = CopilotHostRegistry.GetDiagnosticReport();
            Assert.Contains("Grasshopper bridge: Registered", report);
            Assert.Contains("Canvas created: True", report);
            Assert.Contains("Loaded proxies: 42", report);
            Assert.Contains("Summary: Test GH session ready", report);
        }

        [Fact]
        public void CoreAssembly_HasZeroRhinoGrasshopperOrEtoReferences()
        {
            var referencedNames = typeof(CopilotHostRegistry).Assembly
                .GetReferencedAssemblies()
                .Select(a => a.Name ?? string.Empty)
                .ToArray();

            Assert.DoesNotContain(referencedNames, name =>
                name.StartsWith("Rhino", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("Grasshopper", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("GH_IO", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("Eto", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void PluginConstants_GuidsAreValidAndDistinct()
        {
            var rhinoId = Guid.Parse(PluginConstants.RhinoPlugInId);
            var ghId = Guid.Parse(PluginConstants.GhAssemblyId);
            var panelId = Guid.Parse(PluginConstants.DockPanelId);

            Assert.NotEqual(Guid.Empty, rhinoId);
            Assert.NotEqual(Guid.Empty, ghId);
            Assert.NotEqual(Guid.Empty, panelId);
            Assert.NotEqual(rhinoId, ghId);
            Assert.NotEqual(rhinoId, panelId);
            Assert.NotEqual(ghId, panelId);
        }

        [Fact]
        public void RegisterGrasshopperBridge_RaisesGrasshopperBridgeRegisteredEvent()
        {
            CopilotHostRegistry.ResetForTests();
            int raised = 0;
            EventHandler handler = (_, _) => raised++;
            CopilotHostRegistry.GrasshopperBridgeRegistered += handler;
            try
            {
                var fake = new FakeGrasshopperBridge(true, 10, "Ready");
                CopilotHostRegistry.RegisterGrasshopperBridge(fake);
                Assert.Equal(1, raised);
                Assert.Same(fake, CopilotHostRegistry.GrasshopperBridge);
            }
            finally
            {
                CopilotHostRegistry.GrasshopperBridgeRegistered -= handler;
                CopilotHostRegistry.ResetForTests();
            }
        }

        [Fact]
        public void RhinoBridge_InitiallyNull_AndDiagnosticReportReflectsUnregisteredState()
        {
            Assert.Null(CopilotHostRegistry.RhinoBridge);
            string report = CopilotHostRegistry.GetDiagnosticReport();
            Assert.Contains("Rhino Direct bridge: Not registered", report);
        }

        [Fact]
        public void RegisterRhinoBridge_ThrowsOnNull()
        {
            Assert.Throws<ArgumentNullException>(() => CopilotHostRegistry.RegisterRhinoBridge(null!));
        }

        [Fact]
        public void RegisterRhinoBridge_StoresBridgeRaisesEventAndPopulatesDiagnosticReport()
        {
            CopilotHostRegistry.ResetForTests();
            int raised = 0;
            EventHandler handler = (_, _) => raised++;
            CopilotHostRegistry.RhinoBridgeRegistered += handler;
            try
            {
                var fake = new FakeRhinoBridge("Doc=Test.3dm, Units=Millimeters");
                CopilotHostRegistry.RegisterRhinoBridge(fake);
                Assert.Equal(1, raised);
                Assert.Same(fake, CopilotHostRegistry.RhinoBridge);

                string report = CopilotHostRegistry.GetDiagnosticReport();
                Assert.Contains("Rhino Direct bridge: Registered", report);
                Assert.Contains("Doc=Test.3dm, Units=Millimeters", report);
            }
            finally
            {
                CopilotHostRegistry.RhinoBridgeRegistered -= handler;
                CopilotHostRegistry.ResetForTests();
            }
        }

        [Fact]
        public void RegisterGrasshopper2Bridge_StoresBridgeRaisesEventAndPopulatesDiagnosticReport()
        {
            CopilotHostRegistry.ResetForTests();
            int raised = 0;
            EventHandler handler = (_, _) => raised++;
            CopilotHostRegistry.Grasshopper2BridgeRegistered += handler;
            try
            {
                Assert.Null(CopilotHostRegistry.Grasshopper2Bridge);
                string emptyReport = CopilotHostRegistry.GetDiagnosticReport();
                Assert.Contains("Grasshopper 2 bridge: Not registered", emptyReport);

                var fake = new FakeGrasshopperBridge(true, 88, "GH2 ready in Rhino 9");
                CopilotHostRegistry.RegisterGrasshopper2Bridge(fake);

                Assert.Equal(1, raised);
                Assert.Same(fake, CopilotHostRegistry.Grasshopper2Bridge);
                Assert.Null(CopilotHostRegistry.GrasshopperBridge);

                string report = CopilotHostRegistry.GetDiagnosticReport();
                Assert.Contains("Grasshopper 2 bridge: Registered", report);
                Assert.Contains("GH2 Canvas created: True", report);
                Assert.Contains("GH2 Loaded proxies: 88", report);
                Assert.Contains("GH2 Summary: GH2 ready in Rhino 9", report);
            }
            finally
            {
                CopilotHostRegistry.Grasshopper2BridgeRegistered -= handler;
                CopilotHostRegistry.ResetForTests();
            }
        }

        private sealed class FakeRhinoBridge : IRhinoHostBridge
        {
            private readonly string _summary;

            public FakeRhinoBridge(string summary)
            {
                _summary = summary;
            }

            public ChatSession Session { get; } = new ChatSession();
            public bool CanUndoLastTurn => false;
            public bool HasActiveDocument => true;
            public event Action<int>? TokenEstimateChanged { add { } remove { } }
            public event Action<string>? ProgressStageChanged { add { } remove { } }
            public event EventHandler? RhinoStateChanged { add { } remove { } }

            public Task<CopilotGenerationResponse> SendRhinoChatAsync(string prompt, bool explainOnly = false, CancellationToken cancellationToken = default) =>
                Task.FromResult(new CopilotGenerationResponse { IsSuccess = true, StatusLine = "Fake rhino done" });

            public string UndoLastRhinoTurn() => "Undid";
            public string SpawnRhinoDemo() => "Spawned";
            public void NewChat() => Session.Clear();
            public string GetRhinoStatusSummary() => _summary;
        }

        private sealed class FakeGrasshopperBridge : IGrasshopperHostBridge
        {
            private readonly string _summary;

            public FakeGrasshopperBridge(bool isCanvasCreated, int loadedProxyCount, string summary)
            {
                IsCanvasCreated = isCanvasCreated;
                LoadedProxyCount = loadedProxyCount;
                _summary = summary;
            }

            public bool IsCanvasCreated { get; }
            public int LoadedProxyCount { get; }
            public bool HasActivePreview { get; private set; }

            public string GetRuntimeStatusSummary() => _summary;

            public string SpawnDemoGraph()
            {
                HasActivePreview = true;
                return "Fake demo spawned";
            }

            public bool AcceptActivePreview()
            {
                if (!HasActivePreview)
                {
                    return false;
                }

                HasActivePreview = false;
                return true;
            }

            public bool RejectActivePreview()
            {
                if (!HasActivePreview)
                {
                    return false;
                }

                HasActivePreview = false;
                return true;
            }

            public string DumpIndexToJson() => "Fake dump written";

            public string ReloadCompanyLibrary() => "Fake reloaded";

            public string SaveSelectionAsRecipe(string recipeName, string description) => "Fake recipe saved";

            public void SaveApiKeyAndModel(string? apiKey, string? modelId)
            {
            }

            public string GetConfiguredModelId() => "gemini-3.6-flash";

            public Task<string> VerifyConfiguredModelAsync(CancellationToken cancellationToken = default) =>
                Task.FromResult("Fake verified");

            public Task<string> GenerateGraphFromPromptAsync(string prompt, CancellationToken cancellationToken = default) =>
                Task.FromResult("Fake generated");

            public Task<CopilotGenerationResponse> RunPromptAsync(string prompt, CancellationToken cancellationToken = default) =>
                Task.FromResult(new CopilotGenerationResponse { IsSuccess = true, StatusLine = "Fake generated" });

            public Task<CopilotGenerationResponse> ExplainSelectionAsync(string? userHint = null, CancellationToken cancellationToken = default) =>
                Task.FromResult(new CopilotGenerationResponse { IsSuccess = true, StatusLine = "Fake explained", Explanation = "Fake explanation" });

            public Task<CopilotGenerationResponse> FixSelectionAsync(string? userHint = null, CancellationToken cancellationToken = default) =>
                Task.FromResult(new CopilotGenerationResponse { IsSuccess = true, StatusLine = "Fake fixed" });

            public void ShowModelessCopilotWindow()
            {
            }
        }
    }
}
