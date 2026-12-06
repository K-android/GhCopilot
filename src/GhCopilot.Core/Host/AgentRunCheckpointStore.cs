using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GhCopilot.Core.Host
{
    public sealed class AgentRunCheckpoint
    {
        [JsonPropertyName("host")]
        public string Host { get; set; } = string.Empty;

        [JsonPropertyName("sessionKey")]
        public string SessionKey { get; set; } = string.Empty;

        [JsonPropertyName("documentTitle")]
        public string DocumentTitle { get; set; } = string.Empty;

        [JsonPropertyName("originalPrompt")]
        public string OriginalPrompt { get; set; } = string.Empty;

        [JsonPropertyName("status")]
        public string Status { get; set; } = "in_progress";

        [JsonPropertyName("turnCount")]
        public int TurnCount { get; set; }

        [JsonPropertyName("lastThoughtOrPlan")]
        public string LastThoughtOrPlan { get; set; } = string.Empty;

        [JsonPropertyName("completedSteps")]
        public List<string> CompletedSteps { get; set; } = new List<string>();

        [JsonPropertyName("keyFindings")]
        public List<string> KeyFindings { get; set; } = new List<string>();

        [JsonPropertyName("mutatedElementIds")]
        public List<string> MutatedElementIds { get; set; } = new List<string>();

        [JsonPropertyName("failureReason")]
        public string FailureReason { get; set; } = string.Empty;

        [JsonPropertyName("updatedAtUtc")]
        public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    }

    /// <summary>
    /// Thread-safe incremental progress & plan checkpoint store shared by Archie (Revit) and Mantis (Rhino/GH).
    /// Persists completed parts, inspected facts/IDs/coordinates, and current plan after every turn so
    /// interrupted multi-minute runs can resume cleanly instead of starting over from zero.
    /// </summary>
    public static class AgentRunCheckpointStore
    {
        private static readonly object _sync = new object();
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };

        public static string DefaultStorePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BIMCommandCenter",
            "run_checkpoints.json");

        public static bool IsResumePrompt(string? prompt)
        {
            if (string.IsNullOrWhiteSpace(prompt)) return false;
            string lower = prompt!.Trim().ToLowerInvariant();
            return lower == "?" || lower == "??" || lower == "???" ||
                   lower == "try again" || lower == "retry" || lower == "continue" ||
                   lower == "resume" || lower == "proceed" || lower == "keep going" ||
                   lower == "next part" || lower == "finish it" || lower == "fix" ||
                   lower == "fix it" || lower == "what happened" || lower == "why";
        }

        public static void SaveProgress(AgentRunCheckpoint checkpoint, string? overridePath = null)
        {
            if (checkpoint == null) return;
            string host = NormalizeHost(checkpoint.Host);
            string sessionKey = NormalizeKey(checkpoint.SessionKey);
            string path = string.IsNullOrWhiteSpace(overridePath) ? DefaultStorePath : overridePath!;

            var normalized = new AgentRunCheckpoint
            {
                Host = host,
                SessionKey = sessionKey,
                DocumentTitle = (checkpoint.DocumentTitle ?? string.Empty).Trim(),
                OriginalPrompt = TrimText(checkpoint.OriginalPrompt, 2000),
                Status = string.IsNullOrWhiteSpace(checkpoint.Status) ? "in_progress" : checkpoint.Status.Trim(),
                TurnCount = Math.Max(0, checkpoint.TurnCount),
                LastThoughtOrPlan = TrimText(checkpoint.LastThoughtOrPlan, 1200),
                CompletedSteps = NormalizeList(checkpoint.CompletedSteps, 12, 240),
                KeyFindings = NormalizeList(checkpoint.KeyFindings, 10, 380),
                MutatedElementIds = NormalizeList(checkpoint.MutatedElementIds, 40, 120),
                FailureReason = TrimText(checkpoint.FailureReason, 500),
                UpdatedAtUtc = DateTime.UtcNow
            };

            lock (_sync)
            {
                List<AgentRunCheckpoint> items = LoadUnsafe(path);
                int idx = FindIndex(items, host, sessionKey);
                if (idx >= 0) items[idx] = normalized;
                else items.Add(normalized);

                if (items.Count > 24)
                {
                    items = items
                        .OrderByDescending(x => x.UpdatedAtUtc)
                        .Take(24)
                        .ToList();
                }

                SaveUnsafe(path, items);
            }
        }

        public static AgentRunCheckpoint? MarkInterrupted(
            string host,
            string sessionKey,
            string reason,
            string? overridePath = null)
        {
            string h = NormalizeHost(host);
            string k = NormalizeKey(sessionKey);
            string path = string.IsNullOrWhiteSpace(overridePath) ? DefaultStorePath : overridePath!;

            lock (_sync)
            {
                List<AgentRunCheckpoint> items = LoadUnsafe(path);
                int idx = FindIndex(items, h, k);
                if (idx < 0) return null;

                AgentRunCheckpoint cp = items[idx];
                cp.Status = "interrupted";
                if (!string.IsNullOrWhiteSpace(reason))
                    cp.FailureReason = TrimText(reason, 500);
                cp.UpdatedAtUtc = DateTime.UtcNow;
                SaveUnsafe(path, items);
                return cp;
            }
        }

        public static AgentRunCheckpoint? GetActiveCheckpoint(
            string host,
            string sessionKey,
            TimeSpan? maxAge = null,
            string? overridePath = null)
        {
            string h = NormalizeHost(host);
            string k = NormalizeKey(sessionKey);
            string path = string.IsNullOrWhiteSpace(overridePath) ? DefaultStorePath : overridePath!;
            TimeSpan limit = maxAge ?? TimeSpan.FromHours(12);

            lock (_sync)
            {
                List<AgentRunCheckpoint> items = LoadUnsafe(path);
                int idx = FindIndex(items, h, k);
                if (idx < 0) return null;

                AgentRunCheckpoint cp = items[idx];
                if (string.Equals(cp.Status, "completed", StringComparison.OrdinalIgnoreCase))
                    return null;
                if (DateTime.UtcNow - cp.UpdatedAtUtc > limit)
                    return null;
                if (cp.TurnCount <= 0 &&
                    (cp.CompletedSteps == null || cp.CompletedSteps.Count == 0) &&
                    string.IsNullOrWhiteSpace(cp.LastThoughtOrPlan))
                    return null;

                return cp;
            }
        }

        public static void ClearCheckpoint(string host, string sessionKey, string? overridePath = null)
        {
            string h = NormalizeHost(host);
            string k = NormalizeKey(sessionKey);
            string path = string.IsNullOrWhiteSpace(overridePath) ? DefaultStorePath : overridePath!;

            lock (_sync)
            {
                List<AgentRunCheckpoint> items = LoadUnsafe(path);
                int idx = FindIndex(items, h, k);
                if (idx < 0) return;
                items.RemoveAt(idx);
                SaveUnsafe(path, items);
            }
        }

        public static string FormatResumeContext(AgentRunCheckpoint cp)
        {
            if (cp == null) return string.Empty;
            int nextPart = Math.Max(1, cp.TurnCount + 1);
            var sb = new StringBuilder();
            sb.AppendLine($"[SAVED PROGRESS CHECKPOINT — CONTINUE FROM PART {nextPart}, DO NOT REDO COMPLETED WORK]");
            if (!string.IsNullOrWhiteSpace(cp.OriginalPrompt))
                sb.AppendLine("Original Goal: " + cp.OriginalPrompt);
            if (!string.IsNullOrWhiteSpace(cp.DocumentTitle))
                sb.AppendLine("Document: " + cp.DocumentTitle);
            if (cp.CompletedSteps != null && cp.CompletedSteps.Count > 0)
            {
                sb.AppendLine("Completed Parts / Steps:");
                foreach (string step in cp.CompletedSteps)
                    sb.AppendLine("  - " + step);
            }
            if (!string.IsNullOrWhiteSpace(cp.LastThoughtOrPlan))
                sb.AppendLine("Latest Plan / Reasoning:\n" + cp.LastThoughtOrPlan);
            if (cp.KeyFindings != null && cp.KeyFindings.Count > 0)
            {
                sb.AppendLine("Saved Key Findings (IDs / Coordinates / Tool Outputs / Errors):");
                foreach (string f in cp.KeyFindings)
                    sb.AppendLine("  * " + f);
            }
            if (cp.MutatedElementIds != null && cp.MutatedElementIds.Count > 0)
                sb.AppendLine("Already-Mutated Element IDs / GUIDs: " + string.Join(", ", cp.MutatedElementIds));
            if (!string.IsNullOrWhiteSpace(cp.FailureReason))
                sb.AppendLine("Previous Stop / Error Reason: " + cp.FailureReason);
            sb.Append("Instruction: Continue directly from where the checkpoint left off without re-inspecting already-known facts or redoing already-completed edits.");
            return sb.ToString();
        }

        private static string NormalizeHost(string? host)
            => string.IsNullOrWhiteSpace(host) ? "unknown" : host!.Trim().ToLowerInvariant();

        private static string NormalizeKey(string? sessionKey)
            => string.IsNullOrWhiteSpace(sessionKey) ? "default" : sessionKey!.Trim();

        private static string TrimText(string? text, int maxChars)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            string s = text!.Trim();
            if (s.Length <= maxChars) return s;
            return s.Substring(0, maxChars) + "...";
        }

        private static List<string> NormalizeList(List<string>? src, int maxItems, int maxItemChars)
        {
            var result = new List<string>();
            if (src == null || src.Count == 0) return result;
            foreach (string item in src)
            {
                string trimmed = TrimText(item, maxItemChars);
                if (!string.IsNullOrWhiteSpace(trimmed))
                    result.Add(trimmed);
            }
            if (result.Count > maxItems)
                result = result.Skip(result.Count - maxItems).ToList();
            return result;
        }

        private static int FindIndex(List<AgentRunCheckpoint> items, string host, string sessionKey)
        {
            for (int i = 0; i < items.Count; i++)
            {
                if (string.Equals(items[i].Host, host, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(items[i].SessionKey, sessionKey, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
            return -1;
        }

        private static List<AgentRunCheckpoint> LoadUnsafe(string path)
        {
            try
            {
                if (!File.Exists(path)) return new List<AgentRunCheckpoint>();
                string raw = File.ReadAllText(path, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(raw)) return new List<AgentRunCheckpoint>();
                return JsonSerializer.Deserialize<List<AgentRunCheckpoint>>(raw, JsonOptions) ?? new List<AgentRunCheckpoint>();
            }
            catch
            {
                return new List<AgentRunCheckpoint>();
            }
        }

        private static void SaveUnsafe(string path, List<AgentRunCheckpoint> items)
        {
            try
            {
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir!);

                string tmp = path + ".tmp";
                string json = JsonSerializer.Serialize(items, JsonOptions);
                File.WriteAllText(tmp, json, new UTF8Encoding(false));
                if (File.Exists(path)) File.Delete(path);
                File.Copy(tmp, path, overwrite: true);
                try { File.Delete(tmp); } catch { }
            }
            catch { }
        }
    }
}
