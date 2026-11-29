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
                undone = doc.Undo();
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

        public void Clear()
        {
            lock (_sync)
            {
                Enabled = false;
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
