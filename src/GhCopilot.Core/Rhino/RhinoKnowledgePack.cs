using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace GhCopilot.Core.Rhino
{
    public sealed class RhinoKnowledgeEntry
    {
        public string Id { get; set; } = string.Empty;
        public string Slug { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Summary { get; set; } = string.Empty;
        public string WhenToUse { get; set; } = string.Empty;
        public string TriggerPrompt { get; set; } = string.Empty;
        public List<string> Ops { get; set; } = new List<string>();
        public List<string> Steps { get; set; } = new List<string>();
        public List<string> Tags { get; set; } = new List<string>();
        public string MarkdownContent { get; set; } = string.Empty;
    }

    /// <summary>
    /// Curated library of 18 battle-tested RhinoCommon / Grasshopper engineering recipes and API pitfall rules
    /// distilled from official McNeel samples and Rhino.Inside.Revit best practices.
    /// </summary>
    public static class RhinoKnowledgePack
    {
        private static readonly HashSet<string> StopWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "the", "and", "for", "with", "from", "this", "that", "into", "onto", "please", "can", "you",
            "rhino", "mantis", "make", "create", "all", "selected", "active", "model", "object", "objects",
            "using", "use", "run", "now", "here", "there", "some", "any", "our", "your", "how", "what"
        };

        public static IReadOnlyList<RhinoKnowledgeEntry> All { get; } = BuildEntries();

        public static List<RhinoKnowledgeEntry> RetrieveTopK(string? queryPrompt, int topK = 3)
        {
            if (string.IsNullOrWhiteSpace(queryPrompt) || topK <= 0)
            {
                return new List<RhinoKnowledgeEntry>();
            }

            List<string> queryTerms = ExtractKeywords(queryPrompt!);
            if (queryTerms.Count == 0)
            {
                return new List<RhinoKnowledgeEntry>();
            }

            var scored = new List<KeyValuePair<RhinoKnowledgeEntry, double>>();
            foreach (RhinoKnowledgeEntry entry in All)
            {
                double score = 0.0;
                string titleTags = $"{entry.Title} {entry.Summary} {entry.WhenToUse} {string.Join(" ", entry.Tags)}".ToLowerInvariant();
                string mdHead = entry.MarkdownContent.Length > 900 ? entry.MarkdownContent.Substring(0, 900) : entry.MarkdownContent;
                string haystack = $"{titleTags} {entry.TriggerPrompt} {string.Join(" ", entry.Ops)} {mdHead}".ToLowerInvariant();

                foreach (string term in queryTerms)
                {
                    if (haystack.IndexOf(term, StringComparison.Ordinal) >= 0)
                    {
                        score += 2.0;
                        if (titleTags.IndexOf(term, StringComparison.Ordinal) >= 0)
                        {
                            score += 1.0;
                        }
                    }
                    else if (term.Length > 4)
                    {
                        string stem = term.Substring(0, term.Length - 1);
                        if (haystack.IndexOf(stem, StringComparison.Ordinal) >= 0)
                        {
                            score += 1.0;
                        }
                    }
                }

                if (score > 0.0)
                {
                    scored.Add(new KeyValuePair<RhinoKnowledgeEntry, double>(entry, score));
                }
            }

            return scored
                .OrderByDescending(kv => kv.Value)
                .Take(topK)
                .Select(kv => kv.Key)
                .ToList();
        }

        public static string FormatForPrompt(IReadOnlyList<RhinoKnowledgeEntry>? entries)
        {
            if (entries == null || entries.Count == 0)
            {
                return string.Empty;
            }

            var sb = new StringBuilder();
            sb.AppendLine("[CURATED RHINO/GH RECIPES & PITFALLS — APPLY IF RELEVANT]:");
            foreach (RhinoKnowledgeEntry entry in entries.Take(3))
            {
                string guide = (entry.MarkdownContent ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
                if (guide.Length > 420)
                {
                    guide = guide.Substring(0, 420) + "...";
                }
                sb.AppendLine($"- [{entry.Title}] when: {entry.WhenToUse} | guide: {guide}");
            }
            return sb.ToString().TrimEnd();
        }

        private static List<string> ExtractKeywords(string text)
        {
            return Regex.Split(text.ToLowerInvariant(), @"[^a-z0-9]+")
                .Where(w => w.Length >= 3 && !StopWords.Contains(w))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(20)
                .ToList();
        }

        private static IReadOnlyList<RhinoKnowledgeEntry> BuildEntries()
        {
            return new List<RhinoKnowledgeEntry>
            {
                new RhinoKnowledgeEntry
                {
                    Id = "builtin-rhino-trim-walls-to-roof",
                    Slug = "rhino-trim-walls-to-roof",
                    Title = "Trim / Cut Protruding Walls Below & Inside a Selected Roof Brep",
                    Summary = "Split overlapping walls against curved/sloped roof Breps, keep interior/lower segments, cap cuts, and optionally clip outside the roof plan footprint.",
                    WhenToUse = "When trimming, cutting, or clipping walls/elements extending above or outside a selected roof or canopy Brep.",
                    TriggerPrompt = "Trim protruding walls so nothing extends above or outside the selected roof",
                    Ops = new List<string> { "inspect_rhino_selection", "run_rhino_python" },
                    Steps = new List<string>
                    {
                        "Call inspect_rhino_selection to capture selected roof GUIDs and nearby/protruding wall GUIDs.",
                        "Convert Extrusion/Surface inputs to Brep via .ToBrep() in run_rhino_python.",
                        "Use Brep.Split with roof Breps, pick pieces with centroid below roof via Intersection.RayShoot / ClosestPoint, CapPlanarHoles(tol).",
                        "For plan footprint clipping, project roof footprint boundary to WorldXY, extrude vertical prism, intersect with Brep.CreateBooleanIntersection, and preserve original object Attributes."
                    },
                    Tags = new List<string> { "roof", "wall", "walls", "trim", "cut", "protruding", "extending", "above", "outside", "split", "brep", "clip", "cap", "canopy" },
                    MarkdownContent = "## Recipe: Trim Walls Against Selected Roof Brep\n- Always call `inspect_rhino_selection` first to resolve roof GUIDs and candidate nearby walls (`extends_above_selection_z`, `extends_outside_selection_xy`).\n- Convert lightweight `Extrusion` objects via `geom.ToBrep()` before `Brep.Split` or Boolean operations.\n- Split each wall with roof Breps (`wall.Split(cutters, tol)`), evaluate each piece centroid with `rg.Intersect.Intersection.RayShoot` (upward ray Z+1) or roof `ClosestPoint` to identify the piece below the roof, and call `piece.CapPlanarHoles(tol)`.\n- To clip protrusions outside the roof footprint, build an extruded vertical cutter from the roof WorldXY shadow/outline (`rg.Brep.CreateFromBox` or extruded footprint curves) and intersect via `rg.Brep.CreateBooleanIntersection`.\n- Replace via `orig.Attributes.Duplicate()` + `doc.Objects.AddBrep(result, attr)` + `doc.Objects.Delete(orig, True)` so layers, names, colors, and UserText stay intact."
                },
                new RhinoKnowledgeEntry
                {
                    Id = "builtin-rhino-extrusion-to-brep-pitfall",
                    Slug = "rhino-extrusion-to-brep-pitfall",
                    Title = "Pitfall: Convert Lightweight Extrusion to Brep Before Splits or Booleans",
                    Summary = "Walls, slabs, and boxes in Rhino are often Extrusion objects that lack Brep.Split/Face/Edge methods unless converted via .ToBrep().",
                    WhenToUse = "When splitting, Boolean-diffing, filleting, or querying faces/edges on walls, columns, slabs, or boxes in Rhino.",
                    TriggerPrompt = "Normalize selected Extrusion objects into closed Breps safely",
                    Ops = new List<string> { "run_rhino_python" },
                    Steps = new List<string>
                    {
                        "Check isinstance(geom, rg.Extrusion) or hasattr(geom, 'ToBrep').",
                        "Convert via geom.ToBrep(True) and verify brep.IsValid before Brep.Split or CreateBooleanDifference."
                    },
                    Tags = new List<string> { "extrusion", "tobrep", "brep", "split", "boolean", "difference", "union", "pitfall", "failed", "wall" },
                    MarkdownContent = "## API Pitfall: Extrusion vs Brep\n- Rhino creates walls, boxes, and straight extrusions as lightweight `Rhino.Geometry.Extrusion` objects by default.\n- `Extrusion` does **not** expose `.Faces`, `.Edges`, or `.Split(...)` directly and causes silent failures in Boolean/clash pipelines.\n- Always normalize first: `brep = geom if isinstance(geom, rg.Brep) else (geom.ToBrep(True) if isinstance(geom, rg.Extrusion) else rg.Brep.TryConvertBrep(geom))`.\n- Verify `brep is not None and brep.IsValid` and call `brep.MergeCoplanarFaces(tol)` if needed for clean downstream booleans."
                },
                new RhinoKnowledgeEntry
                {
                    Id = "builtin-rhino-boolean-failure-recovery",
                    Slug = "rhino-boolean-failure-recovery",
                    Title = "Recovering Failed Brep Booleans & Coplanar Face Pitfalls",
                    Summary = "Diagnose and fix Brep.CreateBooleanDifference/Union/Intersection failures caused by open Breps, inward normals, or flush coplanar cutter faces.",
                    WhenToUse = "When boolean_difference, boolean_union, boolean_intersection, or Brep.CreateBoolean* returns null or empty results.",
                    TriggerPrompt = "Fix failed Brep Boolean difference or union on selected solids",
                    Ops = new List<string> { "inspect_rhino_selection", "run_rhino_python", "boolean_difference" },
                    Steps = new List<string>
                    {
                        "Ensure both target and cutter Breps are closed solids (IsSolid) and check SolidOrientation != Inward (Flip if inward).",
                        "Nudge or extend coplanar cutter faces slightly past base bounds (e.g. +0.01 * doc unit) to remove tangent ambiguity.",
                        "Retry with tol = max(doc.ModelAbsoluteTolerance, 1e-4), or fallback to tol * 2."
                    },
                    Tags = new List<string> { "boolean", "difference", "union", "intersection", "coplanar", "failed", "null", "solid", "flip", "cutter", "pitfall" },
                    MarkdownContent = "## Recipe: Boolean Failure Recovery\n- RhinoCommon Boolean operations fail silently when: (1) either input is an open Brep (`not b.IsSolid`), (2) normals point inward (`b.SolidOrientation == rg.BrepSolidOrientation.Inward`), or (3) faces are exact coplanar duplicates.\n- Fix step-by-step: call `b.CapPlanarHoles(tol)`; if `b.SolidOrientation == rg.BrepSolidOrientation.Inward: b.Flip()`; run `rg.Intersect.Intersection.BrepBrep` to verify actual intersection curves exist.\n- If cutters sit flush on a wall face, slightly extend the cutter beyond the boundary (`Scale` along cutter normal by 1–2 mm) or use `Brep.Split` + keep desired pieces."
                },
                new RhinoKnowledgeEntry
                {
                    Id = "builtin-rhino-join-heal-open-breps",
                    Slug = "rhino-join-heal-open-breps",
                    Title = "Heal Open Polysurfaces, Naked Edges & Outward Normals",
                    Summary = "Join loose surfaces, cap planar openings, merge coplanar faces, orient normals outward, and report any remaining naked edges.",
                    WhenToUse = "When repairing open Breps, naked edges, unjoined surfaces, or inverted normals before export or booleans.",
                    TriggerPrompt = "Join and heal open Breps into closed outward-oriented solids",
                    Ops = new List<string> { "inspect_rhino_selection", "run_rhino_python", "join_breps", "cap_planar_holes", "flip_normals" },
                    Steps = new List<string>
                    {
                        "Convert Extrusions/Surfaces with ToBrep() and join with rg.Brep.JoinBreps(breps, tol).",
                        "Call CapPlanarHoles(tol), MergeCoplanarFaces(tol), and Flip() if SolidOrientation is Inward.",
                        "Report remaining naked edges via sum(1 for e in b.Edges if e.Valence == rg.EdgeAdjacency.Naked)."
                    },
                    Tags = new List<string> { "heal", "open", "brep", "naked", "edges", "join", "cap", "normals", "flip", "solid", "repair" },
                    MarkdownContent = "## Recipe: Join & Heal Open Breps\n- Join disconnected faces using `joined = rg.Brep.JoinBreps(breps, tol)` then loop `capped = b.CapPlanarHoles(tol) or b`.\n- Run `b.MergeCoplanarFaces(tol)` and fix inverted solid orientation: `if b.IsSolid and b.SolidOrientation == rg.BrepSolidOrientation.Inward: b.Flip()`.\n- Measure health after healing: `naked = sum(1 for e in b.Edges if e.Valence == rg.EdgeAdjacency.Naked)`. If `naked > 0` on curved openings, inform the user with exact naked-edge count and bounding box."
                },
                new RhinoKnowledgeEntry
                {
                    Id = "builtin-rhino-mesh-to-clean-brep",
                    Slug = "rhino-mesh-to-clean-brep",
                    Title = "Convert & Heal Mesh Geometry to Clean Closed Brep",
                    Summary = "Weld coincident vertices, unify normals, fill small holes, convert planar faces cleanly to Brep, and merge coplanar faces.",
                    WhenToUse = "When converting imported Mesh geometry (OBJ/FBX/DirectShape/scan) into NURBS/Brep solids.",
                    TriggerPrompt = "Clean and convert selected Mesh into a closed merged Brep",
                    Ops = new List<string> { "inspect_rhino_selection", "run_rhino_python", "ask_user_options" },
                    Steps = new List<string>
                    {
                        "Check mesh face count first; if > 5,000 non-planar organic triangles, ask user via ask_user_options whether to QuadRemesh/ShrinkWrap or convert raw faceted Brep.",
                        "Clone mesh, run UnifyNormals(), Weld(math.pi / 12.0), FillHoles(), Compact().",
                        "Convert with rg.Brep.CreateFromMesh(mesh, True), then MergeCoplanarFaces(tol) and CapPlanarHoles(tol)."
                    },
                    Tags = new List<string> { "mesh", "brep", "convert", "nurbs", "weld", "fillholes", "merge", "coplanar", "triangulated", "import" },
                    MarkdownContent = "## Recipe: Mesh-to-Brep Conversion\n- Never blindly convert ultra-dense organic meshes (>5,000 faces) into faceted Breps without warning — use `ask_user_options` to offer QuadRemesh/decimation vs raw Brep.\n- For faceted architectural meshes: `m = mesh.Duplicate(); m.Vertices.CombineIdentical(True, True); m.Weld(3.14159); m.UnifyNormals(); m.FillHoles(); m.Compact()`.\n- Convert via `b = rg.Brep.CreateFromMesh(m, True)` and call `b.MergeCoplanarFaces(tol, angle_tol)` to collapse coplanar triangle fans into crisp architectural faces."
                },
                new RhinoKnowledgeEntry
                {
                    Id = "builtin-rhino-contour-ribs-waffle",
                    Slug = "rhino-contour-ribs-waffle",
                    Title = "Generate Structural Contour Ribs, Louvers & Floor Plates from Massing",
                    Summary = "Slice a Brep/Extrusion along an axis into contour curves, planarize into surfaces, and extrude thickness into solid ribs or floor slabs.",
                    WhenToUse = "When creating contoured topography slabs, facade fins/louvers, waffle ribs, or stacked floor plates from a massing volume.",
                    TriggerPrompt = "Slice selected massing Brep into horizontal floor plates or vertical structural ribs",
                    Ops = new List<string> { "inspect_rhino_selection", "contour_slice", "run_rhino_python" },
                    Steps = new List<string>
                    {
                        "Compute target bounding box Z/X/Y extents from inspect_rhino_selection.",
                        "Call rg.Brep.CreateContourCurves(brep, start_pt, end_pt, spacing) (or execute_rhino_ops contour_slice with extrudeThickness).",
                        "Join coplanar loops, create planar Breps with rg.Brep.CreatePlanarBreps(curves, tol), and extrude each slab/rib to thickness."
                    },
                    Tags = new List<string> { "contour", "slice", "ribs", "waffle", "fins", "louvers", "floor", "plates", "slabs", "massing" },
                    MarkdownContent = "## Recipe: Structural Ribs & Floor Plates\n- Use `execute_rhino_ops` with `op='contour_slice'`, `distance`, and `extrudeThickness` for standard Z-axis floor plates.\n- For custom angled/bi-directional waffle ribs, use `run_rhino_python` with `rg.Brep.CreateContourCurves(brep, p0, p1, spacing)` -> group coplanar curves by elevation/offset -> `rg.Curve.JoinCurves` -> `rg.Brep.CreatePlanarBreps` -> `rg.Brep.CreateFromOffsetFace` or extrude normal to slice plane."
                },
                new RhinoKnowledgeEntry
                {
                    Id = "builtin-rhino-project-curves-to-surface",
                    Slug = "rhino-project-curves-to-surface",
                    Title = "Project or Pull Curves & Site Paths onto Terrain / Curved Roof",
                    Summary = "Project plan curves onto a curved roof or topo Brep along WorldZ (or pull to closest surface points) and join segments cleanly.",
                    WhenToUse = "When projecting roads, property boundaries, skylight outlines, or mullions onto a curved roof or topography Brep.",
                    TriggerPrompt = "Project selected plan curves vertically onto the target roof or terrain surface",
                    Ops = new List<string> { "inspect_rhino_selection", "run_rhino_python" },
                    Steps = new List<string>
                    {
                        "Convert target surface/extrusion to Brep via .ToBrep().",
                        "Project curves along projection vector (usually Vector3d(0,0,1)) using rg.Curve.ProjectToBrep(curves, breps, direction, tol).",
                        "Join fragmented result segments per source curve via rg.Curve.JoinCurves(projected, tol)."
                    },
                    Tags = new List<string> { "project", "pull", "curve", "terrain", "topo", "roof", "surface", "skylight", "site", "road" },
                    MarkdownContent = "## Recipe: Project vs Pull Curves\n- Use `rg.Curve.ProjectToBrep(curves, breps, rg.Vector3d(0, 0, 1), tol)` for vertical plan-to-surface projections (site roads, building footprints, skylights).\n- Use `rg.Curve.PullToBrepFace(curve, face, tol)` when wrapping a curve along local surface normals.\n- Always post-process outputs with `rg.Curve.JoinCurves(out_curves, tol)` because Brep seam crossings split projected curves into multiple pieces."
                },
                new RhinoKnowledgeEntry
                {
                    Id = "builtin-rhino-curtain-wall-panelization",
                    Slug = "rhino-curtain-wall-panelization",
                    Title = "Subdivide Curved Surface / Brep Face into UV Panels & Mullions",
                    Summary = "Evaluate UV surface grids safely across trimmed/untrimmed domains to generate facade glass panels and structural mullion pipes.",
                    WhenToUse = "When panelizing a facade surface, roof canopy, or diagrid into UV panels, frames, or mullions.",
                    TriggerPrompt = "Panelize selected facade surface into UV glass panels and mullion frames",
                    Ops = new List<string> { "inspect_rhino_selection", "run_rhino_python" },
                    Steps = new List<string>
                    {
                        "Inspect face U/V domains via face.Domain(0) and face.Domain(1), and check face.IsTrimmed (use Curve.DivideByCount on trim curves or UV quad grid).",
                        "Sample grid corners face.PointAt(u, v), construct planar/bilinear panels via rg.Brep.CreateFromCornerPoints, skip cells fully outside trimmed boundary (PointFaceRelation.Exterior).",
                        "Build mullions along UV grid edges using rg.Brep.CreatePipe or Sweeps on 'Facade::Mullions' and panels on 'Facade::Glass'."
                    },
                    Tags = new List<string> { "panel", "panelize", "facade", "curtain", "mullion", "diagrid", "uv", "subdivide", "grid", "glazing" },
                    MarkdownContent = "## Recipe: UV Panelization & Mullions\n- Always normalize U/V spacing against physical arc length at mid-domain (`face.IsoCurve(0, v_mid).GetLength()`) rather than guessing UV counts blindly.\n- For trimmed faces, verify each quad midpoint with `face.IsPointOnFace(u_mid, v_mid) != rg.PointFaceRelation.Exterior` before baking.\n- Separate panels (`Facade::Panels`) and framing (`Facade::Mullions`) into child layers with distinct colors."
                },
                new RhinoKnowledgeEntry
                {
                    Id = "builtin-rhino-layer-organization-bim",
                    Slug = "rhino-layer-organization-bim",
                    Title = "Organize Model into Hierarchical BIM Layers with UserText Metadata",
                    Summary = "Create Parent::Child architectural layers, assign objects cleanly, set ColorFromLayer, and tag BIM_Category/BIM_Level/BIM_Material UserText.",
                    WhenToUse = "When organizing messy geometry onto structured layers, naming elements, or tagging BIM UserText attributes for Revit handoff.",
                    TriggerPrompt = "Organize selected geometry into structured BIM layers and tag UserText attributes",
                    Ops = new List<string> { "inspect_rhino_selection", "create_layer", "set_layer", "set_user_text", "run_rhino_python" },
                    Steps = new List<string>
                    {
                        "Inspect current layers and object types/heights via inspect_rhino_selection.",
                        "Create hierarchical Parent::Child layers (e.g. 'Arch::Walls', 'Arch::Roofs', 'Arch::Slabs') without duplicating existing layer paths.",
                        "Assign layer indices and key-value UserText (Attributes.SetUserString) using doc.Objects.ModifyAttributes."
                    },
                    Tags = new List<string> { "layer", "layers", "organize", "usertext", "bim", "tag", "metadata", "color", "rename", "hierarchy" },
                    MarkdownContent = "## Recipe: Hierarchical Layers & UserText\n- Check `doc.Layers.FindByFullPath(path, -1)` before creating layers; create missing parent layers sequentially when building `Parent::Child` paths.\n- Tag elements cleanly via `attr = obj.Attributes.Duplicate(); attr.LayerIndex = idx; attr.SetUserString('BIM_Category', cat); doc.Objects.ModifyAttributes(obj, attr, True)`.\n- Set `attr.ColorSource = rg.DocObjects.ObjectColorSource.ColorFromLayer` when unifying layer presentation."
                },
                new RhinoKnowledgeEntry
                {
                    Id = "builtin-rhino-clash-intersection-audit",
                    Slug = "rhino-clash-intersection-audit",
                    Title = "Spatial Clash Detection & Protrusion Audit Between Object Sets",
                    Summary = "Perform fast BoundingBox broad-phase pruning followed by exact BrepBrep intersection checks to report and isolate clashing pairs.",
                    WhenToUse = "When checking intersections, clashes, clearances, or protruding overlaps between two layers or sets of geometry.",
                    TriggerPrompt = "Check for 3D clashes between structural and architectural layers and mark intersections",
                    Ops = new List<string> { "inspect_rhino_selection", "check_intersections", "run_rhino_python" },
                    Steps = new List<string>
                    {
                        "Convert candidate objects to Brep and run broad-phase BoundingBox.Intersection(a_box, b_box) before exact geometry intersection.",
                        "Confirm true solid/surface overlap via rg.Intersect.Intersection.BrepBrep(a, b, tol) or CreateBooleanIntersection.",
                        "Summarize clashing pairs with GUIDs/names/layers and optionally place intersection curves on 'QA::Clashes'."
                    },
                    Tags = new List<string> { "clash", "intersection", "overlap", "protrusion", "audit", "qa", "clearance", "check", "conflict" },
                    MarkdownContent = "## Recipe: Broad-Phase + Exact Clash Check\n- Never run N x M `BrepBrep` without BoundingBox filtering first: `if not rg.BoundingBox.Intersection(boxA, boxB).IsValid: continue`.\n- Notice that mere face touching returns intersection curves without volume overlap; if checking solid intrusion, test `vol_breps = rg.Brep.CreateBooleanIntersection(a, b, tol)` and verify volume > `tol`.\n- Output intersection curves/markers to a dedicated `QA::Clashes` red layer for visual review."
                },
                new RhinoKnowledgeEntry
                {
                    Id = "builtin-rhino-unit-tolerance-safety",
                    Slug = "rhino-unit-tolerance-safety",
                    Title = "Pitfall: Always Scale Dimensions to doc.ModelUnitSystem & ModelAbsoluteTolerance",
                    Summary = "Avoid 1000x scale errors (mm vs meters vs feet) by reading document units and tolerance before generating dimensions, margins, or offsets.",
                    WhenToUse = "Whenever creating geometry, offsetting curves/surfaces, or passing BoundingBox/Boolean tolerances in any Rhino document.",
                    TriggerPrompt = "Verify active Rhino document units and scale clearances appropriately",
                    Ops = new List<string> { "inspect_rhino_scene", "inspect_rhino_selection", "run_rhino_python" },
                    Steps = new List<string>
                    {
                        "Read doc.ModelUnitSystem (Millimeters vs Meters vs Feet/Inches) and doc.ModelAbsoluteTolerance.",
                        "Compute scale factor via Rhino.RhinoMath.UnitScale(Rhino.UnitSystem.Meters, doc.ModelUnitSystem) in scripts."
                    },
                    Tags = new List<string> { "units", "millimeters", "meters", "feet", "inches", "tolerance", "scale", "pitfall", "margin", "offset" },
                    MarkdownContent = "## API Pitfall: Unit & Tolerance Scaling\n- Hardcoding `margin = 0.5` means `0.5 mm` in a Millimeters template vs `0.5 m` in a Meters template (1000x difference!).\n- In `run_rhino_python`, compute unit-aware distances dynamically: `m_to_doc = Rhino.RhinoMath.UnitScale(Rhino.UnitSystem.Meters, doc.ModelUnitSystem)` and `tol = doc.ModelAbsoluteTolerance`.\n- Use `max(tol, 1e-4)` for geometric booleans and splits."
                },
                new RhinoKnowledgeEntry
                {
                    Id = "builtin-rhino-site-setback-massing",
                    Slug = "rhino-site-setback-massing",
                    Title = "Generate Setback-Compliant Site Envelope & Gross Floor Area Check",
                    Summary = "Verify closed planar boundary curve orientation (CCW in WorldXY), apply inward setback offset cleanly, extrude floors, and compute total GFA.",
                    WhenToUse = "When offsetting site boundaries inward for setbacks, building zoning envelopes, or computing gross floor area (GFA).",
                    TriggerPrompt = "Offset selected site boundary inward by setback distance and extrude zoning massing with GFA readout",
                    Ops = new List<string> { "inspect_rhino_selection", "run_rhino_python" },
                    Steps = new List<string>
                    {
                        "Verify closed planar curve and enforce WorldXY counter-clockwise orientation before offsetting inward.",
                        "Offset via curve.Offset(rg.Plane.WorldXY, -setback, tol, rg.CurveOffsetCornerStyle.Sharp) — check sign against area change!",
                        "Measure AreaMassProperties.Compute(buildable).Area and extrude to floor heights."
                    },
                    Tags = new List<string> { "setback", "site", "offset", "curve", "zoning", "envelope", "massing", "gfa", "area", "footprint" },
                    MarkdownContent = "## Recipe: Guaranteed Inward Setback Offset\n- Rhino's `curve.Offset(plane, distance, ...)` offsets outward or inward depending on clockwise vs counter-clockwise curve orientation!\n- Never guess the sign blindly: compute both `+d` and `-d` (or check `rg.AreaMassProperties.Compute(res).Area < original_area`) to guarantee an **inward** setback regardless of how the user drew the site boundary."
                },
                new RhinoKnowledgeEntry
                {
                    Id = "builtin-rhino-section-plan-extraction",
                    Slug = "rhino-section-plan-extraction",
                    Title = "Extract Clean 2D Floor Plan & Section Cuts from 3D Geometry",
                    Summary = "Intersect 3D Breps/Extrusions with horizontal/vertical cutting planes, join curve loops, and place onto dedicated Drawing layers.",
                    WhenToUse = "When extracting 2D plan cuts, elevation sections, or silhouette profiles from a 3D Rhino model.",
                    TriggerPrompt = "Generate clean 2D horizontal plan cut at Z=1.2m onto Drawings::Plan layer",
                    Ops = new List<string> { "inspect_rhino_selection", "run_rhino_python" },
                    Steps = new List<string>
                    {
                        "Define cut plane (e.g. rg.Plane(rg.Point3d(0,0,cut_z), rg.Vector3d.ZAxis)).",
                        "Intersect all visible Breps/Extrusions via rg.Intersect.Intersection.BrepPlane(brep, plane, tol).",
                        "Join coplanar curves and bake onto 'Drawings::Plan' with crisp linework colors."
                    },
                    Tags = new List<string> { "section", "plan", "cut", "2d", "drawing", "elevation", "plane", "brepplane", "silhouette" },
                    MarkdownContent = "## Recipe: Clean 2D Section & Plan Cuts\n- Convert Extrusions via `.ToBrep()`, then run `ok, crvs, pts = rg.Intersect.Intersection.BrepPlane(brep, cut_plane, tol)`.\n- Join fragmented intersection loops using `rg.Curve.JoinCurves(all_crvs, tol)`.\n- Place output onto a dedicated `Drawings::Plan` or `Drawings::Section` layer without mutating the 3D source geometry."
                },
                new RhinoKnowledgeEntry
                {
                    Id = "builtin-rhino-replace-preserve-attributes",
                    Slug = "rhino-replace-preserve-attributes",
                    Title = "Pitfall: Preserve Layer, Name, Color & UserText When Replacing Geometry",
                    Summary = "Always clone original ObjectAttributes or use doc.Objects.Replace when updating existing geometry so BIM metadata and layer assignments are never lost.",
                    WhenToUse = "Whenever trimming, splitting, healing, offsetting, or rebuilding existing RhinoDoc objects in place.",
                    TriggerPrompt = "Update selected geometry in place while preserving layers, names, and UserText",
                    Ops = new List<string> { "run_rhino_python" },
                    Steps = new List<string>
                    {
                        "For 1-to-1 replacement, use doc.Objects.Replace(obj.Id, new_brep) which automatically keeps Attributes.",
                        "For 1-to-many replacements (split producing multiple pieces), duplicate obj.Attributes, add each piece with dup_attr, then doc.Objects.Delete(obj, True)."
                    },
                    Tags = new List<string> { "replace", "attributes", "preserve", "layer", "name", "usertext", "delete", "pitfall", "metadata" },
                    MarkdownContent = "## API Pitfall: Don't Lose Object Attributes on Replace\n- Calling `doc.Objects.AddBrep(new_b)` without attributes drops the new object onto the active layer and strips names, colors, materials, and UserText!\n- For 1-to-1 updates (e.g. trimmed wall): prefer `doc.Objects.Replace(orig_obj.Id, new_brep)`.\n- For 1-to-many splits: `attr = orig_obj.Attributes.Duplicate(); doc.Objects.AddBrep(part, attr)` and finish with `doc.Objects.Delete(orig_obj, True)`."
                },
                new RhinoKnowledgeEntry
                {
                    Id = "builtin-rhino-block-instances-handling",
                    Slug = "rhino-block-instances-handling",
                    Title = "Pitfall: Inspect & Transform Block Instances (InstanceObject) Safely",
                    Summary = "Access block sub-geometry with InstanceXform transforms without silently exploding block definitions unless explicitly requested.",
                    WhenToUse = "When inspecting, measuring, clashing, or trimming models containing Rhino Block instances (InstanceReference).",
                    TriggerPrompt = "Inspect nested geometry and world bounds inside selected Block instances",
                    Ops = new List<string> { "inspect_rhino_selection", "run_rhino_python", "ask_user_options" },
                    Steps = new List<string>
                    {
                        "Check isinstance(obj, rg.DocObjects.InstanceObject); read inst.GetSubObjects() and apply inst.InstanceXform to duplicate geometry for measurement.",
                        "If Boolean/trim modification requires exploding blocks, ask or warn before converting instances into independent Breps."
                    },
                    Tags = new List<string> { "block", "instance", "instancereference", "xform", "explode", "nested", "pitfall", "transform" },
                    MarkdownContent = "## API Pitfall: Block Instances (`InstanceReference`)\n- An `InstanceObject`'s raw `Geometry` only stores a reference point + transform — `.ToBrep()` returns `None`!\n- Read world-space sub-geometry cleanly: `for sub in inst_obj.GetSubObjects(): g = sub.Geometry.Duplicate(); g.Transform(inst_obj.InstanceXform)`.\n- Never silently explode all blocks in the document; if a trim/split requires baking block instances into editable Breps, clone the transformed geometry or ask the user via `ask_user_options`."
                },
                new RhinoKnowledgeEntry
                {
                    Id = "builtin-rhino-gh-datatree-pitfalls",
                    Slug = "rhino-gh-datatree-pitfalls",
                    Title = "Grasshopper Data Tree Matching Rules (Graft, Simplify, Flatten)",
                    Summary = "Prevent N x M list explosion or mismatched branches in Grasshopper definitions by grafting/simplifying deliberately before wiring.",
                    WhenToUse = "When building or fixing Grasshopper definitions involving multiple branches, grids, attractors, lofts, or pairwise intersections.",
                    TriggerPrompt = "Fix Grasshopper Data Tree branch mismatch between curve inputs and loft/boolean components",
                    Ops = new List<string> { "gh_graph" },
                    Steps = new List<string>
                    {
                        "Simplify mismatched path depths before pairwise Merge or Loft operations.",
                        "Graft the list side only when performing 1-to-many operations per item (e.g., Divide Curve -> Loft cross-sections vs rails).",
                        "Reserve Flatten for final Solid Union / Join / Preview consolidation."
                    },
                    Tags = new List<string> { "grasshopper", "datatree", "graft", "flatten", "simplify", "branch", "path", "loft", "wire", "mismatch" },
                    MarkdownContent = "## Grasshopper Data Tree Rules\n- **Longest List trap**: Wiring `{0;0}` (10 points) into `{0}` (5 vectors) applies item-to-item with the last vector repeated 5 times — Graft both sides for per-row grids or Simplify path depths first.\n- **Loft direction**: Profile curves per loft must live on the **same branch**; multiple separate lofts require each loft's profile list on its own `{0;i}` branch.\n- Never Flatten mid-definition unless merging everything into a single collection."
                },
                new RhinoKnowledgeEntry
                {
                    Id = "builtin-rhino-viewport-camera-framing",
                    Slug = "rhino-viewport-camera-framing",
                    Title = "Frame Modified Scene Cleanly & Update Display Mode",
                    Summary = "Set appropriate shaded/arctic/rendered display mode, zoom extents or selected objects smoothly, and trigger doc.Views.Redraw().",
                    WhenToUse = "After creating multi-part massing, finishing a geometry edit, or setting up presentation views in Rhino.",
                    TriggerPrompt = "Switch viewport to Arctic mode and zoom extents cleanly",
                    Ops = new List<string> { "set_display_mode", "zoom", "set_view" },
                    Steps = new List<string>
                    {
                        "Call set_display_mode (Shaded / Arctic / Ghosted / Rendered) as appropriate.",
                        "Call zoom {'scope':'extents'} or {'scope':'selected'} so the user sees results immediately."
                    },
                    Tags = new List<string> { "viewport", "camera", "zoom", "extents", "display", "shaded", "arctic", "rendered", "perspective", "redraw" },
                    MarkdownContent = "## Recipe: Clean Viewport Framing\n- Use `execute_rhino_ops` (`set_view`, `set_display_mode`, `zoom`) rather than heavy scripts for view adjustments.\n- In `run_rhino_python`, always end mutations with `doc.Views.Redraw()` so Rhino updates immediately before post-build verification runs."
                },
                new RhinoKnowledgeEntry
                {
                    Id = "builtin-rhino-rhinoinside-revit-handoff",
                    Slug = "rhino-rhinoinside-revit-handoff",
                    Title = "Prepare Solid Rhino Breps for Clean Rhino.Inside.Revit / Revit DirectShape Transfer",
                    Summary = "Ensure Breps are closed solids with outward normals, merged coplanar faces, zero naked edges, and clear BIM UserText before Revit transfer.",
                    WhenToUse = "When preparing Rhino massing, roofs, or custom families for Rhino.Inside.Revit, Revit DirectShape, or Archie solid conversion.",
                    TriggerPrompt = "Audit and clean selected Rhino geometry for lossless Revit DirectShape transfer",
                    Ops = new List<string> { "inspect_rhino_selection", "run_rhino_python" },
                    Steps = new List<string>
                    {
                        "Convert Extrusions to Brep, JoinBreps, CapPlanarHoles, MergeCoplanarFaces, and orient SolidOrientation outward.",
                        "Eliminate sliver/micro edges smaller than 1/16 inch (~1.6mm) via MergeAllCoplanarFaces or ShrinkFaces.",
                        "Verify IsValid and IsSolid == True; tag BIM_Category and BIM_Level UserText."
                    },
                    Tags = new List<string> { "revit", "rhino.inside", "rir", "directshape", "transfer", "export", "solid", "clean", "sliver", "handoff" },
                    MarkdownContent = "## Recipe: Clean Geometry for Revit / RiR\n- Revit rejects Rhino solids with edges shorter than ~1/32 inch (0.8 mm), open Breps, or self-intersecting faces.\n- Before exporting/transferring: convert Extrusions with `.ToBrep()`, run `b.CapPlanarHoles(tol)`, `b.MergeCoplanarFaces(tol)`, `b.Faces.ShrinkFaces()`, and enforce outward orientation (`if b.IsSolid and b.SolidOrientation == rg.BrepSolidOrientation.Inward: b.Flip()`).\n- Report any remaining open Breps or short edges (`edge.GetLength() < short_edge_tol`) before sending to Revit."
                }
            };
        }
    }
}
