#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace GhCopilot.Core.Rhino
{
    public sealed class BridgeHandoffPayload
    {
        [JsonPropertyName("targetAgent")]
        public string TargetAgent { get; set; } = "archie";

        [JsonPropertyName("summary")]
        public string Summary { get; set; } = string.Empty;

        [JsonPropertyName("questionOrInstruction")]
        public string QuestionOrInstruction { get; set; } = string.Empty;

        [JsonPropertyName("manifestPath")]
        public string ManifestPath { get; set; } = string.Empty;

        [JsonPropertyName("artifacts")]
        public List<string> Artifacts { get; set; } = new List<string>();

        [JsonPropertyName("readyForRhinoApproval")]
        public bool ReadyForRhinoApproval { get; set; }

        [JsonPropertyName("proposedLayers")]
        public List<string> ProposedLayers { get; set; } = new List<string>();

        [JsonPropertyName("estimatedObjectCount")]
        public int EstimatedObjectCount { get; set; }
    }

    public sealed class BridgeHopRecord
    {
        [JsonPropertyName("hopNumber")]
        public int HopNumber { get; set; }

        [JsonPropertyName("agent")]
        public string Agent { get; set; } = string.Empty;

        [JsonPropertyName("status")]
        public string Status { get; set; } = string.Empty;

        [JsonPropertyName("summary")]
        public string Summary { get; set; } = string.Empty;

        [JsonPropertyName("questionOrInstruction")]
        public string QuestionOrInstruction { get; set; } = string.Empty;

        [JsonPropertyName("manifestPath")]
        public string ManifestPath { get; set; } = string.Empty;

        [JsonPropertyName("artifacts")]
        public List<string> Artifacts { get; set; } = new List<string>();

        [JsonPropertyName("durationMs")]
        public long DurationMs { get; set; }

        [JsonPropertyName("tokensIn")]
        public int TokensIn { get; set; }

        [JsonPropertyName("tokensOut")]
        public int TokensOut { get; set; }

        [JsonPropertyName("timestampUtc")]
        public string TimestampUtc { get; set; } = string.Empty;
    }

    public sealed class BridgeSessionState
    {
        [JsonPropertyName("bridgeSessionId")]
        public string BridgeSessionId { get; set; } = string.Empty;

        [JsonPropertyName("exchangeDir")]
        public string ExchangeDir { get; set; } = string.Empty;

        [JsonPropertyName("originalPrompt")]
        public string OriginalPrompt { get; set; } = string.Empty;

        [JsonPropertyName("direction")]
        public string Direction { get; set; } = "rhino_to_revit";

        [JsonPropertyName("lastAgent")]
        public string LastAgent { get; set; } = string.Empty;

        [JsonPropertyName("pendingResumeAgent")]
        public string PendingResumeAgent { get; set; } = string.Empty;

        [JsonPropertyName("pendingRhinoApprovalSummary")]
        public string PendingRhinoApprovalSummary { get; set; } = string.Empty;

        [JsonPropertyName("pendingRhinoApprovalManifestPath")]
        public string PendingRhinoApprovalManifestPath { get; set; } = string.Empty;

        [JsonPropertyName("pendingRhinoApprovalInstruction")]
        public string PendingRhinoApprovalInstruction { get; set; } = string.Empty;

        [JsonPropertyName("pendingRhinoProposedLayers")]
        public List<string> PendingRhinoProposedLayers { get; set; } = new List<string>();

        [JsonPropertyName("pendingRhinoArtifacts")]
        public List<string> PendingRhinoArtifacts { get; set; } = new List<string>();

        [JsonPropertyName("pendingRhinoEstimatedObjectCount")]
        public int PendingRhinoEstimatedObjectCount { get; set; }

        [JsonPropertyName("hops")]
        public List<BridgeHopRecord> Hops { get; set; } = new List<BridgeHopRecord>();

        [JsonPropertyName("updatedAtUtc")]
        public string UpdatedAtUtc { get; set; } = string.Empty;
    }

    public sealed class BridgeArtifactInfo
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("fullPath")]
        public string FullPath { get; set; } = string.Empty;

        [JsonPropertyName("sizeBytes")]
        public long SizeBytes { get; set; }
    }

    /// <summary>
    /// Heuristic entry-agent router for shared Archie &lt;-&gt; Mantis Bridge Mode.
    /// Routes Rhino selection/geometry/layer/GH prompts to Mantis first, and Revit level/sheet/clash/BIM parameter prompts to Archie first.
    /// </summary>
    public static class BridgeEntryRouter
    {
        private static readonly string[] ExplicitRhinoToRevitPatterns =
        {
            @"\bfrom\s+rhino\b",
            @"\bin\s+rhino\b",
            @"\brhino\s*(?:to|->|→|into)\s*revit\b",
            @"\bselected\b.*\brhino\b",
            @"\brhino\b.*\bselected\b",
            @"\buser\s*text\b",
            @"\brhino\s+layer",
            @"\brhino\s+geometry\b",
            @"\bgrasshopper\b",
            @"\.gh[xz]?\b",
            @"\bb-?reps?\b",
            @"\bnurbs\b",
            @"\bsubd\b"
        };

        private static readonly string[] ExplicitRevitToRhinoPatterns =
        {
            @"\bfrom\s+revit\b",
            @"\bin\s+revit\b",
            @"\brev?it\s*(?:to|->|→|into)\s*rhino\b",
            @"\bexport\s+revit\b",
            @"\brevit\s+levels?\b",
            @"\brevit\s+sheets?\b",
            @"\brevit\s+(?:walls?|floors?|roofs?|beams?|columns?|rooms?|elements?|model|families?)\b",
            @"\bbim\s+parameters?\b"
        };

        private static readonly string[] RhinoSignals =
        {
            "selected", "selection", "rhino", "grasshopper", "layer", "layers", "brep", "breps",
            "surface", "surfaces", "nurbs", "subd", "curve", "curves", "mesh", "meshes", "usertext", ".3dm"
        };

        private static readonly string[] RevitSignals =
        {
            "revit", "level", "levels", "sheet", "sheets", "clash", "clashes", "schedule", "schedules",
            "parameter", "parameters", "rfa", "family", "families", "directshape", "adaptive", "framing",
            "workset", "grid", "grids", "room", "rooms", "wall", "walls", ".rvt"
        };

        public static string ChooseEntryAgent(string prompt)
        {
            string p = (prompt ?? string.Empty).Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(p)) return "mantis";

            int rhinoScore = 0;
            int revitScore = 0;

            foreach (string pat in ExplicitRhinoToRevitPatterns)
            {
                if (Regex.IsMatch(p, pat, RegexOptions.IgnoreCase))
                    rhinoScore += 10;
            }
            foreach (string pat in ExplicitRevitToRhinoPatterns)
            {
                if (Regex.IsMatch(p, pat, RegexOptions.IgnoreCase))
                    revitScore += 10;
            }

            // Directional explicit overrides
            bool hasExplicitRhinoStart = Regex.IsMatch(p, @"\b(from\s+rhino|rhino\s*(?:to|->|→|into)\s*revit)\b", RegexOptions.IgnoreCase);
            bool hasExplicitRevitStart = Regex.IsMatch(p, @"\b(from\s+revit|revit\s*(?:to|->|→|into)\s*rhino)\b", RegexOptions.IgnoreCase);
            if (hasExplicitRhinoStart && !hasExplicitRevitStart) return "mantis";
            if (hasExplicitRevitStart && !hasExplicitRhinoStart) return "archie";

            foreach (string tok in RhinoSignals)
            {
                if (Regex.IsMatch(p, @"(^|\W)" + Regex.Escape(tok) + @"(\W|$)", RegexOptions.IgnoreCase))
                    rhinoScore += 2;
            }
            foreach (string tok in RevitSignals)
            {
                if (Regex.IsMatch(p, @"(^|\W)" + Regex.Escape(tok) + @"(\W|$)", RegexOptions.IgnoreCase))
                    revitScore += 2;
            }

            if (rhinoScore > revitScore) return "mantis";
            if (revitScore > rhinoScore) return "archie";

            if (Regex.IsMatch(p, @"\b(selected|selection|layer|layers|geometry|breps?|grasshopper)\b", RegexOptions.IgnoreCase))
                return "mantis";

            return "archie";
        }

        public static string InferDirection(string prompt)
        {
            string p = (prompt ?? string.Empty).ToLowerInvariant();
            bool r2rev = Regex.IsMatch(p, @"\b(from\s+rhino|rhino\s*(?:to|->|→|into)\s*revit)\b");
            bool rev2r = Regex.IsMatch(p, @"\b(from\s+revit|revit\s*(?:to|->|→|into)\s*rhino)\b");
            if (r2rev && !rev2r) return "rhino_to_revit";
            if (rev2r && !r2rev) return "revit_to_rhino";
            if (r2rev && rev2r) return "bidirectional";
            return string.Equals(ChooseEntryAgent(p), "mantis", StringComparison.OrdinalIgnoreCase)
                ? "rhino_to_revit"
                : "revit_to_rhino";
        }
    }

    public static class BridgeExchangeStore
    {
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = true
        };

        public static string GetBaseDirectory()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "BIMCommandCenter",
                "bridge_exchange");
        }

        public static string MakeSafeSessionId(string? raw)
        {
            if (!string.IsNullOrWhiteSpace(raw))
            {
                string cleaned = Regex.Replace(raw!.Trim(), @"[^a-zA-Z0-9_-]", "_");
                if (!string.IsNullOrWhiteSpace(cleaned))
                    return cleaned;
            }
            return $"bridge_{DateTime.UtcNow:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N").Substring(0, 6)}";
        }

        public static string GetSessionDirectory(string bridgeSessionId)
        {
            string safe = MakeSafeSessionId(bridgeSessionId);
            string dir = Path.Combine(GetBaseDirectory(), safe);
            Directory.CreateDirectory(dir);
            return dir;
        }

        public static List<BridgeArtifactInfo> ListArtifacts(string bridgeSessionId)
        {
            string dir = GetSessionDirectory(bridgeSessionId);
            if (!Directory.Exists(dir)) return new List<BridgeArtifactInfo>();

            var list = new List<BridgeArtifactInfo>();
            try
            {
                foreach (string file in Directory.GetFiles(dir, "*", SearchOption.TopDirectoryOnly)
                    .OrderByDescending(f => new FileInfo(f).LastWriteTimeUtc))
                {
                    string name = Path.GetFileName(file);
                    if (string.Equals(name, "bridge_state.json", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var fi = new FileInfo(file);
                    list.Add(new BridgeArtifactInfo
                    {
                        Name = name,
                        FullPath = file,
                        SizeBytes = fi.Exists ? fi.Length : 0
                    });
                }
            }
            catch { }
            return list;
        }

        public static void SaveState(BridgeSessionState state)
        {
            if (state == null) return;
            state.BridgeSessionId = MakeSafeSessionId(state.BridgeSessionId);
            string dir = GetSessionDirectory(state.BridgeSessionId);
            state.ExchangeDir = dir;
            state.UpdatedAtUtc = DateTime.UtcNow.ToString("o");
            string path = Path.Combine(dir, "bridge_state.json");
            File.WriteAllText(path, JsonSerializer.Serialize(state, JsonOptions));
        }

        public static BridgeSessionState? LoadState(string bridgeSessionId)
        {
            if (string.IsNullOrWhiteSpace(bridgeSessionId)) return null;
            string dir = GetSessionDirectory(bridgeSessionId);
            string path = Path.Combine(dir, "bridge_state.json");
            if (!File.Exists(path)) return null;
            try
            {
                string raw = File.ReadAllText(path);
                return JsonSerializer.Deserialize<BridgeSessionState>(raw, JsonOptions);
            }
            catch
            {
                return null;
            }
        }
    }
}
