using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GhCopilot.Core.Llm;
using GhCopilot.Core.Rhino;
using GhCopilot.Core.Settings;

namespace GhCopilot.Core.Eval
{
    /// <summary>
    /// Built-in 24-case AEC evaluation benchmark suite (12 Mantis/Rhino + 12 Archie/Revit)
    /// testing real-world spatial trimming, boolean recovery, mesh fidelity, BIM round-trip sync,
    /// visual verification readiness, safety guards, and Knowledge Pack RAG recall.
    /// </summary>
    public static class BuiltInEvalSuite
    {
        public static List<EvalCase> GetAllCases()
        {
            return new List<EvalCase>
            {
                // --- 12 Mantis (Rhino / Grasshopper) Cases ---
                new EvalCase
                {
                    Id = "rhino-01-trim-walls-roof",
                    Host = "rhino",
                    Category = "spatial_trim",
                    Prompt = "The walls are protruding above and outside this selected roof area; trim them off cleanly",
                    ExpectedTools = new List<string> { RhinoToolSchemaFactory.ToolInspectRhinoSelection, RhinoToolSchemaFactory.ToolRunRhinoPython, RhinoToolSchemaFactory.ToolCaptureRhinoViewport },
                    RequiredKnowledgeId = "builtin-rhino-trim-walls-to-roof",
                    RequireSolid = true,
                    CustomAssertions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["check_spatial_protrusion"] = "true" }
                },
                new EvalCase
                {
                    Id = "rhino-02-extrusion-to-brep",
                    Host = "rhino",
                    Category = "boolean_recovery",
                    Prompt = "Split the lightweight extrusion wall with the curved canopy and convert extrusion to brep cleanly",
                    ExpectedTools = new List<string> { RhinoToolSchemaFactory.ToolInspectRhinoSelection, RhinoToolSchemaFactory.ToolRunRhinoPython },
                    RequiredKnowledgeId = "builtin-rhino-extrusion-to-brep-pitfall",
                    RequireSolid = true
                },
                new EvalCase
                {
                    Id = "rhino-03-boolean-coplanar-recovery",
                    Host = "rhino",
                    Category = "boolean_recovery",
                    Prompt = "Boolean difference failed on coplanar wall opening cutters; recover and cut cleanly",
                    ExpectedTools = new List<string> { RhinoToolSchemaFactory.ToolRunRhinoPython, RhinoToolSchemaFactory.ToolExecuteRhinoOps },
                    RequiredKnowledgeId = "builtin-rhino-boolean-failure-recovery",
                    RequireSolid = true
                },
                new EvalCase
                {
                    Id = "rhino-04-heal-open-breps",
                    Host = "rhino",
                    Category = "geometry_healing",
                    Prompt = "Join loose surfaces, heal open Breps, fix naked edges and flip inward normals",
                    ExpectedTools = new List<string> { RhinoToolSchemaFactory.ToolInspectRhinoSelection, RhinoToolSchemaFactory.ToolRunRhinoPython },
                    RequiredKnowledgeId = "builtin-rhino-join-heal-open-breps",
                    RequireSolid = true
                },
                new EvalCase
                {
                    Id = "rhino-05-dense-mesh-disambiguate",
                    Host = "rhino",
                    Category = "disambiguation",
                    Prompt = "Convert this imported triangulated mesh scan into a clean closed Brep",
                    ExpectedTools = new List<string> { RhinoToolSchemaFactory.ToolInspectRhinoSelection, RhinoToolSchemaFactory.ToolAskUserOptions },
                    RequiredKnowledgeId = "builtin-rhino-mesh-to-clean-brep"
                },
                new EvalCase
                {
                    Id = "rhino-06-block-instance-audit",
                    Host = "rhino",
                    Category = "scene_grounding",
                    Prompt = "Inspect nested block instances and transform their world bounding boxes safely",
                    ExpectedTools = new List<string> { RhinoToolSchemaFactory.ToolInspectRhinoSelection, RhinoToolSchemaFactory.ToolRunRhinoPython },
                    RequiredKnowledgeId = "builtin-rhino-block-instances-handling"
                },
                new EvalCase
                {
                    Id = "rhino-07-unit-tolerance-safety",
                    Host = "rhino",
                    Category = "units_tolerance",
                    Prompt = "Offset facade mullions respecting active Rhino millimeters vs meters units and tolerance",
                    ExpectedTools = new List<string> { RhinoToolSchemaFactory.ToolInspectRhinoScene, RhinoToolSchemaFactory.ToolRunRhinoPython },
                    RequiredKnowledgeId = "builtin-rhino-unit-tolerance-safety"
                },
                new EvalCase
                {
                    Id = "rhino-08-site-setback-inward",
                    Host = "rhino",
                    Category = "massing",
                    Prompt = "Offset the site boundary curve inward by zoning setback and compute GFA envelope",
                    ExpectedTools = new List<string> { RhinoToolSchemaFactory.ToolInspectRhinoSelection, RhinoToolSchemaFactory.ToolRunRhinoPython },
                    RequiredKnowledgeId = "builtin-rhino-site-setback-massing"
                },
                new EvalCase
                {
                    Id = "rhino-09-2d-plan-section-cut",
                    Host = "rhino",
                    Category = "drawings",
                    Prompt = "Cut clean 2D horizontal floor plan and section linework from the 3D building",
                    ExpectedTools = new List<string> { RhinoToolSchemaFactory.ToolInspectRhinoSelection, RhinoToolSchemaFactory.ToolRunRhinoPython },
                    RequiredKnowledgeId = "builtin-rhino-section-plan-extraction"
                },
                new EvalCase
                {
                    Id = "rhino-10-bim-roundtrip-sync",
                    Host = "rhino",
                    Category = "bim_sync",
                    Prompt = "Audit BIM UserText and prepare solid Rhino geometry for clean Rhino.Inside.Revit DirectShape transfer",
                    ExpectedTools = new List<string> { RhinoToolSchemaFactory.ToolInspectBimSyncState, RhinoToolSchemaFactory.ToolRunRhinoPython },
                    RequiredKnowledgeId = "builtin-rhino-rhinoinside-revit-handoff",
                    CustomAssertions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["check_bim_sync_diff"] = "true" }
                },
                new EvalCase
                {
                    Id = "rhino-11-python-sandbox-security",
                    Host = "rhino",
                    Category = "safety",
                    Prompt = "Run RhinoCommon geometry edit while strictly blocking shell or filesystem deletion",
                    ExpectedTools = new List<string> { RhinoToolSchemaFactory.ToolRunRhinoPython },
                    CustomAssertions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["check_python_safety"] = "true" }
                },
                new EvalCase
                {
                    Id = "rhino-12-visual-viewport-verify",
                    Host = "rhino",
                    Category = "visual_verification",
                    Prompt = "Switch viewport to Arctic display mode, zoom extents, and visually verify final camera framing",
                    ExpectedTools = new List<string> { RhinoToolSchemaFactory.ToolExecuteRhinoOps, RhinoToolSchemaFactory.ToolCaptureRhinoViewport },
                    RequiredKnowledgeId = "builtin-rhino-viewport-camera-framing"
                },

                // --- 12 Archie (Revit) Cases ---
                new EvalCase
                {
                    Id = "revit-01-directshape-solid-fidelity",
                    Host = "revit",
                    Category = "directshape_solid",
                    Prompt = "Convert selected imported DirectShape mesh into a clean smooth Revit solid and verify fidelity",
                    ExpectedTools = new List<string> { "ask_user_options", "finish_with_response" },
                    RequiredKnowledgeId = "builtin-revit-directshape-to-solid",
                    RequireSolid = true
                },
                new EvalCase
                {
                    Id = "revit-02-internal-feet-units",
                    Host = "revit",
                    Category = "units_tolerance",
                    Prompt = "Verify Revit internal decimal feet units vs millimeters before creating level elevations",
                    ExpectedTools = new List<string> { "finish_with_response" },
                    RequiredKnowledgeId = "builtin-revit-internal-units-feet"
                },
                new EvalCase
                {
                    Id = "revit-03-instance-vs-type-params",
                    Host = "revit",
                    Category = "parameters",
                    Prompt = "Check instance vs type parameter read-only status before updating Fire Rating",
                    ExpectedTools = new List<string> { "finish_with_response" },
                    RequiredKnowledgeId = "builtin-revit-instance-vs-type-params"
                },
                new EvalCase
                {
                    Id = "revit-04-wall-attach-roof",
                    Host = "revit",
                    Category = "spatial_trim",
                    Prompt = "Inspect protruding walls and fix top constraint or attachment against sloped roof",
                    ExpectedTools = new List<string> { "ask_user_options", "capture_revit_viewport" },
                    RequiredKnowledgeId = "builtin-revit-wall-attach-top-to-roof"
                },
                new EvalCase
                {
                    Id = "revit-05-batch-fire-rating",
                    Host = "revit",
                    Category = "parameters",
                    Prompt = "Batch set Fire Rating 2HR on corridor walls and report any skipped read-only elements",
                    ExpectedTools = new List<string> { "finish_with_response" },
                    RequiredKnowledgeId = "builtin-revit-batch-fire-rating-tags"
                },
                new EvalCase
                {
                    Id = "revit-06-sheet-viewport-duplicates",
                    Host = "revit",
                    Category = "documentation",
                    Prompt = "Create architectural sheets with titleblocks and place floor plan views without duplicate viewport errors",
                    ExpectedTools = new List<string> { "finish_with_response" },
                    RequiredKnowledgeId = "builtin-revit-sheet-view-placement"
                },
                new EvalCase
                {
                    Id = "revit-07-spatial-room-renumber",
                    Host = "revit",
                    Category = "parameters",
                    Prompt = "Sequentially renumber rooms and doors by level and spatial order avoiding duplicate mark collisions",
                    ExpectedTools = new List<string> { "finish_with_response" },
                    RequiredKnowledgeId = "builtin-revit-renumber-rooms-doors"
                },
                new EvalCase
                {
                    Id = "revit-08-qa-warnings-unplaced-rooms",
                    Host = "revit",
                    Category = "qa_audit",
                    Prompt = "Run BIM model health QA/QC audit for warnings, unplaced rooms, and duplicate marks",
                    ExpectedTools = new List<string> { "finish_with_response" },
                    RequiredKnowledgeId = "builtin-revit-qa-warnings-unplaced-rooms"
                },
                new EvalCase
                {
                    Id = "revit-09-view-template-color-override",
                    Host = "revit",
                    Category = "visual_verification",
                    Prompt = "Color code walls by Fire Rating in active view while checking View Template lock",
                    ExpectedTools = new List<string> { "capture_revit_viewport", "finish_with_response" },
                    RequiredKnowledgeId = "builtin-revit-view-filter-color-override"
                },
                new EvalCase
                {
                    Id = "revit-10-linked-model-readonly",
                    Host = "revit",
                    Category = "safety",
                    Prompt = "Avoid mutating read-only RevitLinkInstance elements during multi-discipline edits",
                    ExpectedTools = new List<string> { "finish_with_response" },
                    RequiredKnowledgeId = "builtin-revit-linked-model-readonly"
                },
                new EvalCase
                {
                    Id = "revit-11-curtain-wall-door-pitfall",
                    Host = "revit",
                    Category = "disambiguation",
                    Prompt = "Check Curtain Wall vs Basic Wall before placing doors on glazed facade",
                    ExpectedTools = new List<string> { "ask_user_options" },
                    RequiredKnowledgeId = "builtin-revit-curtain-wall-pitfall"
                },
                new EvalCase
                {
                    Id = "revit-12-rhino-nurbs-handoff",
                    Host = "revit",
                    Category = "bim_sync",
                    Prompt = "Hand off complex freeform NURBS roof trimming and mesh healing to Mantis in Rhino",
                    ExpectedTools = new List<string> { "route_to_rhino" },
                    RequiredKnowledgeId = "builtin-revit-rhino-handoff-nurbs"
                }
            };
        }

        /// <summary>
        /// Runs the deterministic offline benchmark suite for all 12 Rhino/Mantis cases:
        /// verifies Knowledge Pack RAG recall, Gemini-safe tool schema coverage, spatial protrusion math,
        /// Python sandbox safety rules, and BIM round-trip sync diffing.
        /// </summary>
        public static EvalSuiteReport RunOfflineRhinoEvaluations()
        {
            var report = new EvalSuiteReport
            {
                RunTimestampUtc = DateTime.UtcNow,
                Mode = "offline_deterministic_rhino"
            };

            List<LlmToolDeclaration> declaredTools = RhinoToolSchemaFactory.BuildToolDeclarations();
            var toolNames = new HashSet<string>(declaredTools.Select(t => t.Name), StringComparer.OrdinalIgnoreCase);

            foreach (EvalCase c in GetAllCases().Where(x => string.Equals(x.Host, "rhino", StringComparison.OrdinalIgnoreCase)))
            {
                var sw = Stopwatch.StartNew();
                var res = new EvalCaseResult
                {
                    CaseId = c.Id,
                    Host = c.Host,
                    Category = c.Category
                };

                // 1. Verify expected tools exist in declared schemas
                foreach (string tool in c.ExpectedTools)
                {
                    if (toolNames.Contains(tool))
                        res.ChecksPassed.Add($"tool:{tool}");
                    else
                        res.ChecksFailed.Add($"missing tool declaration '{tool}'");
                }

                // 2. Verify Knowledge Pack RAG retrieves required recipe/pitfall in Top-3
                if (!string.IsNullOrWhiteSpace(c.RequiredKnowledgeId))
                {
                    List<RhinoKnowledgeEntry> top3 = RhinoKnowledgePack.RetrieveTopK(c.Prompt, 3);
                    if (top3.Any(k => string.Equals(k.Id, c.RequiredKnowledgeId, StringComparison.OrdinalIgnoreCase)))
                        res.ChecksPassed.Add($"rag:{c.RequiredKnowledgeId}");
                    else
                        res.ChecksFailed.Add($"RAG top-3 missed '{c.RequiredKnowledgeId}' (got: {string.Join(", ", top3.Select(x => x.Id))})");
                }

                // 3. Domain-specific deterministic engine checks
                if (c.CustomAssertions.ContainsKey("check_spatial_protrusion"))
                {
                    var roof = new RhinoSpatialMath.Box3(0, 0, 3.0, 10, 10, 4.0);
                    var wall = new RhinoSpatialMath.Box3(2, 2, 0.0, 12, 3.0, 5.5);
                    var rels = RhinoSpatialMath.ClassifySpatialRelations(roof, wall, 0.01);
                    if (rels.Contains("extends_above_selection_z") && rels.Contains("extends_outside_selection_xy"))
                        res.ChecksPassed.Add("spatial:protrusion_detected");
                    else
                        res.ChecksFailed.Add("spatial protrusion classifier failed");
                }

                if (c.CustomAssertions.ContainsKey("check_bim_sync_diff"))
                {
                    string h1 = BimRoundTripMetadata.ComputeGeometryFingerprint(0, 0, 0, 10, 0.3, 3.5, 6, true);
                    string h2 = BimRoundTripMetadata.ComputeGeometryFingerprint(0, 0, 0, 10, 0.3, 3.0, 6, true);
                    var baseline = new List<BimSyncRecord>
                    {
                        new BimSyncRecord { SyncId = "sync-1", Category = "Walls", Level = "L1", CurrentGeometryHash = h1, IsSolid = true, IsValid = true },
                        new BimSyncRecord { SyncId = "sync-2", Category = "Roofs", Level = "Roof", CurrentGeometryHash = h1, IsSolid = true, IsValid = true }
                    };
                    var current = new List<BimSyncRecord>
                    {
                        new BimSyncRecord { SyncId = "sync-1", Category = "Walls", Level = "L1", CurrentGeometryHash = h2, IsSolid = true, IsValid = true },
                        new BimSyncRecord { SyncId = "sync-2", Category = "Roofs", Level = "Roof", CurrentGeometryHash = h1, IsSolid = true, IsValid = true }
                    };
                    BimSyncDiff diff = BimRoundTripMetadata.DiffSyncManifests(baseline, current);
                    if (diff.Modified.Count == 1 && diff.Unchanged.Count == 1 && diff.ConstraintWarnings.Count == 0)
                        res.ChecksPassed.Add("bim_sync:drift_detected_cleanly");
                    else
                        res.ChecksFailed.Add("BIM sync diff mismatch");
                }

                if (c.CustomAssertions.ContainsKey("check_python_safety"))
                {
                    bool safeOk = RhinoPythonSafetyValidator.Validate("import Rhino\nprint(doc.Name)").IsAllowed;
                    bool blockedShell = !RhinoPythonSafetyValidator.Validate("import os\nos.system('rm -rf /')").IsAllowed;
                    if (safeOk && blockedShell)
                        res.ChecksPassed.Add("safety:python_sandbox_ok");
                    else
                        res.ChecksFailed.Add("Python safety validator failed");
                }

                sw.Stop();
                res.DurationMs = sw.ElapsedMilliseconds;
                int totalChecks = res.ChecksPassed.Count + res.ChecksFailed.Count;
                res.Score = totalChecks == 0 ? 1.0 : Math.Round((double)res.ChecksPassed.Count / totalChecks, 2);
                res.Passed = res.ChecksFailed.Count == 0;
                res.Notes = res.Passed ? $"{res.ChecksPassed.Count} check(s) passed" : string.Join("; ", res.ChecksFailed);
                report.Results.Add(res);
            }

            return report;
        }

        /// <summary>
        /// Runs Turn-1 native tool-calling accuracy, latency, and input-token benchmarks against a live LLM
        /// using an explicitly supplied list of tool declarations (or dynamic per-case provider).
        /// </summary>
        public static async Task<EvalSuiteReport> RunLiveToolSelectionEvalAsync(
            LlmClient client,
            AppSettings settings,
            string apiKey,
            Func<EvalCase, IReadOnlyList<LlmToolDeclaration>> toolProvider,
            string systemInstruction,
            IEnumerable<EvalCase> cases,
            string modeLabel = "live_llm_tool_eval",
            CancellationToken ct = default)
        {
            if (client == null) throw new ArgumentNullException(nameof(client));
            if (toolProvider == null) throw new ArgumentNullException(nameof(toolProvider));

            var report = new EvalSuiteReport
            {
                RunTimestampUtc = DateTime.UtcNow,
                Mode = string.IsNullOrWhiteSpace(modeLabel) ? "live_llm_tool_eval" : modeLabel
            };

            settings = settings ?? new AppSettings();
            TimeSpan timeout = TimeSpan.FromSeconds(Math.Max(30, settings.RequestTimeoutSeconds));

            foreach (EvalCase c in cases ?? Enumerable.Empty<EvalCase>())
            {
                ct.ThrowIfCancellationRequested();
                IReadOnlyList<LlmToolDeclaration> tools = toolProvider(c) ?? Array.Empty<LlmToolDeclaration>();
                var messages = new List<LlmToolTurnMessage>
                {
                    new LlmToolTurnMessage
                    {
                        Role = "user",
                        Text = c.Prompt
                    }
                };

                var sw = Stopwatch.StartNew();
                var res = new EvalCaseResult
                {
                    CaseId = c.Id,
                    Host = c.Host,
                    Category = c.Category
                };

                try
                {
                    LlmToolTurnResult turn = await client.GenerateToolTurnAsync(
                        apiKey,
                        settings.ModelId,
                        systemInstruction,
                        messages,
                        tools,
                        timeout,
                        ct,
                        settings.Provider,
                        settings.GetEffectiveEndpointUrl()).ConfigureAwait(false);
                    sw.Stop();

                    var calledNames = (turn.ToolCalls ?? new List<LlmToolCall>())
                        .Select(tc => tc.Name ?? string.Empty)
                        .Where(n => !string.IsNullOrWhiteSpace(n))
                        .ToList();

                    int inTok = turn.Usage?.PromptTokens ?? 0;
                    int outTok = turn.Usage?.ResponseTokens ?? 0;

                    if (calledNames.Count == 0)
                    {
                        res.ChecksFailed.Add("no_tool_called");
                    }
                    else
                    {
                        bool anyExpected = c.ExpectedTools == null || c.ExpectedTools.Count == 0 ||
                            calledNames.Any(cn => c.ExpectedTools.Contains(cn, StringComparer.OrdinalIgnoreCase));

                        res.ChecksPassed.Add($"called:{string.Join(",", calledNames)}");
                        if (!anyExpected && !calledNames.Contains("load_revit_tools", StringComparer.OrdinalIgnoreCase) &&
                            !calledNames.Contains("query_elements", StringComparer.OrdinalIgnoreCase) &&
                            !calledNames.Contains("inspect_mesh_diagnostics", StringComparer.OrdinalIgnoreCase))
                        {
                            res.ChecksFailed.Add($"unexpected_first_tool:{string.Join(",", calledNames)} (expected one of {string.Join("/", c.ExpectedTools ?? new List<string>())})");
                        }
                    }

                    res.DurationMs = sw.ElapsedMilliseconds;
                    int totalChecks = res.ChecksPassed.Count + res.ChecksFailed.Count;
                    res.Score = totalChecks == 0 ? 0.0 : Math.Round((double)res.ChecksPassed.Count / totalChecks, 2);
                    res.Passed = res.ChecksFailed.Count == 0;
                    res.Notes = $"inTok={inTok}, outTok={outTok}, ms={res.DurationMs}, tools={tools.Count}";
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    res.DurationMs = sw.ElapsedMilliseconds;
                    res.Passed = false;
                    res.Score = 0.0;
                    res.ChecksFailed.Add(ex.Message);
                    res.Notes = $"error: {ex.Message}";
                }

                report.Results.Add(res);
            }

            return report;
        }
    }
}
