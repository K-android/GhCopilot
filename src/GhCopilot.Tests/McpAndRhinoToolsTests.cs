using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GhCopilot.Core.Eval;
using GhCopilot.Core.Graph;
using GhCopilot.Core.Host;
using GhCopilot.Core.Index;
using GhCopilot.Core.Llm;
using GhCopilot.Core.Mcp;
using GhCopilot.Core.Rhino;
using Xunit;

namespace GhCopilot.Tests
{
    public sealed class McpAndRhinoToolsTests
    {
        [Fact]
        public void McpServerScope_FiltersRevitRhinoAndBothCorrectly()
        {
            Assert.Equal(McpServerScope.Revit, McpServerScope.Normalize("revit"));
            Assert.Equal(McpServerScope.Revit, McpServerScope.Normalize("Archie"));
            Assert.Equal(McpServerScope.Rhino, McpServerScope.Normalize("RHINO"));
            Assert.Equal(McpServerScope.Rhino, McpServerScope.Normalize("Mantis"));
            Assert.Equal(McpServerScope.Both, McpServerScope.Normalize(""));
            Assert.Equal(McpServerScope.Both, McpServerScope.Normalize(null));

            Assert.True(McpServerScope.MatchesHost("revit", McpServerScope.Revit));
            Assert.False(McpServerScope.MatchesHost("revit", McpServerScope.Rhino));

            Assert.True(McpServerScope.MatchesHost("rhino", McpServerScope.Rhino));
            Assert.False(McpServerScope.MatchesHost("rhino", McpServerScope.Revit));

            Assert.True(McpServerScope.MatchesHost("both", McpServerScope.Revit));
            Assert.True(McpServerScope.MatchesHost("both", McpServerScope.Rhino));
            Assert.True(McpServerScope.MatchesHost(null, McpServerScope.Rhino));
        }

        [Fact]
        public void ScopedMcpConfigStore_LoadsAndFiltersByHostScope()
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "gh_mcp_scope_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            try
            {
                string cfgPath = Path.Combine(tmpDir, "mcp_servers.json");
                string json = JsonSerializer.Serialize(new object[]
                {
                    new { name = "horizun-revit-mcp", command = "npx", args = new[] { "-y", "horizun-revit-mcp" }, enabled = true, scope = "revit" },
                    new { name = "rhinoai", command = "uvx", args = new[] { "rhinoai-mcp" }, enabled = true, scope = "rhino" },
                    new { name = "notion", command = "npx", args = new[] { "-y", "@notion/mcp" }, enabled = true, scope = "both" }
                });
                File.WriteAllText(cfgPath, json);

                List<ScopedMcpServerEntry> forMantis = ScopedMcpConfigStore.Load(cfgPath, McpServerScope.Rhino);
                Assert.Equal(2, forMantis.Count);
                Assert.Contains(forMantis, s => s.Name == "rhinoai");
                Assert.Contains(forMantis, s => s.Name == "notion");
                Assert.DoesNotContain(forMantis, s => s.Name == "horizun-revit-mcp");

                List<ScopedMcpServerEntry> forArchie = ScopedMcpConfigStore.Load(cfgPath, McpServerScope.Revit);
                Assert.Equal(2, forArchie.Count);
                Assert.Contains(forArchie, s => s.Name == "horizun-revit-mcp");
                Assert.Contains(forArchie, s => s.Name == "notion");
                Assert.DoesNotContain(forArchie, s => s.Name == "rhinoai");
            }
            finally
            {
                try { Directory.Delete(tmpDir, true); } catch { }
            }
        }

        [Fact]
        public void ScopedMcpConfigStore_ParsesStandardMcpServersObjectFormat()
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "gh_mcp_obj_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            try
            {
                string cfgPath = Path.Combine(tmpDir, "mcp.json");
                string json = """
                {
                  "mcpServers": {
                    "rhino-ai": { "command": "uvx", "args": ["rhinoai"], "scope": "rhino", "enabled": true },
                    "revit-ext": { "command": "npx", "args": ["-y", "revit-mcp"], "scope": "revit", "enabled": true },
                    "disabled-srv": { "command": "node", "args": ["off.js"], "scope": "both", "enabled": false }
                  }
                }
                """;
                File.WriteAllText(cfgPath, json);

                List<ScopedMcpServerEntry> rhinoEntries = ScopedMcpConfigStore.Load(cfgPath, McpServerScope.Rhino);
                Assert.Contains(rhinoEntries, s => s.Name == "rhino-ai" && s.Enabled && s.Scope == McpServerScope.Rhino);
                Assert.Contains(rhinoEntries, s => s.Name == "disabled-srv" && !s.Enabled);
                Assert.DoesNotContain(rhinoEntries, s => s.Name == "revit-ext");
            }
            finally
            {
                try { Directory.Delete(tmpDir, true); } catch { }
            }
        }

        [Fact]
        public void RhinoToolSchemaFactory_BuildsGeminiSafeSchemas_AndParsesOps()
        {
            List<LlmToolDeclaration> decls = RhinoToolSchemaFactory.BuildToolDeclarations();
            Assert.Equal(17, decls.Count);
            Assert.Contains(decls, d => d.Name == RhinoToolSchemaFactory.ToolInspectRhinoScene);
            Assert.Contains(decls, d => d.Name == RhinoToolSchemaFactory.ToolInspectRhinoSelection);
            Assert.Contains(decls, d => d.Name == RhinoToolSchemaFactory.ToolRunRhinoPython);
            Assert.Contains(decls, d => d.Name == RhinoToolSchemaFactory.ToolSaveLiveScript);
            Assert.Contains(decls, d => d.Name == RhinoToolSchemaFactory.ToolBakeGrasshopperToRhino);
            Assert.Contains(decls, d => d.Name == RhinoToolSchemaFactory.ToolCleanupRhinoModel);
            Assert.Contains(decls, d => d.Name == RhinoToolSchemaFactory.ToolOrganizeGrasshopperCanvas);
            Assert.Contains(decls, d => d.Name == RhinoToolSchemaFactory.ToolNavigateGrasshopperCanvas);
            Assert.Contains(decls, d => d.Name == RhinoToolSchemaFactory.ToolCaptureGrasshopperCanvas);
            Assert.Contains(decls, d => d.Name == RhinoToolSchemaFactory.ToolCaptureRhinoViewport);
            Assert.Contains(decls, d => d.Name == RhinoToolSchemaFactory.ToolInspectBimSyncState);
            Assert.Contains(decls, d => d.Name == RhinoToolSchemaFactory.ToolLookupRhinoApi);
            Assert.Contains(decls, d => d.Name == RhinoToolSchemaFactory.ToolReadKnowledgeSkill);
            Assert.Contains(decls, d => d.Name == RhinoToolSchemaFactory.ToolBuildFromImageSpec);
            Assert.Contains(decls, d => d.Name == RhinoToolSchemaFactory.ToolExecuteRhinoOps);
            Assert.Contains(decls, d => d.Name == RhinoToolSchemaFactory.ToolFinishWithResponse);
            Assert.Contains(decls, d => d.Name == RhinoToolSchemaFactory.ToolAskUserOptions);

            LlmToolDeclaration viewportDecl = decls.First(d => d.Name == RhinoToolSchemaFactory.ToolCaptureRhinoViewport);
            Assert.Contains("\"mode\"", viewportDecl.ParametersSchemaJson);
            Assert.Contains("\"objectIds\"", viewportDecl.ParametersSchemaJson);

            foreach (LlmToolDeclaration decl in decls)
            {
                Assert.DoesNotContain("additionalProperties", decl.ParametersSchemaJson);
                using JsonDocument doc = JsonDocument.Parse(decl.ParametersSchemaJson);
                Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
                AssertNoEmptyObjectProperties(doc.RootElement);
            }

            string callArgs = JsonSerializer.Serialize(new
            {
                explanation = "Build parametric bay box and array it",
                ops = new object[]
                {
                    new { op = "add_box", origin = new[] { 0.0, 0.0, 0.0 }, width = 5.0, depth = 4.0, height = 3.0, name = "ModuleA" },
                    new { op = "array_linear", target = "last_created", count = 3, vector = new[] { 6.0, 0.0, 0.0 } }
                }
            });

            Assert.True(RhinoToolSchemaFactory.TryParseRhinoActionPlanFromToolArgs(callArgs, out RhinoActionPlan? plan, out string err), err);
            Assert.NotNull(plan);
            Assert.Equal(2, plan!.Ops.Count);
            Assert.Equal("add_box", plan.Ops[0].Op);
            Assert.Equal("array_linear", plan.Ops[1].Op);
        }

        [Fact]
        public void RhinoVerificationEngine_FlagsInvalidGeometryAndPassesCleanSolid()
        {
            var plan = new RhinoActionPlan
            {
                Ops = new List<RhinoActionOp>
                {
                    new RhinoActionOp { Op = "add_box", Origin = new[] { 0.0, 0.0, 0.0 }, Width = 2.0, Depth = 2.0, Height = 2.0 }
                }
            };

            RhinoVerificationReport clean = RhinoVerificationEngine.Verify(
                plan,
                createdCount: 1,
                modifiedCount: 0,
                deletedCount: 0,
                invalidGeometryCount: 0,
                openBrepCount: 0);
            Assert.True(clean.Passed);
            Assert.Equal("high", clean.Confidence);

            RhinoVerificationReport invalid = RhinoVerificationEngine.Verify(
                plan,
                createdCount: 1,
                modifiedCount: 0,
                deletedCount: 0,
                invalidGeometryCount: 2,
                openBrepCount: 1);
            Assert.False(invalid.Passed);
            Assert.Equal("low", invalid.Confidence);
            Assert.NotEmpty(invalid.Issues);
        }

        [Fact]
        public void RhinoToolSchemaFactory_IncludesSelectionInspectorAndPythonRunner()
        {
            var tools = RhinoToolSchemaFactory.BuildToolDeclarations();
            Assert.Contains(tools, t => t.Name == RhinoToolSchemaFactory.ToolInspectRhinoSelection);
            Assert.Contains(tools, t => t.Name == RhinoToolSchemaFactory.ToolRunRhinoPython);

            foreach (var tool in tools)
            {
                Assert.DoesNotContain("additionalProperties", tool.ParametersSchemaJson, StringComparison.OrdinalIgnoreCase);
                using var doc = JsonDocument.Parse(tool.ParametersSchemaJson);
                AssertNoEmptyObjectProperties(doc.RootElement);
            }
        }

        [Fact]
        public void RhinoSpatialMath_DetectsProtrudingWallAboveAndOutsideRoof()
        {
            var roofBox = new RhinoSpatialMath.Box3(0, 0, 3.0, 10, 10, 4.0);
            var protrudingWall = new RhinoSpatialMath.Box3(2, 2, 0.0, 12, 3, 5.5);

            var rels = RhinoSpatialMath.ClassifySpatialRelations(roofBox, protrudingWall, 0.01);
            Assert.Contains("intersects_selection_bbox", rels);
            Assert.Contains("overlaps_selection_xy", rels);
            Assert.Contains("extends_above_selection_z", rels);
            Assert.Contains("extends_outside_selection_xy", rels);
            Assert.DoesNotContain("contained_in_selection_bbox", rels);

            var containedBox = new RhinoSpatialMath.Box3(1, 1, 3.1, 2, 2, 3.9);
            var containedRels = RhinoSpatialMath.ClassifySpatialRelations(roofBox, containedBox, 0.01);
            Assert.Contains("contained_in_selection_bbox", containedRels);
        }

        [Fact]
        public void RhinoPythonSafetyValidator_AllowsRhinoCommonAndBlocksDangerousApis()
        {
            string safeScript = """
                import System
                roof = doc.Objects.FindId(System.Guid.Parse("11111111-1111-1111-1111-111111111111"))
                brep = roof.Geometry.ToBrep()
                print("Faces:", brep.Faces.Count)
                """;
            var safeRes = RhinoPythonSafetyValidator.Validate(safeScript);
            Assert.True(safeRes.IsAllowed);
            Assert.Empty(safeRes.BlockedReasons);

            Assert.False(RhinoPythonSafetyValidator.Validate("import subprocess\nsubprocess.Popen('cmd')").IsAllowed);
            Assert.False(RhinoPythonSafetyValidator.Validate("import os\nos.system('del *')").IsAllowed);
            Assert.False(RhinoPythonSafetyValidator.Validate("System.IO.File.Delete('test.3dm')").IsAllowed);
            Assert.False(RhinoPythonSafetyValidator.Validate("eval('1+1')").IsAllowed);
            Assert.False(RhinoPythonSafetyValidator.Validate("open('foo.txt', 'w').write('x')").IsAllowed);
        }

        [Fact]
        public void RhinoKnowledgePack_Contains18CuratedEntries_AndRetrievesRoofWallTrimAndBooleanPitfalls()
        {
            Assert.Equal(24, RhinoKnowledgePack.All.Count);
            Assert.Equal(6, RhinoKnowledgePack.All.Count(e => e.Library == RhinoKnowledgePack.MantisProLibraryName));
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var slugs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (RhinoKnowledgeEntry entry in RhinoKnowledgePack.All)
            {
                Assert.False(string.IsNullOrWhiteSpace(entry.Id));
                Assert.False(string.IsNullOrWhiteSpace(entry.Slug));
                Assert.False(string.IsNullOrWhiteSpace(entry.Title));
                Assert.False(string.IsNullOrWhiteSpace(entry.MarkdownContent));
                Assert.True(ids.Add(entry.Id), $"Duplicate ID: {entry.Id}");
                Assert.True(slugs.Add(entry.Slug), $"Duplicate Slug: {entry.Slug}");
            }

            foreach (RhinoKnowledgeEntry pro in RhinoKnowledgePack.All.Where(e => e.Library == RhinoKnowledgePack.MantisProLibraryName))
            {
                Assert.NotEmpty(pro.Files);
                string firstRef = pro.Files.Keys.First();
                RhinoSkillReadResult readRes = RhinoKnowledgePack.ReadSkillFile(pro.Slug, firstRef);
                Assert.True(readRes.Ok, readRes.Error);
                Assert.False(string.IsNullOrWhiteSpace(readRes.Content));

                string query = !string.IsNullOrWhiteSpace(pro.TriggerPrompt) ? pro.TriggerPrompt : pro.Title;
                List<RhinoKnowledgeEntry> top = RhinoKnowledgePack.RetrieveTopK(query, 3);
                Assert.NotEmpty(top);
                Assert.Equal(pro.Id, top[0].Id);
            }

            List<RhinoKnowledgeEntry> roofMatches = RhinoKnowledgePack.RetrieveTopK("walls protruding above selected roof trim cut", 3);
            Assert.NotEmpty(roofMatches);
            Assert.Equal("builtin-rhino-trim-walls-to-roof", roofMatches[0].Id);

            List<RhinoKnowledgeEntry> boolMatches = RhinoKnowledgePack.RetrieveTopK("boolean difference failed extrusion", 3);
            Assert.Contains(boolMatches, m =>
                m.Id == "builtin-rhino-extrusion-to-brep-pitfall" ||
                m.Id == "builtin-rhino-boolean-failure-recovery");

            string promptBlock = RhinoKnowledgePack.FormatForPrompt(roofMatches);
            Assert.Contains("[CURATED RHINO/GH RECIPES & PITFALLS", promptBlock, StringComparison.Ordinal);
        }

        [Fact]
        public void BimRoundTripMetadata_ComputesDeterministicFingerprint_AndDiffsDriftCleanly()
        {
            string hashA1 = BimRoundTripMetadata.ComputeGeometryFingerprint(0, 0, 0, 10, 0.3, 3.5, 6, true);
            string hashA2 = BimRoundTripMetadata.ComputeGeometryFingerprint(0, 0, 0, 10, 0.3, 3.5, 6, true);
            string hashTrimmed = BimRoundTripMetadata.ComputeGeometryFingerprint(0, 0, 0, 10, 0.3, 3.0, 6, true);

            Assert.Equal(hashA1, hashA2);
            Assert.NotEqual(hashA1, hashTrimmed);

            var baseline = new List<BimSyncRecord>
            {
                new BimSyncRecord { SyncId = "sync-wall-1", Category = "Walls", Level = "L1", CurrentGeometryHash = hashA1, IsSolid = true, IsValid = true },
                new BimSyncRecord { SyncId = "sync-wall-2", Category = "Walls", Level = "L1", CurrentGeometryHash = hashA1, IsSolid = true, IsValid = true },
                new BimSyncRecord { SyncId = "sync-old", Category = "Walls", Level = "L1", CurrentGeometryHash = hashA1, IsSolid = true, IsValid = true }
            };
            var current = new List<BimSyncRecord>
            {
                new BimSyncRecord { SyncId = "sync-wall-1", Category = "Walls", Level = "L1", CurrentGeometryHash = hashTrimmed, IsSolid = true, IsValid = true },
                new BimSyncRecord { SyncId = "sync-wall-2", Category = "Walls", Level = "L1", CurrentGeometryHash = hashA1, IsSolid = true, IsValid = true },
                new BimSyncRecord { SyncId = "sync-new-roof", Category = "Roofs", Level = "Roof", CurrentGeometryHash = hashTrimmed, IsSolid = false, IsValid = true }
            };

            BimSyncDiff diff = BimRoundTripMetadata.DiffSyncManifests(baseline, current);
            Assert.Single(diff.Added);
            Assert.Single(diff.Modified);
            Assert.Single(diff.Deleted);
            Assert.Single(diff.Unchanged);
            Assert.Equal("sync-wall-1", diff.Modified[0].SyncId);
            Assert.Contains(diff.ConstraintWarnings, w => w.Contains("Open Brep", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void BuiltInEvalSuite_All12RhinoBenchmarkCases_PassDeterministically()
        {
            Assert.Equal(24, BuiltInEvalSuite.GetAllCases().Count);

            EvalSuiteReport report = BuiltInEvalSuite.RunOfflineRhinoEvaluations();
            Assert.Equal(12, report.TotalCases);
            Assert.Equal(12, report.PassedCases);
            Assert.Equal(100.0, report.PassRatePercent);

            string md = report.FormatMarkdownSummary();
            Assert.Contains("12/12 passed (100.0%)", md, StringComparison.Ordinal);
            Assert.Contains("rhino-01-trim-walls-roof", md, StringComparison.Ordinal);
        }

        [Fact]
        public void BimAutoLayerRouter_ResolvesDisciplineLayersAndOverrides()
        {
            BimLayerAssignment beam = BimAutoLayerRouter.Resolve("Structural Framing", "SteelGirder_01", null, null);
            Assert.Equal("BIM::S-BEAM", beam.LayerPath);
            Assert.Equal("Structural Framing", beam.BimCategory);
            Assert.True(beam.MatchedRule);

            BimLayerAssignment wall = BimAutoLayerRouter.Resolve(null, "Perimeter Wall", null, null);
            Assert.Equal("BIM::A-WALL", wall.LayerPath);
            Assert.Equal("Walls", wall.BimCategory);

            string overridePath = Path.Combine(Path.GetTempPath(), "bim_layer_override_" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                File.WriteAllText(overridePath, """[{"keywords":["skylight_custom"],"layerPath":"FIRM::F-SKYLIGHT","bimCategory":"Roofs","colorRgb":[12,34,56]}]""");
                BimLayerAssignment custom = BimAutoLayerRouter.Resolve(null, "skylight_custom_panel", null, null, overridePath);
                Assert.Equal("FIRM::F-SKYLIGHT", custom.LayerPath);
                Assert.Equal("Roofs", custom.BimCategory);
                Assert.Equal(12, custom.ColorRgb[0]);
            }
            finally
            {
                try { File.Delete(overridePath); } catch { }
            }
        }

        [Fact]
        public void LiveScriptCodec_RoundTripsClampsParamsAndBuildsPython()
        {
            var def = new LiveScriptDefinition
            {
                Title = "Beam & Girder Bay",
                Description = "Parametric steel bay",
                Category = "Structural Framing",
                Code = "print(girder_length, bay_count, add_bridging)",
                Params = new List<LiveScriptParam>
                {
                    new LiveScriptParam { Name = "girder_length", Label = "Girder Length", Type = "number", Min = 2000, Max = 12000, Step = 100, NumericValue = 6400, Unit = "mm" },
                    new LiveScriptParam { Name = "bay_count", Label = "Bays", Type = "int", Min = 1, Max = 10, Step = 1, NumericValue = 3 },
                    new LiveScriptParam { Name = "add_bridging", Label = "Bridging", Type = "bool", BoolValue = true }
                }
            };

            string json = LiveScriptCodec.Serialize(def);
            Assert.True(LiveScriptCodec.TryDeserialize(json, out LiveScriptDefinition? roundTripped));
            Assert.NotNull(roundTripped);
            Assert.Equal("beam_girder_bay", roundTripped!.Id);

            using JsonDocument updDoc = JsonDocument.Parse("""{"girder_length": 99999, "bay_count": 4.6, "add_bridging": false}""");
            var map = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in updDoc.RootElement.EnumerateObject()) map[p.Name] = p.Value.Clone();
            LiveScriptCodec.ApplyParamUpdates(roundTripped, map);

            Assert.Equal(12000, roundTripped.Params[0].NumericValue);
            Assert.Equal(5, roundTripped.Params[1].NumericValue);
            Assert.False(roundTripped.Params[2].BoolValue);

            string exePy = LiveScriptCodec.BuildExecutablePython(roundTripped);
            Assert.Contains("girder_length = 12000", exePy, StringComparison.Ordinal);
            Assert.Contains("bay_count = 5", exePy, StringComparison.Ordinal);
            Assert.Contains("add_bridging = False", exePy, StringComparison.Ordinal);

            string libPy = LiveScriptCodec.BuildLibraryExportPython(roundTripped);
            Assert.Contains("# @bimcc-live-script:", libPy, StringComparison.Ordinal);
        }

        [Fact]
        public void GraphPatchValidator_BlocksLockedNodesAndEnforcesWorkspaceZones()
        {
            var shortlist = new List<ComponentRecord>
            {
                new ComponentRecord
                {
                    ShortId = "slider",
                    Name = "Number Slider",
                    Outputs = new List<ParamRecord> { new ParamRecord { Name = "Number", TypeName = "Number" } }
                },
                new ComponentRecord
                {
                    ShortId = "add",
                    Name = "Addition",
                    Inputs = new List<ParamRecord>
                    {
                        new ParamRecord { Name = "A", TypeName = "Number" },
                        new ParamRecord { Name = "B", TypeName = "Number" }
                    },
                    Outputs = new List<ParamRecord> { new ParamRecord { Name = "Result", TypeName = "Number" } }
                }
            };

            var snapshot = new CanvasSnapshot
            {
                AllowReadingLockedOutputs = false,
                Zones = new List<CanvasZoneBounds>
                {
                    new CanvasZoneBounds { Name = "[ZONE] Editable Bay", Kind = "workspace", X = 200, Y = 0, Width = 400, Height = 400 },
                    new CanvasZoneBounds { Name = "[LOCK] Core Grid", Kind = "lock", X = 0, Y = 0, Width = 150, Height = 150 }
                },
                Nodes = new List<CanvasNodeSnapshot>
                {
                    new CanvasNodeSnapshot
                    {
                        Id = "s_locked",
                        Name = "Number Slider",
                        X = 50,
                        Y = 50,
                        IsLocked = true,
                        LockReason = "GH locked",
                        Outputs = new List<ParamRecord> { new ParamRecord { Name = "Number", TypeName = "Number" } }
                    },
                    new CanvasNodeSnapshot
                    {
                        Id = "add_work",
                        Name = "Addition",
                        X = 300,
                        Y = 100,
                        IsLocked = false,
                        Inputs = new List<ParamRecord>
                        {
                            new ParamRecord { Name = "A", TypeName = "Number" },
                            new ParamRecord { Name = "B", TypeName = "Number" }
                        },
                        Outputs = new List<ParamRecord> { new ParamRecord { Name = "Result", TypeName = "Number" } }
                    }
                }
            };

            // 1. Mutating locked node fails
            var setLocked = new GraphPatch
            {
                Ops = new List<GraphPatchOp> { new GraphPatchOp { Op = "set_param", NodeId = "s_locked", Settings = new NodeSettings { Value = 9 } } }
            };
            Assert.False(GraphPatchValidator.Validate(setLocked, snapshot, shortlist).IsValid);

            // 2. Deleting locked node fails
            var delLocked = new GraphPatch
            {
                Ops = new List<GraphPatchOp> { new GraphPatchOp { Op = "delete_node", NodeId = "s_locked" } }
            };
            Assert.False(GraphPatchValidator.Validate(delLocked, snapshot, shortlist).IsValid);

            // 3. Reading locked output fails when AllowReadingLockedOutputs = false, succeeds when true
            var readLocked = new GraphPatch
            {
                Ops = new List<GraphPatchOp> { new GraphPatchOp { Op = "wire", Wire = new WireSpec { FromNode = "s_locked", FromParam = "Number", ToNode = "add_work", ToParam = "A" } } }
            };
            Assert.False(GraphPatchValidator.Validate(readLocked, snapshot, shortlist).IsValid);

            snapshot.AllowReadingLockedOutputs = true;
            Assert.True(GraphPatchValidator.Validate(readLocked, snapshot, shortlist).IsValid);

            // 4. Adding node inside [LOCK] zone or outside [ZONE] bounds fails; inside [ZONE] succeeds
            var addInLock = new GraphPatch
            {
                Ops = new List<GraphPatchOp> { new GraphPatchOp { Op = "add_node", Node = new NodeSpec { Id = "n1", Ref = "add", X = 60, Y = 60 } } }
            };
            Assert.False(GraphPatchValidator.Validate(addInLock, snapshot, shortlist).IsValid);

            var addOutsideZone = new GraphPatch
            {
                Ops = new List<GraphPatchOp> { new GraphPatchOp { Op = "add_node", Node = new NodeSpec { Id = "n2", Ref = "add", X = 900, Y = 900 } } }
            };
            Assert.False(GraphPatchValidator.Validate(addOutsideZone, snapshot, shortlist).IsValid);

            var addInsideZone = new GraphPatch
            {
                Ops = new List<GraphPatchOp> { new GraphPatchOp { Op = "add_node", Node = new NodeSpec { Id = "n3", Ref = "add", X = 350, Y = 150 } } }
            };
            Assert.True(GraphPatchValidator.Validate(addInsideZone, snapshot, shortlist).IsValid);
        }

        [Fact]
        public void ChatSession_ForceCompact_ReducesTokenEstimateAndPreservesLatestTurn()
        {
            var session = new ChatSession();
            for (int i = 1; i <= 3; i++)
            {
                session.CompleteTurn(
                    $"Turn {i}: build parametric steel truss bay {new string('A', 240)}",
                    $"Created bay {i} with girders and bracing {new string('B', 240)}");
            }

            var (beforeTokens, afterTokens, foldedCount) = session.ForceCompact(keepRecentTurns: 1);

            Assert.True(foldedCount >= 2);
            Assert.True(afterTokens < beforeTokens);
            Assert.Equal(2, session.Messages.Count);
            Assert.False(string.IsNullOrWhiteSpace(session.Summary));
        }

        [Fact]
        public void LocalWorkspaceSafetyStore_TemporaryGrantPermitsOutsidePathWhileBlockingSystemDirs()
        {
            string externalRoot = @"C:\BIMCC_GrantTest_" + Guid.NewGuid().ToString("N");
            string externalFile = Path.Combine(externalRoot, "out.3dm");

            var ex = Assert.Throws<UnauthorizedAccessException>(() =>
                LocalWorkspaceSafetyStore.ResolveSafeOutputPath(externalFile, "RhinoExports", ".3dm", "test", overwrite: true));
            Assert.Contains("PERMISSION_REQUIRED|", ex.Message, StringComparison.Ordinal);

            Assert.Throws<InvalidOperationException>(() =>
                LocalWorkspaceSafetyStore.GrantTemporaryPathAccess(@"C:\Windows\System32\bad.3dm"));

            try
            {
                LocalWorkspaceSafetyStore.GrantTemporaryPathAccess(externalFile);
                string resolved = LocalWorkspaceSafetyStore.ResolveSafeOutputPath(externalFile, "RhinoExports", ".3dm", "test", overwrite: true);
                Assert.Equal(Path.GetFullPath(externalFile), resolved);
            }
            finally
            {
                try { if (Directory.Exists(externalRoot)) Directory.Delete(externalRoot, true); } catch { }
            }
        }

        [Fact]
        public void GraphPatchValidator_AllowsCSharpScriptNodeCodeUpdates_AndBlocksUnsafeCSharp()
        {
            var shortlist = new List<ComponentRecord>
            {
                new ComponentRecord { ShortId = "cs1", Name = "C# Script", Inputs = new List<ParamRecord> { new ParamRecord { Name = "x", TypeName = "Number" } } }
            };
            var snapshot = new CanvasSnapshot
            {
                Nodes = new List<CanvasNodeSnapshot>
                {
                    new CanvasNodeSnapshot { Id = "c1", Name = "C# Script", X = 120, Y = 120 }
                }
            };

            var safePatch = new GraphPatch
            {
                Ops = new List<GraphPatchOp>
                {
                    new GraphPatchOp { Op = "set_param", NodeId = "c1", Settings = new NodeSettings { Text = "A = x * 2.0;" } }
                }
            };
            Assert.True(GraphPatchValidator.Validate(safePatch, snapshot, shortlist).IsValid);

            var unsafePatch = new GraphPatch
            {
                Ops = new List<GraphPatchOp>
                {
                    new GraphPatchOp { Op = "set_param", NodeId = "c1", Settings = new NodeSettings { Text = "System.Diagnostics.Process.Start(\"calc\"); File.WriteAllText(\"a\", \"b\");" } }
                }
            };
            Assert.False(GraphPatchValidator.Validate(unsafePatch, snapshot, shortlist).IsValid);
        }

        [Fact]
        public void LiveScriptCodec_RoundTripsModifierChainsAndPausedFlag()
        {
            var def = new LiveScriptDefinition
            {
                Id = "tower_fin",
                Title = "Twisted Tower Fin",
                Code = "pass",
                Paused = false,
                Modifiers = new List<LiveScriptModifier>
                {
                    new LiveScriptModifier { Id = "m1", Type = "twist", Value = 45.0, Axis = "Z", Enabled = true },
                    new LiveScriptModifier { Id = "m2", Type = "array_linear", Value = 3000.0, SecondaryValue = 6, Axis = "X", Enabled = true }
                }
            };

            string json = LiveScriptCodec.Serialize(def);
            Assert.True(LiveScriptCodec.TryDeserialize(json, out LiveScriptDefinition? restored));
            Assert.NotNull(restored);
            Assert.Equal(2, restored!.Modifiers.Count);
            Assert.False(restored.Paused);

            LiveScriptCodec.ApplyModifierUpdates(restored, new List<LiveScriptModifier>
            {
                new LiveScriptModifier { Type = "OFFSET", Value = 250.0, Axis = "invalid_axis", Enabled = false }
            }, paused: true);

            Assert.True(restored.Paused);
            Assert.Single(restored.Modifiers);
            Assert.Equal("offset", restored.Modifiers[0].Type);
            Assert.Equal("Z", restored.Modifiers[0].Axis);
            Assert.False(restored.Modifiers[0].Enabled);
        }

        [Fact]
        public void ImageToRhinoSpec_ValidatesAndCompilesAllPrimitives_AndRejectsInvalidSpecs()
        {
            string validJson = """
            {
              "name": "Desk Lamp",
              "units": "Meters",
              "dimensionMode": "proportional_proxy",
              "targetMaxDimension": 1.0,
              "components": [
                { "id": "base", "kind": "cylinder", "origin": [0,0,0], "radius": 0.14, "height": 0.03, "layer": "Base", "color": [50,60,70] },
                { "id": "stem", "kind": "pipe", "parent": "base", "radius": 0.015, "points": [[0,0,0.03],[0,0,0.45],[0.2,0,0.52]], "layer": "Frame" },
                { "id": "shade", "kind": "cone", "parent": "stem", "origin": [0.2,0,0.52], "normal": [0,0,-1], "radius": 0.16, "height": 0.18 },
                { "id": "finial", "kind": "sphere", "parent": "shade", "center": [0.2,0,0.54], "radius": 0.02 },
                { "id": "plinth", "kind": "box", "origin": [0,0,-0.01], "size": [0.4,0.4,0.02], "rotationDeg": 45 }
              ]
            }
            """;

            ImageBlockoutValidationResult okVal = ImageToRhinoSpecValidator.Validate(validJson);
            Assert.True(okVal.IsValid, string.Join("; ", okVal.Errors));
            Assert.NotNull(okVal.Spec);

            RhinoActionPlan compiled = ImageToRhinoSpecCompiler.ToRhinoActionPlan(okVal.Spec!);
            RhinoActionValidationResult planVal = RhinoActionPlanValidator.Validate(compiled);
            Assert.True(planVal.IsValid, string.Join("; ", planVal.Errors));
            Assert.Contains(compiled.Ops, o => o.Op == "create_layer");
            Assert.Contains(compiled.Ops, o => o.Op == "add_cylinder");
            Assert.Contains(compiled.Ops, o => o.Op == "pipe");
            Assert.Contains(compiled.Ops, o => o.Op == "add_cone");
            Assert.Contains(compiled.Ops, o => o.Op == "add_sphere");
            Assert.Contains(compiled.Ops, o => o.Op == "add_box");
            Assert.Contains(compiled.Ops, o => o.Op == "rotate");
            Assert.Contains(compiled.Ops, o => o.Op == "set_user_text" && o.UserTextKey == "ImageSpec_Id");
            Assert.Contains(compiled.Ops, o => o.Op == "set_user_text" && o.UserTextKey == "ImageSpec_Parent");
            Assert.Equal("zoom", compiled.Ops.Last().Op);

            string badJson = """
            {
              "name": "Bad",
              "components": [
                { "id": "b1", "kind": "torus_unknown", "origin": [0,0,0] },
                { "id": "p1", "kind": "pipe", "radius": -1, "points": [[0,0,0]] }
              ]
            }
            """;
            ImageBlockoutValidationResult badVal = ImageToRhinoSpecValidator.Validate(badJson);
            Assert.False(badVal.IsValid);
            Assert.True(badVal.Errors.Count >= 2);
        }

        [Fact]
        public void RhinoToolSchemaFactory_ReadOnlyLearnTools_ExcludesAllMutatingTools()
        {
            List<LlmToolDeclaration> learnTools = RhinoToolSchemaFactory.BuildReadOnlyLearnToolDeclarations();
            Assert.Equal(10, learnTools.Count);

            var names = new HashSet<string>(learnTools.Select(t => t.Name), StringComparer.OrdinalIgnoreCase);
            Assert.Contains(RhinoToolSchemaFactory.ToolInspectRhinoScene, names);
            Assert.Contains(RhinoToolSchemaFactory.ToolInspectRhinoSelection, names);
            Assert.Contains(RhinoToolSchemaFactory.ToolCaptureRhinoViewport, names);
            Assert.Contains(RhinoToolSchemaFactory.ToolCaptureGrasshopperCanvas, names);
            Assert.Contains(RhinoToolSchemaFactory.ToolNavigateGrasshopperCanvas, names);
            Assert.Contains(RhinoToolSchemaFactory.ToolReadKnowledgeSkill, names);
            Assert.Contains(RhinoToolSchemaFactory.ToolLookupRhinoApi, names);

            Assert.DoesNotContain(RhinoToolSchemaFactory.ToolExecuteRhinoOps, names);
            Assert.DoesNotContain(RhinoToolSchemaFactory.ToolRunRhinoPython, names);
            Assert.DoesNotContain(RhinoToolSchemaFactory.ToolSaveLiveScript, names);
            Assert.DoesNotContain(RhinoToolSchemaFactory.ToolBakeGrasshopperToRhino, names);
            Assert.DoesNotContain(RhinoToolSchemaFactory.ToolCleanupRhinoModel, names);
            Assert.DoesNotContain(RhinoToolSchemaFactory.ToolOrganizeGrasshopperCanvas, names);
            Assert.DoesNotContain(RhinoToolSchemaFactory.ToolBuildFromImageSpec, names);
        }

        [Fact]
        public void DocumentWorkspaceStore_IsolatesPerDocumentFolders_AndBlocksPathTraversal()
        {
            string tmpRoot = Path.Combine(Path.GetTempPath(), "gh_doc_ws_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpRoot);
            try
            {
                DocumentWorkspaceInfo wsA = DocumentWorkspaceStore.ResolveWorkspace("rhino", "Tower_v1.3dm", @"C:\proj\Tower_v1.3dm", tmpRoot);
                DocumentWorkspaceInfo wsB = DocumentWorkspaceStore.ResolveWorkspace("rhino", "Bridge_v2.3dm", @"C:\proj\Bridge_v2.3dm", tmpRoot);

                Assert.NotEqual(wsA.WorkspaceId, wsB.WorkspaceId);
                Assert.True(Directory.Exists(wsA.CapturesDir));
                Assert.True(Directory.Exists(wsA.ScriptsDir));
                Assert.True(Directory.Exists(wsA.ImageSpecsDir));
                Assert.True(Directory.Exists(wsA.MirrorsDir));
                Assert.True(File.Exists(Path.Combine(wsA.RootDirectory, "workspace.json")));

                string saved = DocumentWorkspaceStore.SaveTextArtifact(wsA, "image-specs", "canopy.json", "{\"name\":\"Canopy\"}");
                Assert.True(File.Exists(saved));

                Assert.Throws<ArgumentException>(() => DocumentWorkspaceStore.SaveTextArtifact(wsA, "scripts", "..\\evil.txt", "bad"));
                Assert.Throws<ArgumentException>(() => DocumentWorkspaceStore.SaveTextArtifact(wsA, "unknown_dir", "ok.txt", "bad"));
            }
            finally
            {
                try { Directory.Delete(tmpRoot, true); } catch { }
            }
        }

        [Fact]
        public void UserPreferencesSkillStore_PersistsDeduplicatesRedactsSecrets_AndFormatsPrompt()
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "gh_user_prefs_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            string prefPath = Path.Combine(tmpDir, "SKILL.md");
            try
            {
                Assert.Equal(string.Empty, GhCopilot.Core.Settings.UserPreferencesSkillStore.FormatForPrompt(prefPath));

                GhCopilot.Core.Settings.UserPreferencesSkillStore.AddPreference("Always confirm units in millimeters first", prefPath);
                GhCopilot.Core.Settings.UserPreferencesSkillStore.AddPreference("Always confirm units in millimeters first", prefPath);
                GhCopilot.Core.Settings.UserPreferencesSkillStore.AddPreference("Never include sk-testsecretkey1234567890 in notes", prefPath);

                List<string> rules = GhCopilot.Core.Settings.UserPreferencesSkillStore.ListPreferences(prefPath);
                Assert.Equal(2, rules.Count);
                Assert.DoesNotContain(rules, r => r.Contains("sk-testsecretkey", StringComparison.Ordinal));

                string formatted = GhCopilot.Core.Settings.UserPreferencesSkillStore.FormatForPrompt(prefPath);
                Assert.Contains("[USER PREFERENCES", formatted, StringComparison.Ordinal);
                Assert.Contains("millimeters", formatted, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                try { Directory.Delete(tmpDir, true); } catch { }
            }
        }

        [Fact]
        public void RhinoPythonSafetyValidator_BlocksUndoStackTamperingAndAllowsNormalGeometry()
        {
            string[] blockedSnippets =
            {
                "sc.doc.Undo()",
                "doc.Redo()",
                "doc.BeginUndoRecord('x')",
                "doc.EndUndoRecord(1)",
                "doc.ClearUndoRecords(True)",
                "doc.UndoRecordingEnabled = False",
                "Rhino.RhinoApp.RunScript('_Undo', False)",
                "rs.Command('_Redo')"
            };

            foreach (string snippet in blockedSnippets)
            {
                RhinoPythonValidationResult blocked = RhinoPythonSafetyValidator.Validate(snippet);
                Assert.False(blocked.IsAllowed, $"Expected snippet to be blocked: {snippet}");
                Assert.NotEmpty(blocked.BlockedReasons);
            }

            string cleanChairScript =
                "import Rhino.Geometry as rg\n" +
                "box = rg.Box(rg.Plane.WorldXY, rg.Interval(0, 440), rg.Interval(0, 490), rg.Interval(0, 450))\n" +
                "sc.doc.Objects.AddBrep(box.ToBrep())\n";
            RhinoPythonValidationResult allowed = RhinoPythonSafetyValidator.Validate(cleanChairScript);
            Assert.True(allowed.IsAllowed, string.Join("; ", allowed.BlockedReasons));
        }

        [Fact]
        public void CanvasSnapshot_IncludesLiveOutputSamples_InPromptAndCompactGraph()
        {
            var snapshot = new CanvasSnapshot
            {
                Zones = new List<CanvasZoneBounds>
                {
                    new CanvasZoneBounds { Name = "Workspace 1", Kind = "workspace", X = 100, Y = 100, Width = 360, Height = 260 }
                },
                Nodes = new List<CanvasNodeSnapshot>
                {
                    new CanvasNodeSnapshot
                    {
                        Id = "n57",
                        InstanceGuid = Guid.NewGuid(),
                        ShortId = "crv_len",
                        Name = "Length",
                        X = 240,
                        Y = 180,
                        OutputSamples = new List<CanvasOutputSample>
                        {
                            new CanvasOutputSample
                            {
                                Param = "L",
                                Branches = 1,
                                Count = 9,
                                Summary = "9 numbers: smallest=[73.88, 144.42, 649.85], range=[73.88..13092]"
                            }
                        }
                    }
                }
            };

            string promptText = snapshot.FormatForPrompt(includeNonSelectedContext: true);
            Assert.Contains("[live] L: 9 numbers: smallest=[73.88, 144.42, 649.85], range=[73.88..13092]", promptText, StringComparison.Ordinal);

            string convPayload = ChatPromptBuilder.BuildConversationalPayload(new ChatSession(), snapshot, "how do I filter tiny curves?");
            Assert.Contains("9 numbers: smallest=[73.88, 144.42, 649.85]", convPayload, StringComparison.Ordinal);
            Assert.Contains("\"liveData\"", convPayload, StringComparison.Ordinal);
        }

        [Fact]
        public void GraphAutoLayout_ZoneBoundedAndPatchPacking_StayInsideWorkspaceBounds()
        {
            var zone = new CanvasZoneBounds
            {
                Name = "Workspace 1",
                Kind = "workspace",
                X = 100f,
                Y = 100f,
                Width = 340f,
                Height = 250f
            };
            var snapshot = new CanvasSnapshot
            {
                Zones = new List<CanvasZoneBounds> { zone },
                Nodes = new List<CanvasNodeSnapshot>
                {
                    new CanvasNodeSnapshot { Id = "n55", X = 180f, Y = 220f },
                    new CanvasNodeSnapshot { Id = "n57", X = 230f, Y = 175f }
                }
            };

            var patch = new GraphPatch
            {
                Explanation = "Added Filter tiny curves inside Workspace 1.",
                Ops = new List<GraphPatchOp>
                {
                    new GraphPatchOp { Op = "add_node", Node = new NodeSpec { Id = "n58", Ref = "slider", X = 0f, Y = 0f } },
                    new GraphPatchOp { Op = "add_node", Node = new NodeSpec { Id = "n59", Ref = "gt", X = 0f, Y = 0f } },
                    new GraphPatchOp { Op = "add_node", Node = new NodeSpec { Id = "n60", Ref = "cull", X = 900f, Y = 900f } },
                    new GraphPatchOp { Op = "wire", Wire = new WireSpec { FromNode = "n58", FromParam = "N", ToNode = "n59", ToParam = "B" } },
                    new GraphPatchOp { Op = "wire", Wire = new WireSpec { FromNode = "n59", FromParam = ">", ToNode = "n60", ToParam = "P" } }
                }
            };

            GraphAutoLayout.PackPatchNodesInsideZone(patch, snapshot, out string? note);
            foreach (GraphPatchOp op in patch.Ops.Where(o => o.Op == "add_node"))
            {
                Assert.True(zone.ContainsPoint(op.Node!.X, op.Node.Y), $"Expected node {op.Node.Id} ({op.Node.X},{op.Node.Y}) inside Workspace 1.");
            }
            Assert.Equal("Filter tiny curves", GraphAutoLayout.BuildSubGroupTitle("Added Filter tiny curves: removes short outliers.", "yes please"));
        }

        [Fact]
        public void ChatPromptBuilder_IsAdvisoryHowToPrompt_DistinguishesAdviceFromExecution()
        {
            Assert.True(ChatPromptBuilder.IsAdvisoryHowToPrompt("in this workspace, there are tiny curves how do i sort this out?"));
            Assert.True(ChatPromptBuilder.IsAdvisoryHowToPrompt("how should I filter small curves in Grasshopper?"));
            Assert.True(ChatPromptBuilder.IsConversationalOnlyPrompt("in this workspace, there are tiny curves how do i sort this out?"));

            Assert.False(ChatPromptBuilder.IsAdvisoryHowToPrompt("yes please"));
            Assert.False(ChatPromptBuilder.IsAdvisoryHowToPrompt("add larger than and cull pattern"));
            Assert.False(ChatPromptBuilder.IsAdvisoryHowToPrompt("create a parametric diagrid tower"));
        }

        private static void AssertNoEmptyObjectProperties(JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.Object)
            {
                if (el.TryGetProperty("type", out JsonElement typeEl) &&
                    typeEl.ValueKind == JsonValueKind.String &&
                    string.Equals(typeEl.GetString(), "object", StringComparison.OrdinalIgnoreCase))
                {
                    Assert.True(el.TryGetProperty("properties", out JsonElement propsEl) && propsEl.ValueKind == JsonValueKind.Object);
                    Assert.True(propsEl.EnumerateObject().Any(), "Gemini schemas must not have empty OBJECT properties.");
                }

                foreach (JsonProperty p in el.EnumerateObject())
                {
                    AssertNoEmptyObjectProperties(p.Value);
                }
            }
            else if (el.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in el.EnumerateArray())
                {
                    AssertNoEmptyObjectProperties(item);
                }
            }
        }
    }
}
