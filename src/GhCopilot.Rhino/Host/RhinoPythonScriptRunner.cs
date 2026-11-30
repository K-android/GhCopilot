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

            // Snapshot existing object IDs, runtime serial numbers, and lightweight geometry clones (capped at 40) for diff preview.
            var beforeObjects = new Dictionary<Guid, uint>();
            var beforeGeomSnapshots = new Dictionary<Guid, GeometryBase>();
            int beforeInvalidCount = 0;
            foreach (RhinoObject obj in doc.Objects)
            {
                if (obj == null || obj.IsDeleted) continue;
                beforeObjects[obj.Id] = obj.RuntimeSerialNumber;
                if (obj.Geometry != null && !obj.Geometry.IsValid) beforeInvalidCount++;
                if (beforeGeomSnapshots.Count < 40 && obj.Geometry != null && obj.Geometry.IsValid && !obj.IsHidden)
                {
                    GeometryBase? dup = obj.Geometry.Duplicate();
                    if (dup != null) beforeGeomSnapshots[obj.Id] = dup;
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

            uint undoSerial = doc.BeginUndoRecord(undoLabel);
            bool undoEnded = false;

            try
            {
                py.SetupScriptContext(doc);
                py.SetVariable("doc", doc);

                // Ensure scriptcontext.doc is pointed at the active RhinoDoc and Rhino/System are ready.
                string preamble =
                    "import Rhino\n" +
                    "import Rhino.Geometry as rg\n" +
                    "import scriptcontext as sc\n" +
                    "sc.doc = doc\n";

                bool executed = py.ExecuteScript(preamble + "\n" + code);
                doc.EndUndoRecord(undoSerial);
                undoEnded = true;

                if (!executed)
                {
                    if (undoSerial > 0) doc.Undo();
                    result.Ok = false;
                    result.RolledBack = undoSerial > 0;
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
                        if (result.RemovedPreviewGeometry.Count < 40 && beforeGeomSnapshots.TryGetValue(obj.Id, out GeometryBase? oldGeom))
                        {
                            result.RemovedPreviewGeometry.Add(oldGeom);
                            beforeGeomSnapshots.Remove(obj.Id);
                        }
                    }
                }

                foreach (Guid prevId in beforeObjects.Keys)
                {
                    if (!afterObjects.ContainsKey(prevId))
                    {
                        result.DeletedCount++;
                        if (result.RemovedPreviewGeometry.Count < 40 && beforeGeomSnapshots.TryGetValue(prevId, out GeometryBase? deletedGeom))
                        {
                            result.RemovedPreviewGeometry.Add(deletedGeom);
                            beforeGeomSnapshots.Remove(prevId);
                        }
                    }
                }

                foreach (GeometryBase unused in beforeGeomSnapshots.Values)
                {
                    try { unused.Dispose(); } catch { }
                }
                beforeGeomSnapshots.Clear();

                result.InvalidGeometryCount = afterInvalidCount;
                result.OpenBrepCount = afterOpenBreps;
                result.Stdout = stdout.ToString().Trim();
                result.UndoRecordSerial = undoSerial;

                int newlyInvalid = Math.Max(0, afterInvalidCount - beforeInvalidCount);
                if (rollbackOnInvalidGeometry && newlyInvalid > 0 && (result.CreatedCount + result.ModifiedCount + result.DeletedCount) > 0)
                {
                    if (undoSerial > 0) doc.Undo();
                    result.Ok = false;
                    result.RolledBack = true;
                    result.Error = $"Script introduced {newlyInvalid} invalid Rhino geometry object(s) and was automatically rolled back.";
                    return result;
                }

                doc.Views.Redraw();
                result.Ok = true;
                return result;
            }
            catch (Exception ex)
            {
                if (!undoEnded)
                {
                    try { doc.EndUndoRecord(undoSerial); } catch { }
                }

                bool didRollback = false;
                if (undoSerial > 0)
                {
                    try
                    {
                        didRollback = doc.Undo();
                        doc.Views.Redraw();
                    }
                    catch { }
                }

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
                foreach (GeometryBase unused in beforeGeomSnapshots.Values)
                {
                    try { unused.Dispose(); } catch { }
                }
                beforeGeomSnapshots.Clear();
            }
        }
    }
}
