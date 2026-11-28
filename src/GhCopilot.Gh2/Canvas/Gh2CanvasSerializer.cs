using System;
using System.Collections.Generic;
using System.Linq;
using GhCopilot.Core.Graph;
using GhCopilot.Core.Index;
using Grasshopper2.Components;
using Grasshopper2.Doc;
using Grasshopper2.Parameters;
using Grasshopper2.UI;

namespace GhCopilot.Gh2.Canvas
{
    /// <summary>
    /// Captures live Grasshopper 2 document state, nodes, wires, and solution messages
    /// into a framework-agnostic <see cref="CanvasSnapshot"/> for <see cref="Copilot.Core"/>.
    /// </summary>
    public static class Gh2CanvasSerializer
    {
        public static Document? GetActiveDocument()
        {
            return Editor.Instance?.Canvas?.Document;
        }

        public static CanvasSnapshot Capture(
            Document? doc,
            IndexStore? store = null,
            bool selectionFirst = true,
            int maxNodes = 80)
        {
            var snapshot = new CanvasSnapshot();
            if (doc is null)
            {
                return snapshot;
            }

            List<IDocumentObject> allObjects = doc.Objects.Forwards.Where(o => o != null).ToList();
            List<IDocumentObject> selected = allObjects.Where(o => o.Selected).ToList();
            List<IDocumentObject> scoped = (selectionFirst && selected.Count > 0 ? selected : allObjects)
                .Take(Math.Max(1, maxNodes))
                .ToList();

            var guidToAlias = new Dictionary<Guid, string>();
            for (int i = 0; i < scoped.Count; i++)
            {
                guidToAlias[scoped[i].InstanceId] = "c" + (i + 1);
            }

            foreach (IDocumentObject obj in scoped)
            {
                string alias = guidToAlias[obj.InstanceId];
                string objName = !string.IsNullOrWhiteSpace(obj.Nomen.Name) ? obj.Nomen.Name : (obj.DisplayName ?? "Object");
                ComponentRecord? indexed = store?.AllComponents.FirstOrDefault(r =>
                    string.Equals(r.Name, objName, StringComparison.OrdinalIgnoreCase));

                float x = obj.Attributes?.Pivot.X ?? 0f;
                float y = obj.Attributes?.Pivot.Y ?? 0f;

                var nodeSnap = new CanvasNodeSnapshot
                {
                    Id = alias,
                    InstanceGuid = obj.InstanceId,
                    ComponentGuid = obj.GetType().GUID,
                    ShortId = indexed?.ShortId ?? string.Empty,
                    Name = objName,
                    NickName = obj.DisplayName ?? objName,
                    Category = obj.Nomen.Chapter ?? string.Empty,
                    SubCategory = obj.Nomen.Section ?? string.Empty,
                    X = x,
                    Y = y,
                    IsSelected = obj.Selected
                };

                CollectMessages(obj, nodeSnap.RuntimeMessages);
                snapshot.Nodes.Add(nodeSnap);
            }

            foreach (IDocumentObject obj in scoped)
            {
                string dstAlias = guidToAlias[obj.InstanceId];
                if (obj is Component comp)
                {
                    for (int i = 0; i < comp.Parameters.InputCount; i++)
                    {
                        IParameter inputParam = comp.Parameters.Input(i);
                        string inName = !string.IsNullOrWhiteSpace(inputParam.Nomen.Name) ? inputParam.Nomen.Name : ("in" + i);
                        AddInputWires(doc, inputParam, dstAlias, inName, guidToAlias, snapshot);
                    }
                }
                else if (obj is IParameter param)
                {
                    AddInputWires(doc, param, dstAlias, obj.Nomen.Name ?? "in", guidToAlias, snapshot);
                }
            }

            return snapshot;
        }

        private static void AddInputWires(
            Document doc,
            IParameter targetParam,
            string dstAlias,
            string dstParamName,
            Dictionary<Guid, string> guidToAlias,
            CanvasSnapshot snapshot)
        {
            for (int i = 0; i < targetParam.Inputs.Count; i++)
            {
                Guid srcParamId = targetParam.Inputs[i];
                IParameter? srcParam = doc.Objects.FindParameter(srcParamId);
                if (srcParam is null) continue;

                Guid srcOwnerGuid = ResolveOwnerGuid(doc, srcParam);
                if (guidToAlias.TryGetValue(srcOwnerGuid, out string? srcAlias))
                {
                    snapshot.Wires.Add(new CanvasWireSnapshot
                    {
                        FromNode = srcAlias,
                        FromParam = !string.IsNullOrWhiteSpace(srcParam.Nomen.Name) ? srcParam.Nomen.Name : srcParam.FallbackName,
                        ToNode = dstAlias,
                        ToParam = dstParamName
                    });
                }
            }
        }

        private static Guid ResolveOwnerGuid(Document doc, IParameter param)
        {
            foreach (IDocumentObject obj in doc.Objects.Forwards)
            {
                if (obj.InstanceId == param.InstanceId)
                {
                    return obj.InstanceId;
                }

                if (obj is Component comp)
                {
                    for (int i = 0; i < comp.Parameters.OutputCount; i++)
                    {
                        if (comp.Parameters.Output(i).InstanceId == param.InstanceId)
                        {
                            return comp.InstanceId;
                        }
                    }
                }
            }

            return param.InstanceId;
        }

        public static void CollectMessages(IDocumentObject obj, List<CanvasRuntimeMessage> target)
        {
            try
            {
                ObjectSolutionState state = obj.State;
                if (state.FaultException != null)
                {
                    target.Add(new CanvasRuntimeMessage
                    {
                        Level = "Error",
                        Message = state.FaultException.Message
                    });
                }

                SolutionData? data = state.Data;
                if (data is null) return;

                foreach (Message err in data.Messages.Errors)
                {
                    if (!string.IsNullOrWhiteSpace(err.Text))
                    {
                        target.Add(new CanvasRuntimeMessage { Level = "Error", Message = err.Text });
                    }
                }

                foreach (Message warn in data.Messages.Warnings)
                {
                    if (!string.IsNullOrWhiteSpace(warn.Text))
                    {
                        target.Add(new CanvasRuntimeMessage { Level = "Warning", Message = warn.Text });
                    }
                }
            }
            catch (Exception)
            {
                // Best-effort message collection.
            }
        }
    }
}
