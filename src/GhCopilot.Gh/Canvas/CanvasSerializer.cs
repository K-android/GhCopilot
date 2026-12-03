using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using GhCopilot.Core.Graph;
using GhCopilot.Core.Index;
using GhCopilot.Core.Settings;
using Grasshopper.GUI.Base;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Special;
using Grasshopper.Kernel.Types;

namespace GhCopilot.Gh.Canvas
{
    /// <summary>
    /// Serializes selected Grasshopper canvas objects, their connections, parameter settings, data-tree modifiers,
    /// external boundary wires, and RuntimeMessages into a geometry-free CanvasSnapshot respecting privacy settings.
    /// </summary>
    public static class CanvasSerializer
    {
        private const int MaxPanelTextLength = 200;
        public const int MaxAutoInspectNodes = 80;

        public static CanvasSnapshot SerializeSelection(
            GH_Document doc,
            IndexStore indexStore,
            bool includeNonSelectedNeighbors,
            IReadOnlyList<Guid>? fallbackNodeIds = null,
            Func<Guid, string>? stableId = null,
            bool selectionFirst = true,
            bool fallbackToAllCanvasObjects = false)
        {
            if (doc is null) throw new ArgumentNullException(nameof(doc));
            if (indexStore is null) throw new ArgumentNullException(nameof(indexStore));

            var snapshot = new CanvasSnapshot();
            try { snapshot.AllowReadingLockedOutputs = AppSettings.Load().AllowReadingLockedOutputs; } catch { snapshot.AllowReadingLockedOutputs = true; }

            var lockedGroupMemberGuids = new HashSet<Guid>();
            try
            {
                foreach (GH_Group grp in doc.Objects.OfType<GH_Group>())
                {
                    if (grp is null) continue;
                    string nick = (grp.NickName ?? string.Empty).Trim();
                    bool isLockGrp = nick.StartsWith("[LOCK]", StringComparison.OrdinalIgnoreCase) ||
                                     nick.StartsWith("[LOCKED]", StringComparison.OrdinalIgnoreCase);
                    bool isZoneGrp = nick.StartsWith("[ZONE]", StringComparison.OrdinalIgnoreCase) ||
                                     nick.StartsWith("[WORKSPACE]", StringComparison.OrdinalIgnoreCase) ||
                                     nick.StartsWith("Workspace", StringComparison.OrdinalIgnoreCase);
                    if (!isLockGrp && !isZoneGrp) continue;

                    if (isLockGrp && grp.ObjectIDs != null)
                    {
                        foreach (Guid memberId in grp.ObjectIDs) lockedGroupMemberGuids.Add(memberId);
                    }

                    var b = grp.Attributes?.Bounds ?? System.Drawing.RectangleF.Empty;
                    snapshot.Zones.Add(new CanvasZoneBounds
                    {
                        Name = nick,
                        Kind = isLockGrp ? "locked" : "workspace",
                        X = b.X,
                        Y = b.Y,
                        Width = b.Width,
                        Height = b.Height
                    });
                }
            }
            catch { }

            List<IGH_DocumentObject> selected = (selectionFirst ? doc.SelectedObjects() : new List<IGH_DocumentObject>())
                .Where(o => o != null && !(o is GH_Group))
                .OrderBy(o => o.Attributes?.Pivot.X ?? 0f)
                .ThenBy(o => o.Attributes?.Pivot.Y ?? 0f)
                .ThenBy(o => o.InstanceGuid)
                .ToList();

            if (selected.Count == 0)
            {
                selected = (fallbackNodeIds ?? Array.Empty<Guid>())
                    .Select(id => doc.FindObject(id, false))
                    .Where(o => o != null && !(o is GH_Group)).Cast<IGH_DocumentObject>().ToList();
            }

            if (selected.Count == 0 && fallbackToAllCanvasObjects)
            {
                selected = doc.Objects
                    .Where(o => o != null && !(o is GH_Group))
                    .OrderBy(o => o.Attributes?.Pivot.X ?? 0f)
                    .ThenBy(o => o.Attributes?.Pivot.Y ?? 0f)
                    .ThenBy(o => o.InstanceGuid)
                    .Take(MaxAutoInspectNodes)
                    .ToList();
            }

            var idByInstanceGuid = new Dictionary<Guid, string>();
            var selectedInstanceSet = new HashSet<Guid>();
            var includedObjects = new List<(IGH_DocumentObject Obj, string Id, bool IsSelected)>();

            for (int i = 0; i < selected.Count; i++)
            {
                IGH_DocumentObject obj = selected[i];
                string id = stableId?.Invoke(obj.InstanceGuid) ?? $"s{i + 1}";
                idByInstanceGuid[obj.InstanceGuid] = id;
                selectedInstanceSet.Add(obj.InstanceGuid);
                includedObjects.Add((obj, id, true));
            }

            if (includeNonSelectedNeighbors)
            {
                var neighborSet = new Dictionary<Guid, IGH_DocumentObject>();
                foreach (IGH_DocumentObject obj in selected)
                {
                    foreach (IGH_Param input in GetInputParams(obj))
                    {
                        foreach (IGH_Param src in input.Sources)
                        {
                            IGH_DocumentObject owner = GetTopLevelOwner(src);
                            if (!(owner is GH_Group) &&
                                !idByInstanceGuid.ContainsKey(owner.InstanceGuid) &&
                                !neighborSet.ContainsKey(owner.InstanceGuid))
                            {
                                neighborSet[owner.InstanceGuid] = owner;
                            }
                        }
                    }

                    foreach (IGH_Param output in GetOutputParams(obj))
                    {
                        foreach (IGH_Param recipient in output.Recipients)
                        {
                            IGH_DocumentObject owner = GetTopLevelOwner(recipient);
                            if (!(owner is GH_Group) &&
                                !idByInstanceGuid.ContainsKey(owner.InstanceGuid) &&
                                !neighborSet.ContainsKey(owner.InstanceGuid))
                            {
                                neighborSet[owner.InstanceGuid] = owner;
                            }
                        }
                    }
                }

                List<IGH_DocumentObject> sortedNeighbors = neighborSet.Values
                    .OrderBy(o => o.Attributes?.Pivot.X ?? 0f)
                    .ThenBy(o => o.Attributes?.Pivot.Y ?? 0f)
                    .ThenBy(o => o.InstanceGuid)
                    .ToList();

                for (int i = 0; i < sortedNeighbors.Count; i++)
                {
                    IGH_DocumentObject neighbor = sortedNeighbors[i];
                    string id = $"ctx{i + 1}";
                    idByInstanceGuid[neighbor.InstanceGuid] = id;
                    includedObjects.Add((neighbor, id, false));
                }
            }

            foreach ((IGH_DocumentObject obj, string id, bool isSelected) in includedObjects)
            {
                ComponentRecord? record = indexStore.GetByGuid(obj.ComponentGuid);

                var nodeSnap = new CanvasNodeSnapshot
                {
                    Id = id,
                    InstanceGuid = obj.InstanceGuid,
                    ComponentGuid = obj.ComponentGuid,
                    ShortId = record?.ShortId ?? string.Empty,
                    Name = obj.Name ?? string.Empty,
                    NickName = obj.NickName ?? string.Empty,
                    Category = obj.Category ?? string.Empty,
                    SubCategory = obj.SubCategory ?? string.Empty,
                    X = obj.Attributes?.Pivot.X ?? 0f,
                    Y = obj.Attributes?.Pivot.Y ?? 0f,
                    IsSelected = isSelected,
                    IsLocked = (obj is IGH_ActiveObject activeCheck && activeCheck.Locked) || lockedGroupMemberGuids.Contains(obj.InstanceGuid),
                    LockReason = lockedGroupMemberGuids.Contains(obj.InstanceGuid) ? "Inside [LOCK] group" : (obj is IGH_ActiveObject aChk && aChk.Locked ? "Component Locked" : null),
                    Settings = ExtractNodeSettings(obj),
                    Inputs = ExtractParamRecords(obj, isInput: true),
                    Outputs = ExtractParamRecords(obj, isInput: false),
                    OutputSamples = ExtractOutputSamples(obj)
                };

                if (obj is IGH_ActiveObject activeObj)
                {
                    AppendRuntimeMessages(activeObj, GH_RuntimeMessageLevel.Error, "Error", nodeSnap.RuntimeMessages);
                    AppendRuntimeMessages(activeObj, GH_RuntimeMessageLevel.Warning, "Warning", nodeSnap.RuntimeMessages);
                    AppendRuntimeMessages(activeObj, GH_RuntimeMessageLevel.Remark, "Remark", nodeSnap.RuntimeMessages);
                }

                snapshot.Nodes.Add(nodeSnap);
            }

            // Capture internal wires among included nodes.
            var seenWires = new HashSet<(Guid Source, Guid Target)>();
            foreach ((IGH_DocumentObject targetObj, string toId, _) in includedObjects)
            {
                foreach (IGH_Param input in GetInputParams(targetObj))
                {
                    foreach (IGH_Param sourceParam in input.Sources)
                    {
                        IGH_DocumentObject sourceOwner = GetTopLevelOwner(sourceParam);
                        if (!idByInstanceGuid.TryGetValue(sourceOwner.InstanceGuid, out string? fromId))
                        {
                            continue;
                        }

                        string fromParam = Selector(sourceOwner, sourceParam, input: false);
                        string toParam = Selector(targetObj, input, input: true);
                        var key = (sourceParam.InstanceGuid, input.InstanceGuid);
                        if (seenWires.Add(key))
                        {
                            string? mapping = input.DataMapping switch
                            {
                                GH_DataMapping.Flatten => "flatten",
                                GH_DataMapping.Graft => "graft",
                                _ => null
                            };

                            snapshot.Wires.Add(new CanvasWireSnapshot
                            {
                                FromNode = fromId,
                                FromParam = fromParam,
                                ToNode = toId,
                                ToParam = toParam,
                                TargetMapping = mapping,
                                Simplify = input.Simplify ? true : (bool?)null,
                                Reverse = input.Reverse ? true : (bool?)null
                            });
                        }
                    }
                }
            }

            // Capture external boundary wires crossing into/out of the selected set (for Fix Selection preservation).
            foreach (IGH_DocumentObject selectedObj in selected)
            {
                string selectedId = idByInstanceGuid[selectedObj.InstanceGuid];

                foreach (IGH_Param input in GetInputParams(selectedObj))
                {
                    foreach (IGH_Param sourceParam in input.Sources)
                    {
                        IGH_DocumentObject sourceOwner = GetTopLevelOwner(sourceParam);
                        if (!selectedInstanceSet.Contains(sourceOwner.InstanceGuid))
                        {
                            snapshot.ExternalIncomingWires.Add(new CanvasExternalWire
                            {
                                ExternalInstanceGuid = sourceOwner.InstanceGuid,
                                ExternalParamName = Selector(sourceOwner, sourceParam, input: false),
                                SelectedNodeId = selectedId,
                                SelectedParamName = Selector(selectedObj, input, input: true)
                            });
                        }
                    }
                }

                foreach (IGH_Param output in GetOutputParams(selectedObj))
                {
                    foreach (IGH_Param recipient in output.Recipients)
                    {
                        IGH_DocumentObject targetOwner = GetTopLevelOwner(recipient);
                        if (!selectedInstanceSet.Contains(targetOwner.InstanceGuid))
                        {
                            snapshot.ExternalOutgoingWires.Add(new CanvasExternalWire
                            {
                                SelectedNodeId = selectedId,
                                SelectedParamName = Selector(selectedObj, output, input: false),
                                ExternalInstanceGuid = targetOwner.InstanceGuid,
                                ExternalParamName = Selector(targetOwner, recipient, input: true)
                            });
                        }
                    }
                }
            }

            return snapshot;
        }

        public static CanvasSnapshot SerializeObjects(GH_Document doc, IndexStore store, IReadOnlyList<Guid> ids, Func<Guid, string> stableId)
            => SerializeSelection(doc, store, false, ids, stableId, selectionFirst: false);

        private static List<ParamRecord> ExtractParamRecords(IGH_DocumentObject obj, bool isInput)
        {
            var list = new List<ParamRecord>();
            IEnumerable<IGH_Param> parameters = isInput ? GetInputParams(obj) : GetOutputParams(obj);

            if (!isInput && obj is GH_NumberSlider)
            {
                list.Add(new ParamRecord { Name = "Number", NickName = "N", TypeName = "Number", Access = "item" });
                return list;
            }

            if (isInput && obj is GH_NumberSlider)
            {
                return list;
            }

            foreach (IGH_Param p in parameters)
            {
                list.Add(new ParamRecord
                {
                    Name = p.Name ?? string.Empty,
                    NickName = p.NickName ?? string.Empty,
                    TypeName = string.IsNullOrWhiteSpace(p.TypeName) ? "Generic" : p.TypeName,
                    Access = p.Access.ToString().ToLowerInvariant(),
                    Optional = p.Optional
                });
            }

            return list;
        }

        private static NodeSettings? ExtractNodeSettings(IGH_DocumentObject obj)
        {
            NodeSettings? settings = null;

            if (obj is GH_NumberSlider slider)
            {
                int decimals = slider.Slider.Type == GH_SliderAccuracy.Integer
                    ? 0
                    : slider.Slider.DecimalPlaces;

                settings = new NodeSettings
                {
                    Min = (double)slider.Slider.Minimum,
                    Max = (double)slider.Slider.Maximum,
                    Value = (double)slider.CurrentValue,
                    Decimals = decimals,
                    Nickname = string.IsNullOrWhiteSpace(slider.NickName) ? null : slider.NickName
                };
            }
            else if (obj is GH_Panel panel)
            {
                string raw = panel.UserText ?? string.Empty;
                string truncated = raw.Length > MaxPanelTextLength
                    ? raw.Substring(0, MaxPanelTextLength) + "..."
                    : raw;

                settings = new NodeSettings
                {
                    Text = truncated,
                    Nickname = string.IsNullOrWhiteSpace(panel.NickName) ? null : panel.NickName
                };
            }
            else if (GhCopilot.Gh.Script.PythonScriptSpawner.IsScriptObject(obj))
            {
                string? code = GhCopilot.Gh.Script.PythonScriptSpawner.TryExtractCode(obj);
                if (!string.IsNullOrWhiteSpace(code))
                {
                    const int maxCodeLength = 4000;
                    string trimmedCode = code!.Length > maxCodeLength ? code.Substring(0, maxCodeLength) + "\n# ..." : code;
                    settings = new NodeSettings
                    {
                        Text = trimmedCode,
                        Nickname = string.IsNullOrWhiteSpace(obj.NickName) ? null : obj.NickName
                    };
                }
            }
            else if (!string.IsNullOrWhiteSpace(obj.NickName) &&
                     !string.Equals(obj.NickName, obj.Name, StringComparison.OrdinalIgnoreCase))
            {
                settings = new NodeSettings { Nickname = obj.NickName };
            }

            foreach (IGH_Param input in GetInputParams(obj))
            {
                string paramName = Selector(obj, input, input: true);
                if (input.DataMapping == GH_DataMapping.Flatten)
                {
                    settings ??= new NodeSettings();
                    settings.FlattenInputs ??= new List<string>();
                    settings.FlattenInputs.Add(paramName);
                }
                else if (input.DataMapping == GH_DataMapping.Graft)
                {
                    settings ??= new NodeSettings();
                    settings.GraftInputs ??= new List<string>();
                    settings.GraftInputs.Add(paramName);
                }

                if (input.Simplify)
                {
                    settings ??= new NodeSettings();
                    settings.SimplifyInputs ??= new List<string>();
                    settings.SimplifyInputs.Add(paramName);
                }

                if (input.Reverse)
                {
                    settings ??= new NodeSettings();
                    settings.ReverseInputs ??= new List<string>();
                    settings.ReverseInputs.Add(paramName);
                }
            }

            return settings;
        }

        private static void AppendRuntimeMessages(
            IGH_ActiveObject activeObj,
            GH_RuntimeMessageLevel level,
            string levelName,
            List<CanvasRuntimeMessage> target)
        {
            IList<string>? messages = activeObj.RuntimeMessages(level);
            if (messages is null)
            {
                return;
            }

            foreach (string msg in messages)
            {
                if (!string.IsNullOrWhiteSpace(msg))
                {
                    target.Add(new CanvasRuntimeMessage
                    {
                        Level = levelName,
                        Message = msg
                    });
                }
            }
        }

        private static string Selector(IGH_DocumentObject owner, IGH_Param param, bool input)
        {
            if (owner is IGH_Param)
            {
                return string.Empty;
            }

            string name = param.Name ?? string.Empty;
            IEnumerable<IGH_Param> parameters = input ? GetInputParams(owner) : GetOutputParams(owner);
            int matches = 0;
            int occurrence = 0;
            foreach (IGH_Param candidate in parameters)
            {
                if (string.Equals(candidate.Name ?? string.Empty, name, StringComparison.OrdinalIgnoreCase))
                {
                    if (ReferenceEquals(candidate, param))
                    {
                        occurrence = matches;
                    }
                    matches++;
                }
            }

            return matches > 1 ? $"{name}[{occurrence}]" : name;
        }

        private static IEnumerable<IGH_Param> GetInputParams(IGH_DocumentObject obj)
        {
            if (obj is IGH_Component comp)
            {
                return comp.Params.Input;
            }

            if (obj is IGH_Param param)
            {
                return new[] { param };
            }

            return Array.Empty<IGH_Param>();
        }

        private static IEnumerable<IGH_Param> GetOutputParams(IGH_DocumentObject obj)
        {
            if (obj is IGH_Component comp)
            {
                return comp.Params.Output;
            }

            if (obj is IGH_Param param)
            {
                return new[] { param };
            }

            return Array.Empty<IGH_Param>();
        }

        private static IGH_DocumentObject GetTopLevelOwner(IGH_Param param)
        {
            return param.Attributes?.GetTopLevel?.DocObject ?? param;
        }

        private static List<CanvasOutputSample> ExtractOutputSamples(IGH_DocumentObject obj)
        {
            var samples = new List<CanvasOutputSample>();
            try
            {
                foreach (IGH_Param p in GetOutputParams(obj).Take(4))
                {
                    if (p?.VolatileData == null) continue;
                    int count = p.VolatileDataCount;
                    int branches = p.VolatileData.PathCount;
                    if (count <= 0 && branches <= 0) continue;

                    string paramLabel = string.IsNullOrWhiteSpace(p.NickName) ? (p.Name ?? "out") : p.NickName;
                    string summary;
                    if (count <= 0)
                    {
                        summary = "0 items";
                    }
                    else
                    {
                        var numbers = new List<double>();
                        int boolTrue = 0, boolFalse = 0;
                        int curveClosed = 0, curveOpen = 0;
                        var curveLens = new List<double>();
                        int brepSolid = 0, brepOpen = 0;
                        var textSnippets = new List<string>();
                        string firstTypeName = string.Empty;
                        int nonNull = 0;

                        foreach (IGH_Goo? goo in p.VolatileData.AllData(true))
                        {
                            if (goo == null) continue;
                            nonNull++;
                            if (nonNull > 200) break;
                            if (string.IsNullOrEmpty(firstTypeName)) firstTypeName = goo.TypeName ?? "item";

                            if ((goo is GH_Number || goo is GH_Integer) && GH_Convert.ToDouble(goo, out double dv, GH_Conversion.Both))
                            {
                                numbers.Add(dv);
                            }
                            else if (goo is GH_Boolean gb)
                            {
                                if (gb.Value) boolTrue++;
                                else boolFalse++;
                            }
                            else if (goo is GH_Curve gc && gc.Value != null)
                            {
                                if (gc.Value.IsClosed) curveClosed++;
                                else curveOpen++;
                                if (curveLens.Count < 12)
                                {
                                    curveLens.Add(gc.Value.GetLength());
                                }
                            }
                            else if (goo is GH_Brep gbr && gbr.Value != null)
                            {
                                if (gbr.Value.IsSolid) brepSolid++;
                                else brepOpen++;
                            }
                            else if (textSnippets.Count < 3)
                            {
                                string s = (goo.ToString() ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
                                if (s.Length > 42) s = s.Substring(0, 41) + "…";
                                if (!string.IsNullOrEmpty(s)) textSnippets.Add(s);
                            }
                        }

                        if (numbers.Count > 0 && numbers.Count == nonNull)
                        {
                            numbers.Sort();
                            if (count <= 6)
                            {
                                summary = $"{count} numbers: [{string.Join(", ", numbers.Select(v => v.ToString("0.##", CultureInfo.InvariantCulture)))}]";
                            }
                            else
                            {
                                string smallest3 = string.Join(", ", numbers.Take(3).Select(v => v.ToString("0.##", CultureInfo.InvariantCulture)));
                                string minStr = numbers[0].ToString("0.##", CultureInfo.InvariantCulture);
                                string maxStr = numbers[numbers.Count - 1].ToString("0.##", CultureInfo.InvariantCulture);
                                summary = $"{count} numbers: smallest=[{smallest3}], range=[{minStr}..{maxStr}]";
                            }
                        }
                        else if ((boolTrue + boolFalse) > 0 && (boolTrue + boolFalse) == nonNull)
                        {
                            summary = $"{count} booleans ({boolTrue} True, {boolFalse} False)";
                        }
                        else if ((curveClosed + curveOpen) > 0 && (curveClosed + curveOpen) == nonNull)
                        {
                            curveLens.Sort();
                            string lenHint = curveLens.Count > 0
                                ? $", lengths=[{string.Join(", ", curveLens.Take(4).Select(v => v.ToString("0.##", CultureInfo.InvariantCulture)))}..{curveLens[curveLens.Count - 1].ToString("0.##", CultureInfo.InvariantCulture)}]"
                                : string.Empty;
                            summary = $"{count} curves ({curveClosed} closed, {curveOpen} open){lenHint}";
                        }
                        else if ((brepSolid + brepOpen) > 0 && (brepSolid + brepOpen) == nonNull)
                        {
                            summary = $"{count} breps ({brepSolid} solid, {brepOpen} open)";
                        }
                        else
                        {
                            string kind = string.IsNullOrWhiteSpace(firstTypeName) ? "item" : firstTypeName;
                            string preview = textSnippets.Count > 0 ? ": [" + string.Join(", ", textSnippets) + "]" : string.Empty;
                            summary = $"{count} {kind}(s){preview}";
                        }

                        if (branches > 1)
                        {
                            summary += $" in {branches} branches";
                        }
                    }

                    if (summary.Length > 150) summary = summary.Substring(0, 149) + "…";
                    samples.Add(new CanvasOutputSample
                    {
                        Param = paramLabel,
                        Branches = branches,
                        Count = count,
                        Summary = summary
                    });
                }
            }
            catch { }
            return samples;
        }

        public static string SummarizeSolvedOutputs(
            GH_Document doc,
            IReadOnlyList<Guid>? nodeGuids,
            Func<Guid, string>? idFormatter = null)
        {
            if (doc is null || nodeGuids is null || nodeGuids.Count == 0)
            {
                return string.Empty;
            }

            var lines = new List<string>();
            foreach (Guid gid in nodeGuids)
            {
                if (lines.Count >= 6) break;
                IGH_DocumentObject? obj = doc.FindObject(gid, false);
                if (obj == null || obj is GH_Group) continue;

                List<CanvasOutputSample> outs = ExtractOutputSamples(obj);
                if (outs.Count == 0) continue;

                CanvasOutputSample mainOut = outs[outs.Count - 1];
                string shortId = idFormatter != null ? idFormatter(gid) : string.Empty;
                string disp = !string.IsNullOrWhiteSpace(obj.NickName) && !string.Equals(obj.NickName, obj.Name, StringComparison.OrdinalIgnoreCase)
                    ? obj.NickName
                    : (obj.Name ?? "Component");
                string tag = string.IsNullOrWhiteSpace(shortId) ? disp : $"{disp} ({shortId})";
                lines.Add($"- **{tag}**: {mainOut.Summary}");
            }

            return lines.Count > 0
                ? "**Verified solved outputs:**\n" + string.Join("\n", lines)
                : string.Empty;
        }
    }
}
