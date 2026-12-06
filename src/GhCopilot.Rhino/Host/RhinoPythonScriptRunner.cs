using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using GhCopilot.Core.Host;
using GhCopilot.Core.Rhino;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rhino.Runtime;

namespace GhCopilot.Rhino.Host
{
    internal sealed class RhinoPythonRunResult
    {
        public bool Ok { get; set; }
        public bool RolledBack { get; set; }
        public string Stdout { get; set; } = string.Empty;
        public string Error { get; set; } = string.Empty;
        public int CreatedCount { get; set; }
        public int ModifiedCount { get; set; }
        public int DeletedCount { get; set; }
        public int InvalidGeometryCount { get; set; }
        public int OpenBrepCount { get; set; }
        public List<Guid> CreatedIds { get; set; } = new List<Guid>();
        public uint UndoRecordSerial { get; set; }
        public List<GeometryBase> AddedPreviewGeometry { get; } = new List<GeometryBase>();
        public List<GeometryBase> RemovedPreviewGeometry { get; } = new List<GeometryBase>();
    }

    /// <summary>
    /// Executes validated RhinoCommon Python scripts inside the active Rhino 8/9 document,
    /// wrapped in a single undo record with automatic rollback on runtime error or invalid geometry.
    /// Must be invoked on the Rhino UI thread.
    /// </summary>
    internal static class RhinoPythonScriptRunner
    {
        private const int MaxStdoutChars = 8000;

        public static RhinoPythonRunResult Execute(
            RhinoDoc? doc,
            string code,
            string? description = null,
            bool rollbackOnInvalidGeometry = true)
        {
            var result = new RhinoPythonRunResult();

            if (doc == null)
            {
                result.Ok = false;
                result.Error = "No active Rhino document is open.";
                return result;
            }

            RhinoPythonValidationResult safety = RhinoPythonSafetyValidator.Validate(code);
            if (!safety.IsAllowed)
            {
                result.Ok = false;
                result.Error = "Script blocked by Mantis safety guard: " + string.Join(" ", safety.BlockedReasons);
                return result;
            }

            PythonScript? py = null;
            try
            {
                py = PythonScript.Create();
            }
            catch (Exception ex)
            {
                result.Ok = false;
                result.Error = "Failed to initialize Rhino PythonScript runtime: " + ex.Message;
                return result;
            }

            if (py == null)
            {
                result.Ok = false;
                result.Error = "Rhino IronPython runtime is unavailable in this Rhino session. Use 'execute_rhino_ops' or load Rhino's IronPython plug-in.";
                return result;
            }

            if (!doc.UndoRecordingEnabled)
            {
                doc.UndoRecordingEnabled = true;
            }

            // Snapshot existing object IDs, runtime serial numbers, attributes, and geometry clones
            // for deterministic in-place rollback (capped at 500 objects to bound memory).
            var beforeObjects = new Dictionary<Guid, uint>();
            var beforeGeomSnapshots = new Dictionary<Guid, GeometryBase>();
            var beforeAttrSnapshots = new Dictionary<Guid, ObjectAttributes>();
            int beforeInvalidCount = 0;
            foreach (RhinoObject obj in doc.Objects)
            {
                if (obj == null || obj.IsDeleted) continue;
                beforeObjects[obj.Id] = obj.RuntimeSerialNumber;
                if (obj.Geometry != null && !obj.Geometry.IsValid) beforeInvalidCount++;
                if (beforeGeomSnapshots.Count < 500 && obj.Geometry != null)
                {
                    GeometryBase? dup = obj.Geometry.Duplicate();
                    if (dup != null) beforeGeomSnapshots[obj.Id] = dup;
                }
                if (beforeAttrSnapshots.Count < 500 && obj.Attributes != null)
                {
                    beforeAttrSnapshots[obj.Id] = obj.Attributes.Duplicate();
                }
            }

            var stdout = new StringBuilder();
            py.Output = text =>
            {
                if (string.IsNullOrEmpty(text)) return;
                if (stdout.Length < MaxStdoutChars)
                {
                    int remaining = MaxStdoutChars - stdout.Length;
                    stdout.Append(text.Length <= remaining ? text : text.Substring(0, remaining));
                }
            };

            string undoLabel = string.IsNullOrWhiteSpace(description)
                ? "Mantis RhinoCommon Script"
                : "Mantis: " + description!.Trim();
            if (undoLabel.Length > 80) undoLabel = undoLabel.Substring(0, 80);

            bool manageManualUndo = !global::Rhino.Commands.Command.InCommand();
            uint undoSerial = manageManualUndo ? doc.BeginUndoRecord(undoLabel) : 0;
            bool undoEnded = false;

            try
            {
                py.SetupScriptContext(doc);
                py.SetVariable("doc", doc);

                // Ensure scriptcontext.doc is pointed at the active RhinoDoc and Rhino/System/mh helpers are ready.
                string preamble =
                    "import System\n" +
                    "import Rhino\n" +
                    "import Rhino.Geometry as rg\n" +
                    "import scriptcontext as sc\n" +
                    "sc.doc = doc\n" +
                    MantisPythonHelpers.BuildPreamble() + "\n";

                bool executed = py.ExecuteScript(preamble + "\n" + code);
                if (undoSerial > 0)
                {
                    doc.EndUndoRecord(undoSerial);
                    undoEnded = true;
                }

                if (!executed)
                {
                    result.Ok = false;
                    result.RolledBack = RollbackDocumentMutations(doc, beforeObjects, beforeGeomSnapshots, beforeAttrSnapshots);
                    result.Stdout = stdout.ToString().Trim();
                    result.Error = "Python script returned false (execution did not complete).";
                    return result;
                }

                // Diff document objects before vs after.
                var afterObjects = new Dictionary<Guid, uint>();
                int afterInvalidCount = 0;
                int afterOpenBreps = 0;

                foreach (RhinoObject obj in doc.Objects)
                {
                    if (obj == null || obj.IsDeleted) continue;
                    afterObjects[obj.Id] = obj.RuntimeSerialNumber;
                    if (obj.Geometry != null && !obj.Geometry.IsValid) afterInvalidCount++;
                    if (obj.Geometry is Brep b && !b.IsSolid) afterOpenBreps++;

                    if (!beforeObjects.TryGetValue(obj.Id, out uint prevSerial))
                    {
                        result.CreatedCount++;
                        result.CreatedIds.Add(obj.Id);
                        if (result.AddedPreviewGeometry.Count < 40 && obj.Geometry != null && obj.Geometry.IsValid)
                        {
                            GeometryBase? dup = obj.Geometry.Duplicate();
                            if (dup != null) result.AddedPreviewGeometry.Add(dup);
                        }
                    }
                    else if (prevSerial != obj.RuntimeSerialNumber)
                    {
                        result.ModifiedCount++;
                        if (result.AddedPreviewGeometry.Count < 40 && obj.Geometry != null && obj.Geometry.IsValid)
                        {
                            GeometryBase? dup = obj.Geometry.Duplicate();
                            if (dup != null) result.AddedPreviewGeometry.Add(dup);
                        }
                        if (result.RemovedPreviewGeometry.Count < 40 && beforeGeomSnapshots.TryGetValue(obj.Id, out GeometryBase? oldGeom) && oldGeom != null)
                        {
                            GeometryBase? oldCopy = oldGeom.Duplicate();
                            if (oldCopy != null) result.RemovedPreviewGeometry.Add(oldCopy);
                        }
                    }
                }

                foreach (Guid prevId in beforeObjects.Keys)
                {
                    if (!afterObjects.ContainsKey(prevId))
                    {
                        result.DeletedCount++;
                        if (result.RemovedPreviewGeometry.Count < 40 && beforeGeomSnapshots.TryGetValue(prevId, out GeometryBase? deletedGeom) && deletedGeom != null)
                        {
                            GeometryBase? delCopy = deletedGeom.Duplicate();
                            if (delCopy != null) result.RemovedPreviewGeometry.Add(delCopy);
                        }
                    }
                }

                result.InvalidGeometryCount = afterInvalidCount;
                result.OpenBrepCount = afterOpenBreps;
                result.Stdout = stdout.ToString().Trim();
                result.UndoRecordSerial = undoSerial;

                int newlyInvalid = Math.Max(0, afterInvalidCount - beforeInvalidCount);
                if (rollbackOnInvalidGeometry && newlyInvalid > 0 && (result.CreatedCount + result.ModifiedCount + result.DeletedCount) > 0)
                {
                    result.Ok = false;
                    result.RolledBack = RollbackDocumentMutations(doc, beforeObjects, beforeGeomSnapshots, beforeAttrSnapshots);
                    result.Error = $"Script introduced {newlyInvalid} invalid Rhino geometry object(s) and was automatically rolled back.";
                    return result;
                }

                doc.Views.Redraw();
                result.Ok = true;
                return result;
            }
            catch (Exception ex)
            {
                if (undoSerial > 0 && !undoEnded)
                {
                    try { doc.EndUndoRecord(undoSerial); undoEnded = true; } catch { }
                }

                bool didRollback = false;
                try
                {
                    didRollback = RollbackDocumentMutations(doc, beforeObjects, beforeGeomSnapshots, beforeAttrSnapshots);
                }
                catch { }

                result.Ok = false;
                result.RolledBack = didRollback;
                result.Stdout = stdout.ToString().Trim();
                string errMsg = ex.Message ?? "Python execution failed.";
                string apiHint = DotNetApiReflector.TryBuildErrorReflectionHint(errMsg, new[] { "RhinoCommon", "Grasshopper" });
                result.Error = string.IsNullOrWhiteSpace(apiHint) ? errMsg : $"{errMsg}\n\n{apiHint}";
                return result;
            }
            finally
            {
                if (undoSerial > 0 && !undoEnded)
                {
                    try { doc.EndUndoRecord(undoSerial); } catch { }
                }
                if (!doc.UndoRecordingEnabled)
                {
                    try { doc.UndoRecordingEnabled = true; } catch { }
                }
                foreach (GeometryBase unused in beforeGeomSnapshots.Values)
                {
                    try { unused.Dispose(); } catch { }
                }
                beforeGeomSnapshots.Clear();
                foreach (ObjectAttributes unusedAttr in beforeAttrSnapshots.Values)
                {
                    try { unusedAttr.Dispose(); } catch { }
                }
                beforeAttrSnapshots.Clear();
            }
        }

        /// <summary>
        /// Deterministically rolls back only mutations introduced during the failed Python script execution.
        /// Never calls raw <c>doc.Undo()</c>, so zero-mutation errors (like SyntaxError) never undo prior turns.
        /// </summary>
        private static bool RollbackDocumentMutations(
            RhinoDoc doc,
            Dictionary<Guid, uint> beforeObjects,
            Dictionary<Guid, GeometryBase> beforeGeoms,
            Dictionary<Guid, ObjectAttributes> beforeAttrs)
        {
            var currentSerials = new Dictionary<Guid, uint>();
            var createdIds = new List<Guid>();
            var modifiedIds = new List<Guid>();

            foreach (RhinoObject obj in doc.Objects)
            {
                if (obj == null || obj.IsDeleted) continue;
                currentSerials[obj.Id] = obj.RuntimeSerialNumber;
                if (!beforeObjects.TryGetValue(obj.Id, out uint oldSerial))
                {
                    createdIds.Add(obj.Id);
                }
                else if (oldSerial != obj.RuntimeSerialNumber)
                {
                    modifiedIds.Add(obj.Id);
                }
            }

            var deletedIds = new List<Guid>();
            foreach (Guid prevId in beforeObjects.Keys)
            {
                if (!currentSerials.ContainsKey(prevId))
                {
                    deletedIds.Add(prevId);
                }
            }

            if (createdIds.Count == 0 && modifiedIds.Count == 0 && deletedIds.Count == 0)
            {
                return false;
            }

            foreach (Guid cid in createdIds)
            {
                try { doc.Objects.Delete(cid, quiet: true); } catch { }
            }

            foreach (Guid mid in modifiedIds)
            {
                try
                {
                    if (beforeGeoms.TryGetValue(mid, out GeometryBase? origGeom) && origGeom != null)
                    {
                        GeometryBase? dup = origGeom.Duplicate();
                        if (dup != null) ReplaceGeometryByConcreteType(doc, mid, dup);
                    }
                    if (beforeAttrs.TryGetValue(mid, out ObjectAttributes? origAttr) && origAttr != null)
                    {
                        doc.Objects.ModifyAttributes(mid, origAttr.Duplicate(), true);
                    }
                }
                catch { }
            }

            foreach (Guid did in deletedIds)
            {
                try
                {
                    if (beforeGeoms.TryGetValue(did, out GeometryBase? origGeom) && origGeom != null)
                    {
                        GeometryBase? dup = origGeom.Duplicate();
                        if (dup != null)
                        {
                            ObjectAttributes? attrCopy = beforeAttrs.TryGetValue(did, out ObjectAttributes? origAttr) && origAttr != null
                                ? origAttr.Duplicate()
                                : null;
                            doc.Objects.Add(dup, attrCopy);
                        }
                    }
                }
                catch { }
            }

            doc.Views?.Redraw();
            return true;
        }

        private static bool ReplaceGeometryByConcreteType(RhinoDoc doc, Guid id, GeometryBase geom)
        {
            if (geom is Brep b) return doc.Objects.Replace(id, b);
            if (geom is Curve c) return doc.Objects.Replace(id, c);
            if (geom is Mesh m) return doc.Objects.Replace(id, m);
            if (geom is Extrusion ext) return doc.Objects.Replace(id, ext);
            if (geom is Surface s) return doc.Objects.Replace(id, s);
            if (geom is SubD sd) return doc.Objects.Replace(id, sd);
            return false;
        }
    }
}
