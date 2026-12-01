using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text.Json;
using GhCopilot.Core.Rhino;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;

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

            uint undoSerial = doc.BeginUndoRecord("Mantis LiveScript: " + def.Title);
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
                    doc.Objects.Delete(oldObj, quiet: true);
                }

                string fullPython = LiveScriptCodec.BuildExecutablePython(def);
                RhinoPythonRunResult pyRes = RhinoPythonScriptRunner.Execute(
                    doc,
                    fullPython,
                    "LiveScript: " + def.Title,
                    rollbackOnInvalidGeometry: true);

                if (!pyRes.Ok)
                {
                    if (undoSerial > 0)
                    {
                        doc.EndUndoRecord(undoSerial);
                        undoSerial = 0;
                        doc.Undo();
                    }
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
            }
        }

        public static LiveScriptRunResult UpdateAndRun(
            RhinoDoc? doc,
            string scriptId,
            Dictionary<string, JsonElement>? paramUpdates)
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
            return SaveAndRun(doc, def);
        }

        public static bool Delete(RhinoDoc? doc, string scriptId, bool deleteGeometry, out int deletedObjects)
        {
            deletedObjects = 0;
            if (doc is null || string.IsNullOrWhiteSpace(scriptId)) return false;

            string safeId = LiveScriptCodec.MakeSafeId(scriptId);
            uint undoSerial = doc.BeginUndoRecord("Mantis Delete LiveScript: " + safeId);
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
