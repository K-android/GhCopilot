using System;
using System.Runtime.ExceptionServices;

namespace GhCopilot.Core.Host
{
    /// <summary>
    /// Shared cross-assembly dispatch bridge (referenced by both <c>GhCopilot.Rhino</c> and <c>GhCopilot.Gh</c>)
    /// so any UI-thread edit executed from either assembly runs inside the single native <c>MantisApply</c>
    /// Rhino command registered by <c>GhCopilot.Rhino</c>.
    /// </summary>
    public static class RhinoCommandDispatchBridge
    {
        private static readonly object _sync = new object();
        private static Action<object?>? _pendingWork;
        private static Exception? _pendingException;
        private static bool _executedInCommand;

        public static bool TryRunInCommand(
            Func<bool> runMantisApplyScript,
            Action<object?> work,
            Action ensureUndoEnabled)
        {
            if (runMantisApplyScript == null) throw new ArgumentNullException(nameof(runMantisApplyScript));
            if (work == null) throw new ArgumentNullException(nameof(work));

            Exception? capturedEx = null;
            bool ranInCommand = false;

            lock (_sync)
            {
                _pendingWork = work;
                _pendingException = null;
                _executedInCommand = false;

                try
                {
                    runMantisApplyScript();
                    capturedEx = _pendingException;
                    ranInCommand = _executedInCommand;
                }
                finally
                {
                    _pendingWork = null;
                    _pendingException = null;
                    _executedInCommand = false;
                    try { ensureUndoEnabled?.Invoke(); } catch { }
                }
            }

            if (capturedEx != null)
            {
                ExceptionDispatchInfo.Capture(capturedEx).Throw();
            }

            return ranInCommand;
        }

        public static bool InvokePendingFromCommand(object? doc)
        {
            Action<object?>? work = _pendingWork;
            _pendingWork = null;
            if (work == null)
            {
                return false;
            }

            try
            {
                work(doc);
            }
            catch (Exception ex)
            {
                _pendingException = ex;
            }
            finally
            {
                _executedInCommand = true;
            }

            return true;
        }
    }
}
