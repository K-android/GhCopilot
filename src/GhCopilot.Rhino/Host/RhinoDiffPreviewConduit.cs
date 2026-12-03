using System;
using System.Collections.Generic;
using System.Drawing;
using Rhino;
using Rhino.Display;
using Rhino.Geometry;

namespace GhCopilot.Rhino.Host
{
    /// <summary>
    /// Live 3D viewport diff preview conduit for Mantis:
    /// renders newly created/modified geometry in translucent Emerald Green and removed/replaced geometry
    /// in translucent Coral Red so architects can visually verify 3D changes before clicking Keep or Revert (Undo).
    /// </summary>
    internal sealed class RhinoDiffPreviewConduit : DisplayConduit
    {
        private const int MaxPreviewItems = 40;

        private readonly object _sync = new object();
        private readonly List<GeometryBase> _added = new List<GeometryBase>();
        private readonly List<GeometryBase> _removed = new List<GeometryBase>();
        private BoundingBox _bounds = BoundingBox.Empty;
        private string _auraState = "idle"; // "idle" | "generating" | "ready" | "error"
        private string _auraLabel = string.Empty;
        private DateTime _auraExpiresUtc = DateTime.MinValue;

        private readonly DisplayMaterial _addedMaterial = new DisplayMaterial(Color.FromArgb(16, 185, 129), 0.48);
        private readonly DisplayMaterial _removedMaterial = new DisplayMaterial(Color.FromArgb(239, 68, 68), 0.68);
        private readonly Color _addedWire = Color.FromArgb(16, 185, 129);
        private readonly Color _removedWire = Color.FromArgb(220, 38, 38);

        public bool HasActivePreview
        {
            get
            {
                lock (_sync)
                {
                    return Enabled && (_added.Count > 0 || _removed.Count > 0);
                }
            }
        }

        public string ActiveSummary { get; private set; } = string.Empty;

        public void Activate(
            RhinoDoc? doc,
            IEnumerable<GeometryBase>? added,
            IEnumerable<GeometryBase>? removed,
            string summary)
        {
            lock (_sync)
            {
                DisposeList(_added);
                DisposeList(_removed);
                _bounds = BoundingBox.Empty;

                if (added != null)
                {
                    foreach (GeometryBase g in added)
                    {
                        if (_added.Count >= MaxPreviewItems) break;
                        if (g == null || !g.IsValid) continue;
                        GeometryBase? dup = g.Duplicate();
                        if (dup == null) continue;
                        _added.Add(dup);
                        BoundingBox b = dup.GetBoundingBox(false);
                        if (b.IsValid) _bounds.Union(b);
                    }
                }

                if (removed != null)
                {
                    foreach (GeometryBase g in removed)
                    {
                        if (_removed.Count >= MaxPreviewItems) break;
                        if (g == null || !g.IsValid) continue;
                        GeometryBase? dup = g.Duplicate();
                        if (dup == null) continue;
                        _removed.Add(dup);
                        BoundingBox b = dup.GetBoundingBox(false);
                        if (b.IsValid) _bounds.Union(b);
                    }
                }

                ActiveSummary = summary ?? string.Empty;
                Enabled = _added.Count > 0 || _removed.Count > 0;
            }

            doc?.Views?.Redraw();
        }

        public string Accept(RhinoDoc? doc)
        {
            bool had = HasActivePreview;
            Clear();
            doc?.Views?.Redraw();
            return had
                ? "Accepted Mantis 3D diff preview — changes kept cleanly in Rhino."
                : "No active 3D diff preview to accept.";
        }

        public string Reject(RhinoDoc? doc)
        {
            bool had = HasActivePreview;
            Clear();
            bool undone = false;
            if (doc != null)
            {
                undone = RhinoCommandScope.RunNativeUndo(doc);
                doc.Views?.Redraw();
            }

            if (undone)
            {
                return "Reverted Mantis 3D diff preview and restored previous Rhino geometry (Undo).";
            }

            return had
                ? "Cleared Mantis 3D diff overlay (no Rhino undo step available)."
                : "No active 3D diff preview to revert.";
        }

        public void SetStatusAura(RhinoDoc? doc, string state, string? label = null, int autoClearSeconds = 0)
        {
            lock (_sync)
            {
                string norm = (state ?? "idle").Trim().ToLowerInvariant();
                if (norm != "generating" && norm != "ready" && norm != "error") norm = "idle";
                _auraState = norm;
                _auraLabel = string.IsNullOrWhiteSpace(label)
                    ? (norm == "generating" ? "MANTIS GENERATING..." : (norm == "ready" ? "MANTIS READY" : string.Empty))
                    : label!.Trim();
                _auraExpiresUtc = (norm == "idle")
                    ? DateTime.MinValue
                    : (autoClearSeconds > 0 ? DateTime.UtcNow.AddSeconds(autoClearSeconds) : DateTime.MaxValue);
                Enabled = _auraState != "idle" || _added.Count > 0 || _removed.Count > 0;
            }
            doc?.Views?.Redraw();
        }

        public void Clear()
        {
            lock (_sync)
            {
                Enabled = _auraState != "idle";
                ActiveSummary = string.Empty;
                DisposeList(_added);
                DisposeList(_removed);
                _bounds = BoundingBox.Empty;
            }
        }

        protected override void CalculateBoundingBox(CalculateBoundingBoxEventArgs e)
        {
            lock (_sync)
            {
                if (_bounds.IsValid)
                {
                    e.IncludeBoundingBox(_bounds);
                }
            }
        }

        protected override void PostDrawObjects(DrawEventArgs e)
        {
            lock (_sync)
            {
                DrawSet(e.Display, _removed, _removedMaterial, _removedWire, wireThickness: 1);
                DrawSet(e.Display, _added, _addedMaterial, _addedWire, wireThickness: 2);
            }
        }

        protected override void DrawForeground(DrawEventArgs e)
        {
            string state;
            string label;
            lock (_sync)
            {
                if (_auraState != "idle" && _auraExpiresUtc != DateTime.MaxValue && DateTime.UtcNow > _auraExpiresUtc)
                {
                    _auraState = "idle";
                    _auraLabel = string.Empty;
                    Enabled = _added.Count > 0 || _removed.Count > 0;
                }
                state = _auraState;
                label = _auraLabel;
            }

            if (state == "idle") return;
            var rect = e.Viewport.Bounds;
            if (rect.Width < 40 || rect.Height < 40) return;

            Color borderColor = state == "ready"
                ? Color.FromArgb(220, 16, 185, 129)
                : Color.FromArgb(225, 239, 68, 68);

            try
            {
                int pad = 3;
                var p1 = new System.Drawing.Point(rect.Left + pad, rect.Top + pad);
                var p2 = new System.Drawing.Point(rect.Right - pad, rect.Top + pad);
                var p3 = new System.Drawing.Point(rect.Right - pad, rect.Bottom - pad);
                var p4 = new System.Drawing.Point(rect.Left + pad, rect.Bottom - pad);
                e.Display.Draw2dLine(p1, p2, borderColor, 3f);
                e.Display.Draw2dLine(p2, p3, borderColor, 3f);
                e.Display.Draw2dLine(p3, p4, borderColor, 3f);
                e.Display.Draw2dLine(p4, p1, borderColor, 3f);

                if (!string.IsNullOrWhiteSpace(label))
                {
                    e.Display.Draw2dText(
                        label,
                        borderColor,
                        new Point2d(rect.Right - 140, rect.Top + 20),
                        middleJustified: false,
                        height: 13);
                }
            }
            catch { }
        }

        private static void DrawSet(
            DisplayPipeline display,
            List<GeometryBase> items,
            DisplayMaterial mat,
            Color wireColor,
            int wireThickness)
        {
            foreach (GeometryBase geom in items)
            {
                if (geom == null) continue;
                try
                {
                    if (geom is Brep brep)
                    {
                        display.DrawBrepShaded(brep, mat);
                        display.DrawBrepWires(brep, wireColor, wireThickness);
                    }
                    else if (geom is Extrusion ext)
                    {
                        using Brep? b = ext.ToBrep(true);
                        if (b != null)
                        {
                            display.DrawBrepShaded(b, mat);
                            display.DrawBrepWires(b, wireColor, wireThickness);
                        }
                    }
                    else if (geom is Mesh mesh)
                    {
                        display.DrawMeshShaded(mesh, mat);
                        display.DrawMeshWires(mesh, wireColor);
                    }
                    else if (geom is Curve crv)
                    {
                        display.DrawCurve(crv, wireColor, wireThickness + 1);
                    }
                    else if (geom is global::Rhino.Geometry.Point pt)
                    {
                        display.DrawPoint(pt.Location, PointStyle.Circle, 4, wireColor);
                    }
                }
                catch
                {
                    // Best-effort overlay drawing: never disrupt Rhino's viewport render pipeline.
                }
            }
        }

        private static void DisposeList(List<GeometryBase> list)
        {
            foreach (GeometryBase g in list)
            {
                try { g?.Dispose(); } catch { }
            }
            list.Clear();
        }
    }
}
