#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace GhCopilot.Core.Rhino
{
    public sealed class WorkflowPipelineInput
    {
        [JsonPropertyName("key")]
        public string Key { get; set; } = string.Empty;

        [JsonPropertyName("label")]
        public string Label { get; set; } = string.Empty;

        [JsonPropertyName("type")]
        public string Type { get; set; } = "string"; // "string" | "number" | "boolean" | "RevitLevel" | "RevitCategory" | "RhinoLayer" | "selection"

        [JsonPropertyName("default")]
        public object? Default { get; set; }

        [JsonPropertyName("options")]
        public List<string> Options { get; set; } = new List<string>();

        [JsonPropertyName("required")]
        public bool Required { get; set; }

        [JsonPropertyName("placeholder")]
        public string Placeholder { get; set; } = string.Empty;
    }

    public sealed class WorkflowPipelineNode
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("workspace")]
        public string Workspace { get; set; } = "Archie"; // "Archie" | "Bridge" | "Mantis"

        [JsonPropertyName("mode")]
        public string Mode { get; set; } = "deterministic_tool"; // "deterministic_tool" | "ai_or_cached_script" | "ai_step"

        [JsonPropertyName("tool")]
        public string Tool { get; set; } = string.Empty;

        [JsonPropertyName("label")]
        public string Label { get; set; } = string.Empty;

        [JsonPropertyName("dependsOn")]
        public List<string> DependsOn { get; set; } = new List<string>();

        [JsonPropertyName("params")]
        public Dictionary<string, object?> Params { get; set; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        [JsonPropertyName("sourceStepId")]
        public string SourceStepId { get; set; } = string.Empty;

        [JsonPropertyName("checkpoint")]
        public string Checkpoint { get; set; } = "none"; // "none" | "dry_run_approve" | "disk_verify_and_approve"

        [JsonPropertyName("intentPrompt")]
        public string IntentPrompt { get; set; } = string.Empty;

        [JsonPropertyName("cachedScriptPath")]
        public string CachedScriptPath { get; set; } = string.Empty;

        [JsonPropertyName("cachedScriptSha256")]
        public string CachedScriptSha256 { get; set; } = string.Empty;
    }

    public sealed class WorkflowPipelineDefinition
    {
        [JsonPropertyName("schemaVersion")]
        public string SchemaVersion { get; set; } = "2.0";

        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("title")]
        public string Title { get; set; } = "Untitled Pipeline";

        [JsonPropertyName("description")]
        public string Description { get; set; } = string.Empty;

        [JsonPropertyName("workspaces")]
        public List<string> Workspaces { get; set; } = new List<string>();

        [JsonPropertyName("tags")]
        public List<string> Tags { get; set; } = new List<string>();

        [JsonPropertyName("inputs")]
        public List<WorkflowPipelineInput> Inputs { get; set; } = new List<WorkflowPipelineInput>();

        [JsonPropertyName("nodes")]
        public List<WorkflowPipelineNode> Nodes { get; set; } = new List<WorkflowPipelineNode>();

        [JsonPropertyName("bundledScripts")]
        public Dictionary<string, string> BundledScripts { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public bool IsZeroTokenEligible()
        {
            if (Nodes == null || Nodes.Count == 0) return false;
            foreach (WorkflowPipelineNode node in Nodes)
            {
                if (node == null) continue;
                string mode = (node.Mode ?? "deterministic_tool").Trim();
                if (string.Equals(mode, "ai_step", StringComparison.OrdinalIgnoreCase))
                    return false;
                if (string.Equals(mode, "ai_or_cached_script", StringComparison.OrdinalIgnoreCase))
                {
                    bool hasScript = !string.IsNullOrWhiteSpace(node.CachedScriptPath) &&
                                     BundledScripts != null &&
                                     BundledScripts.TryGetValue(node.CachedScriptPath, out string? code) &&
                                     !string.IsNullOrWhiteSpace(code);
                    if (!hasScript) return false;
                }
            }
            return true;
        }
    }

    public sealed class PipelineNodeRunState
    {
        [JsonPropertyName("nodeId")]
        public string NodeId { get; set; } = string.Empty;

        [JsonPropertyName("status")]
        public string Status { get; set; } = "pending"; // "pending" | "running" | "verified" | "paused_gate" | "failed" | "stale" | "skipped"

        [JsonPropertyName("summary")]
        public string Summary { get; set; } = string.Empty;

        [JsonPropertyName("error")]
        public string Error { get; set; } = string.Empty;

        [JsonPropertyName("durationMs")]
        public long DurationMs { get; set; }

        [JsonPropertyName("usedZeroTokens")]
        public bool UsedZeroTokens { get; set; } = true;

        [JsonPropertyName("output")]
        public Dictionary<string, object?> Output { get; set; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        [JsonPropertyName("outputCount")]
        public int OutputCount { get; set; }

        [JsonPropertyName("executedScriptHash")]
        public string ExecutedScriptHash { get; set; } = string.Empty;

        [JsonPropertyName("executedFingerprint")]
        public string ExecutedFingerprint { get; set; } = string.Empty;
    }

    public sealed class PipelineExecutionState
    {
        [JsonPropertyName("runId")]
        public string RunId { get; set; } = string.Empty;

        [JsonPropertyName("playbookId")]
        public string PlaybookId { get; set; } = string.Empty;

        [JsonPropertyName("pipeline")]
        public WorkflowPipelineDefinition Pipeline { get; set; } = new WorkflowPipelineDefinition();

        [JsonPropertyName("inputValues")]
        public Dictionary<string, string> InputValues { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        [JsonPropertyName("exchangeSessionId")]
        public string ExchangeSessionId { get; set; } = string.Empty;

        [JsonPropertyName("exchangeDir")]
        public string ExchangeDir { get; set; } = string.Empty;

        [JsonPropertyName("nodeStates")]
        public Dictionary<string, PipelineNodeRunState> NodeStates { get; set; } = new Dictionary<string, PipelineNodeRunState>(StringComparer.OrdinalIgnoreCase);

        [JsonPropertyName("pausedAtNodeId")]
        public string PausedAtNodeId { get; set; } = string.Empty;

        [JsonPropertyName("status")]
        public string Status { get; set; } = "draft"; // "draft" | "running" | "paused" | "completed" | "failed"

        [JsonPropertyName("totalTokensUsed")]
        public int TotalTokensUsed { get; set; }

        [JsonPropertyName("totalDurationMs")]
        public long TotalDurationMs { get; set; }

        [JsonPropertyName("summary")]
        public string Summary { get; set; } = string.Empty;

        public Dictionary<string, object?> ToDictionary()
        {
            string json = JsonSerializer.Serialize(this, PipelineBlockParser.JsonOptions);
            return PipelineBlockParser.DeserializeObjectMap(json) ?? new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Parses, serializes, validates, resolves variables, hashes scripts, and rewires
    /// editable <c>dex-pipeline</c> blocks embedded inside SKILL.md playbooks.
    /// </summary>
    public static class PipelineBlockParser
    {
        public static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        private static readonly Regex DexPipelineFenceRegex = new Regex(
            @"```dex-pipeline\s*\r?\n(?<json>[\s\S]*?)\r?\n```",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex InputTemplateRegex = new Regex(
            @"\{\{\s*(?<key>[a-zA-Z0-9_.-]+)\s*\}\}",
            RegexOptions.Compiled);

        private static readonly Regex StepOutputRefRegex = new Regex(
            @"^@(?<stepId>[a-zA-Z0-9_.-]+)\.(?<field>[a-zA-Z0-9_.-]+)$",
            RegexOptions.Compiled);

        public static bool TryExtractPipeline(
            string? markdown,
            out WorkflowPipelineDefinition? pipeline,
            out string error)
        {
            pipeline = null;
            error = string.Empty;
            if (string.IsNullOrWhiteSpace(markdown))
            {
                error = "Markdown is empty.";
                return false;
            }

            Match match = DexPipelineFenceRegex.Match(markdown!);
            if (!match.Success)
            {
                error = "No fenced ```dex-pipeline block found.";
                return false;
            }

            string rawJson = match.Groups["json"].Value.Trim();
            if (string.IsNullOrWhiteSpace(rawJson))
            {
                error = "dex-pipeline block is empty.";
                return false;
            }

            try
            {
                WorkflowPipelineDefinition? parsed = JsonSerializer.Deserialize<WorkflowPipelineDefinition>(rawJson, JsonOptions);
                if (parsed == null)
                {
                    error = "Failed to deserialize dex-pipeline block.";
                    return false;
                }

                NormalizeDefinition(parsed);
                pipeline = parsed;
                return true;
            }
            catch (Exception ex)
            {
                error = "Invalid dex-pipeline JSON: " + ex.Message;
                return false;
            }
        }

        public static string EmbedPipelineInMarkdown(string? existingMarkdown, WorkflowPipelineDefinition pipeline)
        {
            if (pipeline == null) throw new ArgumentNullException(nameof(pipeline));
            NormalizeDefinition(pipeline);

            // Strip runtime-heavy inline script sources inside SKILL.md JSON only when cachedScriptPath points to external bundled file;
            // keep definition compact while preserving BundledScripts when caller intends self-contained export.
            string json = JsonSerializer.Serialize(pipeline, JsonOptions);
            string block = $"```dex-pipeline\n{json}\n```";

            string md = (existingMarkdown ?? string.Empty).Replace("\r\n", "\n");
            if (DexPipelineFenceRegex.IsMatch(md))
            {
                return DexPipelineFenceRegex.Replace(md, block, 1).Trim();
            }

            var sb = new StringBuilder(md.TrimEnd());
            if (sb.Length > 0) sb.Append("\n\n");
            sb.Append("## Executable Pipeline\n");
            sb.Append(block);
            return sb.ToString();
        }

        public static void NormalizeDefinition(WorkflowPipelineDefinition pipeline)
        {
            if (pipeline == null) return;
            if (string.IsNullOrWhiteSpace(pipeline.SchemaVersion)) pipeline.SchemaVersion = "2.0";
            if (string.IsNullOrWhiteSpace(pipeline.Title)) pipeline.Title = "Untitled Pipeline";
            pipeline.Workspaces ??= new List<string>();
            pipeline.Tags ??= new List<string>();
            pipeline.Inputs ??= new List<WorkflowPipelineInput>();
            pipeline.Nodes ??= new List<WorkflowPipelineNode>();
            pipeline.BundledScripts = pipeline.BundledScripts != null
                ? new Dictionary<string, string>(pipeline.BundledScripts, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < pipeline.Nodes.Count; i++)
            {
                WorkflowPipelineNode n = pipeline.Nodes[i];
                if (string.IsNullOrWhiteSpace(n.Id)) n.Id = $"step_{i + 1}";
                if (string.IsNullOrWhiteSpace(n.Workspace)) n.Workspace = "Archie";
                if (string.IsNullOrWhiteSpace(n.Mode)) n.Mode = "deterministic_tool";
                if (string.IsNullOrWhiteSpace(n.Checkpoint)) n.Checkpoint = "none";
                n.DependsOn ??= new List<string>();
                n.Params = NormalizeObjectMap(n.Params);

                if (string.IsNullOrWhiteSpace(n.SourceStepId) && n.DependsOn.Count > 0)
                {
                    n.SourceStepId = n.DependsOn[0];
                }
            }

            if (pipeline.Workspaces.Count == 0 && pipeline.Nodes.Count > 0)
            {
                pipeline.Workspaces = pipeline.Nodes
                    .Select(n => n.Workspace)
                    .Where(w => !string.IsNullOrWhiteSpace(w))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }

        public static string ComputeScriptSha256(string? scriptContent)
        {
            string normalized = (scriptContent ?? string.Empty).Replace("\r\n", "\n");
            byte[] bytes = Encoding.UTF8.GetBytes(normalized);
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(bytes);
                var sb = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash)
                    sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        public static string ComputeNodeFingerprint(
            WorkflowPipelineNode node,
            IDictionary<string, string>? inputValues = null)
        {
            if (node == null) return string.Empty;
            Dictionary<string, object?> resolvedParams = ResolveVariables(
                node.Params,
                inputValues,
                null);

            var payload = new Dictionary<string, object?>
            {
                ["id"] = node.Id,
                ["workspace"] = node.Workspace,
                ["mode"] = node.Mode,
                ["tool"] = node.Tool,
                ["dependsOn"] = node.DependsOn ?? new List<string>(),
                ["sourceStepId"] = node.SourceStepId ?? string.Empty,
                ["checkpoint"] = node.Checkpoint ?? "none",
                ["intentPrompt"] = node.IntentPrompt ?? string.Empty,
                ["cachedScriptPath"] = node.CachedScriptPath ?? string.Empty,
                ["cachedScriptSha256"] = node.CachedScriptSha256 ?? string.Empty,
                ["params"] = resolvedParams
            };
            string canonical = JsonSerializer.Serialize(payload);
            return ComputeScriptSha256(canonical).Substring(0, 16);
        }

        public static List<WorkflowPipelineNode> TopologicalSort(
            IReadOnlyList<WorkflowPipelineNode>? nodes,
            out string error)
        {
            error = string.Empty;
            var result = new List<WorkflowPipelineNode>();
            if (nodes == null || nodes.Count == 0) return result;

            var byId = new Dictionary<string, WorkflowPipelineNode>(StringComparer.OrdinalIgnoreCase);
            var orderIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < nodes.Count; i++)
            {
                WorkflowPipelineNode n = nodes[i];
                if (n == null || string.IsNullOrWhiteSpace(n.Id)) continue;
                if (byId.ContainsKey(n.Id))
                {
                    error = $"Duplicate pipeline node id '{n.Id}'.";
                    return new List<WorkflowPipelineNode>();
                }
                byId[n.Id] = n;
                orderIndex[n.Id] = i;
            }

            var inDegree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var dependents = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (string id in byId.Keys)
            {
                inDegree[id] = 0;
                dependents[id] = new List<string>();
            }

            foreach (WorkflowPipelineNode n in nodes)
            {
                if (n == null || string.IsNullOrWhiteSpace(n.Id)) continue;
                foreach (string rawDep in (n.DependsOn ?? new List<string>()).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrWhiteSpace(rawDep)) continue;
                    if (!byId.ContainsKey(rawDep))
                    {
                        error = $"Node '{n.Id}' depends on unknown node '{rawDep}'.";
                        return new List<WorkflowPipelineNode>();
                    }
                    if (string.Equals(rawDep, n.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        error = $"Node '{n.Id}' cannot depend on itself.";
                        return new List<WorkflowPipelineNode>();
                    }
                    dependents[rawDep].Add(n.Id);
                    inDegree[n.Id]++;
                }
            }

            var ready = inDegree
                .Where(kv => kv.Value == 0)
                .Select(kv => kv.Key)
                .OrderBy(id => orderIndex[id])
                .ToList();

            while (ready.Count > 0)
            {
                string currentId = ready[0];
                ready.RemoveAt(0);
                result.Add(byId[currentId]);

                foreach (string nextId in dependents[currentId])
                {
                    inDegree[nextId]--;
                    if (inDegree[nextId] == 0)
                        ready.Add(nextId);
                }
                ready = ready.OrderBy(id => orderIndex[id]).ToList();
            }

            if (result.Count != byId.Count)
            {
                error = "Pipeline graph contains a dependency cycle.";
                return new List<WorkflowPipelineNode>();
            }

            return result;
        }

        public static Dictionary<string, object?> ResolveVariables(
            IDictionary<string, object?>? rawParams,
            IDictionary<string, string>? inputValues,
            IDictionary<string, Dictionary<string, object?>>? stepOutputs)
        {
            var resolved = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            if (rawParams == null) return resolved;

            foreach (var kv in rawParams)
            {
                resolved[kv.Key] = ResolveValue(kv.Value, inputValues, stepOutputs);
            }
            return resolved;
        }

        private static object? ResolveValue(
            object? value,
            IDictionary<string, string>? inputValues,
            IDictionary<string, Dictionary<string, object?>>? stepOutputs)
        {
            if (value is JsonElement je)
                value = UnwrapJsonElement(je);

            if (value is string s)
            {
                string trimmed = s.Trim();
                Match refMatch = StepOutputRefRegex.Match(trimmed);
                if (refMatch.Success)
                {
                    string stepId = refMatch.Groups["stepId"].Value;
                    string field = refMatch.Groups["field"].Value;
                    if (stepOutputs != null &&
                        stepOutputs.TryGetValue(stepId, out var stepMap) &&
                        stepMap != null &&
                        stepMap.TryGetValue(field, out object? foundVal))
                    {
                        return foundVal;
                    }
                    return trimmed;
                }

                // Exact single {{input_key}} check preserves numeric strings if needed,
                // otherwise interpolates cleanly inside composite strings.
                return InputTemplateRegex.Replace(s, m =>
                {
                    string key = m.Groups["key"].Value;
                    if (inputValues != null && inputValues.TryGetValue(key, out string? iv))
                        return iv ?? string.Empty;
                    return m.Value;
                });
            }

            if (value is IDictionary<string, object?> dict)
            {
                var copy = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in dict)
                    copy[kv.Key] = ResolveValue(kv.Value, inputValues, stepOutputs);
                return copy;
            }

            if (value is System.Collections.IEnumerable seq && !(value is string))
            {
                var items = new List<object?>();
                foreach (object? item in seq)
                    items.Add(ResolveValue(item, inputValues, stepOutputs));
                return items;
            }

            return value;
        }

        /// <summary>
        /// Inserts a new node at <paramref name="insertIndex"/>, links it after the previous node,
        /// and rewires the next downstream node's <c>DependsOn</c>, <c>SourceStepId</c>, and <c>@prev.field</c>
        /// references so filtering/inspection cards inserted mid-pipeline automatically chain cleanly.
        /// </summary>
        public static void RewireAfterInsert(
            WorkflowPipelineDefinition pipeline,
            int insertIndex,
            WorkflowPipelineNode newNode)
        {
            if (pipeline == null || newNode == null) return;
            pipeline.Nodes ??= new List<WorkflowPipelineNode>();

            if (string.IsNullOrWhiteSpace(newNode.Id))
                newNode.Id = GenerateUniqueNodeId(pipeline);

            int clamped = Math.Max(0, Math.Min(insertIndex, pipeline.Nodes.Count));
            WorkflowPipelineNode? prevNode = clamped > 0 ? pipeline.Nodes[clamped - 1] : null;
            WorkflowPipelineNode? nextNode = clamped < pipeline.Nodes.Count ? pipeline.Nodes[clamped] : null;

            newNode.DependsOn ??= new List<string>();
            if (prevNode != null)
            {
                if (!newNode.DependsOn.Contains(prevNode.Id, StringComparer.OrdinalIgnoreCase))
                    newNode.DependsOn.Add(prevNode.Id);
                if (string.IsNullOrWhiteSpace(newNode.SourceStepId))
                    newNode.SourceStepId = prevNode.Id;
            }

            pipeline.Nodes.Insert(clamped, newNode);

            if (nextNode != null)
            {
                nextNode.DependsOn ??= new List<string>();
                if (prevNode != null)
                {
                    bool hadPrev = nextNode.DependsOn.RemoveAll(d => string.Equals(d, prevNode.Id, StringComparison.OrdinalIgnoreCase)) > 0;
                    if (hadPrev || nextNode.DependsOn.Count == 0)
                        nextNode.DependsOn.Add(newNode.Id);

                    if (string.Equals(nextNode.SourceStepId, prevNode.Id, StringComparison.OrdinalIgnoreCase) ||
                        string.IsNullOrWhiteSpace(nextNode.SourceStepId))
                    {
                        nextNode.SourceStepId = newNode.Id;
                        RewriteStepReferencesInParams(nextNode.Params, prevNode.Id, newNode.Id);
                    }
                }
                else
                {
                    if (!nextNode.DependsOn.Contains(newNode.Id, StringComparer.OrdinalIgnoreCase))
                        nextNode.DependsOn.Add(newNode.Id);
                    if (string.IsNullOrWhiteSpace(nextNode.SourceStepId))
                        nextNode.SourceStepId = newNode.Id;
                }
            }

            NormalizeDefinition(pipeline);
        }

        /// <summary>
        /// Deletes <paramref name="nodeId"/> and bridges any downstream node that depended on it
        /// back onto the deleted node's predecessor.
        /// </summary>
        public static bool RewireAfterDelete(WorkflowPipelineDefinition pipeline, string nodeId)
        {
            if (pipeline?.Nodes == null || string.IsNullOrWhiteSpace(nodeId)) return false;
            int idx = pipeline.Nodes.FindIndex(n => string.Equals(n.Id, nodeId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return false;

            WorkflowPipelineNode target = pipeline.Nodes[idx];
            string replacementPrevId = target.SourceStepId;
            if (string.IsNullOrWhiteSpace(replacementPrevId) && target.DependsOn != null && target.DependsOn.Count > 0)
                replacementPrevId = target.DependsOn[0];
            if (string.IsNullOrWhiteSpace(replacementPrevId) && idx > 0)
                replacementPrevId = pipeline.Nodes[idx - 1].Id;

            pipeline.Nodes.RemoveAt(idx);

            foreach (WorkflowPipelineNode node in pipeline.Nodes)
            {
                node.DependsOn ??= new List<string>();
                bool removed = node.DependsOn.RemoveAll(d => string.Equals(d, nodeId, StringComparison.OrdinalIgnoreCase)) > 0;
                if (removed && !string.IsNullOrWhiteSpace(replacementPrevId) &&
                    !string.Equals(replacementPrevId, node.Id, StringComparison.OrdinalIgnoreCase) &&
                    !node.DependsOn.Contains(replacementPrevId, StringComparer.OrdinalIgnoreCase))
                {
                    node.DependsOn.Add(replacementPrevId);
                }

                if (string.Equals(node.SourceStepId, nodeId, StringComparison.OrdinalIgnoreCase))
                {
                    node.SourceStepId = replacementPrevId ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(replacementPrevId))
                        RewriteStepReferencesInParams(node.Params, nodeId, replacementPrevId);
                }
            }

            NormalizeDefinition(pipeline);
            return true;
        }

        private static string GenerateUniqueNodeId(WorkflowPipelineDefinition pipeline)
        {
            var existing = new HashSet<string>(
                (pipeline.Nodes ?? new List<WorkflowPipelineNode>()).Select(n => n.Id),
                StringComparer.OrdinalIgnoreCase);
            int counter = (pipeline.Nodes?.Count ?? 0) + 1;
            while (existing.Contains($"step_{counter}"))
                counter++;
            return $"step_{counter}";
        }

        private static void RewriteStepReferencesInParams(
            IDictionary<string, object?>? rawParams,
            string oldStepId,
            string newStepId)
        {
            if (rawParams == null || string.IsNullOrWhiteSpace(oldStepId) || string.IsNullOrWhiteSpace(newStepId))
                return;

            string oldPrefix = "@" + oldStepId + ".";
            string newPrefix = "@" + newStepId + ".";
            foreach (string key in rawParams.Keys.ToList())
            {
                object? val = rawParams[key];
                if (val is JsonElement je) val = UnwrapJsonElement(je);
                if (val is string s && s.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    rawParams[key] = newPrefix + s.Substring(oldPrefix.Length);
                }
                else if (val is IDictionary<string, object?> nested)
                {
                    RewriteStepReferencesInParams(nested, oldStepId, newStepId);
                }
            }
        }

        public static Dictionary<string, object?>? DeserializeObjectMap(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            using (JsonDocument doc = JsonDocument.Parse(json!))
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
                return ConvertJsonObject(doc.RootElement);
            }
        }

        private static Dictionary<string, object?> NormalizeObjectMap(IDictionary<string, object?>? map)
        {
            var clean = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            if (map == null) return clean;
            foreach (var kv in map)
            {
                clean[kv.Key] = kv.Value is JsonElement je ? UnwrapJsonElement(je) : kv.Value;
            }
            return clean;
        }

        private static object? UnwrapJsonElement(JsonElement el)
        {
            switch (el.ValueKind)
            {
                case JsonValueKind.String:
                    return el.GetString();
                case JsonValueKind.Number:
                    if (el.TryGetInt64(out long l)) return l;
                    if (el.TryGetDouble(out double d)) return d;
                    return el.GetRawText();
                case JsonValueKind.True:
                    return true;
                case JsonValueKind.False:
                    return false;
                case JsonValueKind.Null:
                case JsonValueKind.Undefined:
                    return null;
                case JsonValueKind.Array:
                    var list = new List<object?>();
                    foreach (JsonElement item in el.EnumerateArray())
                        list.Add(UnwrapJsonElement(item));
                    return list;
                case JsonValueKind.Object:
                    return ConvertJsonObject(el);
                default:
                    return el.GetRawText();
            }
        }

        private static Dictionary<string, object?> ConvertJsonObject(JsonElement obj)
        {
            var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonProperty prop in obj.EnumerateObject())
                dict[prop.Name] = UnwrapJsonElement(prop.Value);
            return dict;
        }
    }
}
