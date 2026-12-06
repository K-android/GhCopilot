using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace GhCopilot.Core.Host
{
    /// <summary>
    /// Structured result returned to the UI after running retrieval, Gemini generation, validation, and preview spawn.
    /// </summary>
    public sealed class CopilotGenerationResponse
    {
        public bool IsSuccess { get; set; }
        public string StatusLine { get; set; } = string.Empty;
        public string Explanation { get; set; } = string.Empty;
        public List<string> ValidatorWarnings { get; set; } = new List<string>();
        public List<string> RuntimeMessages { get; set; } = new List<string>();
        public int NodeCount { get; set; }
        public int WireCount { get; set; }
        public int AttemptsUsed { get; set; }
        public int EstimatedInputTokens { get; set; }
        public int PromptTokens { get; set; }
        public int ResponseTokens { get; set; }
        public long DurationMs { get; set; }
        public string ModelId { get; set; } = string.Empty;
        public string Provider { get; set; } = string.Empty;
        public string? ViewportImageBase64Png { get; set; }
        public string ViewportVerificationSummary { get; set; } = string.Empty;
        public bool IsPlanProposal { get; set; }
        public string? UserChoiceJson { get; set; }
        public bool HasDiffPreview { get; set; }
        public string DiffPreviewSummary { get; set; } = string.Empty;
        public string BackupFilePath { get; set; } = string.Empty;
        public List<string> SavedFilePaths { get; set; } = new List<string>();
        public string DryRunSummary { get; set; } = string.Empty;
        public string? LiveScriptJson { get; set; }
        public List<string> CreatedObjectIds { get; set; } = new List<string>();
        public List<string> SuggestedNextSteps { get; set; } = new List<string>();
        public string? HandoffJson { get; set; }
    }

    public sealed class GhOrganizeResult
    {
        public bool Ok { get; set; }
        public int GroupsCreated { get; set; }
        public int NodesGrouped { get; set; }
        public string Summary { get; set; } = string.Empty;
        public List<string> Warnings { get; set; } = new List<string>();
    }

    public sealed class GhSolveIssue
    {
        public string NodeId { get; set; } = string.Empty;
        public string InstanceGuid { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Level { get; set; } = "Warning";
        public string Message { get; set; } = string.Empty;
    }

    public sealed class GhMissingPluginInfo
    {
        public string Name { get; set; } = string.Empty;
        public string ComponentGuid { get; set; } = string.Empty;
        public string PluginHint { get; set; } = string.Empty;
        public string InstanceGuid { get; set; } = string.Empty;
    }

    public sealed class GhSolveDiagnosticsReport
    {
        public bool Ok { get; set; }
        public int TotalComponents { get; set; }
        public int ErrorCount { get; set; }
        public int WarningCount { get; set; }
        public int MissingPluginCount { get; set; }
        public string Summary { get; set; } = string.Empty;
        public List<GhSolveIssue> Issues { get; set; } = new List<GhSolveIssue>();
        public List<GhMissingPluginInfo> MissingPlugins { get; set; } = new List<GhMissingPluginInfo>();
    }

    public sealed class GhGroupSummaryCard
    {
        public string InstanceGuid { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Kind { get; set; } = "group";
        public int MemberCount { get; set; }
        public int ErrorCount { get; set; }
        public int WarningCount { get; set; }
        public float CenterX { get; set; }
        public float CenterY { get; set; }
        public string Summary { get; set; } = string.Empty;
    }

    public sealed class GhDoorLink
    {
        public string Name { get; set; } = string.Empty;
        public string FromGuid { get; set; } = string.Empty;
        public string FromLabel { get; set; } = string.Empty;
        public string ToGuid { get; set; } = string.Empty;
        public string ToLabel { get; set; } = string.Empty;
        public bool IsWireless { get; set; }
    }

    public sealed class GhCanvasSearchMatch
    {
        public string InstanceGuid { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string NickName { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
        public bool HasError { get; set; }
        public bool HasWarning { get; set; }
        public float X { get; set; }
        public float Y { get; set; }
    }

    public sealed class GhCanvasMapResult
    {
        public bool Ok { get; set; }
        public string Summary { get; set; } = string.Empty;
        public int TotalObjects { get; set; }
        public List<GhGroupSummaryCard> Groups { get; set; } = new List<GhGroupSummaryCard>();
        public List<GhDoorLink> Doors { get; set; } = new List<GhDoorLink>();
        public List<GhCanvasSearchMatch> Matches { get; set; } = new List<GhCanvasSearchMatch>();
    }

    public sealed class GhCanvasCaptureResult
    {
        public bool Ok { get; set; }
        public string Base64Png { get; set; } = string.Empty;
        public int Width { get; set; }
        public int Height { get; set; }
        public string DocumentName { get; set; } = string.Empty;
        public string Scope { get; set; } = "extents";
        public string Summary { get; set; } = string.Empty;
        public string SavedPath { get; set; } = string.Empty;
        public string Error { get; set; } = string.Empty;
    }

    public interface IHeadlessProgressSource
    {
        event System.Action<string>? ProgressStageChanged;
    }

    public interface IGrasshopperNavigatorBridge
    {
        GhSolveDiagnosticsReport DiagnoseCanvasSolve();
        GhCanvasMapResult InspectCanvasNavigation(string? searchQuery = null);
        bool FocusCanvasObject(string instanceGuid, out string status, bool selectObject = true, float? zoom = null);
    }

    public interface IGrasshopperCanvasCaptureBridge
    {
        GhCanvasCaptureResult CaptureGrasshopperCanvas(
            string scope = "extents",
            IReadOnlyList<string>? nodeGuids = null,
            int maxWidth = 1024);
    }

    public interface IGrasshopperCanvasOrganizerBridge
    {
        GhOrganizeResult OrganizeAndGroupCanvas(bool groupByStage = true);
        GhOrganizeResult CreateCanvasZoneOrLock(string kind, string name);
    }

    public sealed class GhBakeResult
    {
        public bool Ok { get; set; }
        public string Scope { get; set; } = "selected";
        public int BakedCount { get; set; }
        public List<string> BakedObjectIds { get; set; } = new List<string>();
        public List<string> TargetLayers { get; set; } = new List<string>();
        public string Summary { get; set; } = string.Empty;
        public List<string> Warnings { get; set; } = new List<string>();
    }

    /// <summary>
    /// Optional capability interface for 3-scope Grasshopper baking to Rhino with BIM auto-layering.
    /// </summary>
    public interface IGrasshopperBakeBridge
    {
        GhBakeResult BakeToRhino(string scope, string? targetLayer = null, string? bimCategory = null, bool autoLayer = true);
    }

    /// <summary>
    /// Optional capability interface for Grasshopper file backups, saving .gh/.ghx files, and opening .gh/.ghx files.
    /// </summary>
    public interface IGrasshopperFileBridge
    {
        bool TryBackupActiveDocument(out string backupPath);
        bool TrySaveActiveDocument(string? requestedPath, bool overwrite, out string savedPath, out string error);
        bool TryOpenDocument(string filePath, out string status, out string error);
    }

    /// <summary>
    /// Contract implemented by the Grasshopper (.gha) host adapter and consumed by the Rhino (.rhp) and GH UIs.
    /// </summary>
    public interface IGrasshopperHostBridge
    {
        /// <summary>
        /// Gets a value indicating whether at least one Grasshopper canvas has been created in this session.
        /// </summary>
        bool IsCanvasCreated { get; }

        /// <summary>
        /// Gets the number of component/object proxies currently loaded in Grasshopper's ComponentServer.
        /// </summary>
        int LoadedProxyCount { get; }

        /// <summary>
        /// Gets a value indicating whether a preview group is currently active and awaiting Accept or Reject.
        /// </summary>
        bool HasActivePreview { get; }

        /// <summary>
        /// Returns a human-readable summary of the active Grasshopper runtime state.
        /// </summary>
        string GetRuntimeStatusSummary();

        /// <summary>
        /// Spawns the hardcoded Phase 1 demonstration graph into a preview group on the active Grasshopper canvas.
        /// </summary>
        string SpawnDemoGraph();

        /// <summary>
        /// Accepts the active preview group (keeps spawned objects and recolours the group).
        /// </summary>
        bool AcceptActivePreview();

        /// <summary>
        /// Rejects the active preview group (removes all spawned objects and the group in a single undo step).
        /// </summary>
        bool RejectActivePreview();

        /// <summary>
        /// Ensures the component index is loaded/built and dumps it to a local JSON file for inspection.
        /// </summary>
        string DumpIndexToJson();

        /// <summary>
        /// Forces a rescan of the configured shared company library folder and rebuilds the index cache if needed.
        /// </summary>
        string ReloadCompanyLibrary();

        /// <summary>
        /// Saves the currently selected Grasshopper canvas objects as a reusable few-shot recipe.
        /// </summary>
        string SaveSelectionAsRecipe(string recipeName, string description);

        /// <summary>
        /// Saves optional API key (DPAPI-encrypted) and Gemini model ID to local settings.
        /// </summary>
        void SaveApiKeyAndModel(string? apiKey, string? modelId);

        /// <summary>
        /// Returns the configured Gemini model ID.
        /// </summary>
        string GetConfiguredModelId();

        /// <summary>
        /// Checks via Gemini ListModels whether the configured model ID is available.
        /// </summary>
        Task<string> VerifyConfiguredModelAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Runs the end-to-end retrieval, Gemini generation, validation/repair loop, and preview spawn for a prompt.
        /// </summary>
        Task<string> GenerateGraphFromPromptAsync(string prompt, CancellationToken cancellationToken = default);

        /// <summary>
        /// Runs prompt generation and returns structured explanation, warnings, and status details for the UI.
        /// </summary>
        Task<CopilotGenerationResponse> RunPromptAsync(string prompt, CancellationToken cancellationToken = default);

        /// <summary>
        /// Serializes selected canvas objects and asks Gemini to explain how they work (including any runtime messages).
        /// </summary>
        Task<CopilotGenerationResponse> ExplainSelectionAsync(string? userHint = null, CancellationToken cancellationToken = default);

        /// <summary>
        /// Serializes selected canvas objects and runtime errors, generates a replacement GraphSpec, and previews it without deleting originals until Accept.
        /// </summary>
        Task<CopilotGenerationResponse> FixSelectionAsync(string? userHint = null, CancellationToken cancellationToken = default);

        /// <summary>
        /// Opens or focuses the modeless Eto Form window owned by Rhino/Grasshopper.
        /// </summary>
        void ShowModelessCopilotWindow();
    }
}
