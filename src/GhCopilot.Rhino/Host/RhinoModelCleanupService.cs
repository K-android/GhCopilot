using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization;
using GhCopilot.Core.Rhino;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;

namespace GhCopilot.Rhino.Host
{
    public sealed class RhinoCleanupReport
    {
        [JsonPropertyName("ok")]
        public bool Ok { get; set; }

        [JsonPropertyName("applied")]
        public bool Applied { get; set; }

        [JsonPropertyName("totalScanned")]
        public int TotalScanned { get; set; }

        [JsonPropertyName("duplicateCount")]
        public int DuplicateCount { get; set; }

        [JsonPropertyName("sliverInvalidCount")]
        public int SliverInvalidCount { get; set; }

        [JsonPropertyName("openBrepCount")]
        public int OpenBrepCount { get; set; }

        [JsonPropertyName("defaultLayerCount")]
        public int DefaultLayerCount { get; set; }

        [JsonPropertyName("emptyLayerCount")]
        public int EmptyLayerCount { get; set; }

        [JsonPropertyName("fixedCount")]
        public int FixedCount { get; set; }

        [JsonPropertyName("backupFilePath")]
        public string BackupFilePath { get; set; } = string.Empty;

        [JsonPropertyName("summary")]
        public string Summary { get; set; } = string.Empty;

        [JsonPropertyName("issueObjectIds")]
        public List<string> IssueObjectIds { get; set; } = new List<string>();
    }

    /// <summary>
    /// Audits and safely cleans messy Rhino models (duplicates, invalid/sliver geometry,
    /// open Brep planar-hole capping, Default-layer objects to BIM layers, and empty layers)
    /// under a single Undo record + automatic .3dm backup.
    /// </summary>
    internal static class RhinoModelCleanupService
    {
        public static RhinoCleanupReport AuditOrClean(
            RhinoDoc? doc,
            bool applyFixes,
            bool removeDuplicates = true,
            bool removeSlivers = true,
            bool healOpenBreps = false,
            bool autoLayerDefaults = true,
            bool purgeEmptyLayers = true)
        {
            var report = new RhinoCleanupReport { Applied = applyFixes };
            if (doc is null)
            {
                report.Ok = false;
                report.Summary = "No active Rhino document is open.";
                return report;
            }

            var seenSignatures = new HashSet<string>(StringComparer.Ordinal);
            var duplicates = new List<RhinoObject>();
            var sliversInvalid = new List<RhinoObject>();
            var openBreps = new List<RhinoObject>();
            var defaultLayerObjs = new List<RhinoObject>();
            var issueIds = new HashSet<Guid>();

            foreach (RhinoObject obj in doc.Objects)
            {
                if (obj is null || obj.IsDeleted) continue;
                report.TotalScanned++;

                GeometryBase? geom = obj.Geometry;
                bool isInvalid = geom == null || !geom.IsValid;
                bool isSliver = false;
                if (geom is Curve crv && crv.GetLength() < 1e-4) isSliver = true;
                else if (geom is Brep brp && !brp.IsValid) isInvalid = true;

                if (isInvalid || isSliver)
                {
                    sliversInvalid.Add(obj);
                    issueIds.Add(obj.Id);
                    continue;
                }

                BoundingBox box = geom!.GetBoundingBox(false);
                if (box.IsValid)
                {
                    string sig = string.Format(
                        CultureInfo.InvariantCulture,
                        "{0}|{1:F3},{2:F3},{3:F3}|{4:F3},{5:F3},{6:F3}",
                        obj.ObjectType,
                        Math.Round(box.Min.X, 3), Math.Round(box.Min.Y, 3), Math.Round(box.Min.Z, 3),
                        Math.Round(box.Max.X, 3), Math.Round(box.Max.Y, 3), Math.Round(box.Max.Z, 3));
                    if (!seenSignatures.Add(sig))
                    {
                        duplicates.Add(obj);
                        issueIds.Add(obj.Id);
                    }
                }

                if (geom is Brep openBrp && !openBrp.IsSolid)
                {
                    openBreps.Add(obj);
                    issueIds.Add(obj.Id);
                }

                if (obj.Attributes != null && obj.Attributes.LayerIndex == 0)
                {
                    defaultLayerObjs.Add(obj);
                    issueIds.Add(obj.Id);
                }
            }

            var emptyLayers = new List<Layer>();
            foreach (Layer layer in doc.Layers)
            {
                if (layer is null || layer.IsDeleted || layer.Index <= 0) continue;
                bool hasChildren = doc.Layers.Any(c => c != null && !c.IsDeleted && c.ParentLayerId == layer.Id);
                if (hasChildren) continue;
                RhinoObject[]? layerObjs = doc.Objects.FindByLayer(layer);
                if (layerObjs == null || layerObjs.Length == 0)
                {
                    emptyLayers.Add(layer);
                }
            }

            report.DuplicateCount = duplicates.Count;
            report.SliverInvalidCount = sliversInvalid.Count;
            report.OpenBrepCount = openBreps.Count;
            report.DefaultLayerCount = defaultLayerObjs.Count;
            report.EmptyLayerCount = emptyLayers.Count;
            report.IssueObjectIds = issueIds.Take(100).Select(g => g.ToString()).ToList();

            if (!applyFixes)
            {
                report.Ok = true;
                report.Summary =
                    $"Audit ({report.TotalScanned} objects): {report.DuplicateCount} duplicate(s), {report.SliverInvalidCount} invalid/sliver, {report.OpenBrepCount} open Brep(s), {report.DefaultLayerCount} on Default layer, {report.EmptyLayerCount} empty layer(s).";
                return report;
            }

            report.BackupFilePath = RhinoActionExecutor.TryCreateAutoBackup3dm(doc) ?? string.Empty;

            int fixedCount = 0;
            if (!doc.UndoRecordingEnabled) doc.UndoRecordingEnabled = true;
            uint undoSerial = !global::Rhino.Commands.Command.InCommand()
                ? doc.BeginUndoRecord("Mantis Model Cleanup")
                : 0;
            try
            {
                var deletedIds = new HashSet<Guid>();
                if (removeSlivers)
                {
                    foreach (RhinoObject sObj in sliversInvalid)
                    {
                        if (doc.Objects.Delete(sObj, quiet: true))
                        {
                            deletedIds.Add(sObj.Id);
                            fixedCount++;
                        }
                    }
                }

                if (removeDuplicates)
                {
                    foreach (RhinoObject dObj in duplicates)
                    {
                        if (!deletedIds.Contains(dObj.Id) && doc.Objects.Delete(dObj, quiet: true))
                        {
                            deletedIds.Add(dObj.Id);
                            fixedCount++;
                        }
                    }
                }

                if (healOpenBreps)
                {
                    double tol = Math.Max(1e-4, doc.ModelAbsoluteTolerance);
                    foreach (RhinoObject oObj in openBreps)
                    {
                        if (deletedIds.Contains(oObj.Id) || !(oObj.Geometry is Brep ob)) continue;
                        Brep? capped = ob.CapPlanarHoles(tol);
                        if (capped != null && capped.IsValid && capped.IsSolid)
                        {
                            if (doc.Objects.Replace(oObj.Id, capped))
                                fixedCount++;
                        }
                    }
                }

                if (autoLayerDefaults)
                {
                    foreach (RhinoObject defObj in defaultLayerObjs)
                    {
                        if (deletedIds.Contains(defObj.Id)) continue;
                        RhinoObject? fresh = doc.Objects.FindId(defObj.Id);
                        if (fresh is null || fresh.IsDeleted) continue;

                        string? existingCat = fresh.Attributes?.GetUserString(BimRoundTripMetadata.KeyCategory);
                        string? name = fresh.Attributes?.Name;
                        BimLayerAssignment assign = BimAutoLayerRouter.Resolve(existingCat, name, null, fresh.ObjectType.ToString());
                        int layerIdx = RhinoLiveScriptManager.EnsureHierarchicalLayer(doc, assign.LayerPath, assign.ColorRgb);
                        if (layerIdx > 0)
                        {
                            ObjectAttributes attrs = fresh.Attributes!.Duplicate();
                            attrs.LayerIndex = layerIdx;
                            if (string.IsNullOrWhiteSpace(attrs.GetUserString(BimRoundTripMetadata.KeyCategory)))
                                attrs.SetUserString(BimRoundTripMetadata.KeyCategory, assign.BimCategory);
                            if (doc.Objects.ModifyAttributes(fresh, attrs, quiet: true))
                                fixedCount++;
                        }
                    }
                }

                if (purgeEmptyLayers)
                {
                    foreach (Layer emptyLayer in emptyLayers.OrderByDescending(l => l.FullPath.Length))
                    {
                        RhinoObject[]? remain = doc.Objects.FindByLayer(emptyLayer);
                        if ((remain == null || remain.Length == 0) && doc.Layers.Delete(emptyLayer.Index, quiet: true))
                        {
                            fixedCount++;
                        }
                    }
                }

                doc.Views?.Redraw();
            }
            finally
            {
                if (undoSerial > 0) doc.EndUndoRecord(undoSerial);
                if (!doc.UndoRecordingEnabled) doc.UndoRecordingEnabled = true;
            }

            report.Ok = true;
            report.FixedCount = fixedCount;
            report.Summary = $"Cleanup complete: {fixedCount} item(s) fixed/organized (1 Undo step available).";
            return report;
        }
    }
}
