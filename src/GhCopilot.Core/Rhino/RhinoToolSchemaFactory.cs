using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using GhCopilot.Core.Llm;

namespace GhCopilot.Core.Rhino
{
    public sealed class RhinoVerificationReport
    {
        [JsonPropertyName("passed")]
        public bool Passed { get; set; }

        [JsonPropertyName("confidence")]
        public string Confidence { get; set; } = "high";

        [JsonPropertyName("summary")]
        public string Summary { get; set; } = string.Empty;

        [JsonPropertyName("checks")]
        public List<string> Checks { get; set; } = new List<string>();

        [JsonPropertyName("issues")]
        public List<string> Issues { get; set; } = new List<string>();
    }

    public static class RhinoVerificationEngine
    {
        public static RhinoVerificationReport Verify(
            RhinoActionPlan? plan,
            int createdCount,
            int modifiedCount,
            int deletedCount,
            int invalidGeometryCount,
            int openBrepCount,
            IReadOnlyList<string>? warnings = null)
        {
            var report = new RhinoVerificationReport();
            int mutated = Math.Max(0, createdCount) + Math.Max(0, modifiedCount) + Math.Max(0, deletedCount);
            bool hasWriteOps = plan?.HasWriteOperations == true;

            if (invalidGeometryCount > 0)
            {
                report.Issues.Add($"{invalidGeometryCount} invalid Rhino geometry object(s) detected in the document.");
            }
            else
            {
                report.Checks.Add("No invalid Rhino geometry objects.");
            }

            if (hasWriteOps && mutated == 0)
            {
                string warnDetail = warnings != null && warnings.Count > 0
                    ? string.Join("; ", warnings.Take(3))
                    : "Write operations produced 0 created/modified/deleted objects.";
                report.Issues.Add(warnDetail);
            }
            else if (hasWriteOps)
            {
                report.Checks.Add($"Applied {mutated} Rhino document change(s) (created={createdCount}, modified={modifiedCount}, deleted={deletedCount}).");
            }

            if (openBrepCount > 0)
            {
                report.Checks.Add($"Note: {openBrepCount} open Brep(s) present (verify if solid/closed geometry was expected).");
            }

            if (warnings != null && warnings.Count > 0 && report.Issues.Count == 0)
            {
                report.Checks.Add($"Executor notes: {string.Join("; ", warnings.Take(3))}");
            }

            report.Passed = report.Issues.Count == 0;
            if (!report.Passed)
            {
                report.Confidence = "low";
                report.Summary = "Rhino verification failed: " + string.Join(" | ", report.Issues);
            }
            else if (openBrepCount > 0 || (warnings != null && warnings.Count > 0))
            {
                report.Confidence = "medium";
                report.Summary = $"Verified Rhino geometry ({mutated} change(s), 0 invalid objects, {openBrepCount} open Brep(s)).";
            }
            else
            {
                report.Confidence = "high";
                report.Summary = $"Verified clean Rhino geometry ({mutated} change(s), 0 invalid objects).";
            }

            return report;
        }
    }

    /// <summary>
    /// Builds Gemini/Anthropic/OpenAI-compatible native function calling declarations for Mantis (Rhino Direct Mode).
    /// Note: Schemas strictly avoid additionalProperties and empty nested properties:{} objects for Gemini compatibility.
    /// </summary>
    public static class RhinoToolSchemaFactory
    {
        public const string ToolExecuteRhinoOps = "execute_rhino_ops";
        public const string ToolInspectRhinoScene = "inspect_rhino_scene";
        public const string ToolInspectRhinoSelection = "inspect_rhino_selection";
        public const string ToolRunRhinoPython = "run_rhino_python";
        public const string ToolSaveLiveScript = "save_live_script";
        public const string ToolBakeGrasshopperToRhino = "bake_grasshopper_to_rhino";
        public const string ToolCleanupRhinoModel = "cleanup_rhino_model";
        public const string ToolOrganizeGrasshopperCanvas = "organize_grasshopper_canvas";
        public const string ToolNavigateGrasshopperCanvas = "navigate_grasshopper_canvas";
        public const string ToolCaptureGrasshopperCanvas = "capture_grasshopper_canvas";
        public const string ToolCaptureRhinoViewport = "capture_rhino_viewport";
        public const string ToolInspectBimSyncState = "inspect_bim_sync_state";
        public const string ToolLookupRhinoApi = "lookup_rhino_api";
        public const string ToolReadKnowledgeSkill = "read_knowledge_skill";
        public const string ToolBuildFromImageSpec = "build_from_image_spec";
        public const string ToolFinishWithResponse = "finish_with_response";
        public const string ToolAskUserOptions = "ask_user_options";
        public const string ToolHandoffToArchie = "handoff_to_archie";

        private static readonly HashSet<string> BridgeReadOnlyToolNames = new HashSet<string>(
            new[]
            {
                ToolInspectRhinoScene,
                ToolInspectRhinoSelection,
                ToolInspectBimSyncState,
                ToolRunRhinoPython,
                ToolLookupRhinoApi,
                ToolReadKnowledgeSkill,
                ToolCaptureRhinoViewport,
                ToolAskUserOptions,
                ToolFinishWithResponse
            },
            StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> ReadOnlyLearnToolNames = new HashSet<string>(
            new[]
            {
                ToolInspectRhinoScene,
                ToolInspectRhinoSelection,
                ToolInspectBimSyncState,
                ToolLookupRhinoApi,
                ToolReadKnowledgeSkill,
                ToolCaptureRhinoViewport,
                ToolCaptureGrasshopperCanvas,
                ToolNavigateGrasshopperCanvas,
                ToolFinishWithResponse,
                ToolAskUserOptions
            },
            StringComparer.OrdinalIgnoreCase);

        private static readonly JsonSerializerOptions ParseOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };

        public enum RhinoIntentBucket
        {
            Inspect,
            Model,
            Grasshopper,
            Bridge,
            Script
        }

        private static readonly string[] StaticUniversalToolNames =
        {
            ToolInspectRhinoScene,
            ToolInspectRhinoSelection,
            ToolAskUserOptions,
            ToolFinishWithResponse,
            ToolReadKnowledgeSkill
        };

        private static readonly Dictionary<RhinoIntentBucket, string[]> BucketSpecificToolNames = new Dictionary<RhinoIntentBucket, string[]>
        {
            [RhinoIntentBucket.Inspect] = new[]
            {
                ToolCaptureGrasshopperCanvas,
                ToolCaptureRhinoViewport,
                ToolInspectBimSyncState,
                ToolLookupRhinoApi,
                ToolNavigateGrasshopperCanvas
            },
            [RhinoIntentBucket.Model] = new[]
            {
                ToolBuildFromImageSpec,
                ToolCaptureRhinoViewport,
                ToolCleanupRhinoModel,
                ToolExecuteRhinoOps,
                ToolRunRhinoPython,
                ToolSaveLiveScript
            },
            [RhinoIntentBucket.Grasshopper] = new[]
            {
                ToolBakeGrasshopperToRhino,
                ToolCaptureGrasshopperCanvas,
                ToolNavigateGrasshopperCanvas,
                ToolOrganizeGrasshopperCanvas,
                ToolRunRhinoPython,
                ToolSaveLiveScript
            },
            [RhinoIntentBucket.Bridge] = new[]
            {
                ToolCaptureRhinoViewport,
                ToolExecuteRhinoOps,
                ToolHandoffToArchie,
                ToolInspectBimSyncState,
                ToolRunRhinoPython
            },
            [RhinoIntentBucket.Script] = new[]
            {
                ToolCaptureRhinoViewport,
                ToolExecuteRhinoOps,
                ToolLookupRhinoApi,
                ToolRunRhinoPython,
                ToolSaveLiveScript
            }
        };

        private static readonly Dictionary<string, string> ToolDisambiguationNotes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [ToolExecuteRhinoOps] = " USE WHEN: Standard primitive/curve/boolean/loft/layer ops suffice. DO NOT USE WHEN: Complex custom math, array-on-surface-normal frames, or multi-step conditionals are needed (use run_rhino_python instead). PREREQUISITE: Call inspect_rhino_selection first if user says 'this' or 'selected'.",
            [ToolRunRhinoPython] = " USE WHEN: Writing custom RhinoCommon logic, hollowing breps, arraying along curves, or headless Bridge import/export. DO NOT USE WHEN: User only wants to organize/bake an open Grasshopper canvas (use organize_grasshopper_canvas / bake_grasshopper_to_rhino).",
            [ToolBakeGrasshopperToRhino] = " USE WHEN: Baking existing Grasshopper outputs into RhinoDoc layers. DO NOT USE WHEN: Modeling directly in Rhino without an open GH definition (use run_rhino_python).",
            [ToolCleanupRhinoModel] = " USE WHEN: Auditing or cleaning duplicates, slivers, open Breps, or Default-layer clutter. DO NOT USE WHEN: Exporting/importing Bridge manifests.",
            [ToolOrganizeGrasshopperCanvas] = " USE WHEN: Grouping, tidying, or locking components on the open Grasshopper canvas. DO NOT USE WHEN: Baking geometry (use bake_grasshopper_to_rhino).",
            [ToolNavigateGrasshopperCanvas] = " USE WHEN: Finding/focusing groups, doors, or errors on an open Grasshopper canvas. DO NOT USE WHEN: Inspecting 3D RhinoDoc objects (use inspect_rhino_scene).",
            [ToolBuildFromImageSpec] = " USE WHEN: Reconstructing massing/facade primitives from an attached photo or elevation sketch. DO NOT USE WHEN: Editing already-modeled Rhino geometry.",
            [ToolSaveLiveScript] = " USE WHEN: Creating a reusable parametric script with interactive sliders stored in .3dm UserText. DO NOT USE WHEN: Running a one-off inspection or Bridge import.",
            [ToolHandoffToArchie] = " USE WHEN: Reporting completed Bridge inspection, verified export artifacts, or staged Revit->Rhino approval back to Archie. PREREQUISITE: Ensure manifest/files actually exist in BRIDGE_EXCHANGE_DIR before setting readyForRhinoApproval=true.",
            [ToolAskUserOptions] = " USE WHEN: Target geometry, dimensions/spacing, layer, or execution mode (Rhino 3D vs GH vs Script) is ambiguous. DO NOT USE WHEN: User explicitly says 'use defaults' or '<ActiveContext>' already resolves the target."
        };

        public static RhinoIntentBucket ClassifyIntent(string? prompt, bool isBridgeMode = false)
        {
            if (isBridgeMode) return RhinoIntentBucket.Bridge;
            string p = (prompt ?? string.Empty).ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(p)) return RhinoIntentBucket.Model;

            int scoreBridge = 0, scoreGh = 0, scoreInspect = 0, scoreScript = 0, scoreModel = 0;
            foreach (var kw in new[] { "bridge", "revit", "archie", "manifest", "r2r", "sat", "bim_sync", "exchange" })
                if (p.Contains(kw)) scoreBridge += 3;
            foreach (var kw in new[] { "grasshopper", "gh ", ".gh", "canvas", "bake", "component", "slider", "wire", "group", "door" })
                if (p.Contains(kw)) scoreGh += 3;
            foreach (var kw in new[] { "inspect", "audit", "check", "what is", "how many", "list", "measure", "bounds", "unit", "status", "screenshot", "capture", "explain" })
                if (p.Contains(kw)) scoreInspect += 2;
            foreach (var kw in new[] { "script", "python", "rhinocommon", "hollow", "array", "normal", "parallel transport", "live script", "centerline", "loop", "code" })
                if (p.Contains(kw)) scoreScript += 3;
            foreach (var kw in new[] { "create", "build", "make", "extrude", "loft", "sweep", "boolean", "move", "rotate", "scale", "clean", "tidy", "sliver", "image", "photo", "sketch" })
                if (p.Contains(kw)) scoreModel += 2;

            int best = scoreModel;
            var winner = RhinoIntentBucket.Model;
            if (scoreBridge > best) { best = scoreBridge; winner = RhinoIntentBucket.Bridge; }
            if (scoreGh > best) { best = scoreGh; winner = RhinoIntentBucket.Grasshopper; }
            if (scoreScript > best) { best = scoreScript; winner = RhinoIntentBucket.Script; }
            if (scoreInspect > best) { winner = RhinoIntentBucket.Inspect; }
            return winner;
        }

        public static List<LlmToolDeclaration> BuildBucketedToolDeclarations(
            string? prompt,
            bool isBridgeMode = false,
            bool readOnlyBridge = false,
            bool learnMode = false)
        {
            if (learnMode) return BuildReadOnlyLearnToolDeclarations();

            if (isBridgeMode)
            {
                var bridgeAll = BuildBridgeToolDeclarations(readOnlyBridge);
                var orderedBridge = new List<LlmToolDeclaration>(bridgeAll.Count);
                var seenBridge = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string sName in StaticUniversalToolNames)
                {
                    var m = bridgeAll.FirstOrDefault(d => string.Equals(d.Name, sName, StringComparison.OrdinalIgnoreCase));
                    if (m != null && seenBridge.Add(m.Name)) orderedBridge.Add(m);
                }
                if (orderedBridge.Count > 0) orderedBridge[orderedBridge.Count - 1].CacheBreakpoint = true;
                foreach (var rem in bridgeAll.Where(d => !seenBridge.Contains(d.Name)).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
                    orderedBridge.Add(rem);
                return orderedBridge;
            }

            var all = BuildToolDeclarations();
            var byName = all.ToDictionary(d => d.Name, StringComparer.OrdinalIgnoreCase);
            var bucket = ClassifyIntent(prompt, false);

            var result = new List<LlmToolDeclaration>();
            var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string sName in StaticUniversalToolNames)
            {
                if (byName.TryGetValue(sName, out var d) && added.Add(d.Name))
                    result.Add(d);
            }
            if (result.Count > 0)
                result[result.Count - 1].CacheBreakpoint = true;

            if (BucketSpecificToolNames.TryGetValue(bucket, out string[]? bucketOps))
            {
                foreach (string bName in bucketOps.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
                {
                    if (byName.TryGetValue(bName, out var d) && added.Add(d.Name))
                        result.Add(d);
                }
            }
            return result;
        }

        /// <summary>
        /// Returns the full static tool schema set sorted strictly alphabetically so Gemini implicit prefix caching
        /// sees a byte-identical large (>4,096 token) prefix across turns, while toolConfig.allowedFunctionNames filters selection.
        /// </summary>
        public static List<LlmToolDeclaration> BuildStaticAlphabeticalToolDeclarations(
            bool isBridgeMode = false,
            bool readOnlyBridge = false,
            bool learnMode = false)
        {
            List<LlmToolDeclaration> raw = learnMode
                ? BuildReadOnlyLearnToolDeclarations()
                : (isBridgeMode ? BuildBridgeToolDeclarations(readOnlyBridge) : BuildToolDeclarations());
            return raw.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public static List<LlmToolDeclaration> BuildReadOnlyLearnToolDeclarations()
        {
            return BuildToolDeclarations()
                .Where(d => !string.IsNullOrWhiteSpace(d.Name) && ReadOnlyLearnToolNames.Contains(d.Name))
                .ToList();
        }

        public static List<LlmToolDeclaration> BuildBridgeToolDeclarations(bool readOnlyBridge)
        {
            var list = readOnlyBridge
                ? BuildToolDeclarations()
                    .Where(d => !string.IsNullOrWhiteSpace(d.Name) && BridgeReadOnlyToolNames.Contains(d.Name))
                    .ToList()
                : BuildToolDeclarations();

            list.Add(new LlmToolDeclaration
            {
                Name = ToolHandoffToArchie,
                Description = "Hand off inspected Rhino geometry, ACIS .sat/.3dm exports, UserText/layer verification answers, or staged Revit->Rhino import readiness to Archie (Revit) in Bridge Mode without mutating RhinoDoc.",
                ParametersSchemaJson = JsonSerializer.Serialize(new
                {
                    type = "object",
                    properties = new
                    {
                        summary = new
                        {
                            type = "string",
                            description = "Concise factual summary of what Mantis inspected, verified, or exported into BRIDGE_EXCHANGE_DIR."
                        },
                        questionOrInstruction = new
                        {
                            type = "string",
                            description = "Specific question or next step for Archie (or summary of staged Rhino import if readyForRhinoApproval=true)."
                        },
                        manifestPath = new
                        {
                            type = "string",
                            description = "Full path to the JSON manifest inside BRIDGE_EXCHANGE_DIR."
                        },
                        artifacts = new
                        {
                            type = "array",
                            items = new { type = "string" },
                            description = "List of exported file paths (.sat, .3dm, .obj, .json) in BRIDGE_EXCHANGE_DIR."
                        },
                        readyForRhinoApproval = new
                        {
                            type = "boolean",
                            description = "Set true ONLY in Revit->Rhino flows when Mantis has inspected Revit's export and is ready for the user's Approve & Import to Rhino confirmation before writing to .3dm."
                        },
                        proposedLayers = new
                        {
                            type = "array",
                            items = new { type = "string" },
                            description = "Target Rhino layers (e.g. Revit_Sync::Structural Framing) to create/populate upon approval."
                        },
                        estimatedObjectCount = new
                        {
                            type = "integer",
                            description = "Estimated count of Rhino objects to be imported upon approval."
                        }
                    },
                    required = new[] { "summary", "questionOrInstruction" }
                })
            });

            return list;
        }

        public static List<LlmToolDeclaration> BuildToolDeclarations()
        {
            var decls = new List<LlmToolDeclaration>
            {
                new LlmToolDeclaration
                {
                    Name = ToolInspectRhinoScene,
                    Description = "Inspect live active Rhino document metadata: document name, units, layer list, total/selected object counts, last created objects, invalid geometry count, and open Brep count.",
                    ParametersSchemaJson = JsonSerializer.Serialize(new
                    {
                        type = "object",
                        properties = new
                        {
                            includeDetails = new
                            {
                                type = "boolean",
                                description = "Include sample object names and scene bounding box details."
                            }
                        }
                    })
                },
                new LlmToolDeclaration
                {
                    Name = ToolInspectRhinoSelection,
                    Description = "Inspect live selected Rhino objects (exact GUIDs, names, types, layers, solid/open Brep status, face/naked-edge counts, bounding boxes, UserText) AND automatically find nearby or intersecting visible objects around the selection with spatial relation tags (e.g. extends_above_selection_z, extends_outside_selection_xy, intersects_selection_bbox). Call this FIRST whenever the user refers to 'this', 'selected', 'protruding', 'walls', 'roof', or existing scene geometry.",
                    ParametersSchemaJson = JsonSerializer.Serialize(new
                    {
                        type = "object",
                        properties = new
                        {
                            includeNearby = new
                            {
                                type = "boolean",
                                description = "Include non-selected visible objects overlapping or near the selection bounding box (default true)."
                            },
                            margin = new
                            {
                                type = "number",
                                description = "Padding distance (in model units) around the selection bounding box when finding nearby objects (default 0.5)."
                            },
                            layerFilter = new
                            {
                                type = "string",
                                description = "Optional case-insensitive substring filter for nearby object layer or name."
                            },
                            maxNearby = new
                            {
                                type = "integer",
                                description = "Maximum number of nearby objects to return (default 60, max 120)."
                            }
                        }
                    })
                },
                new LlmToolDeclaration
                {
                    Name = ToolRunRhinoPython,
                    Description = "Execute a validated RhinoCommon Python script directly in the active Rhino document, wrapped in a single undo record with automatic rollback on runtime error or invalid geometry. Pre-imported globals: 'doc', 'Rhino', 'rg', 'sc', AND built-in geometry helper library 'mh' (mh.get_breps(ids), mh.to_origin(breps), mh.from_origin(geoms, vec), mh.make_hollow_rhs(rail, w, h, t), mh.make_hollow_chs(rail, d, t), mh.safe_replace(obj_or_id, brep), mh.import_file(path, layer_path, user_text), mh.import_bridge_manifest(manifest_path)). NEVER call RunScript/rs.Command with _-Import (interactive OBJ/SAT prompts deadlock Rhino); always use mh.import_file or mh.import_bridge_manifest. Supply 'code' for a new script, OR pass 'scriptPath' (returned by a prior run) + 'patches' [{oldText, newText}] to fix/update an existing script in place without re-emitting the entire script. Write compact code without comment essays; print concise diagnostics with print(...).",
                    ParametersSchemaJson = JsonSerializer.Serialize(new
                    {
                        type = "object",
                        properties = new
                        {
                            code = new
                            {
                                type = "string",
                                description = "IronPython/RhinoCommon script to execute against doc (omit when patching an existing scriptPath)."
                            },
                            scriptPath = new
                            {
                                type = "string",
                                description = "Scratchpad .py path returned by a previous run_rhino_python call (supply with patches to edit & re-run)."
                            },
                            patches = new
                            {
                                type = "array",
                                description = "Small search/replace diffs applied to scriptPath before running (saves output tokens on retries).",
                                items = new
                                {
                                    type = "object",
                                    properties = new
                                    {
                                        oldText = new { type = "string", description = "Exact text snippet to find in scriptPath." },
                                        newText = new { type = "string", description = "Replacement text." }
                                    },
                                    required = new[] { "oldText", "newText" }
                                }
                            },
                            description = new
                            {
                                type = "string",
                                description = "Short human-readable undo label describing what this script does (e.g. 'Trim protruding walls to roof')."
                            },
                            rollbackOnInvalidGeometry = new
                            {
                                type = "boolean",
                                description = "Automatically undo if the script introduces new invalid Rhino geometry (default true)."
                            }
                        },
                        required = Array.Empty<string>()
                    })
                },
                new LlmToolDeclaration
                {
                    Name = ToolCaptureRhinoViewport,
                    Description = "Capture a live PNG render of the active Rhino viewport (or a named view such as Perspective/Top/Front/Right) and attach it directly to your visual context. Use mode='current' (default) to see what the user sees including GH previews/highlights, or mode='framed_objects' with optional objectIds to frame specific objects cleanly and inspect proportions/alignment.",
                    ParametersSchemaJson = JsonSerializer.Serialize(new
                    {
                        type = "object",
                        properties = new
                        {
                            viewName = new
                            {
                                type = "string",
                                description = "Target viewport name ('active', 'Perspective', 'Top', 'Front', 'Right'). Defaults to 'active'."
                            },
                            zoomTarget = new
                            {
                                type = "string",
                                description = "Optional camera framing before capture: 'none', 'selected', or 'extents' (default 'none')."
                            },
                            mode = new
                            {
                                type = "string",
                                @enum = new[] { "current", "framed_objects" },
                                description = "'current' preserves live viewport framing and overlays; 'framed_objects' cleanly frames objectIds/selection and restores camera afterward."
                            },
                            objectIds = new
                            {
                                type = "array",
                                items = new { type = "string" },
                                description = "Optional Rhino object GUIDs to frame cleanly when mode='framed_objects'."
                            },
                            hideGrid = new
                            {
                                type = "boolean",
                                description = "Optional true to omit construction grid and world axes in clean captures."
                            },
                            width = new
                            {
                                type = "integer",
                                description = "Max image width in pixels (320..1280, default 768)."
                            }
                        }
                    })
                },
                new LlmToolDeclaration
                {
                    Name = ToolCaptureGrasshopperCanvas,
                    Description = "Capture a live PNG screenshot of the open Grasshopper 2D node/wire canvas (entire extents, selected components, current viewport, or specific node GUIDs) and attach it directly to your visual context so you can inspect wiring readability, overlap, and group hygiene.",
                    ParametersSchemaJson = JsonSerializer.Serialize(new
                    {
                        type = "object",
                        properties = new
                        {
                            scope = new
                            {
                                type = "string",
                                @enum = new[] { "extents", "selected", "viewport", "nodes" },
                                description = "Canvas capture scope: 'extents' (entire GH graph), 'selected' (selected components), 'viewport' (current canvas pan/zoom), or 'nodes' (matching nodeGuids)."
                            },
                            nodeGuids = new
                            {
                                type = "array",
                                items = new { type = "string" },
                                description = "Optional GH component/group InstanceGuids when scope='nodes'."
                            },
                            width = new
                            {
                                type = "integer",
                                description = "Max image width in pixels (320..1600, default 1024)."
                            }
                        }
                    })
                },
                new LlmToolDeclaration
                {
                    Name = ToolInspectBimSyncState,
                    Description = "Inspect constraint-aware Rhino <-> Revit round-trip BIM sync metadata (BIM_SyncId, BIM_RevitElementId, BIM_Category, BIM_Level, BIM_Family, BIM_Type, BIM_GeometryHash) on selected or visible Rhino objects, detect which objects drifted since last sync, flag non-solid/untagged constraints, and optionally stamp a fresh sync baseline.",
                    ParametersSchemaJson = JsonSerializer.Serialize(new
                    {
                        type = "object",
                        properties = new
                        {
                            selectionOnly = new
                            {
                                type = "boolean",
                                description = "If true, inspect only currently selected Rhino objects (default false inspects all visible BIM-tagged or top visible objects)."
                            },
                            stampBaseline = new
                            {
                                type = "boolean",
                                description = "If true, assign missing BIM_SyncId and update BIM_GeometryHash UserText on inspected objects in a single undo record so future edits track diffs cleanly."
                            }
                        }
                    })
                },
                new LlmToolDeclaration
                {
                    Name = ToolLookupRhinoApi,
                    Description = "Reflect live loaded RhinoCommon / Grasshopper .NET assemblies on demand for exact class constructors, method overloads, properties, or enums before writing run_rhino_python code (e.g. 'Brep.CreateBooleanDifference', 'Extrusion', 'File3dm').",
                    ParametersSchemaJson = JsonSerializer.Serialize(new
                    {
                        type = "object",
                        properties = new
                        {
                            query = new
                            {
                                type = "string",
                                description = "Exact or partial .NET type or Type.Member query (e.g. 'Brep.CreateBooleanDifference' or 'Extrusion')."
                            }
                        },
                        required = new[] { "query" }
                    })
                },
                new LlmToolDeclaration
                {
                    Name = ToolReadKnowledgeSkill,
                    Description = "Lazy-load the full SKILL.md guide or a bundled reference markdown recipe from Mantis Knowledge Book by slug (e.g. 'facade-panelization', 'rhino-2d-drawings', 'cnc-cut-parts', 'rhino-inside-revit', 'grasshopper-authoring', 'image-to-rhino', or 'user-preferences').",
                    ParametersSchemaJson = JsonSerializer.Serialize(new
                    {
                        type = "object",
                        properties = new
                        {
                            slugOrId = new
                            {
                                type = "string",
                                description = "Skill slug or id (e.g. 'facade-panelization', 'image-to-rhino', or 'user-preferences')."
                            },
                            filePath = new
                            {
                                type = "string",
                                description = "Optional bundled relative path inside the skill (omit or pass 'SKILL.md' for main guide, or pass e.g. 'references/panels-and-perforations.md')."
                            }
                        },
                        required = new[] { "slugOrId" }
                    })
                },
                new LlmToolDeclaration
                {
                    Name = ToolBuildFromImageSpec,
                    Description = "Validate and build an editable 3D Rhino primitive blockout (box, cylinder, sphere, cone, pipe with absolute world coordinates) directly from a structured ImageBlockoutSpec JSON derived from a reference image, organize onto layers, tag UserText, save the spec in the per-document workspace, and zoom extents.",
                    ParametersSchemaJson = JsonSerializer.Serialize(new
                    {
                        type = "object",
                        properties = new
                        {
                            specJson = new
                            {
                                type = "string",
                                description = "JSON string matching ImageBlockoutSpec schema (name, units, dimensionMode, targetMaxDimension, components[])."
                            },
                            saveToWorkspace = new
                            {
                                type = "boolean",
                                description = "Save validated spec JSON under the active document workspace image-specs folder (default true)."
                            }
                        },
                        required = new[] { "specJson" }
                    })
                },
                new LlmToolDeclaration
                {
                    Name = ToolExecuteRhinoOps,
                    Description = "Execute one or more compiled Rhino 3D modeling, transform, layer, viewport, or local file operations directly in the active Rhino/Grasshopper session. Supported op values: add_point, add_line, add_arc, add_circle, add_ellipse, add_polygon, add_rectangle, add_polyline, add_helix, add_box, add_sphere, add_cylinder, add_cone, add_torus, extrude, loft, revolve, sweep1, pipe, planar_srf, cap_planar_holes, offset_curve, offset_surface, fillet_edges, boolean_union, boolean_difference, boolean_intersection, contour_slice, move, rotate, scale, mirror, twist, taper, copy, array_linear, array_polar, delete, create_layer, set_layer, set_color, rename, select, hide, show, set_display_mode, zoom, set_view, set_camera, join_breps, flip_normals, rebuild_curve, set_user_text, analyze_geometry, check_intersections, export_to_3dm, import_3dm, save_python_script, save_gh_file, open_gh_file.",
                    ParametersSchemaJson = BuildExecuteRhinoOpsSchemaJson()
                },
                new LlmToolDeclaration
                {
                    Name = ToolSaveLiveScript,
                    Description = "Create or update an editable parametric .3dm Live Script (Python 3 RhinoCommon code + typed slider parameters stored directly on the Rhino document and tagged onto generated objects so users can tweak sliders anytime without Grasshopper or re-prompting).",
                    ParametersSchemaJson = JsonSerializer.Serialize(new
                    {
                        type = "object",
                        properties = new
                        {
                            id = new { type = "string", description = "Optional snake_case identifier (omit to derive from title; reuse existing id when updating an existing Live Script)." },
                            title = new { type = "string", description = "Human-readable name, e.g. 'Beam-and-girder frame'." },
                            description = new { type = "string", description = "Short summary of what the parametric script builds." },
                            category = new { type = "string", description = "Optional BIM category (e.g. 'Structural Framing', 'Curtain Panels', 'Walls', 'Roofs')." },
                            code = new { type = "string", description = "Python RhinoCommon script using scriptcontext.doc, Rhino.Geometry, and pre-injected PARAMS dict / named parameter variables directly (do not hardcode slider values)." },
                            @params = new
                            {
                                type = "array",
                                items = new
                                {
                                    type = "object",
                                    properties = new
                                    {
                                        name = new { type = "string", description = "Python identifier e.g. 'girder_length'." },
                                        label = new { type = "string", description = "Slider label e.g. 'Girder length'." },
                                        type = new { type = "string", description = "number, int, bool, or string." },
                                        min = new { type = "number" },
                                        max = new { type = "number" },
                                        step = new { type = "number" },
                                        numericValue = new { type = "number" },
                                        boolValue = new { type = "boolean" },
                                        stringValue = new { type = "string" },
                                        unit = new { type = "string", description = "e.g. 'mm', 'm', 'count'." }
                                    },
                                    required = new[] { "name", "label", "type" }
                                }
                            }
                        },
                        required = new[] { "title", "code", "params" }
                    })
                },
                new LlmToolDeclaration
                {
                    Name = ToolBakeGrasshopperToRhino,
                    Description = "Bake Grasshopper geometry into Rhino with 3-scope control (selected components, connected upstream/downstream graph, or entire GH document) and automatic BIM / firm layer routing.",
                    ParametersSchemaJson = JsonSerializer.Serialize(new
                    {
                        type = "object",
                        properties = new
                        {
                            scope = new
                            {
                                type = "string",
                                description = "Bake scope: 'selected' (selected GH components), 'connected' (connected graph), or 'document' (whole GH document)."
                            },
                            layer = new
                            {
                                type = "string",
                                description = "Optional explicit target Rhino layer path (overrides auto-layering when specified)."
                            },
                            bimCategory = new
                            {
                                type = "string",
                                description = "Optional BIM discipline/category for firm auto-layering (e.g. 'Walls', 'Structural Framing', 'Curtain Panels', 'Floors', 'Roofs', 'Columns')."
                            },
                            autoLayer = new
                            {
                                type = "boolean",
                                description = "Default true: route baked geometry automatically to structured BIM / firm layers."
                            }
                        },
                        required = new[] { "scope" }
                    })
                },
                new LlmToolDeclaration
                {
                    Name = ToolCleanupRhinoModel,
                    Description = "Scan or clean a messy Rhino 3D model: detect/remove duplicate objects and micro-slivers, heal open Breps, route loose Default-layer objects to BIM layers, and purge empty layers (creates automatic .3dm backup + single Undo when applyFixes=true).",
                    ParametersSchemaJson = JsonSerializer.Serialize(new
                    {
                        type = "object",
                        properties = new
                        {
                            applyFixes = new
                            {
                                type = "boolean",
                                description = "False to scan/audit and report issues read-only; true to apply cleanup fixes safely with automatic backup and 1 Undo."
                            },
                            removeDuplicates = new { type = "boolean", description = "Remove exact/overlapping duplicate objects (default true)." },
                            removeSlivers = new { type = "boolean", description = "Remove tiny micro-sliver curves/surfaces below tolerance (default true)." },
                            healOpenBreps = new { type = "boolean", description = "Attempt CapPlanarHoles / join on open polysurfaces (default false)." },
                            autoLayerDefaults = new { type = "boolean", description = "Move geometry off Default layer to discipline/type layers (default true)." },
                            purgeEmptyLayers = new { type = "boolean", description = "Delete unused empty layers (default true)." }
                        },
                        required = new[] { "applyFixes" }
                    })
                },
                new LlmToolDeclaration
                {
                    Name = ToolOrganizeGrasshopperCanvas,
                    Description = "Tidy and auto-group the active Grasshopper canvas by data-flow stage, or create an Editable Workspace Zone / Protected Lock Zone around selected GH components.",
                    ParametersSchemaJson = JsonSerializer.Serialize(new
                    {
                        type = "object",
                        properties = new
                        {
                            action = new
                            {
                                type = "string",
                                description = "Action: 'group' (tidy layout + color-group canvas by stage), 'zone' (editable workspace around selection), or 'lock' (protected lock zone around selection)."
                            },
                            name = new
                            {
                                type = "string",
                                description = "Optional label for the created workspace zone or lock zone."
                            }
                        },
                        required = new[] { "action" }
                    })
                },
                new LlmToolDeclaration
                {
                    Name = ToolNavigateGrasshopperCanvas,
                    Description = "Inspect the Grasshopper Canvas Map (groups, summary cards, wireless/door links, components matching a search query) or focus/pan/zoom/select a component, group, or door on the GH canvas.",
                    ParametersSchemaJson = JsonSerializer.Serialize(new
                    {
                        type = "object",
                        properties = new
                        {
                            action = new
                            {
                                type = "string",
                                description = "'inspect' to list/search groups, doors, and components; 'focus' to pan, zoom, and select a matching object or GUID on the GH canvas."
                            },
                            query = new
                            {
                                type = "string",
                                description = "Search text for component name, nickname, group name, or door label."
                            },
                            guid = new
                            {
                                type = "string",
                                description = "Optional exact GH component/group InstanceGuid to focus directly."
                            },
                            select = new
                            {
                                type = "boolean",
                                description = "Select target object on the GH canvas when focusing (default true)."
                            },
                            zoom = new
                            {
                                type = "number",
                                description = "Optional GH canvas zoom scale when focusing (e.g. 1.0)."
                            }
                        },
                        required = new[] { "action" }
                    })
                },
                new LlmToolDeclaration
                {
                    Name = ToolFinishWithResponse,
                    Description = "Call when your Rhino task or question is complete to deliver the final response summary to the user.",
                    ParametersSchemaJson = JsonSerializer.Serialize(new
                    {
                        type = "object",
                        properties = new
                        {
                            summary = new
                            {
                                type = "string",
                                description = "Clear, concise summary of what was created, modified, or inspected in Rhino."
                            },
                            suggestedNextSteps = new
                            {
                                type = "array",
                                items = new { type = "string" },
                                description = "Optional 2-3 concise, concrete follow-up actions the user could run next after an open-ended modeling, parametric, or multi-step task (tailored to the geometry just created/edited). Omit for trivial single-fact lookups."
                            }
                        },
                        required = new[] { "summary" }
                    })
                },
                new LlmToolDeclaration
                {
                    Name = ToolAskUserOptions,
                    Description = "Pause and present 2-5 clickable numbered choices (1, 2, 3...) plus an 'Other' option when a Rhino modeling task is not feasible as stated or requires a geometric decision.",
                    ParametersSchemaJson = JsonSerializer.Serialize(new
                    {
                        type = "object",
                        properties = new
                        {
                            summary = new { type = "string", description = "Short headline." },
                            diagnosis = new { type = "string", description = "Factual geometric diagnosis (measured topology/limits)." },
                            feasibility = new { type = "string", @enum = new[] { "needs_decision", "not_possible_natively", "partial_only" } },
                            question = new { type = "string", description = "Question asking how the user wants to proceed." },
                            options = new
                            {
                                type = "array",
                                items = new
                                {
                                    type = "object",
                                    properties = new
                                    {
                                        id = new { type = "string" },
                                        label = new { type = "string" },
                                        description = new { type = "string" },
                                        recommended = new { type = "boolean" }
                                    },
                                    required = new[] { "id", "label", "description" }
                                }
                            },
                            allowCustomAnswer = new { type = "boolean" }
                        },
                        required = new[] { "summary", "diagnosis", "feasibility", "question", "options" }
                    })
                }
            };
            foreach (LlmToolDeclaration decl in decls)
            {
                if (ToolDisambiguationNotes.TryGetValue(decl.Name, out string? note) &&
                    decl.Description.IndexOf("USE WHEN:", StringComparison.Ordinal) < 0)
                {
                    decl.Description += note;
                }
            }
            return decls;
        }

        private static string BuildExecuteRhinoOpsSchemaJson()
        {
            var numberArray = new { type = "array", items = new { type = "number" } };
            var intArray = new { type = "array", items = new { type = "integer" } };
            var opSchema = new
            {
                type = "object",
                properties = new Dictionary<string, object>
                {
                    ["op"] = new { type = "string", description = "Exact Rhino operation name (e.g. add_box, extrude, loft, boolean_difference, array_polar)." },
                    ["target"] = new { type = "string", description = "Target selector ('selected', 'last_created', 'turn_created', 'all', 'name:Wall|Roof', 'layer:Walls')." },
                    ["railTarget"] = new { type = "string", description = "Rail curve selector for sweep1." },
                    ["subtractTarget"] = new { type = "string", description = "Cutter/second solid selector for boolean_difference or boolean_intersection." },
                    ["layer"] = new { type = "string", description = "Layer name (supports Parent::Child). Omit if autoLayer should route to standard BIM:: layers." },
                    ["name"] = new { type = "string", description = "Object name attribute." },
                    ["bimCategory"] = new { type = "string", description = "Optional BIM discipline category (e.g. Walls, Structural Framing, Structural Columns, Floors, Roofs, Curtain Panels, Stairs, Doors, Windows, Mass, MEP) for automatic BIM:: layer routing and UserText tagging." },
                    ["autoLayer"] = new { type = "boolean", description = "Set false to disable automatic BIM layer routing when layer is omitted (defaults true)." },
                    ["loftType"] = new { type = "string", description = "normal, loose, tight, straight, or uniform." },
                    ["capMode"] = new { type = "string", description = "flat, round, or none." },
                    ["displayMode"] = new { type = "string", description = "Wireframe, Shaded, Rendered, Ghosted, Arctic, Monochrome, etc." },
                    ["scope"] = new { type = "string", description = "Scope selector for zoom/visibility/selection." },
                    ["viewName"] = new { type = "string", description = "Named or standard view (Perspective, Top, Front, Right)." },
                    ["point"] = numberArray,
                    ["start"] = numberArray,
                    ["end"] = numberArray,
                    ["center"] = numberArray,
                    ["origin"] = numberArray,
                    ["normal"] = numberArray,
                    ["vector"] = numberArray,
                    ["axis"] = numberArray,
                    ["cameraLocation"] = numberArray,
                    ["cameraTarget"] = numberArray,
                    ["factors"] = numberArray,
                    ["points"] = new { type = "array", items = new { type = "array", items = new { type = "number" } } },
                    ["color"] = intArray,
                    ["width"] = new { type = "number" },
                    ["depth"] = new { type = "number" },
                    ["height"] = new { type = "number" },
                    ["radius"] = new { type = "number" },
                    ["radius2"] = new { type = "number" },
                    ["tubeRadius"] = new { type = "number" },
                    ["radiusX"] = new { type = "number" },
                    ["radiusY"] = new { type = "number" },
                    ["startRadius"] = new { type = "number" },
                    ["endRadius"] = new { type = "number" },
                    ["distance"] = new { type = "number" },
                    ["extrudeThickness"] = new { type = "number" },
                    ["angleDegrees"] = new { type = "number" },
                    ["startAngleDegrees"] = new { type = "number" },
                    ["totalAngleDegrees"] = new { type = "number" },
                    ["turns"] = new { type = "number" },
                    ["factor"] = new { type = "number" },
                    ["count"] = new { type = "integer" },
                    ["sides"] = new { type = "integer" },
                    ["closed"] = new { type = "boolean" },
                    ["smooth"] = new { type = "boolean" },
                    ["centered"] = new { type = "boolean" },
                    ["capped"] = new { type = "boolean" },
                    ["inscribed"] = new { type = "boolean" },
                    ["solid"] = new { type = "boolean" },
                    ["chamfer"] = new { type = "boolean" },
                    ["flat"] = new { type = "boolean" },
                    ["copy"] = new { type = "boolean" },
                    ["keepCutters"] = new { type = "boolean" },
                    ["visible"] = new { type = "boolean" },
                    ["clearFirst"] = new { type = "boolean" },
                    ["userTextKey"] = new { type = "string" },
                    ["userTextValue"] = new { type = "string" },
                    ["pointCount"] = new { type = "integer" },
                    ["degree"] = new { type = "integer" },
                    ["tolerance"] = new { type = "number" },
                    ["filePath"] = new { type = "string", description = "Optional target path or filename for export_to_3dm, import_3dm, save_python_script, save_gh_file, or open_gh_file." },
                    ["overwrite"] = new { type = "boolean", description = "Overwrite existing file when saving locally (default false auto-versions)." },
                    ["description"] = new { type = "string", description = "Short header note when saving a Python script." },
                    ["code"] = new { type = "string", description = "Python script source code for save_python_script." }
                },
                required = new[] { "op" }
            };

            return JsonSerializer.Serialize(new
            {
                type = "object",
                properties = new Dictionary<string, object>
                {
                    ["explanation"] = new
                    {
                        type = "string",
                        description = "Brief explanation of what these Rhino operations build or modify."
                    },
                    ["ops"] = new
                    {
                        type = "array",
                        description = "Ordered list of RhinoActionOp objects to execute inside RhinoDoc.",
                        items = opSchema
                    }
                },
                required = new[] { "ops" }
            });
        }

        public static bool TryParseRhinoActionPlanFromToolArgs(
            string? argsJson,
            out RhinoActionPlan? plan,
            out string error)
        {
            plan = null;
            error = string.Empty;

            if (string.IsNullOrWhiteSpace(argsJson))
            {
                error = "Arguments JSON is empty.";
                return false;
            }

            try
            {
                string trimmed = argsJson!.Trim();
                RhinoActionPlan? parsed = null;

                if (trimmed.StartsWith("[", StringComparison.Ordinal))
                {
                    var ops = JsonSerializer.Deserialize<List<RhinoActionOp>>(trimmed, ParseOptions);
                    parsed = new RhinoActionPlan
                    {
                        Ops = ops ?? new List<RhinoActionOp>()
                    };
                }
                else
                {
                    using JsonDocument doc = JsonDocument.Parse(trimmed);
                    JsonElement root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                    {
                        error = "Rhino tool arguments must be a JSON object.";
                        return false;
                    }

                    // Support both { "ops": [...] } and { "ops_json": "[...]" }
                    if (!root.TryGetProperty("ops", out _) &&
                        root.TryGetProperty("ops_json", out JsonElement opsJsonEl) &&
                        opsJsonEl.ValueKind == JsonValueKind.String)
                    {
                        string innerOps = opsJsonEl.GetString() ?? "[]";
                        var ops = JsonSerializer.Deserialize<List<RhinoActionOp>>(innerOps, ParseOptions);
                        string expl = root.TryGetProperty("explanation", out JsonElement exEl) && exEl.ValueKind == JsonValueKind.String
                            ? (exEl.GetString() ?? string.Empty)
                            : string.Empty;
                        parsed = new RhinoActionPlan
                        {
                            Explanation = expl,
                            Ops = ops ?? new List<RhinoActionOp>()
                        };
                    }
                    else
                    {
                        parsed = JsonSerializer.Deserialize<RhinoActionPlan>(trimmed, ParseOptions);
                    }
                }

                if (parsed == null)
                {
                    error = "Failed to deserialize RhinoActionPlan.";
                    return false;
                }

                RhinoActionValidationResult validation = RhinoActionPlanValidator.Validate(parsed);
                if (!validation.IsValid)
                {
                    error = string.Join("; ", validation.Errors);
                    return false;
                }

                plan = parsed;
                return true;
            }
            catch (Exception ex)
            {
                error = "Invalid Rhino operation payload: " + ex.Message;
                return false;
            }
        }
    }
}
