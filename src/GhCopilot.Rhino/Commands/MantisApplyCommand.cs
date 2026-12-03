using GhCopilot.Core.Host;
using Rhino;
using Rhino.Commands;

namespace GhCopilot.Rhino.Commands
{
    /// <summary>
    /// Native hidden Rhino command (<c>MantisApply</c>) without <c>Style.ScriptRunner</c>.
    /// Wrapping direct Rhino document edits inside <see cref="RunCommand"/> lets Rhino's native
    /// command-based undo stack record one clean undoable entry per Mantis operation.
    /// </summary>
    [CommandStyle(Style.Hidden)]
    public sealed class MantisApplyCommand : Command
    {
        public MantisApplyCommand()
        {
            Instance = this;
        }

        public static MantisApplyCommand? Instance { get; private set; }

        public override string EnglishName => "MantisApply";

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            if (doc != null && !doc.UndoRecordingEnabled)
            {
                doc.UndoRecordingEnabled = true;
            }

            bool ran = RhinoCommandDispatchBridge.InvokePendingFromCommand(doc);

            if (doc != null && !doc.UndoRecordingEnabled)
            {
                doc.UndoRecordingEnabled = true;
            }

            return ran ? Result.Success : Result.Nothing;
        }
    }
}
