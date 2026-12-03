using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text.Json;
using GhCopilot.Core.Rhino;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rhino.Geometry.Morphs;

namespace GhCopilot.Rhino.Host
{
    internal sealed class LiveScriptRunResult
    {
        public bool Ok { get; set; }
        public LiveScriptDefinition? Definition { get; set; }
        public int CreatedCount { get; set; }
        public string Stdout { get; set; } = string.Empty;
        public string Error { get; set; } = string.Empty;
    }

    /// <summary>
    /// Stores, executes, updates, and cleans up parametric .3dm Live Scripts
    /// inside Rhino DocumentStrings and Object UserText (with discipline auto-layering).
    /// </summary>
    internal static class RhinoLiveScriptManager
    {
        public static List<LiveScriptDefinition> ListLiveScripts(RhinoDoc? doc)
        {
            var list = new List<LiveScriptDefinition>();
            if (doc is null) return list;

            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (RhinoObject obj in doc.Objects)
                {
                    if (obj is null || obj.IsDeleted) continue;
                    string? lsId = obj.Attributes?.GetUserString(LiveScriptCodec.ObjIdKey);
                    if (!string.IsNullOrWhiteSpace(lsId))
                    {
                        counts[lsId!] = counts.TryGetValue(lsId!, out int c) ? c + 1 : 1;
                    }
                }
            }
            catch { }

            try
            {
                for (int i = 0; i < doc.Strings.Count; i++)
                {
                    string key = doc.Strings.GetKey(i);
                    if (string.IsNullOrWhiteSpace(key) ||
                        !key.StartsWith(LiveScriptCodec.DocKeyPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string rawJson = doc.Strings.GetValue(key);
                    if (LiveScriptCodec.TryDeserialize(rawJson, out LiveScriptDefinition? def) && def != null)
                    {
                        def.ObjectCount = counts.TryGetValue(def.Id, out int c) ? c : 0;
                        list.Add(def);
                    }
                }
            }
            catch { }

            return list
                .OrderByDescending(d => d.UpdatedAtUtc ?? string.Empty, StringComparer.Ordinal)
                .ThenBy(d => d.Title ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public static LiveScriptRunResult SaveAndRun(RhinoDoc? doc, LiveScriptDefinition def)
        {
            if (doc is null)
            {
                return new LiveScriptRunResult { Ok = false, Error = "No active Rhino document is open." };
            }
            if (def is null || string.IsNullOrWhiteSpace(def.Code))
            {
                return new LiveScriptRunResult { Ok = false, Error = "Live Script code must not be empty." };
            }

            if (string.IsNullOrWhiteSpace(def.Title)) def.Title = "Untitled Live Script";
            def.Id = LiveScriptCodec.MakeSafeId(string.IsNullOrWhiteSpace(def.Id) ? def.Title : def.Id);

            if (def.Paused)
            {
                try
                {
                    int existingCount = 0;
                    foreach (RhinoObject obj in doc.Objects)
                    {
                        if (obj is null || obj.IsDeleted) continue;
                        if (string.Equals(obj.Attributes?.GetUserString(LiveScriptCodec.ObjIdKey), def.Id, StringComparison.OrdinalIgnoreCase))
                            existingCount++;
                    }
                    def.ObjectCount = existingCount;
                    doc.Strings.SetString(LiveScriptCodec.DocKeyPrefix + def.Id, LiveScriptCodec.Serialize(def));
                    return new LiveScriptRunResult
                    {
                        Ok = true,
                        Definition = def,
                        CreatedCount = existingCount,
                        Stdout = "Live Script is paused — definition saved without regenerating geometry."
                    };
                }
                catch (Exception ex)
                {
                    return new LiveScriptRunResult { Ok = false, Definition = def, Error = ex.Message };
                }
            }

            var safety = RhinoPythonSafetyValidator.Validate(def.Code);
            if (!safety.IsAllowed)
            {
                return new LiveScriptRunResult
                {
                    Ok = false,
                    Definition = def,
                    Error = "Script blocked by Mantis safety guard: " + string.Join("; ", safety.BlockedReasons)
                };
            }

            if (!doc.UndoRecordingEnabled) doc.UndoRecordingEnabled = true;
            bool manageUndo = !global::Rhino.Commands.Command.InCommand();
            uint undoSerial = manageUndo ? doc.BeginUndoRecord("Mantis LiveScript: " + def.Title) : 0;
            var deletedBackups = new List<(GeometryBase Geom, global::Rhino.DocObjects.ObjectAttributes? Attrs)>();
            try
            {
                // Preserve existing layer index if geometry already lived on a specific custom layer
                int? preservedLayerIndex = null;
                var toDelete = new List<RhinoObject>();
                foreach (RhinoObject obj in doc.Objects)
                {
                    if (obj is null || obj.IsDeleted) continue;
                    string? tagId = obj.Attributes?.GetUserString(LiveScriptCodec.ObjIdKey);
                    if (string.Equals(tagId, def.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!preservedLayerIndex.HasValue && obj.Attributes != null && obj.Attributes.LayerIndex > 0)
                        {
                            preservedLayerIndex = obj.Attributes.LayerIndex;
                        }
                        toDelete.Add(obj);
                    }
                }

                foreach (RhinoObject oldObj in toDelete)
                {
                    GeometryBase? gDup = oldObj.Geometry?.Duplicate();
                    global::Rhino.DocObjects.ObjectAttributes? aDup = oldObj.Attributes?.Duplicate();
                    if (doc.Objects.Delete(oldObj, quiet: true) && gDup != null)
                    {
                        deletedBackups.Add((gDup, aDup));
                    }
                    else
                    {
                        gDup?.Dispose();
                        aDup?.Dispose();
                    }
                }

                string fullPython = LiveScriptCodec.BuildExecutablePython(def);
                RhinoPythonRunResult pyRes = RhinoPythonScriptRunner.Execute(
                    doc,
                    fullPython,
                    "LiveScript: " + def.Title,
                    rollbackOnInvalidGeometry: true);

                if (!pyRes.Ok)
                {
                    foreach (var (gDup, aDup) in deletedBackups)
                    {
                        try
                        {
                            GeometryBase? restoreGeom = gDup.Duplicate();
                            if (restoreGeom != null) doc.Objects.Add(restoreGeom, aDup?.Duplicate());
                        }
                        catch { }
                    }
                    doc.Views?.Redraw();
                    return new LiveScriptRunResult
                    {
                        Ok = false,
                        Definition = def,
                        Stdout = pyRes.Stdout,
                        Error = string.IsNullOrWhiteSpace(pyRes.Error) ? "Live Script execution failed." : pyRes.Error
                    };
                }

                BimLayerAssignment layerAssign = BimAutoLayerRouter.Resolve(
                    def.Category,
                    def.Title,
                    null,
                    def.Description);
                int autoLayerIdx = EnsureHierarchicalLayer(doc, layerAssign.LayerPath, layerAssign.ColorRgb);

                int taggedCount = 0;
                foreach (Guid cid in pyRes.CreatedIds)
                {
                    RhinoObject? obj = doc.Objects.FindId(cid);
                    if (obj is null || obj.IsDeleted) continue;

                    ObjectAttributes attrs = obj.Attributes.Duplicate();
                    attrs.SetUserString(LiveScriptCodec.ObjIdKey, def.Id);
                    attrs.SetUserString(LiveScriptCodec.ObjTitleKey, def.Title);
                    if (string.IsNullOrWhiteSpace(attrs.GetUserString(BimRoundTripMetadata.KeyCategory)))
                    {
                        attrs.SetUserString(BimRoundTripMetadata.KeyCategory, layerAssign.BimCategory);
                    }
                    if (string.IsNullOrWhiteSpace(attrs.GetUserString(BimRoundTripMetadata.KeySyncId)))
                    {
                        attrs.SetUserString(BimRoundTripMetadata.KeySyncId, Guid.NewGuid().ToString("N").Substring(0, 12));
                    }

                    // Route objects left on Layer 0 (Default) into BIM discipline layer or previous custom layer
                    if (attrs.LayerIndex <= 0)
                    {
                        if (layerAssign.MatchedRule && autoLayerIdx >= 0)
                            attrs.LayerIndex = autoLayerIdx;
                        else if (preservedLayerIndex.HasValue)
                            attrs.LayerIndex = preservedLayerIndex.Value;
                        else if (autoLayerIdx >= 0)
                            attrs.LayerIndex = autoLayerIdx;
                    }

                    doc.Objects.ModifyAttributes(obj, attrs, quiet: true);
                    taggedCount++;
                }

                if (def.Modifiers != null && def.Modifiers.Any(m => m != null && m.Enabled))
                {
                    var taggedIds = new List<Guid>();
                    foreach (Guid cid in pyRes.CreatedIds)
                    {
                        RhinoObject? o = doc.Objects.FindId(cid);
                        if (o != null && !o.IsDeleted) taggedIds.Add(cid);
                    }
                    int modTotal = ApplyModifierChain(doc, taggedIds, def.Modifiers, def.Id, def.Title, layerAssign.BimCategory);
                    if (modTotal > 0) taggedCount = modTotal;
                }

                def.ObjectCount = taggedCount > 0 ? taggedCount : pyRes.CreatedCount;
                string serialized = LiveScriptCodec.Serialize(def);
                doc.Strings.SetString(LiveScriptCodec.DocKeyPrefix + def.Id, serialized);
                doc.Views?.Redraw();

                return new LiveScriptRunResult
                {
                    Ok = true,
                    Definition = def,
                    CreatedCount = def.ObjectCount,
                    Stdout = pyRes.Stdout
                };
            }
            catch (Exception ex)
            {
                return new LiveScriptRunResult
                {
                    Ok = false,
                    Definition = def,
                    Error = ex.Message
                };
            }
            finally
            {
                if (undoSerial > 0) doc.EndUndoRecord(undoSerial);
                if (!doc.UndoRecordingEnabled) doc.UndoRecordingEnabled = true;
                foreach (var (gDup, aDup) in deletedBackups)
                {
                    try { gDup.Dispose(); } catch { }
                    try { aDup?.Dispose(); } catch { }
                }
            }
        }

        public static LiveScriptRunResult UpdateAndRun(
            RhinoDoc? doc,
            string scriptId,
            Dictionary<string, JsonElement>? paramUpdates,
            List<LiveScriptModifier>? modifiers = null,
            bool? paused = null)
        {
            if (doc is null)
            {
                return new LiveScriptRunResult { Ok = false, Error = "No active Rhino document is open." };
            }
            string safeId = LiveScriptCodec.MakeSafeId(scriptId);
            string rawJson = doc.Strings.GetValue(LiveScriptCodec.DocKeyPrefix + safeId);
            if (!LiveScriptCodec.TryDeserialize(rawJson, out LiveScriptDefinition? def) || def is null)
            {
                // Fallback scan by exact id match in case key differed in case
                def = ListLiveScripts(doc).FirstOrDefault(s => string.Equals(s.Id, scriptId, StringComparison.OrdinalIgnoreCase));
            }
            if (def is null)
            {
                return new LiveScriptRunResult { Ok = false, Error = $"Live Script '{scriptId}' was not found in active Rhino document." };
            }

            LiveScriptCodec.ApplyParamUpdates(def, paramUpdates);
            LiveScriptCodec.ApplyModifierUpdates(def, modifiers, paused);
            return SaveAndRun(doc, def);
        }

        private static int ApplyModifierChain(
            RhinoDoc doc,
            List<Guid> targetIds,
            List<LiveScriptModifier> modifiers,
            string scriptId,
            string scriptTitle,
            string bimCategory)
        {
            if (targetIds.Count == 0 || modifiers.Count == 0) return targetIds.Count;
            double tol = Math.Max(1e-4, doc.ModelAbsoluteTolerance);
            var workingIds = new List<Guid>(targetIds);

            foreach (LiveScriptModifier mod in modifiers)
            {
                if (mod == null || !mod.Enabled) continue;
                string kind = (mod.Type ?? "offset").Trim().ToLowerInvariant();
                string axStr = (mod.Axis ?? "Z").Trim().ToUpperInvariant();
                Vector3d axisVec = axStr == "X" ? Vector3d.XAxis : (axStr == "Y" ? Vector3d.YAxis : Vector3d.ZAxis);

                BoundingBox overallBox = BoundingBox.Unset;
                foreach (Guid gid in workingIds)
                {
                    RhinoObject? obj = doc.Objects.FindId(gid);
                    if (obj?.Geometry == null || obj.IsDeleted) continue;
                    BoundingBox b = obj.Geometry.GetBoundingBox(false);
                    if (b.IsValid) overallBox = overallBox.IsValid ? BoundingBox.Union(overallBox, b) : b;
                }
                if (!overallBox.IsValid) continue;

                Point3d center = overallBox.Center;
                double span = Math.Max(1.0, overallBox.Diagonal.Length);
                Line axisLine = new Line(center - axisVec * (span * 0.5), center + axisVec * (span * 0.5));

                if (kind == "move")
                {
                    Transform xf = Transform.Translation(axisVec * mod.Value);
                    foreach (Guid gid in workingIds) doc.Objects.Transform(gid, xf, deleteOriginal: true);
                }
                else if (kind == "rotate")
                {
                    Transform xf = Transform.Rotation(RhinoMath.ToRadians(mod.Value), axisVec, center);
                    foreach (Guid gid in workingIds) doc.Objects.Transform(gid, xf, deleteOriginal: true);
                }
                else if (kind == "scale")
                {
                    double factor = Math.Abs(mod.Value) < 1e-6 ? 1.0 : Math.Max(0.01, mod.Value);
                    Transform xf = Transform.Scale(center, factor);
                    foreach (Guid gid in workingIds) doc.Objects.Transform(gid, xf, deleteOriginal: true);
                }
                else if (kind == "twist")
                {
                    var morph = new TwistSpaceMorph
                    {
                        TwistAxis = axisLine,
                        TwistAngleRadians = RhinoMath.ToRadians(mod.Value),
                        InfiniteTwist = true,
                        Tolerance = tol
                    };
                    foreach (Guid gid in workingIds)
                    {
                        RhinoObject? obj = doc.Objects.FindId(gid);
                        if (obj?.Geometry == null || obj.IsDeleted) continue;
                        GeometryBase? dup = obj.Geometry.Duplicate();
                        if (dup != null && morph.Morph(dup) && dup.IsValid)
                        {
                            ReplaceMorphedGeometry(doc, gid, dup);
                        }
                    }
                }
                else if (kind == "taper")
                {
                    double endScale = Math.Max(0.05, Math.Abs(mod.Value) < 1e-6 ? 1.0 : mod.Value);
                    var morph = new TaperSpaceMorph(axisLine.From, axisLine.To, 1.0, endScale, false, false)
                    {
                        Tolerance = tol
                    };
                    foreach (Guid gid in workingIds)
                    {
                        RhinoObject? obj = doc.Objects.FindId(gid);
                        if (obj?.Geometry == null || obj.IsDeleted) continue;
                        GeometryBase? dup = obj.Geometry.Duplicate();
                        if (dup != null && morph.Morph(dup) && dup.IsValid)
                        {
                            ReplaceMorphedGeometry(doc, gid, dup);
                        }
                    }
                }
                else if (kind == "offset" && Math.Abs(mod.Value) > 1e-6)
                {
                    foreach (Guid gid in workingIds)
                    {
                        RhinoObject? obj = doc.Objects.FindId(gid);
                        if (obj?.Geometry == null || obj.IsDeleted) continue;
                        if (obj.Geometry is Brep brp)
                        {
                            Brep[]? off = Brep.CreateOffsetBrep(brp, mod.Value, solid: true, extend: false, tolerance: tol, out _, out _);
                            if (off != null && off.Length > 0 && off[0] != null && off[0].IsValid)
                            {
                                doc.Objects.Replace(gid, off[0]);
                            }
                        }
                        else if (obj.Geometry is Curve crv)
                        {
                            Curve[]? off = crv.Offset(Plane.WorldXY, mod.Value, tol, CurveOffsetCornerStyle.Sharp);
                            if (off != null && off.Length > 0 && off[0] != null && off[0].IsValid)
                            {
                                doc.Objects.Replace(gid, off[0]);
                            }
                        }
                    }
                }
                else if (kind == "array_linear")
                {
                    int totalCount = Math.Max(2, Math.Min(50, (int)Math.Round(mod.SecondaryValue ?? 3.0)));
                    var seedSnapshot = workingIds.ToList();
                    for (int step = 1; step < totalCount; step++)
                    {
                        Transform xf = Transform.Translation(axisVec * (mod.Value * step));
                        foreach (Guid srcId in seedSnapshot)
                        {
                            RhinoObject? srcObj = doc.Objects.FindId(srcId);
                            if (srcObj?.Geometry == null || srcObj.IsDeleted) continue;
                            GeometryBase? copyGeom = srcObj.Geometry.Duplicate();
                            if (copyGeom == null) continue;
                            if (!copyGeom.Transform(xf)) continue;

                            ObjectAttributes attrs = srcObj.Attributes.Duplicate();
                            attrs.SetUserString(LiveScriptCodec.ObjIdKey, scriptId);
                            attrs.SetUserString(LiveScriptCodec.ObjTitleKey, scriptTitle);
                            if (!string.IsNullOrWhiteSpace(bimCategory) &&
                                string.IsNullOrWhiteSpace(attrs.GetUserString(BimRoundTripMetadata.KeyCategory)))
                            {
                                attrs.SetUserString(BimRoundTripMetadata.KeyCategory, bimCategory);
                            }
                            attrs.SetUserString(BimRoundTripMetadata.KeySyncId, Guid.NewGuid().ToString("N").Substring(0, 12));
                            Guid addedId = doc.Objects.Add(copyGeom, attrs);
                            if (addedId != Guid.Empty) workingIds.Add(addedId);
                        }
                    }
                }
            }

            return workingIds.Count;
        }

        private static bool ReplaceMorphedGeometry(RhinoDoc doc, Guid id, GeometryBase geom)
        {
            if (geom is Brep b) return doc.Objects.Replace(id, b);
            if (geom is Curve c) return doc.Objects.Replace(id, c);
            if (geom is Mesh m) return doc.Objects.Replace(id, m);
            if (geom is Extrusion ext) return doc.Objects.Replace(id, ext);
            if (geom is Surface s) return doc.Objects.Replace(id, s);
            if (geom is SubD sd) return doc.Objects.Replace(id, sd);
            return false;
        }

        public static bool Delete(RhinoDoc? doc, string scriptId, bool deleteGeometry, out int deletedObjects)
        {
            deletedObjects = 0;
            if (doc is null || string.IsNullOrWhiteSpace(scriptId)) return false;

            string safeId = LiveScriptCodec.MakeSafeId(scriptId);
            if (!doc.UndoRecordingEnabled) doc.UndoRecordingEnabled = true;
            uint undoSerial = !global::Rhino.Commands.Command.InCommand()
                ? doc.BeginUndoRecord("Mantis Delete LiveScript: " + safeId)
                : 0;
            try
            {
                doc.Strings.Delete(LiveScriptCodec.DocKeyPrefix + safeId);
                if (deleteGeometry)
                {
                    var victims = new List<RhinoObject>();
                    foreach (RhinoObject obj in doc.Objects)
                    {
                        if (obj is null || obj.IsDeleted) continue;
                        string? tagId = obj.Attributes?.GetUserString(LiveScriptCodec.ObjIdKey);
                        if (string.Equals(tagId, safeId, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(tagId, scriptId, StringComparison.OrdinalIgnoreCase))
                        {
                            victims.Add(obj);
                        }
                    }
                    foreach (RhinoObject v in victims)
                    {
                        if (doc.Objects.Delete(v, quiet: true)) deletedObjects++;
                    }
                }
                doc.Views?.Redraw();
                return true;
            }
            finally
            {
                if (undoSerial > 0) doc.EndUndoRecord(undoSerial);
                if (!doc.UndoRecordingEnabled) doc.UndoRecordingEnabled = true;
            }
        }

        internal static int EnsureHierarchicalLayer(RhinoDoc doc, string layerPath, int[]? colorRgb)
        {
            string[] segments = (layerPath ?? string.Empty).Split(new[] { "::" }, StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0) return -1;

            Guid parentId = Guid.Empty;
            string currentPath = string.Empty;
            int resolvedIdx = -1;
            for (int i = 0; i < segments.Length; i++)
            {
                string seg = segments[i].Trim();
                if (string.IsNullOrEmpty(seg)) return -1;
                currentPath = string.IsNullOrEmpty(currentPath) ? seg : currentPath + "::" + seg;
                int idx = doc.Layers.FindByFullPath(currentPath, -1);
                if (idx < 0)
                {
                    var layer = new Layer { Name = seg };
                    if (parentId != Guid.Empty) layer.ParentLayerId = parentId;
                    if (i == segments.Length - 1 && colorRgb != null && colorRgb.Length >= 3)
                    {
                        layer.Color = Color.FromArgb(
                            Math.Max(0, Math.Min(255, colorRgb[0])),
                            Math.Max(0, Math.Min(255, colorRgb[1])),
                            Math.Max(0, Math.Min(255, colorRgb[2])));
                    }
                    idx = doc.Layers.Add(layer);
                    if (idx < 0) return -1;
                }
                Layer resolved = doc.Layers.FindIndex(idx);
                parentId = resolved != null ? resolved.Id : Guid.Empty;
                resolvedIdx = idx;
            }
            return resolvedIdx;
        }
    }
}
