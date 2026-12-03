using System;
using GhCopilot.Core.Host;
using Rhino;

namespace GhCopilot.Rhino.Host
{
    /// <summary>
    /// Linked into both <c>GhCopilot.Rhino</c> and <c>GhCopilot.Gh</c> so all UI-thread mutations
    /// route cleanly through <c>MantisApply</c> and undo actions use native <c>_Undo</c>.
    /// </summary>
    internal static class RhinoCommandScope
    {
        public static T ExecuteInRhinoCommand<T>(Func<RhinoDoc?, T> work)
        {
            if (work == null) throw new ArgumentNullException(nameof(work));

            RhinoDoc? activeDoc = RhinoDoc.ActiveDoc;
            if (activeDoc != null && !activeDoc.UndoRecordingEnabled)
            {
                activeDoc.UndoRecordingEnabled = true;
            }

            if (activeDoc != null && !global::Rhino.Commands.Command.InCommand())
            {
                T result = default!;
                bool ran = RhinoCommandDispatchBridge.TryRunInCommand(
                    () => RhinoApp.RunScript("_-MantisApply", false),
                    docObj => { result = work((docObj as RhinoDoc) ?? RhinoDoc.ActiveDoc); },
                    () =>
                    {
                        RhinoDoc? d = RhinoDoc.ActiveDoc;
                        if (d != null && !d.UndoRecordingEnabled) d.UndoRecordingEnabled = true;
                    });

                if (ran)
                {
                    return result;
                }
            }

            try
            {
                return work(activeDoc);
            }
            finally
            {
                if (activeDoc != null && !activeDoc.UndoRecordingEnabled)
                {
                    activeDoc.UndoRecordingEnabled = true;
                }
            }
        }

        public static bool RunNativeUndo(RhinoDoc? doc)
        {
            if (doc == null) return false;
            if (!doc.UndoRecordingEnabled)
            {
                doc.UndoRecordingEnabled = true;
            }

            if (!global::Rhino.Commands.Command.InCommand())
            {
                bool ok = RhinoApp.RunScript("_Undo", false);
                doc.Views?.Redraw();
                return ok;
            }

            return false;
        }
    }
}
