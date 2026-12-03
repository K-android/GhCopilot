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
    /// Inspects and stamps constraint-aware BIM round-trip metadata (BIM_SyncId, BIM_GeometryHash,
    /// BIM_Category, BIM_Level, BIM_Family, BIM_Type, BIM_ConstraintNotes) on RhinoDoc objects.
    /// Must be invoked on the Rhino UI thread.
    /// </summary>
    internal static class RhinoBimSyncInspector
    {
        private const int MaxObjects = 120;

        public static string InspectOrStampJson(RhinoDoc? doc, bool selectionOnly = false, bool stampBaseline = false)
        {
            if (doc == null)
            {
                return JsonSerializer.Serialize(new { ok = false, error = "No active Rhino document is open." });
            }

            var targetObjs = new List<RhinoObject>();
            foreach (RhinoObject obj in doc.Objects)
            {
                if (obj == null || obj.IsDeleted || obj.IsHidden || obj.Geometry == null || obj.Attributes == null) continue;
                Layer? layer = doc.Layers?.FindIndex(obj.Attributes.LayerIndex);
                if (layer != null && !layer.IsVisible) continue;

                bool isSel = obj.IsSelected(false) != 0;
                if (selectionOnly && !isSel) continue;

                bool hasBimTag = !string.IsNullOrWhiteSpace(obj.Attributes?.GetUserString(BimRoundTripMetadata.KeySyncId))
                    || !string.IsNullOrWhiteSpace(obj.Attributes?.GetUserString(BimRoundTripMetadata.KeyCategory))
                    || !string.IsNullOrWhiteSpace(obj.Attributes?.GetUserString(BimRoundTripMetadata.KeyRevitElementId));

                if (selectionOnly || hasBimTag || targetObjs.Count < 40)
                {
                    targetObjs.Add(obj);
                    if (targetObjs.Count >= MaxObjects) break;
                }
            }

            if (!doc.UndoRecordingEnabled) doc.UndoRecordingEnabled = true;
            uint undoSerial = 0;
            if (stampBaseline && targetObjs.Count > 0 && !global::Rhino.Commands.Command.InCommand())
            {
                undoSerial = doc.BeginUndoRecord("Mantis: Stamp BIM Round-Trip Sync Baseline");
            }

            int stampedCount = 0;
            int unchangedCount = 0;
            int modifiedCount = 0;
            int untaggedCount = 0;
            var warnings = new List<string>();
            var items = new List<object>();

            try
            {
                foreach (RhinoObject obj in targetObjs)
                {
                    GeometryBase geom = obj.Geometry;
                    BoundingBox box = geom.GetBoundingBox(false);
                    bool isValid = geom.IsValid;
                    bool isSolid = false;
                    int faceCount = 0;

                    if (geom is Brep brep)
                    {
                        isSolid = brep.IsSolid;
                        faceCount = brep.Faces.Count;
                    }
                    else if (geom is Extrusion ext)
                    {
                        isSolid = ext.IsSolid;
                        faceCount = 6;
                    }
                    else if (geom is Mesh mesh)
                    {
                        isSolid = mesh.IsClosed;
                        faceCount = mesh.Faces.Count;
                    }

                    string currentHash = box.IsValid
                        ? BimRoundTripMetadata.ComputeGeometryFingerprint(box.Min.X, box.Min.Y, box.Min.Z, box.Max.X, box.Max.Y, box.Max.Z, faceCount, isSolid)
                        : string.Empty;

                    string syncId = obj.Attributes?.GetUserString(BimRoundTripMetadata.KeySyncId) ?? string.Empty;
                    string storedHash = obj.Attributes?.GetUserString(BimRoundTripMetadata.KeyGeometryHash) ?? string.Empty;
                    string revitId = obj.Attributes?.GetUserString(BimRoundTripMetadata.KeyRevitElementId) ?? string.Empty;
                    string category = obj.Attributes?.GetUserString(BimRoundTripMetadata.KeyCategory) ?? string.Empty;
                    string level = obj.Attributes?.GetUserString(BimRoundTripMetadata.KeyLevel) ?? string.Empty;
                    string family = obj.Attributes?.GetUserString(BimRoundTripMetadata.KeyFamily) ?? string.Empty;
                    string typeName = obj.Attributes?.GetUserString(BimRoundTripMetadata.KeyType) ?? string.Empty;
                    string constraints = obj.Attributes?.GetUserString(BimRoundTripMetadata.KeyConstraintNotes) ?? string.Empty;

                    string status;
                    if (string.IsNullOrWhiteSpace(syncId))
                    {
                        status = "untagged";
                        untaggedCount++;
                    }
                    else if (!string.IsNullOrWhiteSpace(storedHash) && string.Equals(storedHash, currentHash, StringComparison.OrdinalIgnoreCase))
                    {
                        status = "unchanged";
                        unchangedCount++;
                    }
                    else
                    {
                        status = "modified";
                        modifiedCount++;
                    }

                    if (stampBaseline && obj.Attributes != null)
                    {
                        ObjectAttributes attr = obj.Attributes.Duplicate();
                        if (string.IsNullOrWhiteSpace(syncId))
                        {
                            syncId = "sync_" + obj.Id.ToString("N").Substring(0, 12);
                            attr.SetUserString(BimRoundTripMetadata.KeySyncId, syncId);
                        }
                        if (!string.IsNullOrWhiteSpace(currentHash))
                        {
                            attr.SetUserString(BimRoundTripMetadata.KeyGeometryHash, currentHash);
                            storedHash = currentHash;
                        }
                        if (doc.Objects.ModifyAttributes(obj, attr, true))
                        {
                            stampedCount++;
                        }
                    }

                    if (!isValid) warnings.Add($"{obj.Id}: invalid geometry");
                    if (!isSolid) warnings.Add($"{obj.Id}: open Brep/Mesh (cap planar holes before Revit sync)");

                    items.Add(new
                    {
                        id = obj.Id.ToString(),
                        name = obj.Name ?? string.Empty,
                        syncId,
                        revitElementId = revitId,
                        category,
                        level,
                        family,
                        typeName,
                        constraintNotes = constraints,
                        status,
                        isSolid,
                        isValid,
                        storedHash,
                        currentHash
                    });
                }
            }
            finally
            {
                if (undoSerial > 0)
                {
                    doc.EndUndoRecord(undoSerial);
                }
                if (!doc.UndoRecordingEnabled)
                {
                    doc.UndoRecordingEnabled = true;
                }
            }

            return JsonSerializer.Serialize(new
            {
                ok = true,
                inspectedCount = targetObjs.Count,
                unchangedCount,
                modifiedCount,
                untaggedCount,
                stampedCount,
                constraintWarnings = warnings.Take(25).ToList(),
                items = items.Take(60).ToList()
            });
        }
    }
}
