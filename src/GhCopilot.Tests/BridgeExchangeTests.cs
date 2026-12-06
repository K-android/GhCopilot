using System;
using System.IO;
using System.Linq;
using GhCopilot.Core.Llm;
using GhCopilot.Core.Rhino;
using Xunit;

namespace GhCopilot.Tests
{
    public class BridgeExchangeTests
    {
        [Fact]
        public void EntryRouter_RoutesRhinoPromptsToMantis_AndRevitPromptsToArchie()
        {
            Assert.Equal("mantis", BridgeEntryRouter.ChooseEntryAgent(
                "Take the selected atrium ribs in Rhino, match them to Revit levels, and generate loadable Structural Framing families"));
            Assert.Equal("mantis", BridgeEntryRouter.ChooseEntryAgent(
                "Check UserText and B-Rep profiles on the current Rhino layer and send to Revit"));
            Assert.Equal("mantis", BridgeEntryRouter.ChooseEntryAgent(
                "Export the Grasshopper diagrid curves into Revit walls"));

            Assert.Equal("archie", BridgeEntryRouter.ChooseEntryAgent(
                "Check Revit levels, sheets, and clashes and export structural walls to Rhino"));
            Assert.Equal("archie", BridgeEntryRouter.ChooseEntryAgent(
                "Pull BIM parameters and Revit schedules for Level 02 beams to Rhino"));
        }

        [Fact]
        public void EntryRouter_InfersTransferDirection()
        {
            Assert.Equal("rhino_to_revit", BridgeEntryRouter.InferDirection(
                "Send selected atrium ribs from Rhino to Revit Structural Framing"));
            Assert.Equal("revit_to_rhino", BridgeEntryRouter.InferDirection(
                "Export selected curtain walls from Revit into Rhino layers"));
        }

        [Fact]
        public void ExchangeStore_SavesLoadsAndListsArtifactsSafely()
        {
            string sessionId = "test_bridge_" + Guid.NewGuid().ToString("N");
            string dir = BridgeExchangeStore.GetSessionDirectory(sessionId);
            try
            {
                string manifestPath = Path.Combine(dir, "ribs_manifest.json");
                File.WriteAllText(manifestPath, "{\"ribCount\":24}");
                File.WriteAllText(Path.Combine(dir, "rib_profile_01.sat"), "ACIS SAT DATA");

                var state = new BridgeSessionState
                {
                    BridgeSessionId = sessionId,
                    OriginalPrompt = "Transfer 24 atrium ribs",
                    Direction = "rhino_to_revit",
                    LastAgent = "mantis",
                    PendingResumeAgent = "archie"
                };
                state.Hops.Add(new BridgeHopRecord
                {
                    HopNumber = 1,
                    Agent = "mantis",
                    Status = "handoff",
                    Summary = "Exported 24 rib profiles"
                });

                BridgeExchangeStore.SaveState(state);

                BridgeSessionState? loaded = BridgeExchangeStore.LoadState(sessionId);
                Assert.NotNull(loaded);
                Assert.Equal(sessionId, loaded!.BridgeSessionId);
                Assert.Equal("rhino_to_revit", loaded.Direction);
                Assert.Equal("archie", loaded.PendingResumeAgent);
                Assert.Single(loaded.Hops);
                Assert.Equal("Exported 24 rib profiles", loaded.Hops[0].Summary);

                var artifacts = BridgeExchangeStore.ListArtifacts(sessionId);
                Assert.Equal(2, artifacts.Count);
                Assert.Contains(artifacts, a => a.Name == "ribs_manifest.json");
                Assert.Contains(artifacts, a => a.Name == "rib_profile_01.sat");
            }
            finally
            {
                try
                {
                    if (Directory.Exists(dir))
                        Directory.Delete(dir, recursive: true);
                }
                catch { }
            }
        }

        [Fact]
        public void RhinoToolSchemaFactory_BridgeToolsRespectReadOnlyBoundary()
        {
            var readOnlyTools = RhinoToolSchemaFactory.BuildBridgeToolDeclarations(readOnlyBridge: true);
            var readOnlyNames = readOnlyTools.Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

            Assert.Contains(RhinoToolSchemaFactory.ToolHandoffToArchie, readOnlyNames);
            Assert.Contains(RhinoToolSchemaFactory.ToolInspectRhinoSelection, readOnlyNames);
            Assert.Contains(RhinoToolSchemaFactory.ToolRunRhinoPython, readOnlyNames);
            Assert.Contains(RhinoToolSchemaFactory.ToolAskUserOptions, readOnlyNames);
            Assert.DoesNotContain("execute_rhino_ops", readOnlyNames);
            Assert.DoesNotContain("bake_grasshopper_to_rhino", readOnlyNames);

            var writeTools = RhinoToolSchemaFactory.BuildBridgeToolDeclarations(readOnlyBridge: false);
            var writeNames = writeTools.Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

            Assert.Contains(RhinoToolSchemaFactory.ToolHandoffToArchie, writeNames);
            Assert.Contains("execute_rhino_ops", writeNames);
        }
    }
}
