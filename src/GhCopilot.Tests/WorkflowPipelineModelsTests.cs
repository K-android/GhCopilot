using System;
using System.Collections.Generic;
using GhCopilot.Core.Rhino;
using Xunit;

namespace GhCopilot.Tests
{
    public class WorkflowPipelineModelsTests
    {
        [Fact]
        public void TryExtractAndEmbedPipeline_RoundTripsPreservingSkillProse()
        {
            var pipeline = new WorkflowPipelineDefinition
            {
                Id = "curved-panelizer",
                Title = "Curved Wall Panelizer",
                Tags = new List<string> { "facade", "bridge" },
                Inputs = new List<WorkflowPipelineInput>
                {
                    new WorkflowPipelineInput { Key = "target_level", Label = "Target Level", Type = "RevitLevel", Default = "Level 2" },
                    new WorkflowPipelineInput { Key = "spacing_mm", Label = "Spacing", Type = "number", Default = 1500 }
                },
                Nodes = new List<WorkflowPipelineNode>
                {
                    new WorkflowPipelineNode
                    {
                        Id = "step_1",
                        Workspace = "Archie",
                        Mode = "deterministic_tool",
                        Tool = "query_elements",
                        Label = "Filter Walls",
                        Params = new Dictionary<string, object?> { ["category"] = "Walls", ["level"] = "{{target_level}}" }
                    },
                    new WorkflowPipelineNode
                    {
                        Id = "step_2",
                        Workspace = "Mantis",
                        Mode = "ai_or_cached_script",
                        Tool = "rhino_python",
                        Label = "Generate Frames",
                        DependsOn = new List<string> { "step_1" },
                        SourceStepId = "step_1",
                        CachedScriptPath = "scripts/step_2.py",
                        CachedScriptSha256 = PipelineBlockParser.ComputeScriptSha256("print('ok')")
                    }
                },
                BundledScripts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["scripts/step_2.py"] = "print('ok')"
                }
            };

            string existingProse = "## When to Use\nPanelize curved walls reliably.\n\n## Rules\n- Always align to surface normals.";
            string embedded = PipelineBlockParser.EmbedPipelineInMarkdown(existingProse, pipeline);

            Assert.Contains("## When to Use", embedded);
            Assert.Contains("## Rules", embedded);
            Assert.Contains("```dex-pipeline", embedded);

            bool ok = PipelineBlockParser.TryExtractPipeline(embedded, out WorkflowPipelineDefinition? parsed, out string err);
            Assert.True(ok, err);
            Assert.NotNull(parsed);
            Assert.Equal("Curved Wall Panelizer", parsed!.Title);
            Assert.Equal(2, parsed.Nodes.Count);
            Assert.Equal("step_1", parsed.Nodes[1].SourceStepId);
            Assert.True(parsed.IsZeroTokenEligible());

            // Updating an already-embedded markdown block should replace cleanly instead of duplicating
            pipeline.Title = "Updated Panelizer";
            string reEmbedded = PipelineBlockParser.EmbedPipelineInMarkdown(embedded, pipeline);
            Assert.Equal(1, reEmbedded.Split("```dex-pipeline", StringSplitOptions.None).Length - 1);
            Assert.True(PipelineBlockParser.TryExtractPipeline(reEmbedded, out var updated, out _));
            Assert.Equal("Updated Panelizer", updated!.Title);
        }

        [Fact]
        public void ResolveVariables_ResolvesInputsAndTypedUpstreamArrays()
        {
            var rawParams = new Dictionary<string, object?>
            {
                ["level"] = "{{target_level}}",
                ["note"] = "Tag {{target_level}} doors",
                ["elementIds"] = "@step_1.elementIds"
            };
            var inputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["target_level"] = "Level 3"
            };
            var stepOutputs = new Dictionary<string, Dictionary<string, object?>>(StringComparer.OrdinalIgnoreCase)
            {
                ["step_1"] = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["elementIds"] = new List<long> { 101L, 202L, 303L }
                }
            };

            var resolved = PipelineBlockParser.ResolveVariables(rawParams, inputs, stepOutputs);
            Assert.Equal("Level 3", resolved["level"]);
            Assert.Equal("Tag Level 3 doors", resolved["note"]);
            var ids = Assert.IsType<List<long>>(resolved["elementIds"]);
            Assert.Equal(new List<long> { 101L, 202L, 303L }, ids);
        }

        [Fact]
        public void TopologicalSort_RespectsDependenciesAndDetectsCycles()
        {
            var nodes = new List<WorkflowPipelineNode>
            {
                new WorkflowPipelineNode { Id = "step_2", DependsOn = new List<string> { "step_1" } },
                new WorkflowPipelineNode { Id = "step_1" }
            };

            var ordered = PipelineBlockParser.TopologicalSort(nodes, out string err);
            Assert.True(string.IsNullOrEmpty(err));
            Assert.Equal(new[] { "step_1", "step_2" }, new[] { ordered[0].Id, ordered[1].Id });

            nodes[1].DependsOn.Add("step_2");
            var cyclic = PipelineBlockParser.TopologicalSort(nodes, out string cycleErr);
            Assert.Empty(cyclic);
            Assert.Contains("cycle", cycleErr, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void RewireAfterInsertAndDelete_UpdatesDownstreamSourceAndReferences()
        {
            var pipeline = new WorkflowPipelineDefinition
            {
                Nodes = new List<WorkflowPipelineNode>
                {
                    new WorkflowPipelineNode { Id = "step_1", Label = "Query" },
                    new WorkflowPipelineNode
                    {
                        Id = "step_2",
                        Label = "Isolate",
                        DependsOn = new List<string> { "step_1" },
                        SourceStepId = "step_1",
                        Params = new Dictionary<string, object?> { ["elementIds"] = "@step_1.elementIds" }
                    }
                }
            };

            var filterNode = new WorkflowPipelineNode { Id = "step_1b", Label = "Filter Thickness" };
            PipelineBlockParser.RewireAfterInsert(pipeline, 1, filterNode);

            Assert.Equal(3, pipeline.Nodes.Count);
            Assert.Equal("step_1", pipeline.Nodes[1].SourceStepId);
            Assert.Equal("step_1b", pipeline.Nodes[2].SourceStepId);
            Assert.Equal("@step_1b.elementIds", pipeline.Nodes[2].Params["elementIds"]);

            bool deleted = PipelineBlockParser.RewireAfterDelete(pipeline, "step_1b");
            Assert.True(deleted);
            Assert.Equal(2, pipeline.Nodes.Count);
            Assert.Equal("step_1", pipeline.Nodes[1].SourceStepId);
            Assert.Equal("@step_1.elementIds", pipeline.Nodes[1].Params["elementIds"]);
        }

        [Fact]
        public void ComputeScriptSha256_IsNormalizedAcrossCrlfAndLf()
        {
            string crlf = "import rhinoscriptsyntax as rs\r\nprint('hello')\r\n";
            string lf = "import rhinoscriptsyntax as rs\nprint('hello')\n";
            Assert.Equal(PipelineBlockParser.ComputeScriptSha256(crlf), PipelineBlockParser.ComputeScriptSha256(lf));
        }
    }
}
