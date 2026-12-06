using System;
using System.Collections.Generic;
using GhCopilot.Core.Rhino;
using Xunit;

namespace GhCopilot.Tests
{
    public class BridgeTransferStrategyTests
    {
        [Fact]
        public void AecClassifier_ScoresCategoriesAndAssignsTiersFromR2RRules()
        {
            var slab = new BridgeManifestItem
            {
                RhinoGuid = "guid-slab",
                LayerFullPath = "Structure::Floors::Level_02_Slab",
                LayerName = "Floor_Slab",
                ObjectName = "Atrium Slab",
                ObjectType = "Brep",
                GeometryPrimitiveType = "ProfileExtrusion",
                IsClosed = true,
                IsHorizontal = true,
                DzToLevel = 0.0
            };
            BridgeClassificationResult slabCls = BridgeAecClassifier.Classify(slab, "Hybrid");
            Assert.Equal("Floors", slabCls.InferredCategory);
            Assert.Equal("OST_Floors", slabCls.RevitCategoryName);
            Assert.Equal("FloorNative", slabCls.ProposedStrategy);
            Assert.Equal("AUTO_READY", slabCls.ConfidenceTier);

            var wall = new BridgeManifestItem
            {
                RhinoGuid = "guid-wall",
                LayerFullPath = "Arch::Walls",
                LayerName = "Wall",
                ObjectName = "Core Wall",
                ObjectType = "Brep",
                IsClosed = true,
                IsVertical = true,
                Thickness = 0.25,
                DzToLevel = 0.05
            };
            BridgeClassificationResult wallCls = BridgeAecClassifier.Classify(wall, "Hybrid");
            Assert.Equal("Walls", wallCls.InferredCategory);
            Assert.Equal("OST_Walls", wallCls.RevitCategoryName);
            Assert.Equal("WallByCurve", wallCls.ProposedStrategy);

            var rib = new BridgeManifestItem
            {
                RhinoGuid = "guid-rib",
                LayerFullPath = "Atrium::Ribs",
                LayerName = "Ribs",
                ObjectName = "Atrium Rib 01",
                ObjectType = "Brep",
                GeometryPrimitiveType = "FreeFormSolid",
                IsClosed = true,
                RepetitionCount = 24
            };
            BridgeClassificationResult ribCls = BridgeAecClassifier.Classify(rib, "Hybrid");
            Assert.Equal("StructuralFraming", ribCls.InferredCategory);
            Assert.Equal("OST_StructuralFraming", ribCls.RevitCategoryName);

            var veil = new BridgeManifestItem
            {
                RhinoGuid = "guid-veil",
                LayerFullPath = "Facade::Veil",
                LayerName = "Veil_Mesh",
                ObjectName = "Organic Screen",
                ObjectType = "Mesh",
                GeometryPrimitiveType = "OpenMesh",
                IsClosed = false
            };
            BridgeClassificationResult veilCls = BridgeAecClassifier.Classify(veil, "Hybrid");
            Assert.Equal("DirectShape", veilCls.InferredCategory);
            Assert.Equal("OST_GenericModel", veilCls.RevitCategoryName);
            Assert.Equal("DirectShape", veilCls.ProposedStrategy);
        }

        [Fact]
        public void StrategyRuleEngine_MixedAtriumBatch_DetectsPartialAndDirectShapeFallback()
        {
            var items = new List<BridgeManifestItem>();
            for (int i = 1; i <= 22; i++)
            {
                items.Add(new BridgeManifestItem
                {
                    RhinoGuid = $"rib-{i:D2}",
                    ObjectName = $"Rib_{i:D2}",
                    LayerName = "Atrium_Ribs",
                    ObjectType = "Brep",
                    GeometryPrimitiveType = "FreeFormSolid",
                    IsClosed = true,
                    Volume = 0.45,
                    RepetitionCount = 22
                });
            }

            items.Add(new BridgeManifestItem
            {
                RhinoGuid = "rib-23",
                ObjectName = "Rib_23_OpenMesh",
                LayerName = "Atrium_Ribs",
                ObjectType = "Mesh",
                GeometryPrimitiveType = "OpenMesh",
                IsClosed = false
            });
            items.Add(new BridgeManifestItem
            {
                RhinoGuid = "rib-24",
                ObjectName = "Rib_24_OpenMesh",
                LayerName = "Atrium_Ribs",
                ObjectType = "Mesh",
                GeometryPrimitiveType = "OpenMesh",
                IsClosed = false
            });

            BridgeStrategyEvaluation eval = BridgeStrategyRuleEngine.EvaluateBatch(items, "FreeFormFamily", "OST_StructuralFraming");
            Assert.Equal("PARTIAL_MIXED", eval.Status);
            Assert.Equal(24, eval.TotalCount);
            Assert.Equal(22, eval.PassCount);
            Assert.Equal(2, eval.FailCount);
            Assert.Equal("DirectShape", eval.RecommendedFallback);
            Assert.True(eval.IsMixedGeometry);
            Assert.Equal(new[] { "rib-23", "rib-24" }, eval.FailingGuids.ToArray());

            List<BridgeGeometryBucket> buckets = BridgeStrategyRuleEngine.SplitMixedGeometryBuckets("Atrium_Ribs", items);
            Assert.Equal(2, buckets.Count);
            Assert.Equal("FREEFORM_SOLID", buckets[0].BucketKey);
            Assert.Equal(22, buckets[0].Items.Count);
            Assert.Equal("OPEN_MESH", buckets[1].BucketKey);
            Assert.Equal(2, buckets[1].Items.Count);
        }

        [Fact]
        public void StrategyRuleEngine_EmitsSystemOnlyCategoryWarning_AndEvaluatesSyncStates()
        {
            var wallBox = new BridgeManifestItem
            {
                RhinoGuid = "w-1",
                ObjectType = "Brep",
                GeometryPrimitiveType = "Box",
                IsClosed = true,
                Dx = 4.0,
                Dy = 0.3,
                Dz = 3.2,
                GeoHash = "hash-new"
            };
            BridgeObjectRuleCheck check = BridgeStrategyRuleEngine.EvaluateObject(wallBox, "ParametricFamily", "OST_Walls");
            Assert.True(check.Passed);
            Assert.Contains(check.Warnings, w => w.Contains("System category"));

            var unchanged = new BridgeManifestItem { RhinoGuid = "g-same", GeoHash = "h1" };
            var modified = new BridgeManifestItem { RhinoGuid = "g-mod", GeoHash = "h2-new" };
            var created = new BridgeManifestItem { RhinoGuid = "g-new", GeoHash = "h3" };

            var existingHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["g-same"] = "h1",
                ["g-mod"] = "h2-old",
                ["g-deleted-in-rhino"] = "h9"
            };

            BridgeSyncEvaluation sync = BridgeStrategyRuleEngine.EvaluateSyncStates(
                new List<BridgeManifestItem> { unchanged, modified, created },
                existingHashes);

            Assert.Equal("SKIP_UNCHANGED", sync.StatesByGuid["g-same"]);
            Assert.Equal("UPDATE_MODIFIED", sync.StatesByGuid["g-mod"]);
            Assert.Equal("CREATE", sync.StatesByGuid["g-new"]);
            Assert.Equal(1, sync.SkipUnchangedCount);
            Assert.Equal(1, sync.UpdateCount);
            Assert.Equal(1, sync.CreateCount);
            Assert.Contains("g-deleted-in-rhino", sync.MissingInRhinoGuids);
        }
    }
}
