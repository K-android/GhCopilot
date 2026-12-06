using System;
using System.Collections.Generic;

namespace GhCopilot.Core.Llm
{
    /// <summary>
    /// Prunes stale multi-turn viewport images and oversized old tool payloads before sending
    /// tool-loop history back to the LLM, drastically reducing input tokens and latency without
    /// losing the initial user prompt/image or the most recent tool turns and viewport render.
    /// </summary>
    public static class LlmMessageCompactor
    {
        public static void CompactInPlace(
            IList<LlmToolTurnMessage>? messages,
            int keepRecentMessages = 6,
            int maxOldToolJsonChars = 900)
        {
            if (messages == null || messages.Count <= 2) return;

            int lastToolImageIdx = -1;
            for (int i = messages.Count - 1; i > 0; i--)
            {
                LlmToolTurnMessage m = messages[i];
                if (m != null &&
                    string.Equals(m.Role, "tool", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(m.ImageBase64))
                {
                    lastToolImageIdx = i;
                    break;
                }
            }

            // 1. Keep index 0 (initial user message) and the latest tool viewport image; strip older tool screenshots.
            if (lastToolImageIdx > 1)
            {
                for (int i = 1; i < lastToolImageIdx; i++)
                {
                    LlmToolTurnMessage m = messages[i];
                    if (m != null &&
                        string.Equals(m.Role, "tool", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(m.ImageBase64))
                    {
                        m.ImageBase64 = null;
                        m.ImageMimeType = null;
                        string note = "[earlier viewport image omitted]";
                        m.Text = string.IsNullOrWhiteSpace(m.Text) ? note : (m.Text + "\n" + note);
                    }
                }
            }

            // 2. Compact bulky JSON payloads from tool turns older than keepRecentMessages.
            int recentCutoff = Math.Max(1, messages.Count - Math.Max(2, keepRecentMessages));
            for (int i = 1; i < recentCutoff; i++)
            {
                LlmToolTurnMessage m = messages[i];
                if (m == null || m.ToolResults == null || m.ToolResults.Count == 0) continue;

                foreach (LlmToolResult tr in m.ToolResults)
                {
                    if (tr == null || string.IsNullOrWhiteSpace(tr.ResultJson)) continue;
                    if (tr.ResultJson.Length > 1400)
                    {
                        int cap = Math.Max(200, Math.Min(maxOldToolJsonChars, tr.ResultJson.Length));
                        tr.ResultJson = tr.ResultJson.Substring(0, cap) + "... [earlier tool output compacted]";
                    }
                }
            }
        }
    }
}
