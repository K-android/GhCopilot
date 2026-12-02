using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using GhCopilot.Core.Graph;
using Rhino;
using Rhino.Display;
using Rhino.DocObjects;
using Rhino.Geometry;

namespace GhCopilot.Gh.Canvas
{
    /// <summary>
    /// Reads privacy-safe scene & viewport metadata (active camera, display mode, units, visible layers,
    /// object counts, bounding boxes, and optional viewport PNG snapshot) from RhinoDoc.ActiveDoc on the Rhino UI thread.
    /// </summary>
    internal static class RhinoViewportInspector
    {
        private const int MaxObjectsToScan = 2000;
        private const int MaxSampleObjects = 25;
        private const int MaxVisibleLayers = 20;
        private const int MaxCaptureWidth = 560;
        private const int MaxCaptureHeight = 340;

        public static RhinoViewportSnapshot InspectActiveDoc(bool captureImage = true)
        {
            var snapshot = new RhinoViewportSnapshot();
            try
            {
                RhinoDoc? doc = RhinoDoc.ActiveDoc;
                if (doc == null)
                {
                    return snapshot;
                }

                snapshot.HasActiveDocument = true;
                snapshot.DocumentName = string.IsNullOrWhiteSpace(doc.Name) ? "(untitled)" : doc.Name;
                snapshot.ModelUnits = doc.ModelUnitSystem.ToString();

                RhinoView? activeView = doc.Views?.ActiveView;
                RhinoViewport? vp = activeView?.ActiveViewport;
                if (vp != null)
                {
                    snapshot.ActiveViewName = vp.Name ?? string.Empty;
                    snapshot.DisplayMode = vp.DisplayMode?.EnglishName ?? vp.DisplayMode?.LocalName ?? "Default";
                    snapshot.Projection = vp.IsPerspectiveProjection
                        ? (vp.IsTwoPointPerspectiveProjection ? "TwoPointPerspective" : "Perspective")
                        : (vp.IsParallelProjection ? "Parallel" : "Unknown");
                    snapshot.CameraLocation = FormatPoint(vp.CameraLocation);
                    snapshot.CameraTarget = FormatPoint(vp.CameraTarget);
                    snapshot.CameraDirection = FormatVector(vp.CameraDirection);
                }

                RhinoView[]? views = doc.Views?.GetViewList(ViewTypeFilter.Model);
                if (views != null)
                {
                    foreach (RhinoView view in views)
                    {
                        string? viewName = view?.ActiveViewport?.Name;
                        if (!string.IsNullOrWhiteSpace(viewName) && !snapshot.ViewportNames.Contains(viewName!))
                        {
                            snapshot.ViewportNames.Add(viewName!);
                        }
                    }
                }

                BoundingBox sceneBounds = BoundingBox.Unset;
                BoundingBox selectedBounds = BoundingBox.Unset;
                var layerObjectCounts = new Dictionary<int, int>();
                var selectedSamples = new List<string>();
                var otherSamples = new List<string>();

                int scanned = 0;
                foreach (RhinoObject obj in doc.Objects)
                {
                    if (scanned >= MaxObjectsToScan) break;
                    if (obj == null || obj.IsDeleted || obj.IsHidden) continue;

                    Layer? layer = doc.Layers?.FindIndex(obj.Attributes.LayerIndex);
                    if (layer != null && !layer.IsVisible) continue;

                    scanned++;
                    snapshot.TotalVisibleObjects++;

                    string typeName = obj.ObjectType.ToString();
                    snapshot.ObjectCountsByType[typeName] =
                        snapshot.ObjectCountsByType.TryGetValue(typeName, out int existingCount) ? existingCount + 1 : 1;

                    if (layerObjectCounts.TryGetValue(obj.Attributes.LayerIndex, out int lCount))
                    {
                        layerObjectCounts[obj.Attributes.LayerIndex] = lCount + 1;
                    }
                    else
                    {
                        layerObjectCounts[obj.Attributes.LayerIndex] = 1;
                    }

                    BoundingBox objBounds = obj.Geometry != null ? obj.Geometry.GetBoundingBox(false) : BoundingBox.Unset;
                    if (objBounds.IsValid)
                    {
                        sceneBounds = sceneBounds.IsValid ? BoundingBox.Union(sceneBounds, objBounds) : objBounds;
                    }

                    bool isSelected = obj.IsSelected(false) != 0;
                    if (isSelected)
                    {
                        snapshot.SelectedObjectCount++;
                        snapshot.SelectedCountsByType[typeName] =
                            snapshot.SelectedCountsByType.TryGetValue(typeName, out int sCount) ? sCount + 1 : 1;
                        if (objBounds.IsValid)
                        {
                            selectedBounds = selectedBounds.IsValid ? BoundingBox.Union(selectedBounds, objBounds) : objBounds;
                        }
                    }

                    string summary = FormatObjectSample(typeName, layer?.FullPath ?? layer?.Name, obj.Name, objBounds, isSelected);
                    if (isSelected && selectedSamples.Count < MaxSampleObjects)
                    {
                        selectedSamples.Add(summary);
                    }
                    else if (!isSelected && otherSamples.Count < MaxSampleObjects)
                    {
                        otherSamples.Add(summary);
                    }
                }

                snapshot.SceneBoundingBox = FormatBoundingBox(sceneBounds);
                snapshot.SelectedBoundingBox = FormatBoundingBox(selectedBounds);

                foreach (string s in selectedSamples)
                {
                    if (snapshot.SampleObjects.Count >= MaxSampleObjects) break;
                    snapshot.SampleObjects.Add(s);
                }

                foreach (string s in otherSamples)
                {
                    if (snapshot.SampleObjects.Count >= MaxSampleObjects) break;
                    snapshot.SampleObjects.Add(s);
                }

                    if (doc.Layers != null)
                    {
                        foreach (Layer layer in doc.Layers)
                        {
                            if (layer == null || layer.IsDeleted || !layer.IsVisible) continue;
                            if (snapshot.VisibleLayers.Count >= MaxVisibleLayers) break;
                            string layerName = string.IsNullOrWhiteSpace(layer.FullPath) ? layer.Name : layer.FullPath;
                            int count = layerObjectCounts.TryGetValue(layer.Index, out int cnt) ? cnt : 0;
                            snapshot.VisibleLayers.Add($"{layerName} ({count})");
                        }
                    }

                    if (captureImage && activeView != null)
                    {
                        snapshot.ViewportImageBase64Png = TryCaptureViewPngBase64(activeView);
                    }
                }
            catch (Exception)
            {
                // Best-effort inspection: never fail prompt generation if RhinoDoc/Views throws mid-edit.
            }

            return snapshot;
        }

        public static (string? Base64Png, string ViewName, string DisplayMode, string CameraSummary) CaptureViewportForVerification(
            string? requestedViewName = null,
            string? zoomTarget = null,
            int maxWidth = 768,
            string? mode = "current",
            IReadOnlyList<string>? objectIds = null,
            bool hideGrid = false)
        {
            try
            {
                RhinoDoc? doc = RhinoDoc.ActiveDoc;
                if (doc == null) return (null, string.Empty, string.Empty, "No active document");

                RhinoView? targetView = doc.Views?.ActiveView;
                string reqView = (requestedViewName ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(reqView) && !string.Equals(reqView, "active", StringComparison.OrdinalIgnoreCase))
                {
                    RhinoView? found = doc.Views?.Find(reqView, compareCase: false);
                    if (found != null) targetView = found;
                }

                if (targetView == null) return (null, string.Empty, string.Empty, "No active viewport");

                RhinoViewport vp = targetView.ActiveViewport;
                string modeNorm = (mode ?? "current").Trim().ToLowerInvariant();
                bool restoreCamera = modeNorm == "framed_objects";
                Point3d savedCamLoc = vp.CameraLocation;
                Point3d savedCamTarget = vp.CameraTarget;
                Vector3d savedCamUp = vp.CameraUp;
                List<Guid>? savedSelectedIds = null;

                try
                {
                    if (restoreCamera)
                    {
                        var targetBox = BoundingBox.Empty;
                        if (objectIds != null && objectIds.Count > 0)
                        {
                            foreach (string rawId in objectIds)
                            {
                                if (Guid.TryParse((rawId ?? string.Empty).Trim(), out Guid gid))
                                {
                                    RhinoObject? obj = doc.Objects.FindId(gid);
                                    if (obj?.Geometry != null)
                                    {
                                        targetBox.Union(obj.Geometry.GetBoundingBox(true));
                                    }
                                }
                            }
                        }

                        if (!targetBox.IsValid)
                        {
                            foreach (RhinoObject sel in doc.Objects.GetSelectedObjects(includeLights: false, includeGrips: false))
                            {
                                if (sel?.Geometry != null)
                                {
                                    targetBox.Union(sel.Geometry.GetBoundingBox(true));
                                }
                            }
                        }

                        // Temporarily clear selection highlights so framed capture inspects true colors/edges cleanly
                        savedSelectedIds = doc.Objects.GetSelectedObjects(includeLights: false, includeGrips: false)
                            .Select(o => o.Id)
                            .ToList();
                        if (savedSelectedIds.Count > 0)
                        {
                            doc.Objects.UnselectAll();
                        }

                        if (targetBox.IsValid)
                        {
                            vp.ZoomBoundingBox(targetBox);
                        }
                        else
                        {
                            vp.ZoomExtents();
                        }
                        targetView.Redraw();
                    }
                    else
                    {
                        string zoomNorm = (zoomTarget ?? string.Empty).Trim().ToLowerInvariant();
                        if (zoomNorm == "extents")
                        {
                            vp.ZoomExtents();
                            targetView.Redraw();
                        }
                        else if (zoomNorm == "selected")
                        {
                            vp.ZoomExtentsSelected();
                            targetView.Redraw();
                        }
                    }

                    int cappedW = Math.Max(320, Math.Min(1280, maxWidth <= 0 ? 768 : maxWidth));
                    int cappedH = (int)Math.Round(cappedW * 0.66);

                    string? b64 = TryCaptureViewPngBase64(targetView, cappedW, cappedH, showGridAndAxes: !hideGrid);
                    string vName = vp?.Name ?? "Viewport";
                    string dispMode = vp?.DisplayMode?.EnglishName ?? vp?.DisplayMode?.LocalName ?? "Default";
                    string cam = vp != null
                        ? $"Camera={FormatPoint(vp.CameraLocation)}, Target={FormatPoint(vp.CameraTarget)}, Mode={modeNorm}"
                        : string.Empty;

                    return (b64, vName, dispMode, cam);
                }
                finally
                {
                    if (restoreCamera)
                    {
                        try
                        {
                            vp.SetCameraLocations(savedCamTarget, savedCamLoc);
                            vp.CameraUp = savedCamUp;
                            if (savedSelectedIds != null && savedSelectedIds.Count > 0)
                            {
                                doc.Objects.UnselectAll();
                                foreach (Guid sid in savedSelectedIds)
                                {
                                    doc.Objects.Select(sid, select: true, syncHighlight: true, persistentSelect: true);
                                }
                            }
                            targetView.Redraw();
                        }
                        catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                return (null, string.Empty, string.Empty, "Capture failed: " + ex.Message);
            }
        }

        private static string? TryCaptureViewPngBase64(
            RhinoView activeView,
            int maxW = MaxCaptureWidth,
            int maxH = MaxCaptureHeight,
            bool showGridAndAxes = true)
        {
            try
            {
                Size rawSize = activeView.Size;
                int srcW = rawSize.Width > 0 ? rawSize.Width : 640;
                int srcH = rawSize.Height > 0 ? rawSize.Height : 420;
                double scale = Math.Min((double)maxW / srcW, (double)maxH / srcH);
                if (scale > 1.0) scale = 1.0;

                int w = Math.Max(160, (int)Math.Round(srcW * scale));
                int h = Math.Max(120, (int)Math.Round(srcH * scale));

                using Bitmap? bmp = activeView.CaptureToBitmap(new Size(w, h), grid: showGridAndAxes, worldAxes: showGridAndAxes, cplaneAxes: false);
                if (bmp is null)
                {
                    return null;
                }

                using var ms = new MemoryStream();
                bmp.Save(ms, ImageFormat.Png);
                return Convert.ToBase64String(ms.ToArray());
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string FormatObjectSample(string typeName, string? layerName, string? objectName, BoundingBox bounds, bool isSelected)
        {
            var tags = new List<string>();
            if (isSelected) tags.Add("[Selected]");
            tags.Add(typeName);
            if (!string.IsNullOrWhiteSpace(objectName)) tags.Add($"\"{objectName}\"");
            if (!string.IsNullOrWhiteSpace(layerName)) tags.Add($"layer={layerName}");
            if (bounds.IsValid) tags.Add($"bounds={FormatBoundingBox(bounds)}");
            return string.Join(" | ", tags);
        }

        private static string FormatPoint(Point3d pt) =>
            $"({pt.X.ToString("F2", CultureInfo.InvariantCulture)}, {pt.Y.ToString("F2", CultureInfo.InvariantCulture)}, {pt.Z.ToString("F2", CultureInfo.InvariantCulture)})";

        private static string FormatVector(Vector3d v) =>
            $"({v.X.ToString("F2", CultureInfo.InvariantCulture)}, {v.Y.ToString("F2", CultureInfo.InvariantCulture)}, {v.Z.ToString("F2", CultureInfo.InvariantCulture)})";

        private static string FormatBoundingBox(BoundingBox box)
        {
            if (!box.IsValid) return "none";
            Vector3d diag = box.Diagonal;
            return $"{FormatPoint(box.Min)}..{FormatPoint(box.Max)} (size {diag.X.ToString("F2", CultureInfo.InvariantCulture)}x{diag.Y.ToString("F2", CultureInfo.InvariantCulture)}x{diag.Z.ToString("F2", CultureInfo.InvariantCulture)})";
        }
    }
}
