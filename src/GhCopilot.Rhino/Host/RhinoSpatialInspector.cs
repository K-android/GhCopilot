using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using GhCopilot.Core.Rhino;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;

namespace GhCopilot.Rhino.Host
{
    /// <summary>
    /// Live Rhino 8/9 selection & spatial neighborhood inspector for Mantis.
    /// Returns exact object GUIDs, geometry topology (solid/open Brep, face/naked-edge counts),
    /// layer paths, bounding boxes, and nearby/intersecting objects with spatial relation tags.
    /// </summary>
    internal static class RhinoSpatialInspector
    {
        private const int MaxSelectedItems = 60;
        private const int MaxNearbyCap = 120;
        private const int MaxScanObjects = 5000;

        public static string InspectSelectionAndNearbyJson(
            RhinoDoc? doc,
            bool includeNearby = true,
            double margin = 0.5,
            string? layerFilter = null,
            int maxNearby = 60)
        {
            if (doc == null)
            {
                return JsonSerializer.Serialize(new
                {
                    ok = false,
                    error = "No active Rhino document is open."
                });
            }

            int effectiveMaxNearby = Math.Max(1, Math.Min(MaxNearbyCap, maxNearby <= 0 ? 60 : maxNearby));
            double effectiveMargin = Math.Max(0.0, margin);
            string filterNorm = (layerFilter ?? string.Empty).Trim();

            var selectedList = new List<object>();
            var selectedIds = new HashSet<Guid>();
            var visibleCandidates = new List<(RhinoObject Obj, BoundingBox Box, string LayerPath)>();
            var layerCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            BoundingBox selectionUnion = BoundingBox.Unset;
            BoundingBox sceneUnion = BoundingBox.Unset;
            int totalVisible = 0;
            int totalSelected = 0;
            int scanned = 0;

            foreach (RhinoObject obj in doc.Objects)
            {
                if (scanned >= MaxScanObjects) break;
                if (obj == null || obj.IsDeleted || obj.IsHidden || obj.Geometry == null) continue;

                Layer? layer = doc.Layers?.FindIndex(obj.Attributes.LayerIndex);
                if (layer != null && !layer.IsVisible) continue;

                scanned++;
                totalVisible++;

                string layerPath = string.IsNullOrWhiteSpace(layer?.FullPath)
                    ? (layer?.Name ?? "Default")
                    : layer!.FullPath;

                layerCounts[layerPath] = layerCounts.TryGetValue(layerPath, out int lc) ? lc + 1 : 1;

                BoundingBox box = obj.Geometry.GetBoundingBox(false);
                if (box.IsValid)
                {
                    sceneUnion = sceneUnion.IsValid ? BoundingBox.Union(sceneUnion, box) : box;
                }
                bool isSelected = obj.IsSelected(false) != 0;

                if (isSelected)
                {
                    totalSelected++;
                    selectedIds.Add(obj.Id);
                    if (box.IsValid)
                    {
                        selectionUnion = selectionUnion.IsValid ? BoundingBox.Union(selectionUnion, box) : box;
                    }

                    if (selectedList.Count < MaxSelectedItems)
                    {
                        selectedList.Add(BuildObjectDescriptor(obj, box, layerPath, relations: null));
                    }
                }
                else if (box.IsValid)
                {
                    visibleCandidates.Add((obj, box, layerPath));
                }
            }

            var nearbyList = new List<object>();
            int totalMatchingNearby = 0;

            if (includeNearby)
            {
                if (selectionUnion.IsValid)
                {
                    var selBox3 = ToBox3(selectionUnion);
                    var inflatedBox3 = selBox3.Inflate(effectiveMargin);
                    double tol = Math.Max(doc.ModelAbsoluteTolerance * 2.0, 1e-3);

                    var scored = new List<(int Priority, RhinoObject Obj, BoundingBox Box, string LayerPath, List<string> Relations)>();
                    foreach (var cand in visibleCandidates)
                    {
                        if (!string.IsNullOrEmpty(filterNorm) &&
                            cand.LayerPath.IndexOf(filterNorm, StringComparison.OrdinalIgnoreCase) < 0 &&
                            (cand.Obj.Name ?? string.Empty).IndexOf(filterNorm, StringComparison.OrdinalIgnoreCase) < 0)
                        {
                            continue;
                        }

                        var candBox3 = ToBox3(cand.Box);
                        bool hit3D = inflatedBox3.Intersects(candBox3, tol);
                        bool hitXY = inflatedBox3.IntersectsXY(candBox3, tol);
                        if (!hit3D && !hitXY) continue;

                        List<string> relations = RhinoSpatialMath.ClassifySpatialRelations(selBox3, candBox3, tol);
                        int priority = 0;
                        if (relations.Contains("intersects_selection_bbox")) priority += 4;
                        if (relations.Contains("extends_above_selection_z")) priority += 3;
                        if (relations.Contains("extends_outside_selection_xy")) priority += 2;
                        if (relations.Contains("overlaps_selection_xy")) priority += 1;
                        scored.Add((priority, cand.Obj, cand.Box, cand.LayerPath, relations));
                    }

                    totalMatchingNearby = scored.Count;
                    foreach (var item in scored.OrderByDescending(x => x.Priority).Take(effectiveMaxNearby))
                    {
                        nearbyList.Add(BuildObjectDescriptor(item.Obj, item.Box, item.LayerPath, item.Relations));
                    }
                }
                else
                {
                    // Nothing selected: return top visible objects (filtered if requested) so Mantis still gets GUIDs & bounds.
                    var filtered = visibleCandidates
                        .Where(c => string.IsNullOrEmpty(filterNorm)
                            || c.LayerPath.IndexOf(filterNorm, StringComparison.OrdinalIgnoreCase) >= 0
                            || (c.Obj.Name ?? string.Empty).IndexOf(filterNorm, StringComparison.OrdinalIgnoreCase) >= 0)
                        .ToList();

                    totalMatchingNearby = filtered.Count;
                    foreach (var item in filtered.Take(effectiveMaxNearby))
                    {
                        nearbyList.Add(BuildObjectDescriptor(item.Obj, item.Box, item.LayerPath, new List<string> { "scene_object" }));
                    }
                }
            }

            var layersSummary = layerCounts
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Take(40)
                .Select(kv => new { layer = kv.Key, count = kv.Value })
                .ToList();

            BoundingBox refBox = selectionUnion.IsValid ? selectionUnion : sceneUnion;
            Point3d refCenter = refBox.IsValid ? refBox.Center : Point3d.Origin;
            double originDistance = refBox.IsValid ? refCenter.DistanceTo(Point3d.Origin) : 0.0;
            double farThreshold = (doc.ModelUnitSystem == UnitSystem.Millimeters ||
                                   doc.ModelUnitSystem == UnitSystem.Centimeters ||
                                   doc.ModelUnitSystem == UnitSystem.Inches)
                ? 100000.0
                : 10000.0;
            bool farFromOrigin = originDistance > farThreshold;

            return JsonSerializer.Serialize(new
            {
                ok = true,
                documentName = string.IsNullOrWhiteSpace(doc.Name) ? "(untitled)" : doc.Name,
                modelUnits = doc.ModelUnitSystem.ToString(),
                modelAbsoluteTolerance = doc.ModelAbsoluteTolerance,
                totalVisibleObjects = totalVisible,
                selectedCount = totalSelected,
                farFromOrigin = farFromOrigin,
                originDistance = Math.Round(originDistance, 2),
                localOriginOffset = farFromOrigin
                    ? new
                    {
                        x = Math.Round(-refCenter.X, 4),
                        y = Math.Round(-refCenter.Y, 4),
                        z = Math.Round(-refCenter.Z, 4)
                    }
                    : null,
                coordinateWarning = farFromOrigin
                    ? $"Model sits {Math.Round(originDistance, 0)} {doc.ModelUnitSystem} from (0,0,0) (survey/GIS coordinates). Floating-point precision degrades on curved NURBS offsets/Booleans here. In run_rhino_python, clone target Breps in memory (DuplicateBrep), translate by localOriginOffset to (0,0,0), run Sweep1/Loft/curve offsets at origin, validate IsValid & IsSolid, then translate back by -localOriginOffset before replacing."
                    : null,
                selectedBounds = selectionUnion.IsValid ? FormatBoxObject(selectionUnion) : null,
                selectedObjects = selectedList,
                nearbyMatchedCount = totalMatchingNearby,
                nearbyObjects = nearbyList,
                visibleLayers = layersSummary
            });
        }

        private static object BuildObjectDescriptor(
            RhinoObject obj,
            BoundingBox box,
            string layerPath,
            List<string>? relations)
        {
            GeometryBase geom = obj.Geometry;
            string typeName = obj.ObjectType.ToString();
            bool isValid = geom != null && geom.IsValid;
            bool? isSolid = null;
            int? faceCount = null;
            int? nakedEdgeCount = null;
            int? nonManifoldEdgeCount = null;
            int? shortEdgeCount = null;

            double shortEdgeThreshold = 0.0008 * RhinoMath.UnitScale(UnitSystem.Meters, obj.Document?.ModelUnitSystem ?? UnitSystem.Meters);
            if (shortEdgeThreshold <= 0) shortEdgeThreshold = 0.0008;

            if (geom is Brep brep)
            {
                isSolid = brep.IsSolid;
                faceCount = brep.Faces.Count;
                nakedEdgeCount = brep.Edges.Count(e => e.Valence == EdgeAdjacency.Naked);
                nonManifoldEdgeCount = brep.Edges.Count(e => e.Valence == EdgeAdjacency.NonManifold);
                shortEdgeCount = brep.Edges.Count(e => e.GetLength() < shortEdgeThreshold);
            }
            else if (geom is Extrusion ext)
            {
                isSolid = ext.IsSolid;
                using Brep? extBrep = ext.ToBrep(true);
                if (extBrep != null)
                {
                    faceCount = extBrep.Faces.Count;
                    nakedEdgeCount = extBrep.Edges.Count(e => e.Valence == EdgeAdjacency.Naked);
                    nonManifoldEdgeCount = extBrep.Edges.Count(e => e.Valence == EdgeAdjacency.NonManifold);
                }
            }
            else if (geom is Mesh mesh)
            {
                isSolid = mesh.IsClosed;
                faceCount = mesh.Faces.Count;
                nakedEdgeCount = mesh.GetNakedEdges()?.Length ?? 0;
            }

            Dictionary<string, string>? userText = null;
            var keys = obj.Attributes?.GetUserStrings();
            if (keys != null && keys.Count > 0)
            {
                userText = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < Math.Min(keys.Count, 12); i++)
                {
                    string? k = keys.GetKey(i);
                    string? v = keys.Get(i);
                    if (!string.IsNullOrWhiteSpace(k))
                    {
                        userText[k!] = v ?? string.Empty;
                    }
                }
            }

            return new
            {
                id = obj.Id.ToString(),
                name = obj.Name ?? string.Empty,
                type = typeName,
                layer = layerPath,
                isValid,
                isSolid,
                faceCount,
                nakedEdgeCount,
                nonManifoldEdgeCount,
                shortEdgeCount,
                bboxMin = box.IsValid ? new[] { Round3(box.Min.X), Round3(box.Min.Y), Round3(box.Min.Z) } : null,
                bboxMax = box.IsValid ? new[] { Round3(box.Max.X), Round3(box.Max.Y), Round3(box.Max.Z) } : null,
                bboxSize = box.IsValid ? new[] { Round3(box.Diagonal.X), Round3(box.Diagonal.Y), Round3(box.Diagonal.Z) } : null,
                spatialRelations = relations,
                userText
            };
        }

        private static object FormatBoxObject(BoundingBox box)
        {
            return new
            {
                min = new[] { Round3(box.Min.X), Round3(box.Min.Y), Round3(box.Min.Z) },
                max = new[] { Round3(box.Max.X), Round3(box.Max.Y), Round3(box.Max.Z) },
                size = new[] { Round3(box.Diagonal.X), Round3(box.Diagonal.Y), Round3(box.Diagonal.Z) }
            };
        }

        private static RhinoSpatialMath.Box3 ToBox3(BoundingBox box) =>
            new RhinoSpatialMath.Box3(box.Min.X, box.Min.Y, box.Min.Z, box.Max.X, box.Max.Y, box.Max.Z);

        private static double Round3(double v) => Math.Round(v, 3);
    }
}
