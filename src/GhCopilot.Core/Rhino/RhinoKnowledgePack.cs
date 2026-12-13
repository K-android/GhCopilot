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
        public string Library { get; set; } = string.Empty;
        public string Applicability { get; set; } = string.Empty;
        public string Summary { get; set; } = string.Empty;
        public string WhenToUse { get; set; } = string.Empty;
        public string TriggerPrompt { get; set; } = string.Empty;
        public List<string> Ops { get; set; } = new List<string>();
        public List<string> Steps { get; set; } = new List<string>();
        public List<string> Tags { get; set; } = new List<string>();
        public string MarkdownContent { get; set; } = string.Empty;
        public Dictionary<string, string> Files { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class RhinoSkillReadResult
    {
        public bool Ok { get; set; }
        public string Id { get; set; } = string.Empty;
        public string Slug { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Library { get; set; } = string.Empty;
        public string Path { get; set; } = "SKILL.md";
        public string Content { get; set; } = string.Empty;
        public List<string> AvailableFiles { get; set; } = new List<string>();
        public string Error { get; set; } = string.Empty;
    }

    /// <summary>
    /// Curated library of 18 battle-tested Starter recipes + 6 multi-file Mantis Pro skill bundles
    /// covering facade panelization, 2D drawings, CNC cut prep, Rhino.Inside.Revit, Grasshopper trees/GH2, and image-to-Rhino blockouts.
    /// </summary>
    public static class RhinoKnowledgePack
    {
        public const string StarterLibraryName = "Built-in Starter Pack";
        public const string MantisProLibraryName = "Mantis Pro Skills";

        private static readonly HashSet<string> StopWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "the", "and", "for", "with", "from", "this", "that", "into", "onto", "please", "can", "you",
            "rhino", "mantis", "make", "create", "all", "selected", "active", "model", "object", "objects",
            "using", "use", "run", "now", "here", "there", "some", "any", "our", "your", "how", "what"
        };

        private sealed class PreparedEntry
        {
            public RhinoKnowledgeEntry Entry { get; set; } = null!;
            public string NormTitle { get; set; } = string.Empty;
            public string NormTrigger { get; set; } = string.Empty;
            public string TitleText { get; set; } = string.Empty;
            public string MetaText { get; set; } = string.Empty;
            public string BodyText { get; set; } = string.Empty;
            public HashSet<string> TitleTokens { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public HashSet<string> MetaTokens { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public HashSet<string> BodyTokens { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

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

            string normQuery = NormalizeSearchText(queryPrompt!);
            var prepared = new List<PreparedEntry>(All.Count);
            foreach (RhinoKnowledgeEntry entry in All)
            {
                string normTitle = NormalizeSearchText(entry.Title);
                string normTrigger = NormalizeSearchText(entry.TriggerPrompt);
                string slugWords = (entry.Slug ?? entry.Id ?? string.Empty).Replace('-', ' ').Replace('_', ' ');
                string titleText = NormalizeSearchText($"{entry.Title} {entry.TriggerPrompt} {slugWords}");
                string metaText = NormalizeSearchText($"{entry.WhenToUse} {entry.Summary} {entry.Applicability} {string.Join(" ", entry.Tags)} {string.Join(" ", entry.Ops)}");
                string mdHead = entry.MarkdownContent.Length > 900 ? entry.MarkdownContent.Substring(0, 900) : entry.MarkdownContent;
                string bodyText = NormalizeSearchText(mdHead);

                prepared.Add(new PreparedEntry
                {
                    Entry = entry,
                    NormTitle = normTitle,
                    NormTrigger = normTrigger,
                    TitleText = titleText,
                    MetaText = metaText,
                    BodyText = bodyText,
                    TitleTokens = TokenizeNormalized(titleText),
                    MetaTokens = TokenizeNormalized(metaText),
                    BodyTokens = TokenizeNormalized(bodyText)
                });
            }

            int corpusSize = prepared.Count;
            double[] termIdfs = new double[queryTerms.Count];
            for (int i = 0; i < queryTerms.Count; i++)
            {
                string term = queryTerms[i];
                int df = 0;
                foreach (PreparedEntry p in prepared)
                {
                    if (ScoreTermMatch(term, p.TitleText, p.TitleTokens) > 0 ||
                        ScoreTermMatch(term, p.MetaText, p.MetaTokens) > 0 ||
                        ScoreTermMatch(term, p.BodyText, p.BodyTokens) > 0)
                    {
                        df++;
                    }
                }
                termIdfs[i] = 1.0 + Math.Log((double)(corpusSize + 1) / (df + 1));
            }

            var scored = new List<KeyValuePair<RhinoKnowledgeEntry, double>>();
            foreach (PreparedEntry item in prepared)
            {
                double lexicalScore = 0.0;
                int titleHits = 0;
                for (int i = 0; i < queryTerms.Count; i++)
                {
                    string term = queryTerms[i];
                    double titleMatch = ScoreTermMatch(term, item.TitleText, item.TitleTokens);
                    double metaMatch = ScoreTermMatch(term, item.MetaText, item.MetaTokens);
                    double bodyMatch = ScoreTermMatch(term, item.BodyText, item.BodyTokens);
                    double termScore = (titleMatch * 3.0) + (metaMatch * 1.5) + (bodyMatch * 0.5);
                    if (termScore <= 0.0) continue;
                    if (titleMatch > 0.0) titleHits++;
                    lexicalScore += termScore * termIdfs[i];
                }

                if (lexicalScore <= 0.0) continue;

                double score = lexicalScore;
                if (normQuery.Length >= 8)
                {
                    if (!string.IsNullOrEmpty(item.NormTitle) &&
                        (string.Equals(item.NormTitle, normQuery, StringComparison.Ordinal) ||
                         item.NormTitle.IndexOf(normQuery, StringComparison.Ordinal) >= 0 ||
                         normQuery.IndexOf(item.NormTitle, StringComparison.Ordinal) >= 0))
                    {
                        score += 6.0;
                    }
                    else if (!string.IsNullOrEmpty(item.NormTrigger) &&
                             (string.Equals(item.NormTrigger, normQuery, StringComparison.Ordinal) ||
                              item.NormTrigger.IndexOf(normQuery, StringComparison.Ordinal) >= 0 ||
                              normQuery.IndexOf(item.NormTrigger, StringComparison.Ordinal) >= 0))
                    {
                        score += 5.0;
                    }
                }

                if (titleHits > 0 && item.TitleTokens.Count > 0)
                {
                    score += ((double)titleHits / queryTerms.Count) * 3.0 + ((double)titleHits / Math.Max(1, item.TitleTokens.Count)) * 1.5;
                }

                scored.Add(new KeyValuePair<RhinoKnowledgeEntry, double>(item.Entry, score));
            }

            return scored
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key.Id, StringComparer.OrdinalIgnoreCase)
                .Take(topK)
                .Select(kv => kv.Key)
                .ToList();
        }

        public static RhinoSkillReadResult ReadSkillFile(string? slugOrId, string? relativePath = null)
        {
            string key = (slugOrId ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(key))
            {
                return new RhinoSkillReadResult { Ok = false, Error = "Provide a skill slug or id." };
            }

            RhinoKnowledgeEntry? match = All.FirstOrDefault(e =>
                string.Equals(e.Slug, key, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(e.Id, key, StringComparison.OrdinalIgnoreCase));

            if (match == null)
            {
                match = All.FirstOrDefault(e =>
                    (!string.IsNullOrEmpty(e.Slug) && e.Slug.IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0) ||
                    e.Id.IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    e.Title.IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0);
            }

            if (match == null)
            {
                return new RhinoSkillReadResult { Ok = false, Error = $"No Mantis knowledge skill matched '{key}'." };
            }

            var available = new List<string> { "SKILL.md" };
            if (match.Files != null)
            {
                foreach (string f in match.Files.Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    if (!string.Equals(f, "SKILL.md", StringComparison.OrdinalIgnoreCase))
                        available.Add(f);
                }
            }

            string reqPath = (relativePath ?? string.Empty).Replace('\\', '/').Trim().TrimStart('/');
            if (string.IsNullOrEmpty(reqPath) || string.Equals(reqPath, "SKILL.md", StringComparison.OrdinalIgnoreCase))
            {
                return new RhinoSkillReadResult
                {
                    Ok = true,
                    Id = match.Id,
                    Slug = match.Slug,
                    Title = match.Title,
                    Library = string.IsNullOrWhiteSpace(match.Library) ? StarterLibraryName : match.Library,
                    Path = "SKILL.md",
                    Content = match.MarkdownContent,
                    AvailableFiles = available
                };
            }

            if (match.Files != null)
            {
                if (match.Files.TryGetValue(reqPath, out string? exactContent))
                {
                    return new RhinoSkillReadResult
                    {
                        Ok = true,
                        Id = match.Id,
                        Slug = match.Slug,
                        Title = match.Title,
                        Library = string.IsNullOrWhiteSpace(match.Library) ? StarterLibraryName : match.Library,
                        Path = reqPath,
                        Content = exactContent,
                        AvailableFiles = available
                    };
                }

                string? fuzzyKey = match.Files.Keys.FirstOrDefault(k =>
                    k.EndsWith("/" + reqPath, StringComparison.OrdinalIgnoreCase) ||
                    k.IndexOf(reqPath, StringComparison.OrdinalIgnoreCase) >= 0);
                if (!string.IsNullOrEmpty(fuzzyKey))
                {
                    return new RhinoSkillReadResult
                    {
                        Ok = true,
                        Id = match.Id,
                        Slug = match.Slug,
                        Title = match.Title,
                        Library = string.IsNullOrWhiteSpace(match.Library) ? StarterLibraryName : match.Library,
                        Path = fuzzyKey!,
                        Content = match.Files[fuzzyKey!],
                        AvailableFiles = available
                    };
                }
            }

            return new RhinoSkillReadResult
            {
                Ok = false,
                Id = match.Id,
                Slug = match.Slug,
                Title = match.Title,
                Library = string.IsNullOrWhiteSpace(match.Library) ? StarterLibraryName : match.Library,
                AvailableFiles = available,
                Error = $"File '{reqPath}' not found inside skill '{match.Slug}'. Available: {string.Join(", ", available)}"
            };
        }

        public static string FormatForPrompt(IReadOnlyList<RhinoKnowledgeEntry>? entries)
        {
            if (entries == null || entries.Count == 0)
            {
                return string.Empty;
            }

            var sb = new StringBuilder();
            sb.AppendLine("[CURATED RHINO/GH RECIPES & PITFALLS — APPLY IF RELEVANT]:");
            bool hasBundledRefs = false;
            foreach (RhinoKnowledgeEntry entry in entries.Take(3))
            {
                string guide = (entry.MarkdownContent ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
                if (guide.Length > 420)
                {
                    guide = guide.Substring(0, 420) + "...";
                }
                string filesNote = string.Empty;
                if (entry.Files != null && entry.Files.Count > 0)
                {
                    hasBundledRefs = true;
                    filesNote = $" | files(slug={entry.Slug}): {string.Join(", ", entry.Files.Keys.Take(4))}";
                }
                sb.AppendLine($"- [{entry.Title}] when: {entry.WhenToUse} | guide: {guide}{filesNote}");
            }
            if (hasBundledRefs)
            {
                sb.AppendLine("Tip: Call read_knowledge_skill(slug, filePath) whenever you need a bundled reference recipe.");
            }
            return sb.ToString().TrimEnd();
        }

        /// <summary>
        /// Compact (~150-200 tokens) Turn-1 rule-only push summary for prompt-cache efficiency;
        /// agent calls read_knowledge_skill(slug) only when full code examples are required.
        /// </summary>
        public static string FormatCompactRulesForPrompt(IReadOnlyList<RhinoKnowledgeEntry>? entries, int maxEntries = 2)
        {
            if (entries == null || entries.Count == 0 || maxEntries <= 0)
                return string.Empty;

            var sb = new StringBuilder();
            sb.AppendLine("[MATCHED SKILL RULES — call read_knowledge_skill(slug) only for full code examples]:");
            foreach (RhinoKnowledgeEntry entry in entries.Take(maxEntries))
            {
                string ruleSummary = (entry.WhenToUse ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
                if (string.IsNullOrWhiteSpace(ruleSummary))
                    ruleSummary = (entry.MarkdownContent ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
                if (ruleSummary.Length > 180)
                    ruleSummary = ruleSummary.Substring(0, 180) + "...";
                sb.AppendLine($"- slug={entry.Slug} | {entry.Title}: {ruleSummary}");
            }
            return sb.ToString().TrimEnd();
        }

        private static string NormalizeSearchText(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            return Regex.Replace(text.ToLowerInvariant(), @"[^a-z0-9]+", " ").Trim();
        }

        private static HashSet<string> TokenizeNormalized(string normalizedField)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(normalizedField)) return set;
            foreach (string token in normalizedField.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (token.Length >= 3 && !StopWords.Contains(token))
                    set.Add(token);
            }
            return set;
        }

        private static double ScoreTermMatch(string term, string normalizedField, HashSet<string> fieldTokens)
        {
            if (string.IsNullOrEmpty(normalizedField) || string.IsNullOrEmpty(term)) return 0.0;
            if ((fieldTokens != null && fieldTokens.Contains(term)) ||
                (" " + normalizedField + " ").IndexOf(" " + term + " ", StringComparison.Ordinal) >= 0)
                return 1.0;
            if (term.Length > 4 && normalizedField.IndexOf(term.Substring(0, term.Length - 1), StringComparison.Ordinal) >= 0)
                return 0.65;
            if (normalizedField.IndexOf(term, StringComparison.Ordinal) >= 0)
                return 0.5;
            return 0.0;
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
                },

                // --- 6 Clean-Room Mantis Pro Multi-File Skill Bundles ---
                new RhinoKnowledgeEntry
                {
                    Id = "mantis-pro-facade-panelization",
                    Slug = "facade-panelization",
                    Library = MantisProLibraryName,
                    Applicability = "Rhino 7 / 8 / 9 + Grasshopper 1 — Curtain Walls, Cladding & Architectural Facades",
                    Title = "Facade Panelization, Perforations & Bay-Aligned Fins",
                    Summary = "Panelize verified trimmed/untrimmed wall and canopy surfaces using real physical dimensions, U/V outward normal checks, perforation gradients, and bay-aligned structural fins.",
                    WhenToUse = "When panelizing Rhino wall/facade surfaces, creating perforated rainscreens, or laying out mullion fins along curved or trimmed faces.",
                    TriggerPrompt = "Panelize selected facade surfaces with physical panel dimensions, perforation gradient, and bay-aligned fins",
                    Ops = new List<string> { "inspect_rhino_selection", "run_rhino_python", "read_knowledge_skill", "capture_rhino_viewport" },
                    Steps = new List<string>
                    {
                        "Inspect selected face GUIDs, document units, outward normal orientation, and trim loops before subdividing.",
                        "Load references/panels-and-perforations.md or references/fins-and-infill.md via read_knowledge_skill for exact RhinoCommon subdivision & trim clipping rules.",
                        "Verify zero invalid Breps and capture a framed viewport render to confirm panel seam alignment."
                    },
                    Tags = new List<string> { "facade", "panelize", "panelization", "perforation", "porosity", "fins", "cladding", "curtain", "mullion", "uv", "trim" },
                    MarkdownContent = "## Facade Panelization, Perforations & Fins\n- Always query verified face identities (`inspect_rhino_selection`) rather than assuming an axis-aligned bounding box.\n- Distinguish **physical pitch** (fixed panel module with explicit edge remainder) from **equal counts**.\n- Check `BrepFace.OrientationIsReversed` when offsetting or extruding outward panels.\n- Read bundled references with `read_knowledge_skill(slug='facade-panelization', filePath=...)`:\n  - `references/panels-and-perforations.md`\n  - `references/fins-and-infill.md`",
                    Files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["references/panels-and-perforations.md"] = "## Panels, Trim Clipping & Perforation Gradients\n1. Evaluate real arc-length curves along U (width) and V (height) iso-curves before stepping module intervals.\n2. Clip grid cells against trimmed outer + inner opening loops via `rg.Curve.CreateBooleanIntersection` or `rg.Brep.CreatePlanarBreps` on the local tangent frame.\n3. For porosity gradients, clamp aperture radius/slot width to leave a minimum web margin (>= 2x material thickness or explicit user joint minimum).\n4. Name panels sequentially (`Panel_R{row}_C{col}`) and attach source face GUID via `SetUserString(\"SourceFaceId\", ...)`.",
                        ["references/fins-and-infill.md"] = "## Bay-Aligned Fins & Sloped Boundaries\n1. Align vertical/cantilevered fins to structural grid planes (`Plane` normal along tangent X) rather than uniform UV chords on twisted faces.\n2. Intersect structural bay planes cleanly with `BrepFace.ToBrep()` using `rg.Intersect.Intersection.BrepPlane`, extending intersections past slab edges before trimming back to clear zone bounds.\n3. Check clear spacing and keep fin extrusion thickness strictly separate from mullion glazing bite."
                    }
                },
                new RhinoKnowledgeEntry
                {
                    Id = "mantis-pro-rhino-2d-drawings",
                    Slug = "rhino-2d-drawings",
                    Library = MantisProLibraryName,
                    Applicability = "Rhino 7 / 8 / 9 — Plans, Sections, Elevations, Make2D & Print Layouts",
                    Title = "Rhino 2D Drawings, Make2D, Sections & Layout Sheets",
                    Summary = "Generate associative 2D plans, elevations, sections, Make2D hidden-line drawings, and scaled PageViews/Details without mutating 3D source geometry.",
                    WhenToUse = "When creating Make2D projections, floor plan/section cuts, custom CPlanes, dimensioned layouts, or PDF print sheets in Rhino.",
                    TriggerPrompt = "Create scaled 2D plan and section drawings with Make2D layers and layout titleblocks",
                    Ops = new List<string> { "inspect_rhino_scene", "run_rhino_python", "read_knowledge_skill", "capture_rhino_viewport" },
                    Steps = new List<string>
                    {
                        "Keep 3D model objects untransformed at full real-world scale.",
                        "Read references/planes-views-linework.md for section planes/Make2D or references/layouts-dimensions-print.md for DetailViews, annotations, and PDF export.",
                        "Organize output onto explicit Visible/Hidden/SectionCut layers and verify framing visually."
                    },
                    Tags = new List<string> { "drawing", "drawings", "make2d", "section", "elevation", "plan", "layout", "cplane", "dimension", "pdf", "detail", "sheet" },
                    MarkdownContent = "## Rhino 2D Drawings & Layouts\n- Never scale or rotate the 3D source model to fit a sheet — scale belongs strictly on `DetailViewObject.DetailGeometry.SetScale(...)` inside a `RhinoPageView`.\n- Keep 4 contracts separate: **Source Model** (world 1:1), **Drawing Plane** (orthonormal frame), **CPlane** (construction aid only), and **Camera/Clipping View**.\n- Read bundled references with `read_knowledge_skill(slug='rhino-2d-drawings', filePath=...)`:\n  - `references/planes-views-linework.md`\n  - `references/layouts-dimensions-print.md`",
                    Files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["references/planes-views-linework.md"] = "## Drawing Planes, Clipping Sections & Make2D\n1. Define an explicit right-handed drawing plane (Origin, X=right, Y=up, Z=X x Y) for oblique facades or sections.\n2. Run `rg.HiddenLineDrawing.Compute(...)` with explicit `ViewportInfo` (Parallel projection looking down -Z of drawing plane) rather than mutating the interactive Perspective viewport.\n3. Route curves to dedicated sublayers (`Drawings::Plan::Cut`, `Drawings::Plan::Visible`, `Drawings::Plan::Hidden`) with distinct lineweights.",
                        ["references/layouts-dimensions-print.md"] = "## Layout Sheets, Detail Scales & Print Prep\n1. Create sheets via `doc.Views.AddPageView(name, widthMm, heightMm)` using active `PageUnitSystem`.\n2. Add detail viewports (`page.AddDetailView(...)`) in Model vs Paper scale (e.g., 1:100 or 1/4\"=1'-0\") and lock details after framing.\n3. Place dimensions in paper space when annotating layout sheets cleanly, or filter Model-space annotation styles so text height matches plotted scale."
                    }
                },
                new RhinoKnowledgeEntry
                {
                    Id = "mantis-pro-cnc-cut-parts",
                    Slug = "cnc-cut-parts",
                    Library = MantisProLibraryName,
                    Applicability = "Rhino 7 / 8 / 9 — CNC Routing, Laser/Waterjet Cutting & Developable Unrolls",
                    Title = "CNC & Laser Cut-Part Preparation, Unrolling & Nesting",
                    Summary = "Unroll developable panels or orient planar plates to World XY with separated Cut/Engrave layers, part labels, kerf vs clearance tracking, and sheet layout checks.",
                    WhenToUse = "When flattening/unrolling 3D panels or ribs for CNC routing, laser cutting, plasma/waterjet fabrication, or nested cut sheets.",
                    TriggerPrompt = "Unroll and prepare flat cut parts for CNC laser cutting with separated cut and engrave labels",
                    Ops = new List<string> { "inspect_rhino_selection", "run_rhino_python", "read_knowledge_skill", "capture_rhino_viewport" },
                    Steps = new List<string>
                    {
                        "Classify each source part as planar, developable/unrollable (Gaussian curvature ~ 0), or doubly-curved before flattening.",
                        "Read references/flat-patterns-labels.md and references/cnc-fit-release.md via read_knowledge_skill.",
                        "Separate outer Cut contours, inner Cutouts, and single-stroke Engrave labels onto explicit fabrication layers without altering 3D source assemblies."
                    },
                    Tags = new List<string> { "cnc", "laser", "fabrication", "unroll", "nesting", "kerf", "cut", "engrave", "flat", "pattern", "dogbone", "sheet" },
                    MarkdownContent = "## CNC & Laser Cut-Part Preparation\n- Separate **model tolerance** (`doc.ModelAbsoluteTolerance`), **assembly fit clearance**, and **cutter/kerf compensation** — never silently mix or invent missing machining parameters.\n- Refuse unrolling doubly-curved faces (`rg.Unroller` distortion above tolerance) as rigid sheet metal without flagging them explicitly.\n- Read bundled references with `read_knowledge_skill(slug='cnc-cut-parts', filePath=...)`:\n  - `references/flat-patterns-labels.md`\n  - `references/cnc-fit-release.md`",
                    Files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["references/flat-patterns-labels.md"] = "## Planar Transforms, Developable Unrolling & Part Labels\n1. For planar Breps, orient via `Transform.PlaneToPlane(localPlane, Plane.WorldXY)` so Z=0.\n2. For single-curved developables, use `rg.Unroller(brep)` with following curves/dots; verify area drift (`|area_flat - area_3d| / area_3d < 0.005`).\n3. Verify engraving text fits inside the flat part's safe interior margin (away from kerf edge by >= 3 mm) and keep source GUID + PartTag in `UserStrings`.",
                        ["references/cnc-fit-release.md"] = "## CNC Fit Relief, Corner Check & Release Checklist\n1. Join segmented outer profiles into single closed PolyCurves (`Curve.JoinCurves`) and check `IsClosed && IsPlanar`.\n2. Check internal slot corners against user-supplied cutter diameter (warn where sharp internal corners need dogbone/T-bone relief).\n3. Arrange parts onto declared stock sheet rectangles (`Fab::Sheet_01::Cut_Outer`, `Fab::Sheet_01::Cut_Inner`, `Fab::Sheet_01::Engrave_Labels`) with explicit inter-part web spacing."
                    }
                },
                new RhinoKnowledgeEntry
                {
                    Id = "mantis-pro-rhino-inside-revit",
                    Slug = "rhino-inside-revit",
                    Library = MantisProLibraryName,
                    Applicability = "Rhino.Inside.Revit + Grasshopper 1 (GH1)",
                    Title = "Rhino.Inside.Revit (GH1) Workflow, Units & Element Tracking",
                    Summary = "Operate safely inside Rhino.Inside.Revit using native GH1 RiR components, explicit host verification, decimal-feet awareness, and non-destructive element tracking.",
                    WhenToUse = "When building or debugging Rhino.Inside.Revit (RiR) definitions or syncing Rhino/Grasshopper geometry and parameters into an open Revit model.",
                    TriggerPrompt = "Work safely with Revit elements and parameters from Grasshopper hosted in Rhino.Inside.Revit",
                    Ops = new List<string> { "inspect_rhino_scene", "inspect_bim_sync_state", "navigate_grasshopper_canvas", "read_knowledge_skill" },
                    Steps = new List<string>
                    {
                        "Confirm host is Rhino.Inside.Revit and use GH1 (GH2 preview does not establish RiR support).",
                        "Read references/rir-elements-and-tracking.md and references/rir-transactions-and-units.md before mutating Revit elements.",
                        "Verify levels/categories read-only first, then execute tracked creation or hand off native Revit API edits via Archie when needed."
                    },
                    Tags = new List<string> { "rhino.inside", "rir", "revit", "tracking", "directshape", "levels", "categories", "gh1", "transaction", "worksharing" },
                    MarkdownContent = "## Rhino.Inside.Revit (GH1) Playbook\n- Always verify Rhino is hosted inside the intended Revit project (`host` contains `Revit` / `Rhino.Inside`) and keep RiR workflows in **GH1**.\n- Start with a read-only discovery step (active document, Levels, Categories) before running any Revit-writing components.\n- Read bundled references with `read_knowledge_skill(slug='rhino-inside-revit', filePath=...)`:\n  - `references/rir-elements-and-tracking.md`\n  - `references/rir-transactions-and-units.md`",
                    Files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["references/rir-elements-and-tracking.md"] = "## Native RiR Discovery & Element Tracking\n1. Query Revit elements read-only via RiR Category Filter -> Query Elements / Element Parameter before modifying anything.\n2. Preserve RiR **Tracking Mode** (`Replace` vs `Append` vs `Disabled`) intentionally so canvas recomputations do not duplicate Revit elements or destroy downstream tags.\n3. Never try to edit elements from linked Revit models directly (`RevitLinkInstance` is read-only).",
                        ["references/rir-transactions-and-units.md"] = "## Units, Geometry Tolerance & Transaction Safety\n1. Rhino coordinates follow `RhinoDoc.ModelUnitSystem`, while Revit internal API values are always decimal feet (RiR native components auto-convert when using GH1 `RhinoInside.Revit.GH` components, but raw Python scripts must multiply/divide via `UnitUtils.ConvertToInternalUnits`).\n2. Keep Rhino solids clean: >= 1 mm minimum edge length, closed manifold Breps, outward normals.\n3. If a transaction or worksharing checkout error occurs, stop and inspect checked-out owner before retrying."
                    }
                },
                new RhinoKnowledgeEntry
                {
                    Id = "mantis-pro-grasshopper-authoring",
                    Slug = "grasshopper-authoring",
                    Library = MantisProLibraryName,
                    Applicability = "Grasshopper 1 & Grasshopper 2 (Rhino 7 / 8 / 9)",
                    Title = "Grasshopper Authoring, Data Trees, GH1/GH2 & Canvas Hygiene",
                    Summary = "Guide clean Grasshopper graph construction, Data Tree matching, Python geometry input type hints, GH1 vs GH2 differences, and post-solve canvas cleanup & visual capture.",
                    WhenToUse = "When authoring Grasshopper graphs, debugging Python/C# script inputs, resolving Data Tree mismatches, organizing GH zones/doors, or handling GH2 definitions.",
                    TriggerPrompt = "Author clean Grasshopper definition with proper data trees, Python type hints, zone organization, and canvas capture",
                    Ops = new List<string> { "organize_grasshopper_canvas", "navigate_grasshopper_canvas", "capture_grasshopper_canvas", "read_knowledge_skill" },
                    Steps = new List<string>
                    {
                        "Inspect active GH groups/doors first with navigate_grasshopper_canvas(action='inspect').",
                        "Load bundled references via read_knowledge_skill(slug='grasshopper-authoring', filePath=...) when dealing with complex trees, Python inputs, or GH2.",
                        "After solving, organize into clean stage groups/doors and verify visually with capture_grasshopper_canvas."
                    },
                    Tags = new List<string> { "grasshopper", "gh1", "gh2", "canvas", "datatree", "python", "typehint", "groups", "doors", "zones", "organize" },
                    MarkdownContent = "## Grasshopper Authoring & Canvas Hygiene\n- Sequence changes cleanly: **Inspect canvas map → Apply / Author → Solve & read runtime messages → Organize groups/doors → Capture canvas/viewport**.\n- Read bundled references with `read_knowledge_skill(slug='grasshopper-authoring', filePath=...)`:\n  - `references/canvas-and-data-trees.md`\n  - `references/gh1-vs-gh2-and-python-inputs.md`\n  - `references/verification-and-cleanup.md`",
                    Files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["references/canvas-and-data-trees.md"] = "## Canvas Topology & Data Tree Rules\n- Keep clear left-to-right stage columns: `01 Inputs` -> `02 Reference/Planes` -> `03 Core Geometry` -> `04 Fabrication/Analysis` -> `05 Bake/Outputs`.\n- Use `Data` forwarding parameters as named Entry/Exit stage doors rather than dragging long diagonal spaghetti wires across groups.\n- When pairwise matching two trees, match branch counts and depths via Simplify / Graft / Shift Paths rather than relying on accidental longest-list repetition.",
                        ["references/gh1-vs-gh2-and-python-inputs.md"] = "## GH1 vs GH2 & Python Geometry Input Hints\n- In GH1 Python scripts (`GhPython` or Rhino 8 Script Editor), set explicit **Type Hints** (`Curve`, `Brep`, `Surface`, `Point3d`, `Vector3d`) and **Item / List / Tree Access** on inputs so raw `Guid`s do not fail geometry methods like `.PointAtStart` or `.IsSolid`.\n- Guard empty/null branches cleanly (`if not x or not getattr(x, 'IsValid', True): return None`).\n- Grasshopper 2 (`.ghz`) uses separate assemblies/APIs and does NOT host Rhino.Inside.Revit yet; verify host version before opening `.ghz`.",
                        ["references/verification-and-cleanup.md"] = "## Post-Solve Verification & Canvas Capture\n- Never claim a Grasshopper definition solved cleanly without reading post-solve component `RuntimeMessages` (Warnings/Errors) and output counts.\n- Call `capture_grasshopper_canvas` to visually confirm legible spacing, readable group headers, zero overlapping nodes, and clean corridor wires."
                    }
                },
                new RhinoKnowledgeEntry
                {
                    Id = "mantis-pro-image-to-rhino",
                    Slug = "image-to-rhino",
                    Library = MantisProLibraryName,
                    Applicability = "Rhino 7 / 8 / 9 — Reference Image to Editable 3D Blockout",
                    Title = "Image-to-Rhino Editable Blockout Spec & Visual Iteration",
                    Summary = "Reconstruct an isolated hard-surface object from a reference image into editable Rhino primitives (box, cylinder, sphere, cone, pipe) via a validated JSON blockout spec and visual viewport checks.",
                    WhenToUse = "When the user attaches a reference photo/sketch and asks to model, block out, or reconstruct that object in Rhino as editable primitives.",
                    TriggerPrompt = "Build an editable 3D Rhino blockout model from the attached reference image",
                    Ops = new List<string> { "build_from_image_spec", "capture_rhino_viewport", "read_knowledge_skill", "ask_user_options" },
                    Steps = new List<string>
                    {
                        "Inspect the attached reference image; if no image is provided, ask the user to attach one or use ask_user_options.",
                        "State clearly whether dimensions are proportional proxy (e.g. normalized max extent ~10 units) or user-dimensioned.",
                        "Call read_knowledge_skill(slug='image-to-rhino', filePath='references/blockout-spec-schema.md') and construct components via build_from_image_spec.",
                        "Capture framed_objects + current viewport renders (max 2 refinement loops) to verify silhouette, proportions, and alignment."
                    },
                    Tags = new List<string> { "image", "photo", "picture", "reference", "sketch", "blockout", "reconstruct", "primitive", "proxy", "product" },
                    MarkdownContent = "## Image-to-Rhino Editable Blockout Workflow\n- Supports one isolated hard-surface subject decomposed into `box`, `cylinder`, `sphere`, `cone`, and `pipe` primitives using **absolute transforms** (`parent` is metadata only).\n- Never fabricate manufacturing tolerances from a photograph; state proportional proxy vs user-given overall dimensions clearly.\n- Limit visual refinement iterations to **2 passes** using `capture_rhino_viewport(mode='framed_objects')`.\n- Read `references/blockout-spec-schema.md` via `read_knowledge_skill(slug='image-to-rhino', filePath='references/blockout-spec-schema.md')` before calling `build_from_image_spec`.",
                    Files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["references/blockout-spec-schema.md"] = "## ImageBlockoutSpec JSON Schema\nPass this JSON to `build_from_image_spec(specJson=...)`:\n```json\n{\n  \"name\": \"TableLamp\",\n  \"units\": \"Meters\",\n  \"dimensionMode\": \"proportional_proxy\",\n  \"targetMaxDimension\": 1.0,\n  \"components\": [\n    { \"id\": \"base\", \"kind\": \"cylinder\", \"origin\": [0,0,0], \"radius\": 0.14, \"height\": 0.03, \"layer\": \"Base\", \"color\": [60,65,75] },\n    { \"id\": \"stem\", \"kind\": \"pipe\", \"parent\": \"base\", \"radius\": 0.015, \"points\": [[0,0,0.03],[0,0,0.45],[0.18,0,0.52]], \"layer\": \"Frame\" },\n    { \"id\": \"shade\", \"kind\": \"cone\", \"parent\": \"stem\", \"origin\": [0.18,0,0.52], \"normal\": [0,0,-1], \"radius\": 0.16, \"height\": 0.18, \"layer\": \"Shade\" }\n  ]\n}\n```\nRules:\n- `kind`: `box` (`size:[w,d,h]`), `cylinder`/`cone` (`origin`, `radius`, `height`, optional `normal`), `sphere` (`center`, `radius`), `pipe` (`points:[[x,y,z],...]`, `radius`, optional `radius2`).\n- Every component uses world coordinates (`parent` tags `ImageSpec_Parent` UserText only)."
                    }
                }
            };
        }
    }
}
