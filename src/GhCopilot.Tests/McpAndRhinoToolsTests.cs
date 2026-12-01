using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GhCopilot.Core.Eval;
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
        public void RhinoToolSchemaFactory_BuildsGeminiSafeSchemas_AndParsesOps()
        {
            List<LlmToolDeclaration> decls = RhinoToolSchemaFactory.BuildToolDeclarations();
            Assert.Equal(10, decls.Count);
            Assert.Contains(decls, d => d.Name == RhinoToolSchemaFactory.ToolInspectRhinoScene);
            Assert.Contains(decls, d => d.Name == RhinoToolSchemaFactory.ToolInspectRhinoSelection);
            Assert.Contains(decls, d => d.Name == RhinoToolSchemaFactory.ToolRunRhinoPython);
            Assert.Contains(decls, d => d.Name == RhinoToolSchemaFactory.ToolSaveLiveScript);
            Assert.Contains(decls, d => d.Name == RhinoToolSchemaFactory.ToolCaptureRhinoViewport);
            Assert.Contains(decls, d => d.Name == RhinoToolSchemaFactory.ToolInspectBimSyncState);
            Assert.Contains(decls, d => d.Name == RhinoToolSchemaFactory.ToolLookupRhinoApi);
            Assert.Contains(decls, d => d.Name == RhinoToolSchemaFactory.ToolExecuteRhinoOps);
            Assert.Contains(decls, d => d.Name == RhinoToolSchemaFactory.ToolFinishWithResponse);
            Assert.Contains(decls, d => d.Name == RhinoToolSchemaFactory.ToolAskUserOptions);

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
            Assert.Equal(18, RhinoKnowledgePack.All.Count);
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
