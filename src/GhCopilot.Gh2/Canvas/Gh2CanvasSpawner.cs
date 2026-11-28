using System;
using System.Collections.Generic;
using System.Globalization;
using Eto.Drawing;
using GhCopilot.Core.Graph;
using GhCopilot.Core.Index;
using Grasshopper2.Components;
using Grasshopper2.Doc;
using Grasshopper2.Parameters;
using Grasshopper2.Parameters.Special;
using Grasshopper2.UI;
using Grasshopper2.Undo;

namespace GhCopilot.Gh2.Canvas
{
    public sealed class Gh2SpawnResult
    {
        public List<Guid> AddedObjectIds { get; } = new List<Guid>();
        public int WireCount { get; set; }
        public List<string> Warnings { get; } = new List<string>();
        public List<string> RuntimeMessages { get; } = new List<string>();
        public List<string> MissingInputs { get; } = new List<string>();
        public List<string> InvalidInputs { get; } = new List<string>();

        public void Reject(Document doc)
        {
            if (doc is null) return;
            foreach (Guid id in AddedObjectIds)
            {
                try
                {
                    doc.Objects.Remove(id);
                }
                catch (Exception)
                {
                    // Best-effort cleanup.
                }
            }
            AddedObjectIds.Clear();
        }
    }

    /// <summary>
    /// Instantiates a validated <see cref="GraphSpec"/> onto an active Grasshopper 2 <see cref="Document"/>,
    /// wires parameters, applies slider/panel/toggle settings, runs the solution, and reports runtime messages.
    /// Must be called on Rhino's UI thread.
    /// </summary>
    public static class Gh2CanvasSpawner
    {
        public static Gh2SpawnResult Spawn(
            Document doc,
            GraphSpec spec,
            Func<string, ComponentRecord?> recordResolver,
            Func<Guid, Type?> typeResolver)
        {
            if (doc is null) throw new ArgumentNullException(nameof(doc));
            if (spec is null) throw new ArgumentNullException(nameof(spec));
            if (recordResolver is null) throw new ArgumentNullException(nameof(recordResolver));
            if (typeResolver is null) throw new ArgumentNullException(nameof(typeResolver));

            var result = new Gh2SpawnResult();
            var spawned = new Dictionary<string, IDocumentObject>(StringComparer.Ordinal);
            var addedObjs = new List<IDocumentObject>();

            foreach (NodeSpec node in spec.Nodes)
            {
                ComponentRecord? rec = recordResolver(node.Ref);
                IDocumentObject obj = CreateDocumentObject(node, rec, typeResolver);

                doc.Objects.Add(obj, new PointF(node.X, node.Y));
                spawned[node.Id] = obj;
                addedObjs.Add(obj);
                result.AddedObjectIds.Add(obj.InstanceId);
            }

            var undo = new ActionList();
            foreach (WireSpec wire in spec.Wires)
            {
                if (!spawned.TryGetValue(wire.FromNode, out IDocumentObject? fromObj) ||
                    !spawned.TryGetValue(wire.ToNode, out IDocumentObject? toObj))
                {
                    result.Warnings.Add($"Wire skipped: node '{wire.FromNode}' or '{wire.ToNode}' was not spawned.");
                    continue;
                }

                IParameter? srcParam = ResolveOutputParameter(fromObj, wire.FromParam);
                IParameter? dstParam = ResolveInputParameter(toObj, wire.ToParam);
                if (srcParam is null || dstParam is null)
                {
                    result.Warnings.Add($"Wire skipped: could not resolve pin '{wire.FromNode}.{wire.FromParam}' -> '{wire.ToNode}.{wire.ToParam}'.");
                    continue;
                }

                Connections.Connect(srcParam, dstParam, undo);
                result.WireCount++;
            }

            try
            {
                doc.Solution.StartWait(null, SolutionMode.Regular);
            }
            catch (Exception ex)
            {
                result.Warnings.Add($"GH2 solution warning: {ex.Message}");
            }

            var rtMsgs = new List<CanvasRuntimeMessage>();
            foreach (IDocumentObject obj in addedObjs)
            {
                rtMsgs.Clear();
                Gh2CanvasSerializer.CollectMessages(obj, rtMsgs);
                foreach (CanvasRuntimeMessage msg in rtMsgs)
                {
                    result.RuntimeMessages.Add($"[{msg.Level}] {obj.Nomen.Name}: {msg.Message}");
                }
            }

            return result;
        }

        private static IDocumentObject CreateDocumentObject(
            NodeSpec node,
            ComponentRecord? rec,
            Func<Guid, Type?> typeResolver)
        {
            NodeSettings? settings = node.Settings;
            string name = !string.IsNullOrWhiteSpace(settings?.Nickname)
                ? settings!.Nickname!
                : (rec?.Name ?? node.Ref);

            if (rec != null &&
                (rec.Name.IndexOf("Number Slider", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 rec.Name.IndexOf("Slider", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                decimal min = settings?.Min != null ? Convert.ToDecimal(settings.Min.Value, CultureInfo.InvariantCulture) : 0m;
                decimal max = settings?.Max != null ? Convert.ToDecimal(settings.Max.Value, CultureInfo.InvariantCulture) : 100m;
                if (max <= min) max = min + 10m;
                decimal val = settings?.Value != null
                    ? Math.Clamp(Convert.ToDecimal(settings.Value.Value, CultureInfo.InvariantCulture), min, max)
                    : Math.Round((min + max) / 2m, 2);
                int decimals = settings?.Decimals ?? 2;
                if (decimals < 0) decimals = 0;
                if (decimals > 6) decimals = 6;
                return new NumberSliderObject(name, UiNumber.Standard(min, max, val, decimals));
            }

            if (rec != null && rec.Name.IndexOf("Toggle", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                bool initial = settings?.Value != null
                    ? Math.Abs(settings.Value.Value) > 1e-9
                    : (!string.IsNullOrWhiteSpace(settings?.Text) && bool.TryParse(settings!.Text, out bool b) && b);
                return new ToggleObject(initial);
            }

            if (rec != null &&
                (rec.Name.IndexOf("Text", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 rec.Name.IndexOf("Panel", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                string contents = !string.IsNullOrWhiteSpace(settings?.Text)
                    ? settings!.Text!
                    : (settings?.Value != null ? settings.Value.Value.ToString(CultureInfo.InvariantCulture) : string.Empty);
                return new TextInputObject(contents, name);
            }

            if (rec != null)
            {
                Type? objType = typeResolver(rec.ComponentGuid);
                if (objType != null && Activator.CreateInstance(objType) is IDocumentObject created)
                {
                    if (!string.IsNullOrWhiteSpace(settings?.Nickname))
                    {
                        try { created.ModifyNameAndInfo(settings!.Nickname!, created.Nomen.Info); } catch { }
                    }
                    return created;
                }
            }

            throw new InvalidOperationException($"Could not instantiate Grasshopper 2 object for '{node.Ref}' ({rec?.Name ?? "unknown"}).");
        }

        private static IParameter? ResolveOutputParameter(IDocumentObject obj, string paramName)
        {
            if (obj is IParameter standalone)
            {
                return standalone;
            }

            if (obj is Component comp)
            {
                for (int i = 0; i < comp.Parameters.OutputCount; i++)
                {
                    IParameter p = comp.Parameters.Output(i);
                    if (MatchesParamName(p, paramName)) return p;
                }

                if (comp.Parameters.OutputCount > 0)
                {
                    return comp.Parameters.Output(0);
                }
            }

            return null;
        }

        private static IParameter? ResolveInputParameter(IDocumentObject obj, string paramName)
        {
            if (obj is IParameter standalone)
            {
                return standalone;
            }

            if (obj is Component comp)
            {
                for (int i = 0; i < comp.Parameters.InputCount; i++)
                {
                    IParameter p = comp.Parameters.Input(i);
                    if (MatchesParamName(p, paramName)) return p;
                }

                if (int.TryParse(paramName, out int idx) && idx >= 0 && idx < comp.Parameters.InputCount)
                {
                    return comp.Parameters.Input(idx);
                }

                if (comp.Parameters.InputCount > 0)
                {
                    return comp.Parameters.Input(0);
                }
            }

            return null;
        }

        private static bool MatchesParamName(IParameter param, string target)
        {
            if (string.IsNullOrWhiteSpace(target)) return false;
            string n = param.Nomen.Name ?? string.Empty;
            string fb = param.FallbackName ?? string.Empty;
            return string.Equals(n, target, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(fb, target, StringComparison.OrdinalIgnoreCase);
        }
    }
}
