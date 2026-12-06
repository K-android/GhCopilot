using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using GhCopilot.Core.Settings;

namespace GhCopilot.Core.Host
{
    public sealed class HeadlessPromptRequest
    {
        [JsonPropertyName("prompt")]
        public string Prompt { get; set; } = string.Empty;

        [JsonPropertyName("mode")]
        public string Mode { get; set; } = "auto";

        [JsonPropertyName("skipPlanFirst")]
        public bool SkipPlanFirst { get; set; } = true;

        [JsonPropertyName("captureViewport")]
        public bool CaptureViewport { get; set; }

        [JsonPropertyName("timeoutSeconds")]
        public int TimeoutSeconds { get; set; } = AppSettings.DefaultRequestTimeoutSeconds;

        [JsonPropertyName("imageBase64")]
        public string? ImageBase64 { get; set; }

        [JsonPropertyName("imageMimeType")]
        public string? ImageMimeType { get; set; }

        [JsonPropertyName("learnMode")]
        public bool LearnMode { get; set; }

        [JsonPropertyName("rawPrompt")]
        public string? RawPrompt { get; set; }

        [JsonPropertyName("requestId")]
        public string? RequestId { get; set; }

        [JsonPropertyName("conversationContext")]
        public string? ConversationContext { get; set; }
    }

    public sealed class HeadlessPromptResponse
    {
        [JsonPropertyName("status")]
        public string Status { get; set; } = "ok";

        [JsonPropertyName("summary")]
        public string Summary { get; set; } = string.Empty;

        [JsonPropertyName("explanation")]
        public string Explanation { get; set; } = string.Empty;

        [JsonPropertyName("objectsCreated")]
        public int ObjectsCreated { get; set; }

        [JsonPropertyName("objectsModified")]
        public int ObjectsModified { get; set; }

        [JsonPropertyName("errors")]
        public List<string> Errors { get; set; } = new List<string>();

        [JsonPropertyName("warnings")]
        public List<string> Warnings { get; set; } = new List<string>();

        [JsonPropertyName("promptTokens")]
        public int PromptTokens { get; set; }

        [JsonPropertyName("responseTokens")]
        public int ResponseTokens { get; set; }

        [JsonPropertyName("durationMs")]
        public long DurationMs { get; set; }

        [JsonPropertyName("modelId")]
        public string ModelId { get; set; } = string.Empty;

        [JsonPropertyName("provider")]
        public string Provider { get; set; } = string.Empty;

        [JsonPropertyName("host")]
        public string Host { get; set; } = string.Empty;

        [JsonPropertyName("steps")]
        public List<string> Steps { get; set; } = new List<string>();

        [JsonPropertyName("userChoiceJson")]
        public string? UserChoiceJson { get; set; }

        [JsonPropertyName("viewportImageBase64Png")]
        public string? ViewportImageBase64Png { get; set; }

        [JsonPropertyName("hasDiffPreview")]
        public bool HasDiffPreview { get; set; }

        [JsonPropertyName("diffPreviewSummary")]
        public string DiffPreviewSummary { get; set; } = string.Empty;

        [JsonPropertyName("backupFilePath")]
        public string BackupFilePath { get; set; } = string.Empty;

        [JsonPropertyName("savedFilePaths")]
        public List<string> SavedFilePaths { get; set; } = new List<string>();

        [JsonPropertyName("dryRunSummary")]
        public string DryRunSummary { get; set; } = string.Empty;

        [JsonPropertyName("liveScriptJson")]
        public string? LiveScriptJson { get; set; }

        [JsonPropertyName("originalPrompt")]
        public string? OriginalPrompt { get; set; }

        [JsonPropertyName("createdObjectIds")]
        public List<string> CreatedObjectIds { get; set; } = new List<string>();

        [JsonPropertyName("suggestedNextSteps")]
        public List<string> SuggestedNextSteps { get; set; } = new List<string>();

        [JsonPropertyName("checkpointSavedSteps")]
        public int CheckpointSavedSteps { get; set; }

        [JsonPropertyName("checkpointSummary")]
        public string CheckpointSummary { get; set; } = string.Empty;

        [JsonPropertyName("handoffJson")]
        public string? HandoffJson { get; set; }

        [JsonPropertyName("isPlanProposal")]
        public bool IsPlanProposal { get; set; }
    }

    public sealed class HeadlessEndpointInfo
    {
        [JsonPropertyName("pid")]
        public int Pid { get; set; }

        [JsonPropertyName("pipeName")]
        public string PipeName { get; set; } = string.Empty;

        [JsonPropertyName("host")]
        public string Host { get; set; } = string.Empty;

        [JsonPropertyName("rhinoVersion")]
        public string RhinoVersion { get; set; } = string.Empty;

        [JsonPropertyName("documentName")]
        public string DocumentName { get; set; } = string.Empty;

        [JsonPropertyName("startedAtUtc")]
        public DateTime StartedAtUtc { get; set; }
    }

    /// <summary>
    /// Discovers active local headless GH Copilot endpoints (Rhino 8 and Rhino.Inside.Revit)
    /// and prunes stale PID registrations left by closed processes.
    /// </summary>
    public static class HeadlessEndpointDiscovery
    {
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };

        public static string BuildPipeName(int pid) => $"GhCopilot.Headless.{pid}";

        public static string GetEndpointFilePath(int pid, string? directory = null)
        {
            string dir = string.IsNullOrWhiteSpace(directory) ? SharedCopilotPaths.GetHeadlessDirectory() : directory!;
            return Path.Combine(dir, $"headless-{pid}.json");
        }

        public static void WriteEndpoint(HeadlessEndpointInfo info, string? directory = null)
        {
            if (info is null) throw new ArgumentNullException(nameof(info));
            if (info.Pid <= 0) throw new ArgumentException("PID must be positive.", nameof(info));
            if (string.IsNullOrWhiteSpace(info.PipeName))
            {
                info.PipeName = BuildPipeName(info.Pid);
            }

            string path = GetEndpointFilePath(info.Pid, directory);
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string json = JsonSerializer.Serialize(info, JsonOptions);
            File.WriteAllText(path, json, Encoding.UTF8);
        }

        public static void RemoveEndpoint(int pid, string? directory = null)
        {
            if (pid <= 0) return;
            try
            {
                string path = GetEndpointFilePath(pid, directory);
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception)
            {
                // Best-effort cleanup.
            }
        }

        public static List<HeadlessEndpointInfo> ListActiveEndpoints(
            string? directory = null,
            Func<int, bool>? isProcessAlive = null)
        {
            string dir = string.IsNullOrWhiteSpace(directory) ? SharedCopilotPaths.GetHeadlessDirectory() : directory!;
            var active = new List<HeadlessEndpointInfo>();
            if (!Directory.Exists(dir))
            {
                return active;
            }

            Func<int, bool> aliveCheck = isProcessAlive ?? DefaultIsProcessAlive;
            foreach (string file in Directory.GetFiles(dir, "headless-*.json"))
            {
                try
                {
                    string json = File.ReadAllText(file, Encoding.UTF8);
                    HeadlessEndpointInfo? info = JsonSerializer.Deserialize<HeadlessEndpointInfo>(json, JsonOptions);
                    if (info is null || info.Pid <= 0 || string.IsNullOrWhiteSpace(info.PipeName) || !aliveCheck(info.Pid))
                    {
                        TryDeleteFile(file);
                        continue;
                    }

                    active.Add(info);
                }
                catch (Exception)
                {
                    // Skip unreadable or transiently locked files.
                }
            }

            active.Sort((a, b) => b.StartedAtUtc.CompareTo(a.StartedAtUtc));
            return active;
        }

        private static bool DefaultIsProcessAlive(int pid)
        {
            try
            {
                using Process p = Process.GetProcessById(pid);
                try
                {
                    return !p.HasExited;
                }
                catch (Exception)
                {
                    return true;
                }
            }
            catch (ArgumentException)
            {
                return false;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception)
            {
                // Ignore cleanup failure.
            }
        }
    }

    /// <summary>
    /// Streams real-time Mantis reasoning thoughts and execution steps to agent_live_progress.json
    /// using the exact schema polled by DesktopBridge and WebView2.
    /// </summary>
    public sealed class MantisLiveProgressWriter
    {
        public static string DefaultProgressFilePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BIMCommandCenter",
            "agent_live_progress.json");

        private sealed class StageItem
        {
            [JsonPropertyName("id")]
            public string Id { get; set; } = string.Empty;

            [JsonPropertyName("phase")]
            public string Phase { get; set; } = "step";

            [JsonPropertyName("title")]
            public string Title { get; set; } = string.Empty;

            [JsonPropertyName("detail")]
            public string Detail { get; set; } = string.Empty;

            [JsonPropertyName("status")]
            public string Status { get; set; } = "running";

            [JsonPropertyName("elapsedMs")]
            public long ElapsedMs { get; set; }
        }

        private sealed class ProgressPayload
        {
            [JsonPropertyName("requestId")]
            public string RequestId { get; set; } = string.Empty;

            [JsonPropertyName("done")]
            public bool Done { get; set; }

            [JsonPropertyName("activeTitle")]
            public string ActiveTitle { get; set; } = string.Empty;

            [JsonPropertyName("planSummary")]
            public string PlanSummary { get; set; } = string.Empty;

            [JsonPropertyName("planExplanation")]
            public string PlanExplanation { get; set; } = string.Empty;

            [JsonPropertyName("planOps")]
            public List<string> PlanOps { get; set; } = new List<string>();

            [JsonPropertyName("elapsedMs")]
            public long ElapsedMs { get; set; }

            [JsonPropertyName("stages")]
            public List<StageItem> Stages { get; set; } = new List<StageItem>();
        }

        private readonly object _sync = new object();
        private readonly string _requestId;
        private readonly string _outputPath;
        private readonly Stopwatch _sw = Stopwatch.StartNew();
        private readonly List<StageItem> _stages = new List<StageItem>();
        private readonly List<string> _planOps = new List<string>();
        private string _activeTitle = "Connecting to Mantis...";
        private string _planSummary = string.Empty;
        private string _planExplanation = string.Empty;
        private bool _done;
        private int _seq;

        public MantisLiveProgressWriter(string? requestId, string? outputPath = null)
        {
            _requestId = string.IsNullOrWhiteSpace(requestId) ? Guid.NewGuid().ToString("N") : requestId!.Trim();
            _outputPath = string.IsNullOrWhiteSpace(outputPath) ? DefaultProgressFilePath : outputPath!.Trim();
        }

        public string RequestId => _requestId;
        public string OutputPath => _outputPath;

        public void ReportStage(string? message)
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            string clean = message!.Trim();
            if (clean.IndexOf("Thought:", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                int idx = clean.IndexOf("Thought:", StringComparison.OrdinalIgnoreCase);
                string thoughtBody = clean.Substring(idx + "Thought:".Length).Trim();
                ReportThought(thoughtBody);
                return;
            }

            lock (_sync)
            {
                for (int i = 0; i < _stages.Count; i++)
                {
                    if (string.Equals(_stages[i].Status, "running", StringComparison.OrdinalIgnoreCase))
                        _stages[i].Status = "done";
                }

                string truncatedTitle = Truncate(clean, 140);
                _stages.Add(new StageItem
                {
                    Id = "mantis_" + (++_seq),
                    Phase = clean.IndexOf("retry", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            clean.IndexOf("repair", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            clean.IndexOf("correcting", StringComparison.OrdinalIgnoreCase) >= 0
                        ? "retry"
                        : "step",
                    Title = truncatedTitle,
                    Detail = string.Empty,
                    Status = "running",
                    ElapsedMs = _sw.ElapsedMilliseconds
                });
                _activeTitle = truncatedTitle;
            }
            Emit();
        }

        public void ReportThought(string? thoughtText, IEnumerable<string>? plannedOps = null)
        {
            if (string.IsNullOrWhiteSpace(thoughtText)) return;
            string cleanThought = thoughtText!.Replace("\r\n", "\n").Trim();
            lock (_sync)
            {
                _planSummary = "Mantis Reasoning";
                _planExplanation = cleanThought.Length <= 500 ? cleanThought : cleanThought.Substring(0, 499) + "…";
                if (plannedOps != null)
                {
                    _planOps.Clear();
                    foreach (string op in plannedOps)
                    {
                        if (!string.IsNullOrWhiteSpace(op) && _planOps.Count < 10)
                            _planOps.Add(op.Trim());
                    }
                }

                for (int i = 0; i < _stages.Count; i++)
                {
                    if (string.Equals(_stages[i].Status, "running", StringComparison.OrdinalIgnoreCase))
                        _stages[i].Status = "done";
                }

                _stages.Add(new StageItem
                {
                    Id = "mantis_thought_" + (++_seq),
                    Phase = "thought",
                    Title = "💭 AI Reasoning",
                    Detail = cleanThought.Length <= 380 ? cleanThought : cleanThought.Substring(0, 379) + "…",
                    Status = "done",
                    ElapsedMs = _sw.ElapsedMilliseconds
                });
                _activeTitle = "💭 Mantis thinking...";
            }
            Emit();
        }

        public void Finish(bool ok, string? finalNote = null)
        {
            lock (_sync)
            {
                for (int i = 0; i < _stages.Count; i++)
                {
                    if (string.Equals(_stages[i].Status, "running", StringComparison.OrdinalIgnoreCase))
                        _stages[i].Status = ok ? "done" : "error";
                }
                if (!string.IsNullOrWhiteSpace(finalNote))
                    _activeTitle = Truncate(finalNote!, 140);
                _done = true;
            }
            Emit();
        }

        private void Emit()
        {
            string json;
            lock (_sync)
            {
                var snap = new ProgressPayload
                {
                    RequestId = _requestId,
                    Done = _done,
                    ActiveTitle = _activeTitle,
                    PlanSummary = _planSummary,
                    PlanExplanation = _planExplanation,
                    PlanOps = new List<string>(_planOps),
                    ElapsedMs = _sw.ElapsedMilliseconds,
                    Stages = new List<StageItem>(_stages.Count)
                };
                for (int i = 0; i < _stages.Count; i++)
                {
                    StageItem st = _stages[i];
                    snap.Stages.Add(new StageItem
                    {
                        Id = st.Id,
                        Phase = st.Phase,
                        Title = st.Title,
                        Detail = st.Detail,
                        Status = st.Status,
                        ElapsedMs = st.ElapsedMs
                    });
                }
                json = JsonSerializer.Serialize(snap);
            }

            try
            {
                string? dir = Path.GetDirectoryName(_outputPath);
                if (!string.IsNullOrWhiteSpace(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir!);

                string tmp = Path.Combine(dir ?? ".", ".mantis_prog_" + Guid.NewGuid().ToString("N") + ".tmp");
                File.WriteAllText(tmp, json, new UTF8Encoding(false));
                try
                {
                    if (File.Exists(_outputPath))
                        File.Replace(tmp, _outputPath, null);
                    else
                        File.Move(tmp, _outputPath);
                }
                catch
                {
                    File.Copy(tmp, _outputPath, true);
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                }
            }
            catch
            {
                // Best-effort telemetry write.
            }
        }

        private static string Truncate(string raw, int maxLen)
        {
            string clean = raw.Replace("\r", " ").Replace("\n", " ").Trim();
            return clean.Length <= maxLen ? clean : clean.Substring(0, Math.Max(0, maxLen - 1)) + "…";
        }
    }
}
