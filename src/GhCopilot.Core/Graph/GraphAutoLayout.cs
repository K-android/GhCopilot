using System;
using System.Collections.Generic;
using System.Linq;

namespace GhCopilot.Core.Graph
{
    /// <summary>
    /// Assigns non-overlapping left-to-right canvas coordinates using topological DAG layering
    /// and barycenter ordering to minimize wire crossings on complex definitions.
    /// </summary>
    public static class GraphAutoLayout
    {
        public static bool NeedsAutoLayout(GraphSpec spec)
        {
            if (spec is null || spec.Nodes.Count <= 1)
            {
                return false;
            }

            bool allOrigin = spec.Nodes.All(n => Math.Abs(n.X) < 1f && Math.Abs(n.Y) < 1f);
            if (allOrigin)
            {
                return true;
            }

            for (int i = 0; i < spec.Nodes.Count; i++)
            {
                for (int j = i + 1; j < spec.Nodes.Count; j++)
                {
                    float dx = Math.Abs(spec.Nodes[i].X - spec.Nodes[j].X);
                    float dy = Math.Abs(spec.Nodes[i].Y - spec.Nodes[j].Y);
                    if (dx < 60f && dy < 60f)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        public static void ApplyLayeredLayout(
            GraphSpec spec,
            float anchorX = 160f,
            float anchorY = 180f,
            float columnSpacing = 220f,
            float rowSpacing = 95f)
        {
            if (spec is null)
            {
                throw new ArgumentNullException(nameof(spec));
            }

            if (spec.Nodes.Count == 0)
            {
                return;
            }

            var nodesById = new Dictionary<string, NodeSpec>(StringComparer.Ordinal);
            var originalOrder = new Dictionary<string, int>(StringComparer.Ordinal);
            var incoming = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var outgoing = new Dictionary<string, List<string>>(StringComparer.Ordinal);

            for (int i = 0; i < spec.Nodes.Count; i++)
            {
                NodeSpec node = spec.Nodes[i];
                if (!string.IsNullOrWhiteSpace(node.Id) && !nodesById.ContainsKey(node.Id))
                {
                    nodesById[node.Id] = node;
                    originalOrder[node.Id] = i;
                    incoming[node.Id] = new List<string>();
                    outgoing[node.Id] = new List<string>();
                }
            }

            foreach (WireSpec wire in spec.Wires)
            {
                if (nodesById.ContainsKey(wire.FromNode) &&
                    nodesById.ContainsKey(wire.ToNode) &&
                    !string.Equals(wire.FromNode, wire.ToNode, StringComparison.Ordinal))
                {
                    outgoing[wire.FromNode].Add(wire.ToNode);
                    incoming[wire.ToNode].Add(wire.FromNode);
                }
            }

            // Compute topological layer using Kahn-style longest-path propagation, bounded against cycles.
            var layers = new Dictionary<string, int>(StringComparer.Ordinal);
            var inDegree = new Dictionary<string, int>(StringComparer.Ordinal);
            var queue = new Queue<string>();

            foreach (string id in nodesById.Keys)
            {
                layers[id] = 0;
                inDegree[id] = incoming[id].Count;
                if (inDegree[id] == 0)
                {
                    queue.Enqueue(id);
                }
            }

            int visitedCount = 0;
            while (queue.Count > 0 && visitedCount <= nodesById.Count * 2)
            {
                string current = queue.Dequeue();
                visitedCount++;
                int nextLayer = layers[current] + 1;

                foreach (string target in outgoing[current])
                {
                    if (nextLayer > layers[target] && nextLayer <= nodesById.Count)
                    {
                        layers[target] = nextLayer;
                    }

                    inDegree[target]--;
                    if (inDegree[target] == 0)
                    {
                        queue.Enqueue(target);
                    }
                }
            }

            int maxLayer = layers.Values.Count > 0 ? layers.Values.Max() : 0;
            var byLayer = new Dictionary<int, List<NodeSpec>>();
            for (int l = 0; l <= maxLayer; l++)
            {
                byLayer[l] = new List<NodeSpec>();
            }

            foreach (NodeSpec node in spec.Nodes)
            {
                int layer = (!string.IsNullOrWhiteSpace(node.Id) && layers.TryGetValue(node.Id, out int l)) ? l : 0;
                byLayer[layer].Add(node);
            }

            // Order layer 0 by original Y (then original index), then each subsequent layer by upstream barycenter Y.
            var assignedY = new Dictionary<string, float>(StringComparer.Ordinal);

            if (byLayer.TryGetValue(0, out List<NodeSpec>? layer0))
            {
                List<NodeSpec> ordered0 = layer0
                    .OrderBy(n => n.Y)
                    .ThenBy(n => originalOrder.TryGetValue(n.Id, out int idx) ? idx : 0)
                    .ToList();

                for (int i = 0; i < ordered0.Count; i++)
                {
                    ordered0[i].X = anchorX;
                    ordered0[i].Y = anchorY + i * rowSpacing;
                    assignedY[ordered0[i].Id] = ordered0[i].Y;
                }
            }

            for (int l = 1; l <= maxLayer; l++)
            {
                List<NodeSpec> layerNodes = byLayer[l];
                if (layerNodes.Count == 0)
                {
                    continue;
                }

                List<NodeSpec> ordered = layerNodes
                    .OrderBy(n => ComputeBarycenterY(n, incoming, assignedY))
                    .ThenBy(n => originalOrder.TryGetValue(n.Id, out int idx) ? idx : 0)
                    .ToList();

                for (int i = 0; i < ordered.Count; i++)
                {
                    ordered[i].X = anchorX + l * columnSpacing;
                    ordered[i].Y = anchorY + i * rowSpacing;
                    assignedY[ordered[i].Id] = ordered[i].Y;
                }
            }
        }

        private static float ComputeBarycenterY(
            NodeSpec node,
            Dictionary<string, List<string>> incoming,
            Dictionary<string, float> assignedY)
        {
            if (string.IsNullOrWhiteSpace(node.Id) || !incoming.TryGetValue(node.Id, out List<string>? parents) || parents.Count == 0)
            {
                return node.Y;
            }

            float sum = 0f;
            int count = 0;
            foreach (string parentId in parents)
            {
                if (assignedY.TryGetValue(parentId, out float py))
                {
                    sum += py;
                    count++;
                }
            }

            return count > 0 ? sum / count : node.Y;
        }

        public static bool ApplyZoneBoundedLayout(
            GraphSpec spec,
            CanvasZoneBounds zone,
            IReadOnlyList<(float X, float Y)>? existingNodes,
            out string? note)
        {
            note = null;
            if (spec is null) throw new ArgumentNullException(nameof(spec));
            if (zone is null || zone.Width <= 20f || zone.Height <= 20f || spec.Nodes.Count == 0)
            {
                return false;
            }

            float minX = zone.X + 26f;
            float maxX = Math.Max(minX, zone.X + zone.Width - 26f);
            float minY = zone.Y + 30f;
            float maxY = Math.Max(minY, zone.Y + zone.Height - 24f);
            float availW = Math.Max(40f, maxX - minX);
            float availH = Math.Max(30f, maxY - minY);

            // Pick a clean free anchor inside the zone (preferring above/right of existing nodes if room exists)
            float anchorX = minX;
            float anchorY = minY;
            if (existingNodes != null && existingNodes.Count > 0)
            {
                float maxExistingY = existingNodes.Max(p => p.Y);
                float minExistingY = existingNodes.Min(p => p.Y);
                float maxExistingX = existingNodes.Max(p => p.X);

                if (minExistingY - minY >= 72f)
                {
                    anchorX = Math.Min(maxX - 40f, existingNodes.Min(p => p.X) + 90f);
                    anchorY = minY;
                }
                else if (maxY - maxExistingY >= 72f)
                {
                    anchorX = Math.Min(maxX - 40f, existingNodes.Min(p => p.X) + 40f);
                    anchorY = maxExistingY + 56f;
                }
                else if (maxX - maxExistingX >= 110f)
                {
                    anchorX = maxExistingX + 95f;
                    anchorY = minY;
                }
            }

            // Compute topological layer count to decide whether full 220x95 spacing fits inside zone
            ApplyLayeredLayout(spec, anchorX, anchorY, 220f, 95f);
            float fullMaxX = spec.Nodes.Max(n => n.X);
            float fullMaxY = spec.Nodes.Max(n => n.Y);
            bool overflowsWithFull = fullMaxX > maxX || fullMaxY > maxY;

            if (overflowsWithFull)
            {
                int distinctCols = Math.Max(1, spec.Nodes.Select(n => (int)Math.Round((n.X - anchorX) / 220f)).Distinct().Count());
                int distinctRows = Math.Max(1, spec.Nodes.Select(n => (int)Math.Round((n.Y - anchorY) / 95f)).Distinct().Count());

                float remainW = Math.Max(40f, maxX - anchorX);
                float remainH = Math.Max(30f, maxY - anchorY);
                float compactCol = distinctCols <= 1 ? 110f : Math.Max(78f, Math.Min(135f, remainW / Math.Max(1, distinctCols - 1)));
                float compactRow = distinctRows <= 1 ? 52f : Math.Max(42f, Math.Min(64f, remainH / Math.Max(1, distinctRows - 1)));

                // Reset back cleanly around anchorX/anchorY with compact steps
                ApplyLayeredLayout(spec, anchorX, anchorY, compactCol, compactRow);
                note = $"Auto-tidy skipped because it would require enlarging '{zone.Name}'; components are placed compactly inside its bounds.";
            }

            foreach (NodeSpec n in spec.Nodes)
            {
                if (n.X < minX) n.X = minX;
                if (n.X > maxX) n.X = maxX;
                if (n.Y < minY) n.Y = minY;
                if (n.Y > maxY) n.Y = maxY;
            }

            return true;
        }

        public static void PackPatchNodesInsideZone(
            GraphPatch patch,
            CanvasSnapshot snapshot,
            out string? note)
        {
            note = null;
            if (patch?.Ops == null || patch.Ops.Count == 0 || snapshot?.Zones == null || snapshot.Zones.Count == 0)
            {
                return;
            }

            CanvasZoneBounds? wsZone = snapshot.Zones.FirstOrDefault(z =>
                string.Equals(z.Kind, "workspace", StringComparison.OrdinalIgnoreCase));
            if (wsZone == null || wsZone.Width <= 20f || wsZone.Height <= 20f)
            {
                return;
            }

            var addedNodes = patch.Ops
                .Where(op => op != null && string.Equals(op.Op, "add_node", StringComparison.Ordinal) && op.Node != null)
                .Select(op => op!.Node!)
                .ToList();
            if (addedNodes.Count == 0)
            {
                return;
            }

            var addedIds = new HashSet<string>(addedNodes.Select(n => n.Id), StringComparer.Ordinal);
            var miniSpec = new GraphSpec();
            foreach (NodeSpec n in addedNodes)
            {
                miniSpec.Nodes.Add(n);
            }
            foreach (GraphPatchOp op in patch.Ops)
            {
                if (op != null && string.Equals(op.Op, "wire", StringComparison.Ordinal) && op.Wire != null &&
                    addedIds.Contains(op.Wire.FromNode) && addedIds.Contains(op.Wire.ToNode))
                {
                    miniSpec.Wires.Add(op.Wire);
                }
            }

            var existingInZone = (snapshot.Nodes ?? new List<CanvasNodeSnapshot>())
                .Where(n => wsZone.ContainsPoint(n.X, n.Y))
                .Select(n => (n.X, n.Y))
                .ToList();

            ApplyZoneBoundedLayout(miniSpec, wsZone, existingInZone, out note);
        }

        public static string BuildSubGroupTitle(string? explanation, string? userPrompt)
        {
            string source = !string.IsNullOrWhiteSpace(explanation) ? explanation! : (userPrompt ?? string.Empty);
            string firstLine = source
                .Replace("\r", "\n")
                .Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault() ?? string.Empty;

            firstLine = firstLine.Replace("**", string.Empty).Replace("`", string.Empty).Trim();
            string[] stripPrefixes =
            {
                "Added ", "Created ", "Built ", "Wired ", "Inserted ", "I added ", "I have added ",
                "I created ", "I built ", "Here is ", "This adds ", "This creates "
            };
            foreach (string p in stripPrefixes)
            {
                if (firstLine.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                {
                    firstLine = firstLine.Substring(p.Length).Trim();
                    break;
                }
            }

            int punct = firstLine.IndexOfAny(new[] { ':', '.', ';', '\u2014' });
            if (punct > 3 && punct < 42)
            {
                firstLine = firstLine.Substring(0, punct).Trim();
            }

            string[] words = firstLine
                .Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)
                .Take(4)
                .ToArray();
            if (words.Length == 0)
            {
                return "Mantis Feature";
            }

            string joined = string.Join(" ", words).Trim(',', '.', ':', ';', '-');
            if (joined.Length > 34)
            {
                joined = joined.Substring(0, 34).Trim();
            }

            return string.IsNullOrWhiteSpace(joined) ? "Mantis Feature" : joined;
        }
    }
}
