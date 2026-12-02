using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GhCopilot.Core.Llm;

namespace GhCopilot.Core.Mcp
{
    /// <summary>
    /// Host routing scope for external MCP servers shared between Archie (Revit) and Mantis (Rhino/Grasshopper).
    /// </summary>
    public static class McpServerScope
    {
        public const string Revit = "revit";
        public const string Rhino = "rhino";
        public const string Both = "both";

        public static string Normalize(string? raw)
        {
            string s = (raw ?? string.Empty).Trim().ToLowerInvariant();
            if (s == "revit" || s == "archie" || s == "revit-only")
            {
                return Revit;
            }
            if (s == "rhino" || s == "mantis" || s == "grasshopper" || s == "gh" || s == "rhino-only")
            {
                return Rhino;
            }
            return Both;
        }

        public static bool MatchesHost(string? serverScope, string? hostScope)
        {
            string normalizedServer = Normalize(serverScope);
            if (normalizedServer == Both)
            {
                return true;
            }
            if (string.IsNullOrWhiteSpace(hostScope))
            {
                return true;
            }
            string normalizedHost = Normalize(hostScope);
            if (normalizedHost == Both)
            {
                return true;
            }
            return string.Equals(normalizedServer, normalizedHost, StringComparison.OrdinalIgnoreCase);
        }
    }

    public sealed class ScopedMcpServerEntry
    {
        public string Name { get; set; } = string.Empty;
        public string Command { get; set; } = string.Empty;
        public List<string> Args { get; set; } = new List<string>();
        public Dictionary<string, string> Env { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public bool Enabled { get; set; } = true;
        public string Scope { get; set; } = McpServerScope.Both;
    }

    public static class ScopedMcpConfigStore
    {
        public static string DefaultConfigPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BIMCommandCenter",
            "mcp_servers.json");

        public static List<ScopedMcpServerEntry> Load(string? path = null, string? hostScope = null)
        {
            string target = string.IsNullOrWhiteSpace(path) ? DefaultConfigPath : path!;
            var list = new List<ScopedMcpServerEntry>();
            try
            {
                if (!File.Exists(target)) return list;
                string raw = File.ReadAllText(target, Encoding.UTF8);
                using JsonDocument doc = JsonDocument.Parse(raw);

                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement el in doc.RootElement.EnumerateArray())
                    {
                        ScopedMcpServerEntry? entry = TryParseEntry(string.Empty, el);
                        if (entry != null && McpServerScope.MatchesHost(entry.Scope, hostScope))
                        {
                            list.Add(entry);
                        }
                    }
                }
                else if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                         doc.RootElement.TryGetProperty("mcpServers", out JsonElement serversObj) &&
                         serversObj.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty srvProp in serversObj.EnumerateObject())
                    {
                        ScopedMcpServerEntry? entry = TryParseEntry(srvProp.Name, srvProp.Value);
                        if (entry != null && McpServerScope.MatchesHost(entry.Scope, hostScope))
                        {
                            list.Add(entry);
                        }
                    }
                }
            }
            catch
            {
                // Ignore malformed config file and return already parsed entries.
            }

            return list;
        }

        private static ScopedMcpServerEntry? TryParseEntry(string fallbackName, JsonElement el)
        {
            if (el.ValueKind != JsonValueKind.Object) return null;
            string name = el.TryGetProperty("name", out JsonElement n) && n.ValueKind == JsonValueKind.String
                ? (n.GetString() ?? fallbackName)
                : fallbackName;
            string cmd = el.TryGetProperty("command", out JsonElement c) && c.ValueKind == JsonValueKind.String
                ? (c.GetString() ?? "")
                : "";
            bool enabled = !el.TryGetProperty("enabled", out JsonElement en) || en.ValueKind != JsonValueKind.False;
            if (el.TryGetProperty("disabled", out JsonElement dis) && dis.ValueKind == JsonValueKind.True)
            {
                enabled = false;
            }
            string scopeRaw = el.TryGetProperty("scope", out JsonElement sc) && sc.ValueKind == JsonValueKind.String
                ? (sc.GetString() ?? "")
                : McpServerScope.Both;

            var entry = new ScopedMcpServerEntry
            {
                Name = (name ?? string.Empty).Trim(),
                Command = cmd.Trim(),
                Enabled = enabled,
                Scope = McpServerScope.Normalize(scopeRaw)
            };

            if (el.TryGetProperty("args", out JsonElement a) && a.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement arg in a.EnumerateArray())
                {
                    if (arg.ValueKind == JsonValueKind.String)
                    {
                        entry.Args.Add(arg.GetString() ?? "");
                    }
                }
            }

            if (el.TryGetProperty("env", out JsonElement ev) && ev.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty p in ev.EnumerateObject())
                {
                    if (p.Value.ValueKind == JsonValueKind.String)
                    {
                        entry.Env[p.Name] = p.Value.GetString() ?? "";
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(entry.Name) || string.IsNullOrWhiteSpace(entry.Command))
            {
                return null;
            }

            return entry;
        }

        public static string SanitizeSegment(string raw)
        {
            string cleaned = Regex.Replace((raw ?? "tool").Trim(), @"[^a-zA-Z0-9_-]", "_");
            cleaned = cleaned.Trim('_');
            return string.IsNullOrEmpty(cleaned) ? "item" : cleaned;
        }

        public static string FormatNamespacedToolName(string serverName, string toolName)
        {
            string s = SanitizeSegment(serverName);
            string t = SanitizeSegment(toolName);
            string full = $"mcp__{s}__{t}";
            return full.Length <= 64 ? full : full.Substring(0, 64);
        }
    }

    internal static class ScopedMcpProtocol
    {
        public static string BuildInitializeRequest(int id)
        {
            return JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = "initialize",
                ["params"] = new Dictionary<string, object>
                {
                    ["protocolVersion"] = "2024-11-05",
                    ["capabilities"] = new Dictionary<string, object>(),
                    ["clientInfo"] = new Dictionary<string, object>
                    {
                        ["name"] = "ghcopilot-mantis",
                        ["version"] = "2.0.0"
                    }
                }
            });
        }

        public static string BuildInitializedNotification()
        {
            return JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "notifications/initialized"
            });
        }

        public static string BuildToolsListRequest(int id)
        {
            return JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = "tools/list",
                ["params"] = new Dictionary<string, object>()
            });
        }

        public static string BuildToolsCallRequest(int id, string toolName, string argsJson)
        {
            object parsedArgs = new Dictionary<string, object>();
            JsonDocument? tempDoc = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(argsJson))
                {
                    tempDoc = JsonDocument.Parse(argsJson);
                    if (tempDoc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        parsedArgs = tempDoc.RootElement.Clone();
                    }
                }

                return JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["method"] = "tools/call",
                    ["params"] = new Dictionary<string, object>
                    {
                        ["name"] = toolName ?? string.Empty,
                        ["arguments"] = parsedArgs
                    }
                });
            }
            catch
            {
                return JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["method"] = "tools/call",
                    ["params"] = new Dictionary<string, object>
                    {
                        ["name"] = toolName ?? string.Empty,
                        ["arguments"] = new Dictionary<string, object>()
                    }
                });
            }
            finally
            {
                tempDoc?.Dispose();
            }
        }

        public static bool ExtractToolCallResult(string rpcResponseLine, out string resultJson, out bool isError)
        {
            resultJson = "{}";
            isError = false;
            if (string.IsNullOrWhiteSpace(rpcResponseLine)) return false;

            try
            {
                using JsonDocument doc = JsonDocument.Parse(rpcResponseLine);
                JsonElement root = doc.RootElement;
                if (root.TryGetProperty("error", out JsonElement errEl) && errEl.ValueKind == JsonValueKind.Object)
                {
                    isError = true;
                    resultJson = errEl.GetRawText();
                    return true;
                }

                if (root.TryGetProperty("result", out JsonElement resEl) && resEl.ValueKind == JsonValueKind.Object)
                {
                    if (resEl.TryGetProperty("isError", out JsonElement ieEl) && ieEl.ValueKind == JsonValueKind.True)
                    {
                        isError = true;
                    }

                    if (resEl.TryGetProperty("content", out JsonElement contentArr) && contentArr.ValueKind == JsonValueKind.Array)
                    {
                        var textParts = new List<string>();
                        foreach (JsonElement item in contentArr.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.Object &&
                                item.TryGetProperty("text", out JsonElement txtEl) &&
                                txtEl.ValueKind == JsonValueKind.String)
                            {
                                textParts.Add(txtEl.GetString() ?? string.Empty);
                            }
                        }

                        if (textParts.Count == 1)
                        {
                            string single = textParts[0].Trim();
                            if ((single.StartsWith("{", StringComparison.Ordinal) && single.EndsWith("}", StringComparison.Ordinal)) ||
                                (single.StartsWith("[", StringComparison.Ordinal) && single.EndsWith("]", StringComparison.Ordinal)))
                            {
                                resultJson = single;
                            }
                            else
                            {
                                resultJson = JsonSerializer.Serialize(new { ok = !isError, text = single });
                            }
                            return true;
                        }

                        if (textParts.Count > 1)
                        {
                            resultJson = JsonSerializer.Serialize(new { ok = !isError, text = string.Join("\n", textParts) });
                            return true;
                        }
                    }

                    resultJson = resEl.GetRawText();
                    return true;
                }
            }
            catch
            {
                return false;
            }

            return false;
        }
    }

    public sealed class ScopedMcpStdioSession : IDisposable
    {
        private readonly ScopedMcpServerEntry _config;
        private readonly SemaphoreSlim _ioLock = new SemaphoreSlim(1, 1);
        private Process? _process;
        private StreamReader? _stdout;
        private Stream? _stdinStream;
        private int _nextId = 1;
        private bool _initialized;

        public ScopedMcpStdioSession(ScopedMcpServerEntry config)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
        }

        public async Task EnsureConnectedAsync(int timeoutMs, CancellationToken ct)
        {
            if (_initialized && _process != null && !_process.HasExited) return;

            await _ioLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_initialized && _process != null && !_process.HasExited) return;
                CleanupProcess();

                var psi = new ProcessStartInfo
                {
                    FileName = Environment.ExpandEnvironmentVariables(_config.Command.Trim()),
                    Arguments = FormatArgs(_config.Args),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };

                if (_config.Env != null)
                {
                    foreach (var kv in _config.Env)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Key))
                        {
                            psi.EnvironmentVariables[kv.Key] = kv.Value ?? string.Empty;
                        }
                    }
                }

                _process = Process.Start(psi);
                if (_process == null)
                {
                    throw new InvalidOperationException($"Failed to launch MCP server '{_config.Name}'.");
                }

                _process.ErrorDataReceived += (_, __) => { };
                _process.BeginErrorReadLine();
                _stdout = _process.StandardOutput;
                _stdinStream = _process.StandardInput.BaseStream;

                int initId = Interlocked.Increment(ref _nextId);
                await SendLineAsync(ScopedMcpProtocol.BuildInitializeRequest(initId), ct).ConfigureAwait(false);
                string initResp = await ReadResponseByIdAsync(initId, timeoutMs, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(initResp))
                {
                    throw new TimeoutException($"MCP server '{_config.Name}' did not reply to initialize within {timeoutMs}ms.");
                }

                await SendLineAsync(ScopedMcpProtocol.BuildInitializedNotification(), ct).ConfigureAwait(false);
                _initialized = true;
            }
            finally
            {
                _ioLock.Release();
            }
        }

        public async Task<List<(string Name, string Description, string SchemaJson)>> ListToolsAsync(int timeoutMs, CancellationToken ct)
        {
            await EnsureConnectedAsync(timeoutMs, ct).ConfigureAwait(false);
            await _ioLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                int id = Interlocked.Increment(ref _nextId);
                await SendLineAsync(ScopedMcpProtocol.BuildToolsListRequest(id), ct).ConfigureAwait(false);
                string resp = await ReadResponseByIdAsync(id, timeoutMs, ct).ConfigureAwait(false);
                var list = new List<(string Name, string Description, string SchemaJson)>();
                if (string.IsNullOrWhiteSpace(resp)) return list;

                using JsonDocument doc = JsonDocument.Parse(resp);
                if (doc.RootElement.TryGetProperty("result", out JsonElement resEl) &&
                    resEl.TryGetProperty("tools", out JsonElement toolsArr) &&
                    toolsArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement t in toolsArr.EnumerateArray())
                    {
                        string name = t.TryGetProperty("name", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String ? (nEl.GetString() ?? "") : "";
                        string desc = t.TryGetProperty("description", out JsonElement dEl) && dEl.ValueKind == JsonValueKind.String ? (dEl.GetString() ?? "") : "";
                        string schema = t.TryGetProperty("inputSchema", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.Object
                            ? sEl.GetRawText()
                            : "{\"type\":\"object\",\"properties\":{\"input\":{\"type\":\"string\"}}}";
                        if (!string.IsNullOrWhiteSpace(name))
                        {
                            list.Add((name, desc, schema));
                        }
                    }
                }

                return list;
            }
            finally
            {
                _ioLock.Release();
            }
        }

        public async Task<(bool Ok, string ResultJson)> CallToolAsync(string toolName, string argsJson, int timeoutMs, CancellationToken ct)
        {
            await EnsureConnectedAsync(timeoutMs, ct).ConfigureAwait(false);
            await _ioLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                int id = Interlocked.Increment(ref _nextId);
                await SendLineAsync(ScopedMcpProtocol.BuildToolsCallRequest(id, toolName, argsJson), ct).ConfigureAwait(false);
                string resp = await ReadResponseByIdAsync(id, timeoutMs, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(resp))
                {
                    return (false, JsonSerializer.Serialize(new { ok = false, error = $"MCP server '{_config.Name}' timed out calling '{toolName}'." }));
                }

                if (ScopedMcpProtocol.ExtractToolCallResult(resp, out string resultJson, out bool isError))
                {
                    return (!isError, resultJson);
                }

                return (false, JsonSerializer.Serialize(new { ok = false, error = "Invalid MCP tool response." }));
            }
            finally
            {
                _ioLock.Release();
            }
        }

        private async Task SendLineAsync(string json, CancellationToken ct)
        {
            if (_stdinStream == null) throw new InvalidOperationException("MCP stdin stream unavailable.");
            byte[] bytes = new UTF8Encoding(false).GetBytes(json + "\n");
            await _stdinStream.WriteAsync(bytes, 0, bytes.Length, ct).ConfigureAwait(false);
            await _stdinStream.FlushAsync(ct).ConfigureAwait(false);
        }

        private async Task<string> ReadResponseByIdAsync(int expectedId, int timeoutMs, CancellationToken ct)
        {
            if (_stdout == null) return string.Empty;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Math.Max(500, timeoutMs));
            while (!cts.IsCancellationRequested)
            {
                Task<string?> readTask = _stdout.ReadLineAsync();
                Task delayTask = Task.Delay(Timeout.Infinite, cts.Token);
                Task completed = await Task.WhenAny(readTask, delayTask).ConfigureAwait(false);
                if (completed != readTask) return string.Empty;

                string? line = await readTask.ConfigureAwait(false);
                if (line == null) return string.Empty;
                if (string.IsNullOrWhiteSpace(line)) continue;

                try
                {
                    using JsonDocument doc = JsonDocument.Parse(line);
                    if (doc.RootElement.TryGetProperty("id", out JsonElement idEl) &&
                        idEl.ValueKind == JsonValueKind.Number &&
                        idEl.TryGetInt32(out int msgId) &&
                        msgId == expectedId)
                    {
                        return line;
                    }
                }
                catch
                {
                    // Skip non-JSON diagnostic lines.
                }
            }

            return string.Empty;
        }

        private static string FormatArgs(IList<string> args)
        {
            if (args == null || args.Count == 0) return string.Empty;
            var parts = new List<string>(args.Count);
            foreach (string raw in args)
            {
                if (string.IsNullOrEmpty(raw)) continue;
                string expanded = Environment.ExpandEnvironmentVariables(raw);
                parts.Add(expanded.Contains(" ") && !expanded.StartsWith("\"", StringComparison.Ordinal)
                    ? $"\"{expanded}\""
                    : expanded);
            }
            return string.Join(" ", parts);
        }

        private void CleanupProcess()
        {
            _initialized = false;
            try
            {
                if (_process != null && !_process.HasExited)
                {
                    _process.Kill();
                }
            }
            catch
            {
            }
            try { _process?.Dispose(); } catch { }
            _process = null;
            _stdout = null;
            _stdinStream = null;
        }

        public void Dispose()
        {
            CleanupProcess();
            _ioLock.Dispose();
        }
    }

    /// <summary>
    /// Host-scoped external MCP client manager used by Mantis (Rhino/Grasshopper) and shared helpers.
    /// Reads %LOCALAPPDATA%\BIMCommandCenter\mcp_servers.json filtered by server scope.
    /// </summary>
    public sealed class ScopedMcpManager : IDisposable
    {
        private readonly ConcurrentDictionary<string, ScopedMcpStdioSession> _clients =
            new ConcurrentDictionary<string, ScopedMcpStdioSession>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, (string ServerName, string OriginalToolName)> _toolMap =
            new ConcurrentDictionary<string, (string ServerName, string OriginalToolName)>(StringComparer.Ordinal);
        private readonly string? _configPath;

        public ScopedMcpManager(string? configPath = null)
        {
            _configPath = configPath;
        }

        public void Reset()
        {
            foreach (var kv in _clients)
            {
                try { kv.Value.Dispose(); } catch { }
            }
            _clients.Clear();
            _toolMap.Clear();
        }

        public async Task<List<LlmToolDeclaration>> DiscoverToolsAsync(string hostScope, CancellationToken ct)
        {
            var decls = new List<LlmToolDeclaration>();
            List<ScopedMcpServerEntry> configs = ScopedMcpConfigStore.Load(_configPath, hostScope)
                .Where(c => c.Enabled)
                .ToList();
            if (configs.Count == 0) return decls;

            foreach (ScopedMcpServerEntry cfg in configs)
            {
                try
                {
                    ScopedMcpStdioSession client = _clients.GetOrAdd(cfg.Name, _ => new ScopedMcpStdioSession(cfg));
                    List<(string Name, string Description, string SchemaJson)> tools =
                        await client.ListToolsAsync(6000, ct).ConfigureAwait(false);
                    foreach (var t in tools)
                    {
                        string nsName = ScopedMcpConfigStore.FormatNamespacedToolName(cfg.Name, t.Name);
                        _toolMap[nsName] = (cfg.Name, t.Name);
                        decls.Add(new LlmToolDeclaration
                        {
                            Name = nsName,
                            Description = $"[MCP:{cfg.Name}] {t.Description}",
                            ParametersSchemaJson = t.SchemaJson
                        });
                    }
                }
                catch
                {
                    // Skip broken/offline external MCP server without blocking native Mantis execution.
                }
            }

            return decls;
        }

        public async Task<(bool Ok, string ResultJson)> CallToolAsync(string namespacedName, string argsJson, CancellationToken ct)
        {
            if (!_toolMap.TryGetValue(namespacedName, out var target))
            {
                return (false, JsonSerializer.Serialize(new { ok = false, error = $"Unknown external MCP tool '{namespacedName}'." }));
            }

            if (!_clients.TryGetValue(target.ServerName, out ScopedMcpStdioSession? client) || client == null)
            {
                return (false, JsonSerializer.Serialize(new { ok = false, error = $"MCP server '{target.ServerName}' is not connected." }));
            }

            return await client.CallToolAsync(target.OriginalToolName, argsJson, 45000, ct).ConfigureAwait(false);
        }

        public void Dispose()
        {
            Reset();
        }
    }
}
