using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using Grasshopper.GUI.Canvas;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Special;

namespace GhCopilot.Gh.Canvas
{
    /// <summary>
    /// Renders clean Raven-style dashed workspace boundary frames (<c>Workspace N</c> / <c>[ZONE]</c>),
    /// protected region frames (<c>[LOCK]</c>), and small padlock corner badges on locked components.
    /// </summary>
    internal static class WorkspaceZoneOverlay
    {
        private static readonly object _sync = new object();
        private static readonly HashSet<int> _attachedCanvasHashes = new HashSet<int>();

        public static void Attach(GH_Canvas? canvas)
        {
            if (canvas == null) return;
            lock (_sync)
            {
                int hash = canvas.GetHashCode();
                if (!_attachedCanvasHashes.Add(hash)) return;
                canvas.CanvasPostPaintObjects += OnCanvasPostPaintObjects;
            }
        }

        private static void OnCanvasPostPaintObjects(GH_Canvas sender)
        {
            try
            {
                GH_Document? doc = sender?.Document;
                if (doc == null || sender?.Graphics == null) return;

                Graphics g = sender.Graphics;
                float zoom = sender.Viewport?.Zoom ?? 1f;
                var lockMemberGuids = new HashSet<Guid>();

                foreach (GH_Group grp in doc.Objects.OfType<GH_Group>())
                {
                    if (grp?.Attributes == null) continue;
                    string nick = (grp.NickName ?? string.Empty).Trim();
                    bool isLock = nick.StartsWith("[LOCK]", StringComparison.OrdinalIgnoreCase) ||
                                  nick.StartsWith("[LOCKED]", StringComparison.OrdinalIgnoreCase);
                    bool isWorkspace = !isLock && (
                        nick.StartsWith("Workspace", StringComparison.OrdinalIgnoreCase) ||
                        nick.StartsWith("[ZONE]", StringComparison.OrdinalIgnoreCase) ||
                        nick.StartsWith("[WORKSPACE]", StringComparison.OrdinalIgnoreCase));

                    if (!isWorkspace && !isLock) continue;

                    if (isLock && grp.ObjectIDs != null)
                    {
                        foreach (Guid id in grp.ObjectIDs) lockMemberGuids.Add(id);
                    }

                    RectangleF bounds = grp.Attributes.Bounds;
                    if (bounds.IsEmpty || bounds.Width < 10f || bounds.Height < 10f) continue;

                    RectangleF frame = RectangleF.Inflate(bounds, 8f, 8f);
                    Color strokeColor = isLock
                        ? Color.FromArgb(200, 220, 38, 38)
                        : Color.FromArgb(205, 37, 99, 235);
                    Color badgeFill = isLock
                        ? Color.FromArgb(225, 220, 38, 38)
                        : Color.FromArgb(225, 37, 99, 235);

                    SmoothingMode prevSmooth = g.SmoothingMode;
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    try
                    {
                        using (var pen = new Pen(strokeColor, 1.5f) { DashStyle = DashStyle.Dash })
                        {
                            g.DrawRectangle(pen, frame.X, frame.Y, frame.Width, frame.Height);
                        }

                        if (zoom >= 0.28f)
                        {
                            string label = nick;
                            if (label.StartsWith("[ZONE]", StringComparison.OrdinalIgnoreCase))
                                label = label.Substring(6).Trim();
                            else if (label.StartsWith("[LOCK]", StringComparison.OrdinalIgnoreCase))
                                label = "Lock: " + label.Substring(6).Trim();
                            if (string.IsNullOrWhiteSpace(label)) label = isLock ? "Locked" : "Workspace";

                            using var font = new Font("Segoe UI", 8.5f, FontStyle.Bold);
                            SizeF sz = g.MeasureString(label, font);
                            var pill = new RectangleF(frame.X, Math.Max(frame.Y - sz.Height - 5f, frame.Y - 22f), sz.Width + 10f, sz.Height + 3f);
                            using (var bg = new SolidBrush(badgeFill))
                            {
                                g.FillRectangle(bg, pill);
                            }
                            using (var fg = new SolidBrush(Color.White))
                            {
                                g.DrawString(label, font, fg, pill.X + 5f, pill.Y + 1.5f);
                            }
                        }
                    }
                    finally
                    {
                        g.SmoothingMode = prevSmooth;
                    }
                }

                if (zoom < 0.45f) return;

                foreach (IGH_DocumentObject obj in doc.Objects)
                {
                    if (obj is null || obj is GH_Group || obj.Attributes == null) continue;
                    bool isLockedObj = lockMemberGuids.Contains(obj.InstanceGuid) ||
                                       (obj is IGH_ActiveObject active && active.Locked);
                    if (!isLockedObj) continue;

                    RectangleF b = obj.Attributes.Bounds;
                    if (b.IsEmpty || b.Width < 12f || b.Height < 12f) continue;

                    float size = 10f;
                    var badge = new RectangleF(b.Right - size - 1f, b.Top - 3f, size, size);
                    SmoothingMode prevSmooth = g.SmoothingMode;
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    try
                    {
                        using (var fill = new SolidBrush(Color.FromArgb(238, 255, 255, 255)))
                        using (var border = new Pen(Color.FromArgb(210, 71, 85, 105), 1.0f))
                        using (var shackle = new Pen(Color.FromArgb(225, 51, 65, 85), 1.15f))
                        using (var body = new SolidBrush(Color.FromArgb(225, 51, 65, 85)))
                        {
                            g.FillRectangle(fill, badge);
                            g.DrawRectangle(border, badge.X, badge.Y, badge.Width, badge.Height);
                            g.DrawArc(shackle, badge.X + 3.0f, badge.Y + 1.8f, 4.0f, 3.8f, 180f, 180f);
                            g.FillRectangle(body, badge.X + 2.3f, badge.Y + 4.8f, 5.4f, 3.6f);
                        }
                    }
                    finally
                    {
                        g.SmoothingMode = prevSmooth;
                    }
                }
            }
            catch
            {
                // Overlay drawing must never interfere with Grasshopper canvas rendering.
            }
        }
    }
}
