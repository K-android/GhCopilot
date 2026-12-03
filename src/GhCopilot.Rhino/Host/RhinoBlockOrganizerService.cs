#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using GhCopilot.Core.Rhino;
using Rhino;
using Rhino.DocObjects;

namespace GhCopilot.Rhino.Host
{
    public sealed class RhinoBlockAuditReport
    {
        [JsonPropertyName("ok")]
        public bool Ok { get; set; }

        [JsonPropertyName("applied")]
        public bool Applied { get; set; }

        [JsonPropertyName("blockDefinitionCount")]
        public int BlockDefinitionCount { get; set; }

        [JsonPropertyName("blockInstanceCount")]
        public int BlockInstanceCount { get; set; }

        [JsonPropertyName("nestedBlockCount")]
        public int NestedBlockCount { get; set; }

        [JsonPropertyName("unusedBlockCount")]
        public int UnusedBlockCount { get; set; }

        [JsonPropertyName("defaultLayerBlockCount")]
        public int DefaultLayerBlockCount { get; set; }

        [JsonPropertyName("fixedCount")]
        public int FixedCount { get; set; }

        [JsonPropertyName("backupFilePath")]
        public string BackupFilePath { get; set; } = string.Empty;

        [JsonPropertyName("summary")]
        public string Summary { get; set; } = string.Empty;

        [JsonPropertyName("treeLines")]
        public List<string> TreeLines { get; set; } = new List<string>();
    }

    /// <summary>
    /// Audits nested Rhino Block definitions &amp; instances and organizes blocks onto BIM::* layers
    /// while optionally purging unused block definitions under automatic .3dm backup + 1 Undo record.
    /// </summary>
    internal static class RhinoBlockOrganizerService
    {
        public static RhinoBlockAuditReport AuditOrOrganize(
            RhinoDoc? doc,
            bool applyOrganize,
            bool purgeUnusedBlocks = true,
            bool routeBlocksToLayers = true)
        {
            var report = new RhinoBlockAuditReport { Applied = applyOrganize };
            if (doc is null)
            {
                report.Ok = false;
                report.Summary = "No active Rhino document is open.";
                return report;
            }

            var defs = new List<InstanceDefinition>();
            foreach (InstanceDefinition def in doc.InstanceDefinitions)
            {
                if (def is null || def.IsDeleted) continue;
                defs.Add(def);
            }

            var unusedDefs = new List<InstanceDefinition>();
            var defaultLayerInstances = new List<(InstanceObject Instance, InstanceDefinition Def)>();
            int totalInstances = 0;
            int nestedDefs = 0;

            foreach (InstanceDefinition def in defs)
            {
                InstanceObject[]? refs = null;
                try { refs = def.GetReferences(0); } catch { }
                int refCount = refs?.Length ?? 0;
                totalInstances += refCount;

                if (refs != null)
                {
                    foreach (InstanceObject inst in refs)
                    {
                        if (inst is null || inst.IsDeleted) continue;
                        if (inst.Attributes != null && inst.Attributes.LayerIndex == 0)
                        {
                            defaultLayerInstances.Add((inst, def));
                        }
                    }
                }

                var childNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    RhinoObject[]? members = def.GetObjects();
                    if (members != null)
                    {
                        foreach (RhinoObject m in members)
                        {
                            if (m is InstanceObject childInst && childInst.InstanceDefinition != null)
                            {
                                string cname = string.IsNullOrWhiteSpace(childInst.InstanceDefinition.Name)
                                    ? "(Nested)"
                                    : childInst.InstanceDefinition.Name;
                                childNames.Add(cname);
                            }
                        }
                    }
                }
                catch { }

                bool hasChildren = childNames.Count > 0;
                if (hasChildren) nestedDefs++;

                bool inUse = false;
                try { inUse = def.InUse(0) || refCount > 0; } catch { inUse = refCount > 0; }
                if (!inUse) unusedDefs.Add(def);

                if (report.TreeLines.Count < 40)
                {
                    string defName = string.IsNullOrWhiteSpace(def.Name) ? $"Block_{def.Index}" : def.Name;
                    string nestedInfo = hasChildren ? $" | nested: {string.Join(", ", childNames.Take(5))}" : string.Empty;
                    string statusTag = !inUse ? " [unused]" : string.Empty;
                    report.TreeLines.Add($"{defName} ({refCount} inst{nestedInfo}){statusTag}");
                }
            }

            report.BlockDefinitionCount = defs.Count;
            report.BlockInstanceCount = totalInstances;
            report.NestedBlockCount = nestedDefs;
            report.UnusedBlockCount = unusedDefs.Count;
            report.DefaultLayerBlockCount = defaultLayerInstances.Count;

            if (!applyOrganize)
            {
                report.Ok = true;
                report.Summary = defs.Count == 0
                    ? "Active Rhino document contains no block definitions."
                    : $"Blocks Audit: {defs.Count} definition(s) ({nestedDefs} nested), {totalInstances} instance(s), {unusedDefs.Count} unused, {defaultLayerInstances.Count} on Default layer.";
                return report;
            }

            report.BackupFilePath = RhinoActionExecutor.TryCreateAutoBackup3dm(doc) ?? string.Empty;

            int fixedCount = 0;
            if (!doc.UndoRecordingEnabled) doc.UndoRecordingEnabled = true;
            uint undoSerial = !global::Rhino.Commands.Command.InCommand()
                ? doc.BeginUndoRecord("Mantis Organize Blocks & Layers")
                : 0;
            try
            {
                if (routeBlocksToLayers)
                {
                    foreach ((InstanceObject inst, InstanceDefinition def) in defaultLayerInstances)
                    {
                        BimLayerAssignment assign = BimAutoLayerRouter.Resolve(null, def.Name, null, def.Description);
                        string targetLayerPath = assign.MatchedRule
                            ? assign.LayerPath
                            : $"BIM::BLOCKS::{SanitizeLayerSegment(def.Name)}";
                        int layerIdx = RhinoLiveScriptManager.EnsureHierarchicalLayer(doc, targetLayerPath, assign.ColorRgb);
                        if (layerIdx >= 0)
                        {
                            ObjectAttributes attrs = inst.Attributes.Duplicate();
                            attrs.LayerIndex = layerIdx;
                            attrs.SetUserString("BIM_BlockName", def.Name ?? string.Empty);
                            if (assign.MatchedRule && string.IsNullOrWhiteSpace(attrs.GetUserString(BimRoundTripMetadata.KeyCategory)))
                            {
                                attrs.SetUserString(BimRoundTripMetadata.KeyCategory, assign.BimCategory);
                            }
                            if (doc.Objects.ModifyAttributes(inst, attrs, quiet: true))
                            {
                                fixedCount++;
                            }
                        }
                    }
                }

                if (purgeUnusedBlocks)
                {
                    foreach (InstanceDefinition unused in unusedDefs)
                    {
                        try
                        {
                            if (doc.InstanceDefinitions.Delete(unused.Index, deleteReferences: false, quiet: true))
                            {
                                fixedCount++;
                            }
                        }
                        catch { }
                    }
                }

                doc.Views?.Redraw();
            }
            finally
            {
                if (undoSerial > 0) doc.EndUndoRecord(undoSerial);
                if (!doc.UndoRecordingEnabled) doc.UndoRecordingEnabled = true;
            }

            report.FixedCount = fixedCount;
            report.Ok = true;
            report.Summary = $"Organized Blocks: applied {fixedCount} update(s) (routed {defaultLayerInstances.Count} Default-layer instance(s), purged {unusedDefs.Count} unused definition(s)).";
            return report;
        }

        private static string SanitizeLayerSegment(string? name)
        {
            string cleaned = Regex.Replace((name ?? "Block").Trim(), @"[^a-zA-Z0-9_\-\s]+", "_").Trim();
            if (string.IsNullOrEmpty(cleaned)) return "Block";
            return cleaned.Length > 36 ? cleaned.Substring(0, 36).Trim() : cleaned;
        }
    }
}
