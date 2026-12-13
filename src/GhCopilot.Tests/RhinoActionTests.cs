using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GhCopilot.Core.Graph;
using GhCopilot.Core.Host;
using GhCopilot.Core.Index;
using GhCopilot.Core.Llm;
using GhCopilot.Core.Rhino;
using GhCopilot.Core.Settings;
using Xunit;

namespace GhCopilot.Tests
{
    public sealed class RhinoActionTests
    {
        [Fact]
        public void RhinoActionSchema_BuildsValidObjectSchemaWithOpsAndExplanation()
        {
            JsonElement schema = RhinoActionSchema.Build();

            Assert.Equal(JsonValueKind.Object, schema.ValueKind);
            Assert.Equal("object", schema.GetProperty("type").GetString());

            JsonElement props = schema.GetProperty("properties");
            Assert.True(props.TryGetProperty("ops", out JsonElement opsProp));
            Assert.True(props.TryGetProperty("explanation", out JsonElement explanationProp));
            Assert.Equal("array", opsProp.GetProperty("type").GetString());
            Assert.Equal("string", explanationProp.GetProperty("type").GetString());

            JsonElement opEnum = opsProp.GetProperty("items").GetProperty("properties").GetProperty("op").GetProperty("enum");
            var enumValues = new List<string>();
            foreach (JsonElement item in opEnum.EnumerateArray())
            {
                enumValues.Add(item.GetString()!);
            }

            Assert.Equal(RhinoActionPlanValidator.SupportedOpNames.Count, enumValues.Count);
            Assert.Contains("add_box", enumValues);
            Assert.Contains("set_layer", enumValues);
            Assert.Contains("set_color", enumValues);
            Assert.Contains("set_display_mode", enumValues);
            Assert.Contains("array_linear", enumValues);
            Assert.Contains("zoom", enumValues);

            var required = new List<string>();
            foreach (JsonElement req in schema.GetProperty("required").EnumerateArray())
            {
                required.Add(req.GetString()!);
            }
            Assert.Contains("ops", required);
            Assert.Contains("explanation", required);
        }

        [Fact]
        public void Validator_AcceptsValidCreateTransformStyleAndViewportPlan()
        {
            var plan = new RhinoActionPlan
            {
                Explanation = "Create architectural bay with columns, array them, color red, and zoom shaded.",
                Ops = new List<RhinoActionOp>
                {
                    new RhinoActionOp { Op = "create_layer", Layer = "Architecture::Columns", Color = new[] { 16, 185, 129 }, Visible = true },
                    new RhinoActionOp { Op = "add_box", Origin = new[] { 0.0, 0.0, 0.0 }, Width = 20.0, Depth = 10.0, Height = 1.5, Layer = "Architecture", Name = "Plinth" },
                    new RhinoActionOp { Op = "add_cylinder", Origin = new[] { 2.0, 2.0, 1.5 }, Radius = 0.5, Height = 4.0, Capped = true, Layer = "Architecture::Columns" },
                    new RhinoActionOp { Op = "array_linear", Target = "last_created", Count = 4, Vector = new[] { 5.0, 0.0, 0.0 } },
                    new RhinoActionOp { Op = "set_color", Target = "layer:Architecture::Columns", Color = new[] { 220, 38, 38 } },
                    new RhinoActionOp { Op = "set_layer", Target = "selected", Layer = "Architecture::Modified" },
                    new RhinoActionOp { Op = "rotate", Target = "type:brep", AngleDegrees = 45.0, Center = new[] { 0.0, 0.0, 0.0 }, Axis = new[] { 0.0, 0.0, 1.0 } },
                    new RhinoActionOp { Op = "scale", Target = "name:Plinth", Factor = 1.25 },
                    new RhinoActionOp { Op = "set_display_mode", DisplayMode = "Shaded" },
                    new RhinoActionOp { Op = "set_view", ViewName = "Perspective" },
                    new RhinoActionOp { Op = "set_camera", CameraLocation = new[] { 40.0, -40.0, 30.0 }, CameraTarget = new[] { 10.0, 5.0, 3.0 } },
                    new RhinoActionOp { Op = "zoom", Scope = "extents" }
                }
            };

            RhinoActionValidationResult validation = RhinoActionPlanValidator.Validate(plan);

            Assert.True(validation.IsValid, string.Join("; ", validation.Errors));
            Assert.Empty(validation.Errors);
        }

        [Fact]
        public void Validator_RejectsUnsupportedOp_NegativeRadius_NaNCoord_ExcessiveArrayCount_InvalidRgb_InvalidTarget_IdenticalCamera()
        {
            var plan = new RhinoActionPlan
            {
                Ops = new List<RhinoActionOp>
                {
                    new RhinoActionOp { Op = "nuke_everything" },
                    new RhinoActionOp { Op = "add_sphere", Center = new[] { double.NaN, 0.0, 0.0 }, Radius = -3.0 },
                    new RhinoActionOp { Op = "array_linear", Count = 1000, Vector = new[] { 10.0, 0.0, 0.0 } },
                    new RhinoActionOp { Op = "set_color", Target = "bogus_selector", Color = new[] { 300, -1, 128 } },
                    new RhinoActionOp { Op = "set_camera", CameraLocation = new[] { 5.0, 5.0, 5.0 }, CameraTarget = new[] { 5.0, 5.0, 5.0 } }
                }
            };

            RhinoActionValidationResult validation = RhinoActionPlanValidator.Validate(plan);

            Assert.False(validation.IsValid);
            Assert.Contains(validation.Errors, e => e.Contains("Unsupported", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(validation.Errors, e => e.Contains("Radius", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(validation.Errors, e => e.Contains("finite", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(validation.Errors, e => e.Contains("500", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(validation.Errors, e => e.Contains("RGB", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(validation.Errors, e => e.Contains("Invalid target", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(validation.Errors, e => e.Contains("identical", StringComparison.OrdinalIgnoreCase));
        }

        [Theory]
        [InlineData(CopilotWorkMode.Auto, "create a box 10x10x10", false, false, CopilotWorkMode.RhinoDirect)]
        [InlineData(CopilotWorkMode.Auto, "create a circle with a radius slider", false, false, CopilotWorkMode.Grasshopper)]
        [InlineData(CopilotWorkMode.Auto, "create a box 10x10x10", true, false, CopilotWorkMode.Grasshopper)]
        [InlineData(CopilotWorkMode.Auto, "switch viewport to shaded and zoom extents", true, false, CopilotWorkMode.RhinoDirect)]
        [InlineData(CopilotWorkMode.Auto, "create layer Walls and paint selected red", true, false, CopilotWorkMode.RhinoDirect)]
        [InlineData(CopilotWorkMode.RhinoDirect, "create a circle with a radius slider", true, true, CopilotWorkMode.RhinoDirect)]
        [InlineData(CopilotWorkMode.Grasshopper, "switch viewport to shaded", false, false, CopilotWorkMode.Grasshopper)]
        [InlineData(CopilotWorkMode.Auto, "color it red", false, true, CopilotWorkMode.Grasshopper)]
        public void ResolveEffectiveMode_RoutesAutoRhinoAndGrasshopperCorrectly(
            CopilotWorkMode selected,
            string prompt,
            bool isGhOpen,
            bool useRhinoSelection,
            CopilotWorkMode expected)
        {
            CopilotWorkMode actual = RhinoPromptBuilder.ResolveEffectiveMode(selected, prompt, isGhOpen, useRhinoSelection);
            Assert.Equal(expected, actual);
        }

        [Fact]
        public void RhinoPromptBuilder_IncludesViewportAndRedactsGuids()
        {
            var session = new ChatSession();
            session.CompleteTurn("hi", "hello from aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
            var viewport = new RhinoViewportSnapshot
            {
                HasActiveDocument = true,
                DocumentName = "TowerModel.3dm",
                ModelUnits = "Meters",
                ActiveViewName = "Perspective",
                DisplayMode = "Shaded",
                Projection = "Perspective",
                CameraLocation = "(35.00, -45.00, 25.00)",
                CameraTarget = "(0.00, 0.00, 10.00)",
                CameraDirection = "(-0.60, 0.70, -0.38)",
                TotalVisibleObjects = 4,
                SelectedObjectCount = 1,
                VisibleLayers = new List<string> { "Default (4)" }
            };

            string payload = RhinoPromptBuilder.BuildPayload(
                session,
                viewport,
                "move selected up 5m",
                new[] { "Extrusion \"Core\" (layer=Default)" });

            Assert.Contains("RHINO VIEWPORT & SCENE CONTEXT:", payload);
            Assert.Contains("TowerModel.3dm", payload);
            Assert.Contains("Units: Meters", payload);
            Assert.Contains("DisplayMode=Shaded", payload);
            Assert.Contains("LAST CREATED OBJECTS IN THIS SESSION", payload);
            Assert.Contains("Extrusion \"Core\"", payload);
            Assert.Contains("NEW USER MESSAGE:", payload);
            Assert.DoesNotContain("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", payload);
            Assert.Contains("[guid omitted]", payload);

            string sys = RhinoPromptBuilder.BuildSystem();
            Assert.Contains("add_box", sys);
            Assert.Contains("set_display_mode", sys);
            Assert.Contains("last_created", sys);
        }

        [Theory]
        [InlineData("zoom extents", false)]
        [InlineData("switch to shaded", false)]
        [InlineData("hide selected", false)]
        [InlineData("color selected red", false)]
        [InlineData("create layer Walls", false)]
        [InlineData("rename to Column", false)]
        [InlineData("show all hidden objects", false)]
        [InlineData("select all curves", false)]
        [InlineData("what is in my viewport?", true)]
        [InlineData("what layers are visible?", true)]
        [InlineData("how many objects are selected?", true)]
        public void ChatPromptBuilder_IsConversationalOnlyPrompt_DistinguishesRhinoCommandsFromQuestions(
            string prompt,
            bool expectedConversational)
        {
            Assert.Equal(expectedConversational, ChatPromptBuilder.IsConversationalOnlyPrompt(prompt));
        }

        [Fact]
        public void AppSettings_DefaultTimeoutIs180_AndUpgradesLegacy45SecondSetting()
        {
            var fresh = new AppSettings();
            Assert.Equal(180, fresh.RequestTimeoutSeconds);
            Assert.True(fresh.PlanFirstMode);

            string tempDir = Path.Combine(Path.GetTempPath(), "GhCopilotTimeout_" + Guid.NewGuid().ToString("N"));
            string settingsPath = Path.Combine(tempDir, "settings.json");
            try
            {
                Directory.CreateDirectory(tempDir);
                File.WriteAllText(settingsPath, "{\"provider\":\"Gemini\",\"modelId\":\"gemini-2.5-flash\",\"requestTimeoutSeconds\":45}", Encoding.UTF8);
                AppSettings upgraded = AppSettings.Load(settingsPath);
                Assert.Equal(180, upgraded.RequestTimeoutSeconds);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        }

        [Fact]
        public void PlanFirst_DetectsNewRequests_Approvals_AndFollowUpAlterations()
        {
            var session = new ChatSession();

            Assert.True(ChatPromptBuilder.ShouldPlanBeforeBuilding("design a pavilion canopy with columns", session, planFirstEnabled: true));
            Assert.False(ChatPromptBuilder.ShouldPlanBeforeBuilding("design a pavilion canopy with columns", session, planFirstEnabled: false));
            Assert.False(ChatPromptBuilder.ShouldPlanBeforeBuilding("hi there", session, planFirstEnabled: true));

            Assert.True(ChatPromptBuilder.IsApprovalOrBuildConfirmation("yes"));
            Assert.True(ChatPromptBuilder.IsApprovalOrBuildConfirmation("looks good, build it"));
            Assert.True(ChatPromptBuilder.IsApprovalOrBuildConfirmation("[Approve & Build] Yes, approved — build the planned design now."));
            Assert.False(ChatPromptBuilder.IsApprovalOrBuildConfirmation("create a twisted tower"));

            session.PendingPlanSummary = "Step 1: create 20x20x10 plinth; Step 2: 4 columns";
            session.CompleteTurn("design a pavilion", session.PendingPlanSummary);
            Assert.False(ChatPromptBuilder.ShouldPlanBeforeBuilding("Approve & Build", session, planFirstEnabled: true));
            Assert.False(ChatPromptBuilder.ShouldPlanBeforeBuilding("yes", session, planFirstEnabled: true));

            string effective = ChatPromptBuilder.BuildEffectiveExecutionPrompt("yes", session);
            Assert.Contains("USER APPROVED THIS PLAN", effective);
            Assert.Contains("Step 1: create 20x20x10 plinth", effective);
            Assert.Contains("design a pavilion", effective);

            string retrieval = ChatPromptBuilder.BuildRetrievalQuery(session, "yes");
            Assert.Contains("plinth", retrieval);

            session.PendingPlanSummary = string.Empty;
            session.HasBuiltInCurrentSession = true;
            session.LastExecutedSummary = "Built pavilion plinth and 4 columns";
            Assert.True(ChatPromptBuilder.IsFollowUpAlterationPrompt("now make it taller and color it red"));
            Assert.False(ChatPromptBuilder.ShouldPlanBeforeBuilding("now make it taller and color it red", session, planFirstEnabled: true));

            string followUp = ChatPromptBuilder.BuildEffectiveExecutionPrompt("now make it taller", session);
            Assert.Contains("FOLLOW-UP ALTERATION TO EXISTING WORK", followUp);
            Assert.Contains("Built pavilion plinth", followUp);

            string planSystem = ChatPromptBuilder.BuildPlanAndClarifySystem(CopilotWorkMode.RhinoDirect);
            Assert.Contains("```diagram", planSystem);
        }

        [Fact]
        public void RhinoViewportSnapshot_BuildDiffSummary_ReportsBeforeAfterChanges_AndIgnoresImageInJson()
        {
            var before = new RhinoViewportSnapshot
            {
                HasActiveDocument = true,
                TotalVisibleObjects = 2,
                ActiveViewName = "Perspective",
                DisplayMode = "Wireframe",
                SceneBoundingBox = "(0.00, 0.00, 0.00)..(5.00, 5.00, 5.00)"
            };

            var after = new RhinoViewportSnapshot
            {
                HasActiveDocument = true,
                TotalVisibleObjects = 6,
                SelectedObjectCount = 1,
                ActiveViewName = "Perspective",
                DisplayMode = "Shaded",
                SceneBoundingBox = "(0.00, 0.00, 0.00)..(24.00, 24.00, 15.00)",
                ViewportImageBase64Png = "AAAA"
            };

            string diff = RhinoViewportSnapshot.BuildDiffSummary(before, after);
            Assert.Contains("6 visible object(s) (+4 new)", diff);
            Assert.Contains("Selected=1", diff);
            Assert.Contains("Perspective (Shaded)", diff);

            string json = JsonSerializer.Serialize(after);
            Assert.DoesNotContain("ViewportImageBase64Png", json);
            Assert.DoesNotContain("AAAA", json);
        }

        [Fact]
        public void GraphPatchValidator_AllowsTextUpdateOnPythonScriptNodes_AndRejectsUnsafeScriptCode()
        {
            var snapshot = new CanvasSnapshot
            {
                Nodes = new List<CanvasNodeSnapshot>
                {
                    new CanvasNodeSnapshot
                    {
                        Id = "s1",
                        Name = "Python 3 Script",
                        ShortId = "py3",
                        Outputs = new List<ParamRecord> { new ParamRecord { Name = "geo", NickName = "geo", TypeName = "Geometry" } }
                    }
                }
            };
            var shortlist = new List<ComponentRecord>
            {
                new ComponentRecord { ShortId = "py3", Name = "Python 3 Script" }
            };

            var validPatch = new GraphPatch
            {
                Explanation = "Double sphere radius",
                Ops = new List<GraphPatchOp>
                {
                    new GraphPatchOp
                    {
                        Op = "set_param",
                        NodeId = "s1",
                        Settings = new NodeSettings { Text = "import Rhino.Geometry as rg\ngeo = rg.Sphere(rg.Point3d.Origin, 10.0)" }
                    }
                }
            };
            Assert.True(GraphPatchValidator.Validate(validPatch, snapshot, shortlist).IsValid);

            var unsafePatch = new GraphPatch
            {
                Explanation = "Unsafe import",
                Ops = new List<GraphPatchOp>
                {
                    new GraphPatchOp
                    {
                        Op = "set_param",
                        NodeId = "s1",
                        Settings = new NodeSettings { Text = "import os\ngeo = None" }
                    }
                }
            };
            PatchValidationResult bad = GraphPatchValidator.Validate(unsafePatch, snapshot, shortlist);
            Assert.False(bad.IsValid);
            Assert.Contains(bad.Errors, e => e.Contains("Unsafe", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public async Task GeminiClient_SupportsMultimodalImageBase64Attachment()
        {
            string? capturedBody = null;
            int callCount = 0;

            var handler = new StubHttpHandler(req =>
            {
                callCount++;
                capturedBody = req.Content != null ? req.Content.ReadAsStringAsync().Result : null;
                string responseJson = JsonSerializer.Serialize(new
                {
                    candidates = new[]
                    {
                        new { content = new { parts = new[] { new { text = "I see a shaded box in Perspective." } } } }
                    }
                });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
                };
            });

            using var http = new HttpClient(handler);
            using var client = new LlmClient(http);
            string reply = await client.GenerateTextAsync(
                "AIzaSy-TestKey-1234",
                "gemini-2.5-flash",
                "Inspect viewport.",
                "What do you see?",
                TimeSpan.FromSeconds(10),
                CancellationToken.None,
                "Gemini",
                null,
                "iVBORw0KGgo=");

            Assert.Equal(1, callCount);
            Assert.Equal("I see a shaded box in Perspective.", reply);
            Assert.NotNull(capturedBody);
            Assert.Contains("inline_data", capturedBody);
            Assert.Contains("image/png", capturedBody);
            Assert.Contains("iVBORw0KGgo=", capturedBody);
        }

        [Fact]
        public void ComponentRecord_FormatPromptContextLine_IncludesPluginLibraryNameAndRevitFlag()
        {
            var revitWall = new ComponentRecord
            {
                ShortId = "c0142",
                Name = "Add Wall (Curve)",
                Category = "Revit",
                SubCategory = "Wall",
                Source = "plugin",
                LibraryName = "RhinoInside.Revit.GH",
                Inputs = new List<ParamRecord> { new ParamRecord { Name = "Curve", TypeName = "Curve", Access = "item" } },
                Outputs = new List<ParamRecord> { new ParamRecord { Name = "Wall", TypeName = "Wall", Access = "item" } }
            };

            Assert.True(revitWall.IsRevitComponent);
            string revitLine = revitWall.FormatPromptContextLine();
            Assert.Contains("Revit>Wall [RhinoInside.Revit.GH]", revitLine);

            var lunchboxPanel = new ComponentRecord
            {
                ShortId = "c0210",
                Name = "Diamond Panels",
                Category = "LunchBox",
                SubCategory = "Panels",
                Source = "plugin",
                LibraryName = "LunchBox"
            };

            Assert.False(lunchboxPanel.IsRevitComponent);
            string lbLine = lunchboxPanel.FormatPromptContextLine();
            Assert.Contains("LunchBox>Panels", lbLine);
            Assert.DoesNotContain("[LunchBox]", lbLine);
        }

        [Fact]
        public void Retriever_PrioritizesRhinoInsideRevitAndThirdPartyPluginComponents_OnMatchingPrompts()
        {
            var corpus = new List<ComponentRecord>
            {
                new ComponentRecord { ShortId = "c0001", Name = "Number Slider", Category = "Params", SubCategory = "Input", Source = "native" },
                new ComponentRecord { ShortId = "c0002", Name = "Panel", Category = "Params", SubCategory = "Input", Source = "native" },
                new ComponentRecord { ShortId = "c0003", Name = "Circle", Category = "Curve", SubCategory = "Primitive", Source = "native" },
                new ComponentRecord { ShortId = "c0004", Name = "Extrude", Category = "Surface", SubCategory = "Freeform", Source = "native" },
                new ComponentRecord { ShortId = "c0005", Name = "Python 3 Script", Category = "Maths", SubCategory = "Script", Source = "native" },
                new ComponentRecord { ShortId = "c0100", Name = "Diamond Panels", Category = "LunchBox", SubCategory = "Panels", Source = "plugin", LibraryName = "LunchBox", Description = "Create a diamond paneling grid on a surface" },
                new ComponentRecord { ShortId = "c0101", Name = "Catmull-Clark Subdivision", Category = "Weaverbird", SubCategory = "Mesh", Source = "plugin", LibraryName = "Weaverbird", Description = "Subdivide a mesh using Catmull-Clark" },
                new ComponentRecord { ShortId = "c0200", Name = "Add Wall (Curve)", Category = "Revit", SubCategory = "Wall", Source = "plugin", LibraryName = "RhinoInside.Revit.GH", Description = "Given a curve, it adds a Wall element to the active Revit document" },
                new ComponentRecord { ShortId = "c0201", Name = "Add Floor", Category = "Revit", SubCategory = "Host", Source = "plugin", LibraryName = "RhinoInside.Revit.GH", Description = "Given its outline boundary, it adds a Floor element to the active Revit document" },
                new ComponentRecord { ShortId = "c0202", Name = "Query Levels", Category = "Revit", SubCategory = "Model", Source = "plugin", LibraryName = "RhinoInside.Revit.GH", Description = "Get Revit document levels" },
                new ComponentRecord { ShortId = "c0203", Name = "Add DirectShape Geometry", Category = "Revit", SubCategory = "DirectShape", Source = "plugin", LibraryName = "RhinoInside.Revit.GH", Description = "Add geometry as a DirectShape element in Revit" },
                new ComponentRecord { ShortId = "c0204", Name = "Element Parameter", Category = "Revit", SubCategory = "Parameter", Source = "plugin", LibraryName = "RhinoInside.Revit.GH", Description = "Get or set Revit element parameter values" }
            };

            IReadOnlyList<ComponentRecord> revitResults = Retriever.Retrieve(corpus, "create Revit walls from curves on Level 1", 8);
            Assert.Contains(revitResults, c => c.Name == "Add Wall (Curve)");
            Assert.Contains(revitResults, c => c.Name == "Query Levels");
            Assert.Equal("Add Wall (Curve)", revitResults[0].Name);

            IReadOnlyList<ComponentRecord> pluginResults = Retriever.Retrieve(corpus, "create diamond diagrid panels on a surface", 6);
            Assert.Equal("Diamond Panels", pluginResults[0].Name);

            IReadOnlyList<ComponentRecord> meshResults = Retriever.Retrieve(corpus, "smooth subdivide mesh catmull clark", 6);
            Assert.Equal("Catmull-Clark Subdivision", meshResults[0].Name);

            var store = new IndexStore(corpus, "test-key");
            IReadOnlyList<string> plugins = store.GetInstalledPluginNames();
            Assert.Contains("LunchBox", plugins);
            Assert.Contains("Weaverbird", plugins);
            Assert.Contains("Rhino.Inside.Revit (Revit)", plugins);
        }

        [Theory]
        [InlineData("create Revit walls along my curves on Level 1", false, CopilotWorkMode.Grasshopper)]
        [InlineData("query Revit elements and update their parameters", false, CopilotWorkMode.Grasshopper)]
        [InlineData("add DirectShape brep geometry in Rhino.Inside.Revit", false, CopilotWorkMode.Grasshopper)]
        [InlineData("now cut it off hollow into 4 seperate walls 200mm thickness only ..will need it for revit transfer", false, CopilotWorkMode.RhinoDirect)]
        [InlineData("make a 3m cube for revit transfer", true, CopilotWorkMode.Grasshopper)]
        [InlineData("panel this surface using LunchBox diamond panels", false, CopilotWorkMode.Grasshopper)]
        [InlineData("subdivide this mesh with Weaverbird", false, CopilotWorkMode.Grasshopper)]
        [InlineData("tween two curves using Pufferfish", false, CopilotWorkMode.Grasshopper)]
        [InlineData("create layer Walls and paint selected red", true, CopilotWorkMode.RhinoDirect)]
        public void ResolveEffectiveMode_RoutesRevitAndPluginPromptsToGrasshopperInAutoMode(
            string prompt,
            bool isGhOpen,
            CopilotWorkMode expected)
        {
            CopilotWorkMode actual = RhinoPromptBuilder.ResolveEffectiveMode(CopilotWorkMode.Auto, prompt, isGhOpen, useRhinoSelection: false);
            Assert.Equal(expected, actual);
        }

        [Theory]
        [InlineData("bake selected Grasshopper outputs to Walls layer", true, CopilotWorkMode.RhinoDirect)]
        [InlineData("bake the whole GH document with BIM auto layering", true, CopilotWorkMode.RhinoDirect)]
        [InlineData("clean up this messy model and purge empty layers", true, CopilotWorkMode.RhinoDirect)]
        [InlineData("tidy my Grasshopper canvas and auto group nodes", true, CopilotWorkMode.RhinoDirect)]
        [InlineData("create a locked zone around selected components", true, CopilotWorkMode.RhinoDirect)]
        [InlineData("show the Grasshopper canvas map and doors", true, CopilotWorkMode.RhinoDirect)]
        [InlineData("jump to the Facade Panels group on canvas", true, CopilotWorkMode.RhinoDirect)]
        [InlineData("build a Voronoi facade definition in Grasshopper", true, CopilotWorkMode.Grasshopper)]
        public void ResolveEffectiveMode_RoutesMantisUtilityToolPromptsToRhinoDirectEvenWhenGhOpen(
            string prompt,
            bool isGhOpen,
            CopilotWorkMode expected)
        {
            CopilotWorkMode actual = RhinoPromptBuilder.ResolveEffectiveMode(CopilotWorkMode.Auto, prompt, isGhOpen, useRhinoSelection: false);
            Assert.Equal(expected, actual);
        }

        [Fact]
        public void PlanFirstSystem_IncludesInstalledPluginsAndShortlist_AndEnforcesComponentFirstOverPython()
        {
            var candidates = new List<ComponentRecord>
            {
                new ComponentRecord { ShortId = "c0200", Name = "Add Wall (Curve)", Category = "Revit", SubCategory = "Wall", Source = "plugin", LibraryName = "RhinoInside.Revit.GH" },
                new ComponentRecord { ShortId = "c0100", Name = "Diamond Panels", Category = "LunchBox", SubCategory = "Panels", Source = "plugin", LibraryName = "LunchBox" }
            };
            var plugins = new[] { "LunchBox", "Rhino.Inside.Revit (Revit)" };

            string planSystem = ChatPromptBuilder.BuildPlanAndClarifySystem(CopilotWorkMode.Grasshopper, candidates, plugins);
            Assert.Contains("COMPONENT-FIRST RULE", planSystem);
            Assert.Contains("Do NOT propose writing a Python 3 script", planSystem);
            Assert.Contains("INSTALLED GRASSHOPPER PLUGINS / LIBRARIES: LunchBox, Rhino.Inside.Revit (Revit)", planSystem);
            Assert.Contains("AVAILABLE NATIVE / PLUGIN / REVIT COMPONENTS MATCHING THIS REQUEST:", planSystem);
            Assert.Contains("Add Wall (Curve)", planSystem);
            Assert.Contains("Diamond Panels", planSystem);

            string sysInstruction = PromptBuilder.BuildSystemInstruction();
            Assert.Contains("COMPONENT-FIRST PRIORITY", sysInstruction);
            Assert.Contains("AVOID UNNECESSARY PYTHON SCRIPTS", sysInstruction);
        }

        [Fact]
        public void SchemaBuilder_OmitsScriptBlock_UnlessIncludeScriptIsTrue()
        {
            var shortlist = new List<ComponentRecord>
            {
                new ComponentRecord { ShortId = "c001", Name = "Number Slider" },
                new ComponentRecord { ShortId = "c002", Name = "Panel" }
            };

            JsonElement nativeOnly = SchemaBuilder.BuildResponseJsonSchema(shortlist, includeScript: false);
            JsonElement propsNoScript = nativeOnly.GetProperty("properties");
            Assert.True(propsNoScript.TryGetProperty("nodes", out _));
            Assert.True(propsNoScript.TryGetProperty("wires", out _));
            Assert.False(propsNoScript.TryGetProperty("script", out _));

            JsonElement withScript = SchemaBuilder.BuildResponseJsonSchema(shortlist, includeScript: true);
            Assert.True(withScript.GetProperty("properties").TryGetProperty("script", out _));

            Assert.False(ChatPromptBuilder.ExplicitlyRequestsPythonScript("create a diagrid facade with sliders"));
            Assert.True(ChatPromptBuilder.ExplicitlyRequestsPythonScript("write a Python 3 script for a recursive fractal"));
        }

        [Fact]
        public void GraphPatch_SanitizeLlmPatchJson_CleansNullsEmptySettingsAndSliderBounds_AndSchemaIncludesShortlistEnum()
        {
            var shortlist = new List<ComponentRecord>
            {
                new ComponentRecord
                {
                    ShortId = "c_slider",
                    Name = "Number Slider",
                    IsStandaloneParam = true,
                    Outputs = new List<ParamRecord> { new ParamRecord { Name = "Number", NickName = "N", TypeName = "Number", Access = "item" } }
                },
                new ComponentRecord
                {
                    ShortId = "c_panel",
                    Name = "Panel",
                    IsStandaloneParam = true,
                    Inputs = new List<ParamRecord> { new ParamRecord { Name = "Panel", NickName = "Panel", TypeName = "Text", Access = "item" } },
                    Outputs = new List<ParamRecord> { new ParamRecord { Name = "Panel", NickName = "Panel", TypeName = "Text", Access = "item" } }
                },
                new ComponentRecord
                {
                    ShortId = "c_crv",
                    Name = "Curve",
                    Category = "Params",
                    SubCategory = "Geometry",
                    IsStandaloneParam = true,
                    Inputs = new List<ParamRecord> { new ParamRecord { Name = "Curve", NickName = "Crv", TypeName = "Curve", Access = "item" } },
                    Outputs = new List<ParamRecord> { new ParamRecord { Name = "Curve", NickName = "Crv", TypeName = "Curve", Access = "item" } }
                },
                new ComponentRecord
                {
                    ShortId = "c_circle",
                    Name = "Circle",
                    Inputs = new List<ParamRecord>
                    {
                        new ParamRecord { Name = "Plane", NickName = "P", TypeName = "Plane", Access = "item", Optional = true },
                        new ParamRecord { Name = "Radius", NickName = "R", TypeName = "Number", Access = "item" }
                    },
                    Outputs = new List<ParamRecord> { new ParamRecord { Name = "Circle", NickName = "C", TypeName = "Circle", Access = "item" } }
                }
            };

            JsonElement patchSchema = GraphPatchSchema.Build(shortlist);
            JsonElement refEnum = patchSchema.GetProperty("properties").GetProperty("ops").GetProperty("items")
                .GetProperty("properties").GetProperty("node").GetProperty("properties").GetProperty("ref").GetProperty("enum");
            Assert.Equal(4, refEnum.GetArrayLength());

            string noisyLlmJson = """
                {
                  "ops": [
                    {
                      "op": "add_node",
                      "nodeId": null,
                      "node": {
                        "id": "n1",
                        "ref": "c_slider",
                        "x": 120,
                        "y": 150,
                        "settings": { "value": 250, "text": null, "nickname": "Height" }
                      },
                      "settings": null,
                      "wire": null
                    },
                    {
                      "op": "add_node",
                      "node": {
                        "id": "n2",
                        "ref": "c_panel",
                        "x": 120,
                        "y": 240,
                        "settings": { "text": "18.5", "min": null, "nickname": "" }
                      }
                    },
                    {
                      "op": "add_node",
                      "node": {
                        "id": "n3",
                        "ref": "c_crv",
                        "x": 120,
                        "y": 330,
                        "settings": {}
                      }
                    },
                    {
                      "op": "add_node",
                      "node": {
                        "id": "n4",
                        "ref": "c_circle",
                        "x": 360,
                        "y": 240,
                        "settings": {}
                      }
                    },
                    {
                      "op": "wire",
                      "wire": { "fromNode": "n2", "fromParam": "Text", "toNode": "n4", "toParam": "Radius", "targetMapping": null }
                    }
                  ],
                  "explanation": "Added slider, panel input, curve selection input, and circle."
                }
                """;

            string sanitized = GraphPatch.SanitizeLlmPatchJson(noisyLlmJson);
            GraphPatch? parsed = JsonSerializer.Deserialize<GraphPatch>(sanitized);
            Assert.NotNull(parsed);
            PatchValidationResult validation = GraphPatchValidator.Validate(parsed!, new CanvasSnapshot(), shortlist);
            Assert.True(validation.IsValid, string.Join("; ", validation.Errors));
        }

        [Fact]
        public void PanelInput_SelectionInputs_And200NodeLimit_ValidateAndRetrieveCleanly()
        {
            Assert.Equal(200, GraphValidator.MaxNodeCount);
            Assert.True(TypeCompat.AreCompatible("Text", "Number"));
            Assert.True(TypeCompat.AreCompatible("Text", "Integer"));
            Assert.True(TypeCompat.AreCompatible("Text", "Point"));
            Assert.True(TypeCompat.AreCompatible("Text", "Boolean"));
            Assert.True(TypeCompat.AreCompatible("Curve", "Surface"));
            Assert.True(ChatPromptBuilder.RequestsRhinoSelectionInPrompt("use my selected Rhino curve as input"));
            Assert.True(ChatPromptBuilder.RequestsRhinoSelectionInPrompt("place a brep input and a slider"));
            Assert.False(ChatPromptBuilder.ShouldPlanBeforeBuilding("place 2 sliders and a panel input", new ChatSession(), planFirstEnabled: true));

            // Build a large 110-component corpus where 95 facade/plugin items all match the query,
            // ensuring Number Slider, Panel, and Curve/Brep/Geometry selection params are STILL preserved!
            var corpus = new List<ComponentRecord>
            {
                new ComponentRecord { ShortId = "c0001", Name = "Number Slider", Category = "Params", SubCategory = "Input", IsStandaloneParam = true },
                new ComponentRecord { ShortId = "c0002", Name = "Panel", Category = "Params", SubCategory = "Input", IsStandaloneParam = true },
                new ComponentRecord { ShortId = "c0003", Name = "Geometry", Category = "Params", SubCategory = "Geometry", IsStandaloneParam = true },
                new ComponentRecord { ShortId = "c0004", Name = "Curve", Category = "Params", SubCategory = "Geometry", IsStandaloneParam = true },
                new ComponentRecord { ShortId = "c0005", Name = "Brep", Category = "Params", SubCategory = "Geometry", IsStandaloneParam = true }
            };
            for (int i = 0; i < 95; i++)
            {
                corpus.Add(new ComponentRecord
                {
                    ShortId = $"p{i:D4}",
                    Name = $"Diagrid Tower Truss Tool {i}",
                    Category = "PluginTools",
                    SubCategory = "Facade",
                    Source = "plugin",
                    LibraryName = "PluginTools",
                    Description = "Parametric tower diagrid facade structure"
                });
            }

            IReadOnlyList<ComponentRecord> retrieved = Retriever.Retrieve(corpus, "parametric tower diagrid facade structure", maxResults: 80);
            Assert.Equal(80, retrieved.Count);
            Assert.Contains(retrieved, c => c.Name == "Number Slider");
            Assert.Contains(retrieved, c => c.Name == "Panel");
            Assert.Contains(retrieved, c => c.Name == "Geometry" && c.IsStandaloneParam);
            Assert.Contains(retrieved, c => c.Name == "Curve" && c.IsStandaloneParam);
            Assert.Contains(retrieved, c => c.Name == "Brep" && c.IsStandaloneParam);
        }

        [Fact]
        public void RhinoActionPlanValidator_AcceptsAllAdvancedArchitectural3DOperations_AndSupports250Ops()
        {
            Assert.Equal(250, RhinoActionPlanValidator.MaxOpsPerTurn);

            var plan = new RhinoActionPlan
            {
                Explanation = "Twisted tapered tower with piped helix diagrid, revolved dome, boolean atrium cutout, and floor slabs.",
                Ops = new List<RhinoActionOp>
                {
                    new RhinoActionOp { Op = "add_polygon", Center = new[] { 0.0, 0.0, 0.0 }, Radius = 14.0, Sides = 8, Inscribed = true, Name = "BaseOctagon" },
                    new RhinoActionOp { Op = "extrude", Target = "name:BaseOctagon", Height = 60.0, Capped = true, Name = "TowerMass" },
                    new RhinoActionOp { Op = "twist", Target = "name:TowerMass", AngleDegrees = 75.0 },
                    new RhinoActionOp { Op = "taper", Target = "name:TowerMass", StartRadius = 14.0, EndRadius = 9.0 },
                    new RhinoActionOp { Op = "add_cylinder", Origin = new[] { 0.0, -14.0, 0.0 }, Radius = 5.0, Height = 12.0, Name = "AtriumCutter" },
                    new RhinoActionOp { Op = "boolean_difference", Target = "name:TowerMass", SubtractTarget = "name:AtriumCutter", Name = "CarvedTower" },
                    new RhinoActionOp { Op = "fillet_edges", Target = "name:CarvedTower", Radius = 0.25 },
                    new RhinoActionOp { Op = "contour_slice", Target = "name:CarvedTower", Distance = 4.0, ExtrudeThickness = 0.3, Layer = "Floors" },
                    new RhinoActionOp { Op = "add_helix", Origin = new[] { 0.0, 0.0, 0.0 }, Radius = 14.2, Radius2 = 9.2, Height = 60.0, Turns = 2.5, Name = "HelixRail" },
                    new RhinoActionOp { Op = "pipe", Target = "name:HelixRail", Radius = 0.35, Radius2 = 0.2, CapMode = "round", Layer = "Diagrid" },
                    new RhinoActionOp { Op = "mirror", Target = "last_created", Normal = new[] { 1.0, 0.0, 0.0 }, Copy = true },
                    new RhinoActionOp { Op = "add_arc", Center = new[] { 0.0, 0.0, 60.0 }, Radius = 9.0, AngleDegrees = 90.0, Normal = new[] { 0.0, 1.0, 0.0 }, Name = "DomeProfile" },
                    new RhinoActionOp { Op = "revolve", Target = "name:DomeProfile", Origin = new[] { 0.0, 0.0, 60.0 }, Axis = new[] { 0.0, 0.0, 1.0 }, AngleDegrees = 360.0, Capped = false, Name = "DomeSrf" },
                    new RhinoActionOp { Op = "offset_surface", Target = "name:DomeSrf", Distance = 0.25, Solid = true },
                    new RhinoActionOp { Op = "add_torus", Center = new[] { 0.0, 0.0, 60.0 }, Radius = 9.2, TubeRadius = 0.4 },
                    new RhinoActionOp { Op = "add_ellipse", Center = new[] { 30.0, 0.0, 0.0 }, RadiusX = 12.0, RadiusY = 7.0, Name = "PlazaOuter" },
                    new RhinoActionOp { Op = "add_circle", Center = new[] { 30.0, 0.0, 0.0 }, Radius = 3.0, Name = "PlazaPond" },
                    new RhinoActionOp { Op = "planar_srf", Target = "name:PlazaOuter|PlazaPond", Layer = "Landscape" },
                    new RhinoActionOp { Op = "zoom", Scope = "extents" }
                }
            };

            RhinoActionValidationResult validation = RhinoActionPlanValidator.Validate(plan);
            Assert.True(validation.IsValid, string.Join("; ", validation.Errors));
        }

        [Fact]
        public void LocalWorkspaceSafetyStore_ResolvesSafePathsVersionsCollisionsAndPrunesBackups()
        {
            string tmpRoot = Path.Combine(Path.GetTempPath(), "SafetyStoreTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpRoot);
            try
            {
                // 1. Auto-versioning when overwrite=false
                string first = Path.Combine(tmpRoot, "canopy_panel.3dm");
                File.WriteAllText(first, "dummy3dm");
                string next = LocalWorkspaceSafetyStore.ResolveSafeOutputPath(
                    first,
                    "rhino",
                    ".3dm",
                    "Canopy",
                    overwrite: false,
                    extraAllowedRoot: tmpRoot);
                Assert.EndsWith("canopy_panel_v2.3dm", next, StringComparison.OrdinalIgnoreCase);

                string over = LocalWorkspaceSafetyStore.ResolveSafeOutputPath(
                    first,
                    "rhino",
                    ".3dm",
                    "Canopy",
                    overwrite: true,
                    extraAllowedRoot: tmpRoot);
                Assert.Equal(Path.GetFullPath(first), Path.GetFullPath(over));

                // 2. Blocks writing inside protected Windows directory
                string blocked = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "blocked_test.3dm");
                Assert.Throws<InvalidOperationException>(() =>
                    LocalWorkspaceSafetyStore.ResolveSafeOutputPath(blocked, "rhino", ".3dm", "Blocked", overwrite: true));

                // 3. Python script saving adds UTF-8 header and keeps code intact
                string pyReq = Path.Combine(tmpRoot, "facade_grid.py");
                string savedPy = LocalWorkspaceSafetyStore.SavePythonScript(
                    "print('hello rhino')",
                    pyReq,
                    "rhino",
                    "Test grid script",
                    overwrite: true,
                    extraAllowedRoot: tmpRoot);
                Assert.True(File.Exists(savedPy));
                string pyContent = File.ReadAllText(savedPy, Encoding.UTF8);
                Assert.Contains("# Purpose: Test grid script", pyContent);
                Assert.Contains("print('hello rhino')", pyContent);

                // 4. Rolling backup creation + pruning
                string bkpDir = Path.Combine(tmpRoot, "backups");
                Directory.CreateDirectory(bkpDir);
                for (int i = 0; i < 4; i++)
                {
                    string f = Path.Combine(bkpDir, $"bkp_{i}.gh");
                    File.WriteAllText(f, "gh-" + i);
                    File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddMinutes(-10 + i));
                }
                LocalWorkspaceSafetyStore.PruneOldBackups(bkpDir, maxRetained: 2);
                Assert.Equal(2, Directory.GetFiles(bkpDir).Length);
            }
            finally
            {
                if (Directory.Exists(tmpRoot))
                    Directory.Delete(tmpRoot, true);
            }
        }

        [Fact]
        public void RhinoActionPlanValidator_ValidatesLocalFileAndPythonScriptOps()
        {
            var validPlan = new RhinoActionPlan
            {
                Explanation = "Author local .3dm, .gh, and .py files.",
                Ops = new List<RhinoActionOp>
                {
                    new RhinoActionOp { Op = "export_to_3dm", Target = "all", FilePath = "module_export.3dm", Overwrite = false },
                    new RhinoActionOp { Op = "import_3dm", FilePath = "module_export.3dm" },
                    new RhinoActionOp { Op = "save_python_script", FilePath = "diagrid_gen.py", Code = "import rhinoscriptsyntax as rs\n", Description = "Diagrid helper" },
                    new RhinoActionOp { Op = "save_gh_file", FilePath = "truss_definition.gh" },
                    new RhinoActionOp { Op = "open_gh_file", FilePath = "truss_definition.gh" }
                }
            };

            RhinoActionValidationResult okRes = RhinoActionPlanValidator.Validate(validPlan);
            Assert.True(okRes.IsValid, string.Join("; ", okRes.Errors));

            var invalidPlan = new RhinoActionPlan
            {
                Explanation = "Missing required args",
                Ops = new List<RhinoActionOp>
                {
                    new RhinoActionOp { Op = "save_python_script", FilePath = "empty.py", Code = "" },
                    new RhinoActionOp { Op = "import_3dm", FilePath = "" }
                }
            };

            RhinoActionValidationResult badRes = RhinoActionPlanValidator.Validate(invalidPlan);
            Assert.False(badRes.IsValid);
            Assert.True(badRes.Errors.Count >= 2);
        }

        [Fact]
        public void DotNetApiReflector_ReflectsTypesMembersAndIronPythonErrorHints_AndSchemaIncludesLookupTool()
        {
            List<LlmToolDeclaration> decls = RhinoToolSchemaFactory.BuildToolDeclarations();
            Assert.Contains(decls, d => d.Name == RhinoToolSchemaFactory.ToolLookupRhinoApi);

            string typeSummary = DotNetApiReflector.LookupSymbols("LocalWorkspaceSafetyStore", new[] { "Copilot.Core" });
            Assert.Contains("LocalWorkspaceSafetyStore", typeSummary);
            Assert.Contains("ResolveSafeOutputPath", typeSummary);

            string memberSummary = DotNetApiReflector.LookupSymbols("LocalWorkspaceSafetyStore.SavePythonScript", new[] { "Copilot.Core" });
            Assert.Contains("SavePythonScript(", memberSummary);
            Assert.DoesNotContain("PruneOldBackups(", memberSummary);

            string enumSummary = DotNetApiReflector.LookupSymbols("CopilotWorkMode", new[] { "Copilot.Core" });
            Assert.Contains("[enum]", enumSummary);

            string hint = DotNetApiReflector.TryBuildErrorReflectionHint(
                "AttributeError: 'RhinoActionPlan' object has no attribute 'NonExistentProp'",
                new[] { "Copilot.Core" });
            Assert.Contains("LIVE .NET API REFLECTION HINT:", hint);
            Assert.Contains("RhinoActionPlan", hint);
        }

        [Fact]
        public void ResolveEffectiveMode_RoutesGhCanvasCaptureAndImageToRhinoPromptsToRhinoDirectEvenWhenGhOpen()
        {
            Assert.Equal(
                CopilotWorkMode.RhinoDirect,
                RhinoPromptBuilder.ResolveEffectiveMode(
                    CopilotWorkMode.Auto,
                    "capture a screenshot of the grasshopper canvas",
                    isGrasshopperOpen: true,
                    useRhinoSelection: false));

            Assert.Equal(
                CopilotWorkMode.RhinoDirect,
                RhinoPromptBuilder.ResolveEffectiveMode(
                    CopilotWorkMode.Auto,
                    "build a 3d blockout model from this attached image",
                    isGrasshopperOpen: true,
                    useRhinoSelection: false));
        }

        [Fact]
        public void ExtractUserIntentAndResolveMode_IgnoresInjectedPlaybookMetadata_AndDetectsDirectVsAmbiguous()
        {
            string enrichedDirectPrompt =
                "create a sample spiral staircase in this rhino viewport - assume dimensions\n\n" +
                "[PROVEN RHINO/GH KNOWLEDGE SKILLS FROM PRIOR SUCCESSFUL RUNS — REUSE IF APPLICABLE]:\n" +
                "- [STARTER · 1x · slug:grasshopper-authoring] Grasshopper Authoring: component panel recipe definition";

            Assert.Equal(
                "create a sample spiral staircase in this rhino viewport - assume dimensions",
                RhinoPromptBuilder.ExtractUserIntentText(enrichedDirectPrompt));

            Assert.Equal(
                CopilotWorkMode.RhinoDirect,
                RhinoPromptBuilder.ResolveEffectiveMode(
                    CopilotWorkMode.Auto,
                    enrichedDirectPrompt,
                    isGrasshopperOpen: false,
                    useRhinoSelection: false));

            string enrichedGenerateDirectly =
                "generate it directly\n\n[PROVEN RHINO/GH KNOWLEDGE SKILLS]: Grasshopper slider panel component";
            Assert.Equal(
                CopilotWorkMode.RhinoDirect,
                RhinoPromptBuilder.ResolveEffectiveMode(
                    CopilotWorkMode.Auto,
                    enrichedGenerateDirectly,
                    isGrasshopperOpen: false,
                    useRhinoSelection: false));

            Assert.True(RhinoPromptBuilder.ShouldAskExecutionTarget("create a spiral staircase", isGrasshopperOpen: false));
            Assert.True(RhinoPromptBuilder.ShouldAskExecutionTarget("create a spiral staircase", isGrasshopperOpen: true));
            Assert.False(RhinoPromptBuilder.ShouldAskExecutionTarget("create a sample spiral staircase in this rhino viewport - assume dimensions", isGrasshopperOpen: false));
            Assert.False(RhinoPromptBuilder.ShouldAskExecutionTarget("create a parametric spiral staircase in grasshopper", isGrasshopperOpen: false));
            Assert.False(RhinoPromptBuilder.ShouldAskExecutionTarget("what objects are currently selected?", isGrasshopperOpen: false));
            Assert.False(RhinoPromptBuilder.ShouldAskExecutionTarget("Selected option 1: 3D Studio Preset", isGrasshopperOpen: false));
            Assert.False(RhinoPromptBuilder.ShouldAskExecutionTarget("create a spiral staircase", isGrasshopperOpen: false, hasActiveSessionTarget: true));
            Assert.False(RhinoPromptBuilder.ShouldAskExecutionTarget("you didnot make the staircase yet", isGrasshopperOpen: false));
            Assert.False(RhinoPromptBuilder.ShouldAskExecutionTarget("try again and build the staircase", isGrasshopperOpen: false));
        }

        [Fact]
        public void PlanRefinement_DoesNotTriggerFalseApprovalFromHistory_AndRoutesSelectionApplyToRhinoDirect()
        {
            string promptWithHistory =
                "BRO THE COLUM DIAMETER IS 650\n\n" +
                "[RECENT CONVERSATION HISTORY — HONOR USER'S PRIOR CHOICES]:\n" +
                "Assistant: Reply with your answers (or any tweaks), or click ✓ Approve & Build / reply \"build it\" once we're aligned!";

            Assert.False(ChatPromptBuilder.IsApprovalOrBuildConfirmation(promptWithHistory));

            var session = new ChatSession
            {
                PendingPlanSummary = "1. Reference Scene Geometry... Column 780x780mm -> bring down to foundation surface."
            };
            Assert.True(ChatPromptBuilder.ShouldPlanBeforeBuilding(
                promptWithHistory,
                session,
                planFirstEnabled: true));

            Assert.Equal(
                CopilotWorkMode.RhinoDirect,
                RhinoPromptBuilder.ResolveEffectiveMode(
                    CopilotWorkMode.Auto,
                    "OK ALLSELECTED PLEASE APPLY",
                    isGrasshopperOpen: true,
                    useRhinoSelection: false));
        }

        [Fact]
        public void MantisPythonHelpers_ExposesFastDecodeHollowAndZeroBooleanAnnularHelpers()
        {
            string preamble = MantisPythonHelpers.BuildPreamble();
            Assert.Contains("def _join_annular_hollow(", preamble);
            Assert.Contains("def decode_brep(", preamble);
            Assert.Contains("def hollow_brep(", preamble);
            Assert.Contains("def extract_centerline(", preamble);
            Assert.Contains("def frames_along(", preamble);
            Assert.Contains("def object_anchor(", preamble);
            Assert.Contains("def export_array_manifest(", preamble);
            Assert.Contains("CreateShell", preamble);
            Assert.Contains("to_origin", preamble);
            Assert.Contains("from_origin", preamble);

            var item = new BridgeManifestItem
            {
                RhinoGuid = "frame_0",
                XAxis = new[] { 0.866, 0.5, 0.0 },
                YAxis = new[] { -0.5, 0.866, 0.0 },
                ZAxis = new[] { 0.0, 0.0, 1.0 },
                AnchorOffsetMm = new[] { 0.0, 0.0, 150.0 },
                SeatDepthMm = 25.0,
                StationArcLengthMm = 1500.0
            };
            string json = JsonSerializer.Serialize(item);
            BridgeManifestItem? roundTrip = JsonSerializer.Deserialize<BridgeManifestItem>(json);
            Assert.NotNull(roundTrip);
            Assert.Equal(25.0, roundTrip.SeatDepthMm);
            Assert.Equal(1500.0, roundTrip.StationArcLengthMm);
            Assert.NotNull(roundTrip.XAxis);
            Assert.Equal(0.866, roundTrip.XAxis[0], 3);
        }

        [Fact]
        public void MantisLiveProgressWriter_WritesThoughtPlanAndStageJsonAtomically()
        {
            string tempFile = Path.Combine(Path.GetTempPath(), "mantis_prog_" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                var writer = new MantisLiveProgressWriter("req_test_123", tempFile);
                writer.ReportStage("🔗 Connected to Rhino engine...");
                writer.ReportStage("🧠 Thought: Building a 3200mm U-shaped staircase with mid-landing and tubular handrails.");
                writer.ReportStage("🐍 Running RhinoCommon script: U-Shaped Staircase...");
                writer.Finish(true, "Applied directly to Rhino: 46 created.");

                Assert.True(File.Exists(tempFile));
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(tempFile));
                JsonElement root = doc.RootElement;
                Assert.Equal("req_test_123", root.GetProperty("requestId").GetString());
                Assert.True(root.GetProperty("done").GetBoolean());
                Assert.Equal("Mantis Reasoning", root.GetProperty("planSummary").GetString());
                Assert.Contains("3200mm U-shaped staircase", root.GetProperty("planExplanation").GetString());

                JsonElement stages = root.GetProperty("stages");
                Assert.True(stages.GetArrayLength() >= 3);
                Assert.Equal("thought", stages[1].GetProperty("phase").GetString());
                Assert.Equal("done", stages[2].GetProperty("status").GetString());
            }
            finally
            {
                try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
            }
        }

        [Fact]
        public void LocalWorkspaceSafetyStore_SkipsLargeFileBackupAboveLimit()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "ghcopilot_backup_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string srcPath = Path.Combine(tempDir, "model.3dm");
            File.WriteAllText(srcPath, "01234567890123456789"); // 20 bytes
            try
            {
                string? skipped = GhCopilot.Core.Host.LocalWorkspaceSafetyStore.CreateFileCopyBackup(
                    srcPath, "rhino_test", "model", maxRetained: 2, maxFileBytes: 10);
                Assert.Null(skipped);

                string? copied = GhCopilot.Core.Host.LocalWorkspaceSafetyStore.CreateFileCopyBackup(
                    srcPath, "rhino_test", "model", maxRetained: 2, maxFileBytes: 1024);
                Assert.False(string.IsNullOrWhiteSpace(copied));
                Assert.True(File.Exists(copied));
                try { if (!string.IsNullOrWhiteSpace(copied)) File.Delete(copied); } catch { }
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void AgentRunCheckpointStore_SavesMarksInterruptedFormatsResumeAndClears()
        {
            string tempPath = Path.Combine(Path.GetTempPath(), "ghcopilot_cp_" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                Assert.True(GhCopilot.Core.Host.AgentRunCheckpointStore.IsResumePrompt("continue"));
                Assert.True(GhCopilot.Core.Host.AgentRunCheckpointStore.IsResumePrompt("?"));
                Assert.False(GhCopilot.Core.Host.AgentRunCheckpointStore.IsResumePrompt("Create a 10m canopy"));

                GhCopilot.Core.Host.AgentRunCheckpointStore.SaveProgress(new GhCopilot.Core.Host.AgentRunCheckpoint
                {
                    Host = "rhino",
                    SessionKey = "Canopy.3dm",
                    DocumentTitle = "Canopy.3dm",
                    OriginalPrompt = "Convert 3 frame Breps to hollow RHS",
                    TurnCount = 2,
                    LastThoughtOrPlan = "Part 1 done on bay 1; next translate bay 2 & 3 to (0,0,0) and Sweep1.",
                    CompletedSteps = new List<string> { "Inspected 3 frames", "Built hollow bay 1" },
                    KeyFindings = new List<string> { "farFromOrigin=true; offset=(-516000000,-2395150000,0)" },
                    MutatedElementIds = new List<string> { "guid-1" }
                }, tempPath);

                var cp = GhCopilot.Core.Host.AgentRunCheckpointStore.MarkInterrupted("rhino", "Canopy.3dm", "Timed out after 180s", tempPath);
                Assert.NotNull(cp);
                Assert.Equal("interrupted", cp!.Status);

                var loaded = GhCopilot.Core.Host.AgentRunCheckpointStore.GetActiveCheckpoint("rhino", "Canopy.3dm", overridePath: tempPath);
                Assert.NotNull(loaded);
                Assert.Equal(2, loaded!.TurnCount);

                string resumeBlock = GhCopilot.Core.Host.AgentRunCheckpointStore.FormatResumeContext(loaded);
                Assert.Contains("CONTINUE FROM PART 3", resumeBlock);
                Assert.Contains("Convert 3 frame Breps to hollow RHS", resumeBlock);
                Assert.Contains("farFromOrigin=true", resumeBlock);
                Assert.Contains("guid-1", resumeBlock);
                Assert.Contains("Timed out after 180s", resumeBlock);

                GhCopilot.Core.Host.AgentRunCheckpointStore.ClearCheckpoint("rhino", "Canopy.3dm", tempPath);
                Assert.Null(GhCopilot.Core.Host.AgentRunCheckpointStore.GetActiveCheckpoint("rhino", "Canopy.3dm", overridePath: tempPath));
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }

        [Fact]
        public void ScriptScratchpadHelper_SavesAndPatchesCleanly()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "ghcopilot_sp_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string path = GhCopilot.Core.Host.ScriptScratchpadHelper.SaveScript(
                    "a = 1\nb = 2\nprint(a + b)\n",
                    "test_py",
                    ".py",
                    tempDir);
                Assert.True(File.Exists(path));

                bool ok = GhCopilot.Core.Host.ScriptScratchpadHelper.TryApplyPatches(
                    path,
                    new[] { new GhCopilot.Core.Host.ScriptPatchOp { OldText = "b = 2", NewText = "b = 5" } },
                    out string updated,
                    out string err,
                    tempDir);
                Assert.True(ok, err);
                Assert.Contains("b = 5", updated);
                Assert.Equal(updated, File.ReadAllText(path));

                bool bad = GhCopilot.Core.Host.ScriptScratchpadHelper.TryApplyPatches(
                    path,
                    new[] { new GhCopilot.Core.Host.ScriptPatchOp { OldText = "not_in_file", NewText = "x" } },
                    out _,
                    out string badErr,
                    tempDir);
                Assert.False(bad);
                Assert.Contains("not found", badErr);
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void LlmMessageCompactor_StripsOlderToolImagesAndCompactsOldJsonWhilePreservingLatest()
        {
            string longJson = new string('x', 2000);
            var msgs = new List<GhCopilot.Core.Llm.LlmToolTurnMessage>
            {
                new GhCopilot.Core.Llm.LlmToolTurnMessage { Role = "user", Text = "initial", ImageBase64 = "USER_IMG", ImageMimeType = "image/png" },
                new GhCopilot.Core.Llm.LlmToolTurnMessage { Role = "assistant", Text = "step 1" },
                new GhCopilot.Core.Llm.LlmToolTurnMessage
                {
                    Role = "tool",
                    Text = "shot 1",
                    ImageBase64 = "OLD_TOOL_IMG",
                    ImageMimeType = "image/png",
                    ToolResults = new List<GhCopilot.Core.Llm.LlmToolResult> { new GhCopilot.Core.Llm.LlmToolResult { ToolName = "t1", ResultJson = longJson } }
                },
                new GhCopilot.Core.Llm.LlmToolTurnMessage { Role = "assistant", Text = "step 2" },
                new GhCopilot.Core.Llm.LlmToolTurnMessage { Role = "tool", Text = "ok" },
                new GhCopilot.Core.Llm.LlmToolTurnMessage { Role = "assistant", Text = "step 3" },
                new GhCopilot.Core.Llm.LlmToolTurnMessage
                {
                    Role = "tool",
                    Text = "shot 2",
                    ImageBase64 = "LATEST_TOOL_IMG",
                    ImageMimeType = "image/png",
                    ToolResults = new List<GhCopilot.Core.Llm.LlmToolResult> { new GhCopilot.Core.Llm.LlmToolResult { ToolName = "t2", ResultJson = longJson } }
                }
            };

            GhCopilot.Core.Llm.LlmMessageCompactor.CompactInPlace(msgs, keepRecentMessages: 4, maxOldToolJsonChars: 300);

            Assert.Equal("USER_IMG", msgs[0].ImageBase64);
            Assert.Null(msgs[2].ImageBase64);
            Assert.True(msgs[2].ToolResults[0].ResultJson.Length < 400);
            Assert.Contains("compacted", msgs[2].ToolResults[0].ResultJson);
            Assert.Equal("LATEST_TOOL_IMG", msgs[6].ImageBase64);
            Assert.Equal(2000, msgs[6].ToolResults[0].ResultJson.Length);
        }

        [Fact]
        public void LlmMessageCompactor_CacheSafeTriggerPreservesShortConversationPrefix()
        {
            string medJson = new string('y', 1800);
            var msgs = new List<GhCopilot.Core.Llm.LlmToolTurnMessage>
            {
                new GhCopilot.Core.Llm.LlmToolTurnMessage { Role = "user", Text = "initial" },
                new GhCopilot.Core.Llm.LlmToolTurnMessage { Role = "assistant", Text = "s1" },
                new GhCopilot.Core.Llm.LlmToolTurnMessage
                {
                    Role = "tool",
                    ToolResults = new List<GhCopilot.Core.Llm.LlmToolResult> { new GhCopilot.Core.Llm.LlmToolResult { ToolName = "t1", ResultJson = medJson } }
                },
                new GhCopilot.Core.Llm.LlmToolTurnMessage { Role = "assistant", Text = "s2" },
                new GhCopilot.Core.Llm.LlmToolTurnMessage { Role = "tool", Text = "ok" },
                new GhCopilot.Core.Llm.LlmToolTurnMessage { Role = "assistant", Text = "s3" },
                new GhCopilot.Core.Llm.LlmToolTurnMessage { Role = "tool", Text = "done" }
            };

            GhCopilot.Core.Llm.LlmMessageCompactor.CompactInPlace(msgs, keepRecentMessages: 4, maxOldToolJsonChars: 300, compactTriggerChars: 24000);
            Assert.Equal(1800, msgs[2].ToolResults[0].ResultJson.Length);
        }

        [Fact]
        public void LlmClient_ParseGeminiSseLines_StreamsTextAndCapturesFunctionCallAndUsage()
        {
            var deltas = new List<string>();
            var lines = new[]
            {
                "data: {\"candidates\":[{\"content\":{\"parts\":[{\"thought\":true,\"text\":\"internal reasoning\"}]}}]}",
                "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"Inspecting \"}]}}]}",
                "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"canopy frames.\"}]}}]}",
                "data: {\"candidates\":[{\"content\":{\"parts\":[{\"functionCall\":{\"name\":\"inspect_rhino_selection\",\"args\":{\"includeNearby\":true}},\"thoughtSignature\":\"sig123\"}]}}],\"usageMetadata\":{\"promptTokenCount\":120,\"candidatesTokenCount\":45}}",
                "data: [DONE]"
            };

            GhCopilot.Core.Llm.LlmToolTurnResult res = GhCopilot.Core.Llm.LlmClient.ParseGeminiSseLines(lines, d => deltas.Add(d));

            Assert.Equal(2, deltas.Count);
            Assert.Equal("Inspecting canopy frames.", res.Text);
            Assert.Single(res.ToolCalls);
            Assert.Equal("inspect_rhino_selection", res.ToolCalls[0].Name);
            Assert.Equal("sig123", res.ToolCalls[0].ThoughtSignature);
            Assert.Contains("sig123", res.RawProviderPartsJson);
            Assert.Equal(120, res.Usage.PromptTokens);
            Assert.Equal(45, res.Usage.ResponseTokens);
        }

        [Fact]
        public void MantisPythonHelpers_BuildPreamble_ContainsCoreGeometryHelpers()
        {
            string preamble = GhCopilot.Core.Rhino.MantisPythonHelpers.BuildPreamble();
            Assert.Contains("mh = _MantisHelpers()", preamble);
            Assert.Contains("def get_breps(", preamble);
            Assert.Contains("def to_origin(", preamble);
            Assert.Contains("def from_origin(", preamble);
            Assert.Contains("def make_hollow_rhs(", preamble);
            Assert.Contains("def make_hollow_chs(", preamble);
            Assert.Contains("def safe_replace(", preamble);
            Assert.Contains("def import_file(", preamble);
            Assert.Contains("def import_bridge_manifest(", preamble);
            Assert.Contains("importedCurveCount", preamble);
            Assert.Contains("def _parse_obj_fallback(", preamble);
        }

        [Fact]
        public void RhinoPythonSafetyValidator_BlocksRunScriptImportMacro_WithHeadlessHint()
        {
            var blockedObj = GhCopilot.Core.Rhino.RhinoPythonSafetyValidator.Validate(
                "import Rhino\nRhino.RhinoApp.RunScript('_-Import \"C:\\\\temp\\\\elem.obj\" _Enter', False)");
            Assert.False(blockedObj.IsAllowed);
            Assert.Contains(blockedObj.BlockedReasons, r => r.Contains("mh.import_file"));

            var blockedRs = GhCopilot.Core.Rhino.RhinoPythonSafetyValidator.Validate(
                "import rhinoscriptsyntax as rs\nrs.Command('_-Import \"C:\\\\temp\\\\elem.sat\" _Enter')");
            Assert.False(blockedRs.IsAllowed);

            var allowedHeadless = GhCopilot.Core.Rhino.RhinoPythonSafetyValidator.Validate(
                "res = mh.import_bridge_manifest(r'C:\\temp\\manifest.json')\nprint(res['importedCount'])");
            Assert.True(allowedHeadless.IsAllowed);
        }

        [Fact]
        public void LlmRetryPolicy_ClassifiesTransientAndNonTransientStatusesAccurately()
        {
            Assert.True(GhCopilot.Core.Llm.LlmRetryPolicy.IsRetryableStatus(429, "{\"error\":\"rate_limit_exceeded\"}"));
            Assert.True(GhCopilot.Core.Llm.LlmRetryPolicy.IsRetryableStatus(408, "Request Timeout"));
            Assert.True(GhCopilot.Core.Llm.LlmRetryPolicy.IsRetryableStatus(500, "Internal Server Error"));
            Assert.True(GhCopilot.Core.Llm.LlmRetryPolicy.IsRetryableStatus(503, "Service Unavailable"));

            Assert.False(GhCopilot.Core.Llm.LlmRetryPolicy.IsRetryableStatus(400, "Bad Request"));
            Assert.False(GhCopilot.Core.Llm.LlmRetryPolicy.IsRetryableStatus(401, "Unauthorized"));
            Assert.False(GhCopilot.Core.Llm.LlmRetryPolicy.IsRetryableStatus(402, "Payment Required"));
            Assert.False(GhCopilot.Core.Llm.LlmRetryPolicy.IsRetryableStatus(403, "Forbidden"));
            Assert.False(GhCopilot.Core.Llm.LlmRetryPolicy.IsRetryableStatus(404, "Not Found"));
            Assert.False(GhCopilot.Core.Llm.LlmRetryPolicy.IsRetryableStatus(422, "Unprocessable Entity"));
            Assert.False(GhCopilot.Core.Llm.LlmRetryPolicy.IsRetryableStatus(429, "{\"error\":{\"code\":\"insufficient_quota\",\"message\":\"You exceeded your current quota, check your plan and billing.\"}}"));
        }

        [Fact]
        public void LlmRetryPolicy_ParsesRetryAfterAndComputesBoundedBackoffWithJitter()
        {
            Assert.True(GhCopilot.Core.Llm.LlmRetryPolicy.TryParseRetryAfterSeconds(null, "Rate limit hit. Please retry in 4.5 seconds.", out double parsedText));
            Assert.InRange(parsedText, 4.4, 4.6);

            Assert.True(GhCopilot.Core.Llm.LlmRetryPolicy.TryParseRetryAfterSeconds(null, "{\"retryDelay\": \"6s\"}", out double parsedJson));
            Assert.InRange(parsedJson, 5.9, 6.1);

            var rng = new Random(42);
            int d0 = GhCopilot.Core.Llm.LlmRetryPolicy.ComputeBackoffDelayMs(0, null, rng);
            int d1 = GhCopilot.Core.Llm.LlmRetryPolicy.ComputeBackoffDelayMs(1, null, rng);
            int d2 = GhCopilot.Core.Llm.LlmRetryPolicy.ComputeBackoffDelayMs(2, null, rng);
            int d3 = GhCopilot.Core.Llm.LlmRetryPolicy.ComputeBackoffDelayMs(3, null, rng);
            Assert.InRange(d0, 800, 1200);
            Assert.InRange(d1, 1600, 2400);
            Assert.InRange(d2, 3200, 4800);
            Assert.InRange(d3, 6400, 9600);

            int hinted = GhCopilot.Core.Llm.LlmRetryPolicy.ComputeBackoffDelayMs(0, 7.0, rng);
            Assert.InRange(hinted, 7100, 7450);
        }

        [Fact]
        public void LlmRetryPolicy_ResolvesSameProviderFlashFallbackModels()
        {
            Assert.Equal("gemini-4-hydrogen", GhCopilot.Core.Llm.LlmRetryPolicy.ResolveFallbackModel("Gemini", "gemini-4-neon"));
            Assert.Equal("gemini-3.8-flash", GhCopilot.Core.Llm.LlmRetryPolicy.ResolveFallbackModel("Gemini", "gemini-4-hydrogen"));
            Assert.Equal("gemini-3.8-flash", GhCopilot.Core.Llm.LlmRetryPolicy.ResolveFallbackModel("Gemini", "gemini-3.1-pro-preview"));
            Assert.Equal("gemini-2.5-flash", GhCopilot.Core.Llm.LlmRetryPolicy.ResolveFallbackModel("Gemini", "gemini-2.5-pro"));
            Assert.Equal("claude-haiku-4-5-20251001", GhCopilot.Core.Llm.LlmRetryPolicy.ResolveFallbackModel("Anthropic", "claude-sonnet-4-5"));
            Assert.Equal(string.Empty, GhCopilot.Core.Llm.LlmRetryPolicy.ResolveFallbackModel("Anthropic", "claude-haiku-4-5-20251001"));
            Assert.Equal("gpt-5-mini", GhCopilot.Core.Llm.LlmRetryPolicy.ResolveFallbackModel("OpenAI", "gpt-5"));
            Assert.Equal("gpt-4o-mini", GhCopilot.Core.Llm.LlmRetryPolicy.ResolveFallbackModel("OpenAI", "gpt-4o"));

            var carbonChain = GhCopilot.Core.Llm.LlmRetryPolicy.ResolveSameKeyStepDownChain("Gemini", "gemini-4-carbon");
            Assert.Equal(new[] { "gemini-4-argon", "gemini-4-neon", "gemini-4-hydrogen" }, carbonChain);
            var hydrogenChain = GhCopilot.Core.Llm.LlmRetryPolicy.ResolveSameKeyStepDownChain("Gemini", "gemini-4-hydrogen");
            Assert.Equal(new[] { "gemini-3.8-flash", "gemini-3.5-flash-lite" }, hydrogenChain);

            Assert.True(GhCopilot.Core.Llm.LlmRetryPolicy.ShouldTrySecondaryKey(new GhCopilot.Core.Llm.LlmApiException("quota", System.Net.HttpStatusCode.PaymentRequired, isTransient: false)));
            Assert.True(GhCopilot.Core.Llm.LlmRetryPolicy.ShouldTrySecondaryKey(new GhCopilot.Core.Llm.LlmApiException("unauth", System.Net.HttpStatusCode.Unauthorized, isTransient: false)));
            Assert.True(GhCopilot.Core.Llm.LlmRetryPolicy.ShouldTrySecondaryKey(new GhCopilot.Core.Llm.LlmApiException("busy", System.Net.HttpStatusCode.ServiceUnavailable, isTransient: true)));
            Assert.False(GhCopilot.Core.Llm.LlmRetryPolicy.ShouldTrySecondaryKey(new GhCopilot.Core.Llm.LlmApiException("bad req", System.Net.HttpStatusCode.BadRequest, isTransient: false)));
            Assert.False(GhCopilot.Core.Llm.LlmRetryPolicy.ShouldTrySecondaryKey(new GhCopilot.Core.Llm.LlmApiException("not found", System.Net.HttpStatusCode.NotFound, isTransient: false)));
        }

        [Fact]
        public void LlmDiagnosticsLog_RecordsAndReadsRecentEvents()
        {
            GhCopilot.Core.Llm.LlmDiagnosticsLog.Record(new GhCopilot.Core.Llm.LlmDiagnosticEvent
            {
                Provider = "Gemini",
                ModelId = "gemini-4-neon",
                FallbackModelId = "gemini-4-hydrogen",
                HttpStatus = 503,
                ReasonPhrase = "Service Unavailable",
                Attempt = 2,
                Outcome = "retrying",
                RawMessage = "Unit test capacity notice"
            });

            List<GhCopilot.Core.Llm.LlmDiagnosticEvent> recent = GhCopilot.Core.Llm.LlmDiagnosticsLog.ReadRecent(5);
            Assert.NotEmpty(recent);
            Assert.Contains(recent, e => e.HttpStatus == 503 && e.RawMessage == "Unit test capacity notice");
        }

        [Fact]
        public void ResolveTurnReasoningEffort_UpgradesTurn1AndDropsExecutionTurns()
        {
            Assert.True(GhCopilot.Core.Llm.LlmClient.UsesGeminiThinkingLevel("gemini-4-hydrogen"));
            Assert.False(GhCopilot.Core.Llm.LlmClient.UsesGeminiThinkingLevel("gemini-2.5-flash"));

            string t1 = GhCopilot.Core.Llm.LlmClient.ResolveTurnReasoningEffort("gemini-4-hydrogen", turnNumber: 1, hasRecentError: false);
            Assert.Equal("high", t1);

            string t2Ok = GhCopilot.Core.Llm.LlmClient.ResolveTurnReasoningEffort("gemini-4-hydrogen", turnNumber: 2, hasRecentError: false);
            Assert.Equal("low", t2Ok);

            string t2Err = GhCopilot.Core.Llm.LlmClient.ResolveTurnReasoningEffort("gemini-4-hydrogen", turnNumber: 2, hasRecentError: true);
            Assert.Equal("medium", t2Err);
        }

        [Fact]
        public async Task GenerateToolTurnAsync_GeminiHydrogen_UsesThinkingLevelAllowedFunctionsAndCachedTokens()
        {
            string? capturedBody = null;
            var handler = new StubHttpHandler(req =>
            {
                capturedBody = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"candidates\":[{\"content\":{\"parts\":[{\"functionCall\":{\"name\":\"inspect_rhino_scene\",\"args\":{}}}]}}],\"usageMetadata\":{\"promptTokenCount\":5000,\"cachedContentTokenCount\":4400,\"candidatesTokenCount\":25}}",
                        System.Text.Encoding.UTF8,
                        "application/json")
                };
            });
            using var http = new HttpClient(handler);
            using var client = new GhCopilot.Core.Llm.LlmClient(http);

            var tools = RhinoToolSchemaFactory.BuildStaticAlphabeticalToolDeclarations();
            var names = tools.ConvertAll(t => t.Name);
            var sorted = new List<string>(names);
            sorted.Sort(StringComparer.OrdinalIgnoreCase);
            Assert.Equal(sorted, names);

            var res = await client.GenerateToolTurnAsync(
                "test-key",
                "gemini-4-hydrogen",
                "Static system prompt",
                new List<GhCopilot.Core.Llm.LlmToolTurnMessage>
                {
                    new GhCopilot.Core.Llm.LlmToolTurnMessage { Role = "user", Text = "Inspect scene" }
                },
                tools,
                provider: "Gemini",
                reasoningEffortOverride: "high",
                allowedFunctionNames: new[] { "inspect_rhino_scene" });

            Assert.NotNull(capturedBody);
            Assert.Contains("\"thinkingLevel\":\"HIGH\"", capturedBody!);
            Assert.DoesNotContain("thinkingBudget", capturedBody!);
            Assert.Contains("\"mode\":\"ANY\"", capturedBody!);
            Assert.Contains("\"allowedFunctionNames\":[\"inspect_rhino_scene\"]", capturedBody!);
            Assert.Equal(4400, res.Usage.CacheReadTokens);
        }

        [Fact]
        public void RhinoIntentRouter_BucketedTools_IncludeCacheBreakpointAndDisambiguation()
        {
            Assert.Equal(RhinoToolSchemaFactory.RhinoIntentBucket.Inspect, RhinoToolSchemaFactory.ClassifyIntent("audit and measure bounding box"));
            Assert.Equal(RhinoToolSchemaFactory.RhinoIntentBucket.Model, RhinoToolSchemaFactory.ClassifyIntent("extrude a lofted facade roof"));
            Assert.Equal(RhinoToolSchemaFactory.RhinoIntentBucket.Grasshopper, RhinoToolSchemaFactory.ClassifyIntent("bake grasshopper canvas groups"));
            Assert.Equal(RhinoToolSchemaFactory.RhinoIntentBucket.Bridge, RhinoToolSchemaFactory.ClassifyIntent("send revit manifest over bridge", isBridgeMode: true));
            Assert.Equal(RhinoToolSchemaFactory.RhinoIntentBucket.Script, RhinoToolSchemaFactory.ClassifyIntent("run python script with parallel transport normal"));

            var bucketed = RhinoToolSchemaFactory.BuildBucketedToolDeclarations("bake grasshopper canvas groups");
            int bpIdx = bucketed.FindLastIndex(d => d.CacheBreakpoint);
            Assert.True(bpIdx >= 0 && bpIdx < bucketed.Count - 1, "Expected static prefix CacheBreakpoint before bucket tail.");

            var tailNames = new List<string>();
            for (int i = bpIdx + 1; i < bucketed.Count; i++)
                tailNames.Add(bucketed[i].Name);
            var sortedTail = new List<string>(tailNames);
            sortedTail.Sort(StringComparer.OrdinalIgnoreCase);
            Assert.Equal(sortedTail, tailNames);

            var all = RhinoToolSchemaFactory.BuildToolDeclarations();
            var runPy = all.Find(d => d.Name == RhinoToolSchemaFactory.ToolRunRhinoPython);
            Assert.NotNull(runPy);
            Assert.Contains("USE WHEN:", runPy!.Description);
            Assert.Contains("DO NOT USE WHEN:", runPy.Description);

            var top2 = GhCopilot.Core.Rhino.RhinoKnowledgePack.RetrieveTopK("hollow brep origin", topK: 2);
            string compact = GhCopilot.Core.Rhino.RhinoKnowledgePack.FormatCompactRulesForPrompt(top2, maxEntries: 2);
            Assert.True(compact.Length < 900, $"Expected compact rules < 900 chars, got {compact.Length}");
        }

        private sealed class StubHttpHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

            public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
            {
                _responder = responder;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(_responder(request));
        }
    }
}
