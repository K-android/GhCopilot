using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace GhCopilot.Core.Llm
{
    /// <summary>
    /// Exception thrown when an LLM API call fails with an HTTP error, timeout, or malformed envelope.
    /// Guarantees the API key is scrubbed from any message.
    /// </summary>
    public sealed class LlmApiException : Exception
    {
        public LlmApiException(string message, HttpStatusCode? statusCode = null, bool isTransient = false, Exception? innerException = null)
            : base(message, innerException)
        {
            StatusCode = statusCode;
            IsTransient = isTransient;
        }

        public HttpStatusCode? StatusCode { get; }

        public bool IsTransient { get; }
    }

    public sealed class LlmUsage
    {
        public int PromptTokens { get; set; }
        public int ResponseTokens { get; set; }
        public int CacheReadTokens { get; set; }
        public int CacheWriteTokens { get; set; }
        public long DurationMs { get; set; }
        public string Provider { get; set; } = string.Empty;
        public string ModelId { get; set; } = string.Empty;
    }

    public sealed class LlmCallResult
    {
        public LlmCallResult(string text, LlmUsage usage)
        {
            Text = text;
            Usage = usage;
        }

        public string Text { get; }
        public LlmUsage Usage { get; }
    }

    /// <summary>
    /// Async HttpClient-based multi-provider BYOK client supporting Google Gemini (structured responseJsonSchema),
    /// Anthropic Claude, and OpenAI / OpenAI-compatible endpoints.
    /// </summary>
    public sealed class LlmClient : IDisposable
    {
        public const string DefaultBaseUrl = "https://generativelanguage.googleapis.com/v1beta";
        public const string AnthropicBaseUrl = "https://api.anthropic.com/v1";
        public const string OpenAiBaseUrl = "https://api.openai.com/v1";

        private readonly HttpClient _httpClient;
        private readonly bool _ownsHttpClient;
        private readonly string _baseUrl;

#if !NET5_0_OR_GREATER
        static LlmClient()
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            }
            catch (Exception)
            {
                // Ignore if OS/runtime policy restricts SecurityProtocol mutation.
            }
        }
#endif

        public LlmClient()
            : this(null, DefaultBaseUrl)
        {
        }

        public LlmClient(HttpClient? httpClient, string baseUrl = DefaultBaseUrl)
        {
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                throw new ArgumentException("Base URL must not be empty.", nameof(baseUrl));
            }

            _ownsHttpClient = httpClient is null;
            _httpClient = httpClient ?? new HttpClient();
            if (_ownsHttpClient)
            {
                _httpClient.Timeout = Timeout.InfiniteTimeSpan;
            }
            _baseUrl = baseUrl.TrimEnd('/');
        }

        public LlmUsage? LastCallUsage { get; private set; }

        public void Dispose()
        {
            if (_ownsHttpClient)
            {
                _httpClient.Dispose();
            }
        }

        /// <summary>
        /// Lists available model names (normalized without the leading "models/" prefix) for Gemini.
        /// </summary>
        public async Task<IReadOnlyList<string>> ListModelsAsync(
            string apiKey,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default,
            string? customEndpointUrl = null)
        {
            string cleanKey = SanitizeApiKey(apiKey);
            string baseEndpoint = string.IsNullOrWhiteSpace(customEndpointUrl) ? _baseUrl : customEndpointUrl!.TrimEnd('/');

            var models = new List<string>();
            string? pageToken = null;
            TimeSpan effectiveTimeout = timeout ?? TimeSpan.FromSeconds(20);

            do
            {
                string url = string.IsNullOrEmpty(pageToken)
                    ? $"{baseEndpoint}/models"
                    : $"{baseEndpoint}/models?pageToken={Uri.EscapeDataString(pageToken)}";

                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("x-goog-api-key", cleanKey);

                string body = await SendAndReadBodyAsync(request, cleanKey, effectiveTimeout, cancellationToken).ConfigureAwait(false);

                using JsonDocument doc = ParseJsonDocument(body, cleanKey);
                if (doc.RootElement.TryGetProperty("models", out JsonElement modelsArray) &&
                    modelsArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement modelEl in modelsArray.EnumerateArray())
                    {
                        if (modelEl.TryGetProperty("name", out JsonElement nameEl) &&
                            nameEl.ValueKind == JsonValueKind.String)
                        {
                            string normalized = NormalizeModelId(nameEl.GetString() ?? string.Empty);
                            if (!string.IsNullOrWhiteSpace(normalized))
                            {
                                models.Add(normalized);
                            }
                        }
                    }
                }

                pageToken = doc.RootElement.TryGetProperty("nextPageToken", out JsonElement nextTokenEl) &&
                            nextTokenEl.ValueKind == JsonValueKind.String
                    ? nextTokenEl.GetString()
                    : null;
            }
            while (!string.IsNullOrEmpty(pageToken));

            return models;
        }

        /// <summary>
        /// Lists available model IDs for the active BYOK provider (Gemini, Anthropic, or OpenAI).
        /// </summary>
        public async Task<IReadOnlyList<string>> ListAvailableModelsAsync(
            string apiKey,
            string provider = "Gemini",
            string? customEndpointUrl = null,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
        {
            string cleanKey = SanitizeApiKey(apiKey);
            string normalizedProvider = NormalizeProvider(provider);
            TimeSpan effectiveTimeout = timeout ?? TimeSpan.FromSeconds(15);

            if (normalizedProvider == "Anthropic")
            {
                string baseEndpoint = string.IsNullOrWhiteSpace(customEndpointUrl) ? AnthropicBaseUrl : customEndpointUrl!.TrimEnd('/');
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseEndpoint}/models");
                req.Headers.Add("x-api-key", cleanKey);
                req.Headers.Add("anthropic-version", "2023-06-01");
                string body = await SendAndReadBodyAsync(req, cleanKey, effectiveTimeout, cancellationToken).ConfigureAwait(false);
                return ParseDataArrayModelIds(body, cleanKey);
            }

            if (normalizedProvider == "OpenAI")
            {
                string baseEndpoint = string.IsNullOrWhiteSpace(customEndpointUrl) ? OpenAiBaseUrl : customEndpointUrl!.TrimEnd('/');
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseEndpoint}/models");
                req.Headers.Add("Authorization", $"Bearer {cleanKey}");
                string body = await SendAndReadBodyAsync(req, cleanKey, effectiveTimeout, cancellationToken).ConfigureAwait(false);
                return ParseDataArrayModelIds(body, cleanKey);
            }

            return await ListModelsAsync(cleanKey, effectiveTimeout, cancellationToken, customEndpointUrl).ConfigureAwait(false);
        }

        /// <summary>
        /// Checks whether the configured model ID is available for the active provider.
        /// </summary>
        public async Task<(bool IsAvailable, string Message)> VerifyConfiguredModelAsync(
            string apiKey,
            string modelId,
            CancellationToken cancellationToken = default,
            string provider = "Gemini",
            string? customEndpointUrl = null)
        {
            string normalizedTarget = NormalizeModelId(modelId);
            if (string.IsNullOrWhiteSpace(normalizedTarget))
            {
                return (false, "Configured model ID is empty.");
            }

            string normalizedProvider = NormalizeProvider(provider);

            try
            {
                string cleanKey = SanitizeApiKey(apiKey);

                if (normalizedProvider == "Anthropic")
                {
                    string baseEndpoint = string.IsNullOrWhiteSpace(customEndpointUrl) ? AnthropicBaseUrl : customEndpointUrl!.TrimEnd('/');
                    using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseEndpoint}/models");
                    req.Headers.Add("x-api-key", cleanKey);
                    req.Headers.Add("anthropic-version", "2023-06-01");
                    string body = await SendAndReadBodyAsync(req, cleanKey, TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
                    return VerifyModelInDataArray(body, normalizedTarget, "Anthropic", cleanKey);
                }

                if (normalizedProvider == "OpenAI")
                {
                    string baseEndpoint = string.IsNullOrWhiteSpace(customEndpointUrl) ? OpenAiBaseUrl : customEndpointUrl!.TrimEnd('/');
                    using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseEndpoint}/models");
                    req.Headers.Add("Authorization", $"Bearer {cleanKey}");
                    string body = await SendAndReadBodyAsync(req, cleanKey, TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
                    return VerifyModelInDataArray(body, normalizedTarget, "OpenAI", cleanKey);
                }

                IReadOnlyList<string> available = await ListModelsAsync(cleanKey, TimeSpan.FromSeconds(15), cancellationToken, customEndpointUrl)
                    .ConfigureAwait(false);

                foreach (string model in available)
                {
                    if (string.Equals(model, normalizedTarget, StringComparison.OrdinalIgnoreCase))
                    {
                        return (true, $"Model '{normalizedTarget}' verified via ListModels ({available.Count} models available).");
                    }
                }

                string suggestions = FormatSuggestedModels(available, "gemini");
                return (false, $"Warning: configured model '{normalizedTarget}' was not returned by ListModels ({available.Count} models available).{suggestions}");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (LlmApiException ex)
            {
                return (false, $"Model check failed: {ex.Message}");
            }
            catch (Exception ex)
            {
                return (false, $"Model check failed: {ScrubSecret(ex.Message, apiKey)}");
            }
        }

        /// <summary>
        /// Calls the configured LLM provider using structured JSON output (and optional live viewport PNG).
        /// </summary>
        public async Task<string> GenerateGraphJsonAsync(
            string apiKey,
            string modelId,
            string systemInstruction,
            string userPrompt,
            JsonElement responseJsonSchema,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default,
            string provider = "Gemini",
            string? customEndpointUrl = null,
            string? imageBase64Png = null)
        {
            LlmCallResult result = await GenerateGraphJsonWithUsageAsync(
                apiKey,
                modelId,
                systemInstruction,
                userPrompt,
                responseJsonSchema,
                timeout,
                cancellationToken,
                provider,
                customEndpointUrl,
                imageBase64Png).ConfigureAwait(false);
            return result.Text;
        }

        /// <summary>
        /// Calls the configured LLM provider using structured JSON output and returns text plus token usage and duration.
        /// </summary>
        public async Task<LlmCallResult> GenerateGraphJsonWithUsageAsync(
            string apiKey,
            string modelId,
            string systemInstruction,
            string userPrompt,
            JsonElement responseJsonSchema,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default,
            string provider = "Gemini",
            string? customEndpointUrl = null,
            string? imageBase64Png = null)
        {
            string cleanKey = SanitizeApiKey(apiKey);
            string normalizedProvider = NormalizeProvider(provider);
            string normalizedModel = NormalizeModelId(modelId);
            Settings.ApiUsageBudgetStore.EnforceBudgetBeforeRequest(normalizedProvider, customEndpointUrl);
            var stopwatch = Stopwatch.StartNew();

            (string Text, int PromptTokens, int ResponseTokens) raw = await GenerateGraphJsonCoreAsync(
                cleanKey,
                modelId,
                systemInstruction,
                userPrompt,
                responseJsonSchema,
                timeout,
                cancellationToken,
                normalizedProvider,
                customEndpointUrl,
                imageBase64Png).ConfigureAwait(false);

            stopwatch.Stop();
            var usage = new LlmUsage
            {
                PromptTokens = raw.PromptTokens,
                ResponseTokens = raw.ResponseTokens,
                DurationMs = stopwatch.ElapsedMilliseconds,
                Provider = normalizedProvider,
                ModelId = normalizedModel
            };
            LastCallUsage = usage;
            Settings.ApiUsageBudgetStore.RecordUsage(normalizedProvider, normalizedModel, usage.PromptTokens, usage.ResponseTokens, usage.DurationMs, "graph_json", customEndpointUrl);
            return new LlmCallResult(raw.Text, usage);
        }

        /// <summary>
        /// Calls the configured LLM provider for plain-text or markdown explanations (with optional live viewport PNG).
        /// </summary>
        public async Task<string> GenerateTextAsync(
            string apiKey,
            string modelId,
            string systemInstruction,
            string userPrompt,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default,
            string provider = "Gemini",
            string? customEndpointUrl = null,
            string? imageBase64Png = null)
        {
            LlmCallResult result = await GenerateTextWithUsageAsync(
                apiKey,
                modelId,
                systemInstruction,
                userPrompt,
                timeout,
                cancellationToken,
                provider,
                customEndpointUrl,
                imageBase64Png).ConfigureAwait(false);
            return result.Text;
        }

        /// <summary>
        /// Calls the configured LLM provider for plain-text output and returns text plus token usage and duration.
        /// </summary>
        public async Task<LlmCallResult> GenerateTextWithUsageAsync(
            string apiKey,
            string modelId,
            string systemInstruction,
            string userPrompt,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default,
            string provider = "Gemini",
            string? customEndpointUrl = null,
            string? imageBase64Png = null)
        {
            string cleanKey = SanitizeApiKey(apiKey);
            string normalizedProvider = NormalizeProvider(provider);
            string normalizedModel = NormalizeModelId(modelId);
            Settings.ApiUsageBudgetStore.EnforceBudgetBeforeRequest(normalizedProvider, customEndpointUrl);
            var stopwatch = Stopwatch.StartNew();

            (string Text, int PromptTokens, int ResponseTokens) raw;
            if (normalizedProvider == "Anthropic")
            {
                raw = await SendAnthropicAsync(cleanKey, modelId, systemInstruction, userPrompt, temperature: 0.2, stripCodeFences: false, timeout, customEndpointUrl, cancellationToken, imageBase64Png).ConfigureAwait(false);
            }
            else if (normalizedProvider == "OpenAI")
            {
                raw = await SendOpenAiAsync(cleanKey, modelId, systemInstruction, userPrompt, temperature: 0.2, jsonMode: false, timeout, customEndpointUrl, cancellationToken, imageBase64Png).ConfigureAwait(false);
            }
            else
            {
                bool useLevel = UsesGeminiThinkingLevel(modelId);
                bool useBudget = !useLevel && SupportsGeminiThinkingBudget(modelId);
                var effortProfile = ResolveEffortProfile(modelId);
                var generationConfig = new Dictionary<string, object>
                {
                    ["maxOutputTokens"] = effortProfile.ToolMaxOutputTokens
                };
                if (!useLevel)
                    generationConfig["temperature"] = 0.2;
                if (useLevel)
                    generationConfig["thinkingConfig"] = new { thinkingLevel = MapToGeminiThinkingLevel(effortProfile.Effort) };
                else if (useBudget)
                    generationConfig["thinkingConfig"] = new { thinkingBudget = effortProfile.GeminiThinkingBudget };

                try
                {
                    raw = await SendGeminiGenerateContentAsync(
                        cleanKey,
                        modelId,
                        systemInstruction,
                        userPrompt,
                        generationConfig,
                        stripCodeFences: false,
                        timeout,
                        customEndpointUrl,
                        cancellationToken,
                        imageBase64Png).ConfigureAwait(false);
                }
                catch (LlmApiException ex) when (ex.StatusCode == HttpStatusCode.BadRequest && !string.IsNullOrWhiteSpace(imageBase64Png))
                {
                    raw = await SendGeminiGenerateContentAsync(
                        cleanKey,
                        modelId,
                        systemInstruction,
                        userPrompt,
                        generationConfig,
                        stripCodeFences: false,
                        timeout,
                        customEndpointUrl,
                        cancellationToken,
                        imageBase64Png: null).ConfigureAwait(false);
                }
            }

            stopwatch.Stop();
            var usage = new LlmUsage
            {
                PromptTokens = raw.PromptTokens,
                ResponseTokens = raw.ResponseTokens,
                DurationMs = stopwatch.ElapsedMilliseconds,
                Provider = normalizedProvider,
                ModelId = normalizedModel
            };
            LastCallUsage = usage;
            Settings.ApiUsageBudgetStore.RecordUsage(normalizedProvider, normalizedModel, usage.PromptTokens, usage.ResponseTokens, usage.DurationMs, "text", customEndpointUrl);
            return new LlmCallResult(raw.Text, usage);
        }

        /// <summary>
        /// Calls the configured LLM provider using native multi-turn function/tool calling
        /// (Gemini functionDeclarations, Anthropic tool_use, or OpenAI tools).
        /// </summary>
        public async Task<LlmToolTurnResult> GenerateToolTurnAsync(
            string apiKey,
            string modelId,
            string systemInstruction,
            IReadOnlyList<LlmToolTurnMessage> messages,
            IReadOnlyList<LlmToolDeclaration> tools,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default,
            string provider = "Gemini",
            string? customEndpointUrl = null,
            Action<string>? onTextDelta = null,
            Action<string>? onStatusNotice = null,
            string? reasoningEffortOverride = null,
            IReadOnlyList<string>? allowedFunctionNames = null)
        {
            string cleanKey = SanitizeApiKey(apiKey);
            ValidateKeyAndModel(cleanKey, modelId, out string normalizedModel);
            string normalizedProvider = NormalizeProvider(provider);
            Settings.ApiUsageBudgetStore.EnforceBudgetBeforeRequest(normalizedProvider, customEndpointUrl);
            TimeSpan effectiveTimeout = timeout ?? TimeSpan.FromSeconds(Settings.AppSettings.DefaultRequestTimeoutSeconds);
            var stopwatch = Stopwatch.StartNew();

            Task<LlmToolTurnResult> ExecuteWithCredentialsAsync(string targetKey, string targetProvider, string targetModel, string? targetEndpoint)
            {
                if (targetProvider == "Anthropic")
                {
                    return SendAnthropicToolTurnAsync(
                        targetKey,
                        targetModel,
                        systemInstruction,
                        messages,
                        tools,
                        effectiveTimeout,
                        targetEndpoint,
                        cancellationToken,
                        onStatusNotice,
                        reasoningEffortOverride);
                }
                if (targetProvider == "OpenAI")
                {
                    return SendOpenAiToolTurnAsync(
                        targetKey,
                        targetModel,
                        systemInstruction,
                        messages,
                        tools,
                        effectiveTimeout,
                        targetEndpoint,
                        cancellationToken,
                        onStatusNotice,
                        reasoningEffortOverride);
                }
                return SendGeminiToolTurnAsync(
                    targetKey,
                    targetModel,
                    systemInstruction,
                    messages,
                    tools,
                    effectiveTimeout,
                    targetEndpoint,
                    cancellationToken,
                    onTextDelta,
                    onStatusNotice,
                    reasoningEffortOverride,
                    allowedFunctionNames);
            }

            string effectiveProvider = normalizedProvider;
            string effectiveModel = normalizedModel;
            string? effectiveEndpoint = customEndpointUrl;
            LlmToolTurnResult? result = null;
            LlmApiException? primaryFailure = null;

            // Tier 1: Primary key -> try active model, then step down 1-tier at a time on same provider/key
            try
            {
                result = await ExecuteWithCredentialsAsync(cleanKey, normalizedProvider, normalizedModel, customEndpointUrl).ConfigureAwait(false);
            }
            catch (LlmApiException ex)
            {
                primaryFailure = ex;
                if (ex.IsTransient)
                {
                    IReadOnlyList<string> stepChain = LlmRetryPolicy.ResolveSameKeyStepDownChain(normalizedProvider, normalizedModel);
                    for (int si = 0; si < stepChain.Count && si < 2; si++)
                    {
                        string stepModel = stepChain[si];
                        if (string.IsNullOrWhiteSpace(stepModel) ||
                            string.Equals(stepModel, normalizedModel, StringComparison.OrdinalIgnoreCase))
                            continue;

                        onStatusNotice?.Invoke($"'{normalizedModel}' high demand — stepping down to '{stepModel}' on primary key...");
                        try
                        {
                            result = await ExecuteWithCredentialsAsync(cleanKey, normalizedProvider, stepModel, customEndpointUrl).ConfigureAwait(false);
                            effectiveModel = stepModel;
                            result.FallbackNotice = $"Stepped down to '{stepModel}' after '{normalizedModel}' hit high demand ({(ex.StatusCode.HasValue ? $"HTTP {(int)ex.StatusCode.Value}" : "transient error")}).";
                            LlmDiagnosticsLog.Record(new LlmDiagnosticEvent
                            {
                                Provider = normalizedProvider,
                                ModelId = normalizedModel,
                                FallbackModelId = stepModel,
                                HttpStatus = ex.StatusCode.HasValue ? (int?)ex.StatusCode.Value : null,
                                ReasonPhrase = ex.StatusCode?.ToString() ?? "Transient",
                                Attempt = LlmRetryPolicy.DefaultMaxRetries + 1 + si,
                                Outcome = "fallback_succeeded",
                                RawMessage = result.FallbackNotice
                            });
                            primaryFailure = null;
                            break;
                        }
                        catch (LlmApiException stepEx)
                        {
                            primaryFailure = stepEx;
                            if (!stepEx.IsTransient)
                                break;
                        }
                    }
                }
            }

            // Tier 2: Secondary Backup Key — ONLY if the primary key completely failed
            if (result == null && primaryFailure != null &&
                LlmRetryPolicy.ShouldTrySecondaryKey(primaryFailure) &&
                Settings.SecretStore.TryLoadSecondaryApiKey(out string? secKeyRaw) &&
                !string.IsNullOrWhiteSpace(secKeyRaw))
            {
                string cleanSecKey = SanitizeApiKey(secKeyRaw!);
                var secCfg = Settings.AppSettings.Load();
                string secProvider = string.IsNullOrWhiteSpace(secCfg.SecondaryProvider)
                    ? normalizedProvider
                    : NormalizeProvider(secCfg.SecondaryProvider);
                string? secEndpoint = !string.IsNullOrWhiteSpace(secCfg.SecondaryEndpointUrl)
                    ? secCfg.SecondaryEndpointUrl.Trim()
                    : (string.Equals(secProvider, normalizedProvider, StringComparison.OrdinalIgnoreCase) ? customEndpointUrl : null);
                string secModel = !string.IsNullOrWhiteSpace(secCfg.SecondaryModelId)
                    ? secCfg.SecondaryModelId.Trim()
                    : (string.Equals(secProvider, normalizedProvider, StringComparison.OrdinalIgnoreCase)
                        ? normalizedModel
                        : (secProvider == "Gemini" ? "gemini-3.8-flash" : secProvider == "Anthropic" ? "claude-3-5-haiku-latest" : "gpt-4.1-mini"));

                bool isIdenticalCreds = string.Equals(cleanSecKey, cleanKey, StringComparison.Ordinal) &&
                                        string.Equals(secProvider, normalizedProvider, StringComparison.OrdinalIgnoreCase) &&
                                        string.Equals(secEndpoint ?? string.Empty, customEndpointUrl ?? string.Empty, StringComparison.OrdinalIgnoreCase);

                if (!isIdenticalCreds)
                {
                    onStatusNotice?.Invoke($"Primary key failed — switching to Secondary Backup Key ({secProvider}/{secModel})...");
                    result = await ExecuteWithCredentialsAsync(cleanSecKey, secProvider, secModel, secEndpoint).ConfigureAwait(false);
                    effectiveProvider = secProvider;
                    effectiveModel = secModel;
                    effectiveEndpoint = secEndpoint;
                    result.FallbackNotice = $"Switched to Secondary Backup Key ({secProvider}/{secModel}) after primary key failed ({(primaryFailure.StatusCode.HasValue ? $"HTTP {(int)primaryFailure.StatusCode.Value}" : "error")}).";
                    LlmDiagnosticsLog.Record(new LlmDiagnosticEvent
                    {
                        Provider = secProvider,
                        ModelId = normalizedModel,
                        FallbackModelId = secModel,
                        HttpStatus = primaryFailure.StatusCode.HasValue ? (int?)primaryFailure.StatusCode.Value : null,
                        ReasonPhrase = primaryFailure.StatusCode?.ToString() ?? "PrimaryFailed",
                        Outcome = "secondary_key_fallback",
                        RawMessage = result.FallbackNotice
                    });
                }
            }

            if (result == null)
            {
                throw primaryFailure ?? new LlmApiException("LLM API request failed.");
            }

            stopwatch.Stop();
            result.Usage.DurationMs = stopwatch.ElapsedMilliseconds;
            result.Usage.Provider = effectiveProvider;
            result.Usage.ModelId = effectiveModel;
            LastCallUsage = result.Usage;
            Settings.ApiUsageBudgetStore.RecordUsage(effectiveProvider, effectiveModel, result.Usage.PromptTokens, result.Usage.ResponseTokens, result.Usage.DurationMs, "tool_turn", effectiveEndpoint);
            return result;
        }

        private async Task<LlmToolTurnResult> SendGeminiToolTurnAsync(
            string apiKey,
            string normalizedModelId,
            string systemInstruction,
            IReadOnlyList<LlmToolTurnMessage> messages,
            IReadOnlyList<LlmToolDeclaration> tools,
            TimeSpan timeout,
            string? customEndpointUrl,
            CancellationToken cancellationToken,
            Action<string>? onTextDelta = null,
            Action<string>? onStatusNotice = null,
            string? reasoningEffortOverride = null,
            IReadOnlyList<string>? allowedFunctionNames = null)
        {
            string baseEndpoint = string.IsNullOrWhiteSpace(customEndpointUrl) ? _baseUrl : customEndpointUrl!.TrimEnd('/');
            string url = $"{baseEndpoint}/models/{Uri.EscapeDataString(normalizedModelId)}:generateContent";

            var tempDocs = new List<JsonDocument>();
            string requestJson;
            try
            {
                var contentsList = new List<object>();
                if (messages != null)
                {
                    foreach (LlmToolTurnMessage msg in messages)
                    {
                        string role = (msg.Role ?? "user").Trim().ToLowerInvariant();
                        if (role == "assistant")
                        {
                            object partsObj;
                            if (!string.IsNullOrWhiteSpace(msg.RawProviderPartsJson))
                            {
                                partsObj = CloneJsonElement(msg.RawProviderPartsJson!, tempDocs);
                            }
                            else
                            {
                                var parts = new List<object>();
                                if (!string.IsNullOrWhiteSpace(msg.Text))
                                {
                                    parts.Add(new { text = msg.Text });
                                }
                                if (msg.ToolCalls != null)
                                {
                                    foreach (LlmToolCall tc in msg.ToolCalls)
                                    {
                                        JsonElement argsEl = CloneJsonObjectOrEmpty(tc.ArgumentsJson, tempDocs);
                                        if (!string.IsNullOrWhiteSpace(tc.ThoughtSignature))
                                        {
                                            parts.Add(new
                                            {
                                                functionCall = new { name = tc.Name, args = argsEl },
                                                thoughtSignature = tc.ThoughtSignature
                                            });
                                        }
                                        else
                                        {
                                            parts.Add(new
                                            {
                                                functionCall = new { name = tc.Name, args = argsEl }
                                            });
                                        }
                                    }
                                }
                                if (parts.Count == 0) parts.Add(new { text = string.Empty });
                                partsObj = parts;
                            }
                            contentsList.Add(new { role = "model", parts = partsObj });
                        }
                        else if (role == "tool")
                        {
                            var parts = new List<object>();
                            if (msg.ToolResults != null)
                            {
                                foreach (LlmToolResult tr in msg.ToolResults)
                                {
                                    JsonElement respObj = CloneJsonObjectOrWrap(tr.ResultJson, tempDocs);
                                    parts.Add(new
                                    {
                                        functionResponse = new
                                        {
                                            name = tr.ToolName,
                                            response = respObj
                                        }
                                    });
                                }
                            }
                            if (!string.IsNullOrWhiteSpace(msg.ImageBase64))
                            {
                                if (!string.IsNullOrWhiteSpace(msg.Text))
                                {
                                    parts.Add(new { text = msg.Text });
                                }
                                parts.Add(new
                                {
                                    inlineData = new
                                    {
                                        mimeType = string.IsNullOrWhiteSpace(msg.ImageMimeType) ? "image/png" : msg.ImageMimeType!,
                                        data = msg.ImageBase64!
                                    }
                                });
                            }
                            if (parts.Count > 0)
                            {
                                contentsList.Add(new { role = "user", parts });
                            }
                        }
                        else
                        {
                            var userParts = new List<object> { new { text = msg.Text ?? string.Empty } };
                            if (!string.IsNullOrWhiteSpace(msg.ImageBase64))
                            {
                                userParts.Add(new
                                {
                                    inlineData = new
                                    {
                                        mimeType = string.IsNullOrWhiteSpace(msg.ImageMimeType) ? "image/png" : msg.ImageMimeType!,
                                        data = msg.ImageBase64!
                                    }
                                });
                            }
                            contentsList.Add(new
                            {
                                role = "user",
                                parts = userParts
                            });
                        }
                    }
                }

                bool hasRecentErr = HasRecentToolError(messages);
                var effortProfile = ResolveEffortProfile(normalizedModelId, hasRecentErr, reasoningEffortOverride);
                bool useThinkingLevel = UsesGeminiThinkingLevel(normalizedModelId);
                bool useThinkingCap = !useThinkingLevel && SupportsGeminiThinkingBudget(normalizedModelId);
                int thinkingBudget = useThinkingCap ? effortProfile.GeminiThinkingBudget : 0;

                var genCfg = new Dictionary<string, object>
                {
                    ["maxOutputTokens"] = effortProfile.ToolMaxOutputTokens
                };
                if (!useThinkingLevel)
                    genCfg["temperature"] = 0.1;
                if (useThinkingLevel)
                    genCfg["thinkingConfig"] = new { thinkingLevel = MapToGeminiThinkingLevel(effortProfile.Effort) };
                else if (useThinkingCap)
                    genCfg["thinkingConfig"] = new { thinkingBudget = thinkingBudget };

                var payload = new Dictionary<string, object>
                {
                    ["systemInstruction"] = new { parts = new[] { new { text = systemInstruction ?? string.Empty } } },
                    ["contents"] = contentsList,
                    ["generationConfig"] = genCfg
                };

                if (tools != null && tools.Count > 0)
                {
                    var decls = new List<object>(tools.Count);
                    var declaredNameSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (LlmToolDeclaration t in tools)
                    {
                        declaredNameSet.Add(t.Name);
                        decls.Add(new
                        {
                            name = t.Name,
                            description = t.Description,
                            parameters = CloneJsonObjectOrEmpty(t.ParametersSchemaJson, tempDocs)
                        });
                    }
                    payload["tools"] = new[] { new { functionDeclarations = decls } };

                    List<string>? filteredAllowed = null;
                    if (allowedFunctionNames != null && allowedFunctionNames.Count > 0)
                    {
                        var seenAllowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        filteredAllowed = new List<string>();
                        foreach (string an in allowedFunctionNames)
                        {
                            if (!string.IsNullOrWhiteSpace(an) && declaredNameSet.Contains(an) && seenAllowed.Add(an))
                                filteredAllowed.Add(an);
                        }
                    }

                    payload["toolConfig"] = (filteredAllowed != null && filteredAllowed.Count > 0)
                        ? (object)new { functionCallingConfig = new { mode = "ANY", allowedFunctionNames = filteredAllowed } }
                        : new { functionCallingConfig = new { mode = "AUTO" } };
                }

                requestJson = JsonSerializer.Serialize(payload);
            }
            finally
            {
                foreach (JsonDocument d in tempDocs) d.Dispose();
            }

            bool hasAnyThinkingConfig = UsesGeminiThinkingLevel(normalizedModelId) || SupportsGeminiThinkingBudget(normalizedModelId);
            if (onTextDelta != null)
            {
                try
                {
                    return await SendGeminiToolTurnStreamAsync(
                        apiKey,
                        normalizedModelId,
                        baseEndpoint,
                        requestJson,
                        hasAnyThinkingConfig,
                        timeout,
                        cancellationToken,
                        onTextDelta,
                        onStatusNotice).ConfigureAwait(false);
                }
                catch (LlmApiException streamEx) when (streamEx.StatusCode == HttpStatusCode.BadRequest ||
                                                       streamEx.StatusCode == HttpStatusCode.NotFound ||
                                                       streamEx.StatusCode == HttpStatusCode.MethodNotAllowed)
                {
                    // Fall back cleanly to non-streaming :generateContent if a custom endpoint doesn't support SSE.
                }
            }

            string responseBody;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(requestJson, Encoding.UTF8, "application/json")
                };
                request.Headers.Add("x-goog-api-key", apiKey);
                responseBody = await SendAndReadBodyAsync(request, apiKey, timeout, cancellationToken, "Gemini", normalizedModelId, onStatusNotice).ConfigureAwait(false);
            }
            catch (LlmApiException apiEx) when (apiEx.StatusCode == HttpStatusCode.BadRequest && hasAnyThinkingConfig)
            {
                // Fallback automatically if a proxy or model variant rejects thinkingConfig.
                string fallbackJson = StripThinkingConfigFromJson(requestJson);
                using var fallbackReq = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(fallbackJson, Encoding.UTF8, "application/json")
                };
                fallbackReq.Headers.Add("x-goog-api-key", apiKey);
                responseBody = await SendAndReadBodyAsync(fallbackReq, apiKey, timeout, cancellationToken, "Gemini", normalizedModelId, onStatusNotice).ConfigureAwait(false);
            }
            using JsonDocument doc = ParseJsonDocument(responseBody, apiKey);

            if (!doc.RootElement.TryGetProperty("candidates", out JsonElement candidates) ||
                candidates.ValueKind != JsonValueKind.Array ||
                candidates.GetArrayLength() == 0)
            {
                throw new LlmApiException("Gemini tool turn response contained no candidates.");
            }

            JsonElement firstCandidate = candidates[0];
            if (!firstCandidate.TryGetProperty("content", out JsonElement content) ||
                !content.TryGetProperty("parts", out JsonElement partsEl) ||
                partsEl.ValueKind != JsonValueKind.Array)
            {
                throw new LlmApiException("Gemini tool turn candidate contained no content parts.");
            }

            var turnResult = new LlmToolTurnResult
            {
                RawProviderPartsJson = partsEl.GetRawText()
            };

            var sbText = new StringBuilder();
            int callSeq = 0;
            foreach (JsonElement part in partsEl.EnumerateArray())
            {
                bool isThought = part.TryGetProperty("thought", out JsonElement thEl) && thEl.ValueKind == JsonValueKind.True;
                if (!isThought && part.TryGetProperty("text", out JsonElement txtEl) && txtEl.ValueKind == JsonValueKind.String)
                {
                    sbText.Append(txtEl.GetString());
                }

                if (part.TryGetProperty("functionCall", out JsonElement fcEl) && fcEl.ValueKind == JsonValueKind.Object)
                {
                    string fnName = fcEl.TryGetProperty("name", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String
                        ? (nEl.GetString() ?? string.Empty)
                        : string.Empty;
                    string argsJson = fcEl.TryGetProperty("args", out JsonElement aEl)
                        ? aEl.GetRawText()
                        : "{}";
                    string callId = fcEl.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(idEl.GetString())
                        ? idEl.GetString()!
                        : $"gem_call_{++callSeq}";
                    string? thoughtSig = null;
                    if (part.TryGetProperty("thoughtSignature", out JsonElement ts1) && ts1.ValueKind == JsonValueKind.String)
                        thoughtSig = ts1.GetString();
                    else if (part.TryGetProperty("thought_signature", out JsonElement ts2) && ts2.ValueKind == JsonValueKind.String)
                        thoughtSig = ts2.GetString();

                    if (!string.IsNullOrWhiteSpace(fnName))
                    {
                        turnResult.ToolCalls.Add(new LlmToolCall
                        {
                            Id = callId,
                            Name = fnName,
                            ArgumentsJson = argsJson,
                            ThoughtSignature = thoughtSig
                        });
                    }
                }
            }

            turnResult.Text = sbText.ToString().Trim();
            if (doc.RootElement.TryGetProperty("usageMetadata", out JsonElement usageEl) && usageEl.ValueKind == JsonValueKind.Object)
            {
                turnResult.Usage.PromptTokens = ReadNonNegativeInt(usageEl, "promptTokenCount");
                turnResult.Usage.ResponseTokens = ReadNonNegativeInt(usageEl, "candidatesTokenCount");
                int cachedTokens = ReadNonNegativeInt(usageEl, "cachedContentTokenCount");
                if (cachedTokens > 0)
                {
                    turnResult.Usage.CacheReadTokens = cachedTokens;
                    RecordGeminiCacheHitTelemetry(normalizedModelId, cachedTokens, turnResult.Usage.PromptTokens);
                }
                if (turnResult.Usage.ResponseTokens == 0)
                {
                    int tot = ReadNonNegativeInt(usageEl, "totalTokenCount");
                    if (tot > turnResult.Usage.PromptTokens) turnResult.Usage.ResponseTokens = tot - turnResult.Usage.PromptTokens;
                }
            }

            return turnResult;
        }

        private async Task<LlmToolTurnResult> SendAnthropicToolTurnAsync(
            string apiKey,
            string normalizedModelId,
            string systemInstruction,
            IReadOnlyList<LlmToolTurnMessage> messages,
            IReadOnlyList<LlmToolDeclaration> tools,
            TimeSpan timeout,
            string? customEndpointUrl,
            CancellationToken cancellationToken,
            Action<string>? onStatusNotice = null,
            string? reasoningEffortOverride = null)
        {
            string baseEndpoint = string.IsNullOrWhiteSpace(customEndpointUrl) ? AnthropicBaseUrl : customEndpointUrl!.TrimEnd('/');
            string url = $"{baseEndpoint}/messages";

            var tempDocs = new List<JsonDocument>();
            string requestJson;
            try
            {
                var rawMsgList = new List<(string Role, List<Dictionary<string, object>>? Blocks, string? PlainText)>();
                if (messages != null)
                {
                    foreach (LlmToolTurnMessage msg in messages)
                    {
                        string role = (msg.Role ?? "user").Trim().ToLowerInvariant();
                        if (role == "assistant")
                        {
                            var blocks = new List<Dictionary<string, object>>();
                            if (!string.IsNullOrWhiteSpace(msg.Text))
                            {
                                blocks.Add(new Dictionary<string, object> { ["type"] = "text", ["text"] = msg.Text });
                            }
                            if (msg.ToolCalls != null)
                            {
                                foreach (LlmToolCall tc in msg.ToolCalls)
                                {
                                    blocks.Add(new Dictionary<string, object>
                                    {
                                        ["type"] = "tool_use",
                                        ["id"] = tc.Id,
                                        ["name"] = tc.Name,
                                        ["input"] = CloneJsonObjectOrEmpty(tc.ArgumentsJson, tempDocs)
                                    });
                                }
                            }
                            if (blocks.Count == 0) blocks.Add(new Dictionary<string, object> { ["type"] = "text", ["text"] = string.Empty });
                            rawMsgList.Add(("assistant", blocks, null));
                        }
                        else if (role == "tool")
                        {
                            var blocks = new List<Dictionary<string, object>>();
                            if (msg.ToolResults != null)
                            {
                                foreach (LlmToolResult tr in msg.ToolResults)
                                {
                                    blocks.Add(new Dictionary<string, object>
                                    {
                                        ["type"] = "tool_result",
                                        ["tool_use_id"] = tr.CallId,
                                        ["content"] = tr.ResultJson ?? "{}",
                                        ["is_error"] = tr.IsError
                                    });
                                }
                            }
                            if (!string.IsNullOrWhiteSpace(msg.ImageBase64))
                            {
                                if (!string.IsNullOrWhiteSpace(msg.Text))
                                {
                                    blocks.Add(new Dictionary<string, object> { ["type"] = "text", ["text"] = msg.Text });
                                }
                                blocks.Add(new Dictionary<string, object>
                                {
                                    ["type"] = "image",
                                    ["source"] = new Dictionary<string, object>
                                    {
                                        ["type"] = "base64",
                                        ["media_type"] = string.IsNullOrWhiteSpace(msg.ImageMimeType) ? "image/png" : msg.ImageMimeType!,
                                        ["data"] = msg.ImageBase64!
                                    }
                                });
                            }
                            if (blocks.Count > 0) rawMsgList.Add(("user", blocks, null));
                        }
                        else
                        {
                            if (!string.IsNullOrWhiteSpace(msg.ImageBase64))
                            {
                                string mediaType = string.IsNullOrWhiteSpace(msg.ImageMimeType) ? "image/png" : msg.ImageMimeType!;
                                string blockType = string.Equals(mediaType, "application/pdf", StringComparison.OrdinalIgnoreCase)
                                    ? "document"
                                    : "image";
                                var blocks = new List<Dictionary<string, object>>
                                {
                                    new Dictionary<string, object>
                                    {
                                        ["type"] = blockType,
                                        ["source"] = new Dictionary<string, object>
                                        {
                                            ["type"] = "base64",
                                            ["media_type"] = mediaType,
                                            ["data"] = msg.ImageBase64!
                                        }
                                    },
                                    new Dictionary<string, object> { ["type"] = "text", ["text"] = msg.Text ?? string.Empty }
                                };
                                rawMsgList.Add(("user", blocks, null));
                            }
                            else
                            {
                                rawMsgList.Add(("user", null, msg.Text ?? string.Empty));
                            }
                        }
                    }
                }

                // Rolling prompt-cache breakpoint on the previous user/tool turn (saves up to 90% on multi-turn input tokens)
                if (rawMsgList.Count >= 3)
                {
                    for (int i = rawMsgList.Count - 2; i >= 0; i--)
                    {
                        var entry = rawMsgList[i];
                        if (!string.Equals(entry.Role, "user", StringComparison.Ordinal)) continue;
                        if (entry.Blocks != null && entry.Blocks.Count > 0)
                        {
                            entry.Blocks[entry.Blocks.Count - 1]["cache_control"] = new Dictionary<string, object> { ["type"] = "ephemeral" };
                        }
                        else
                        {
                            rawMsgList[i] = ("user", new List<Dictionary<string, object>>
                            {
                                new Dictionary<string, object>
                                {
                                    ["type"] = "text",
                                    ["text"] = entry.PlainText ?? string.Empty,
                                    ["cache_control"] = new Dictionary<string, object> { ["type"] = "ephemeral" }
                                }
                            }, null);
                        }
                        break;
                    }
                }

                var msgList = new List<object>(rawMsgList.Count);
                foreach (var entry in rawMsgList)
                {
                    msgList.Add(new
                    {
                        role = entry.Role,
                        content = entry.Blocks != null ? (object)entry.Blocks : (entry.PlainText ?? string.Empty)
                    });
                }

                var effortProfile = ResolveEffortProfile(normalizedModelId, HasRecentToolError(messages), reasoningEffortOverride);
                object systemPayload = string.IsNullOrWhiteSpace(systemInstruction)
                    ? (object)string.Empty
                    : new[]
                    {
                        new Dictionary<string, object>
                        {
                            ["type"] = "text",
                            ["text"] = systemInstruction,
                            ["cache_control"] = new Dictionary<string, object> { ["type"] = "ephemeral" }
                        }
                    };
                var payload = new Dictionary<string, object>
                {
                    ["model"] = normalizedModelId,
                    ["max_tokens"] = effortProfile.ToolMaxOutputTokens,
                    ["temperature"] = 0.1,
                    ["system"] = systemPayload,
                    ["messages"] = msgList
                };

                if (tools != null && tools.Count > 0)
                {
                    int staticBreakpointIdx = -1;
                    for (int ti = 0; ti < tools.Count - 1; ti++)
                    {
                        if (tools[ti].CacheBreakpoint) staticBreakpointIdx = ti;
                    }

                    var decls = new List<Dictionary<string, object>>(tools.Count);
                    for (int ti = 0; ti < tools.Count; ti++)
                    {
                        LlmToolDeclaration t = tools[ti];
                        var td = new Dictionary<string, object>
                        {
                            ["name"] = t.Name,
                            ["description"] = t.Description,
                            ["input_schema"] = CloneJsonObjectOrEmpty(t.ParametersSchemaJson, tempDocs)
                        };
                        if (ti == staticBreakpointIdx || ti == tools.Count - 1)
                        {
                            td["cache_control"] = new Dictionary<string, object> { ["type"] = "ephemeral" };
                        }
                        decls.Add(td);
                    }
                    payload["tools"] = decls;
                }

                requestJson = JsonSerializer.Serialize(payload);
            }
            finally
            {
                foreach (JsonDocument d in tempDocs) d.Dispose();
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(requestJson, Encoding.UTF8, "application/json")
            };
            request.Headers.Add("x-api-key", apiKey);
            request.Headers.Add("anthropic-version", "2023-06-01");

            string responseBody = await SendAndReadBodyAsync(request, apiKey, timeout, cancellationToken, "Anthropic", normalizedModelId, onStatusNotice).ConfigureAwait(false);
            using JsonDocument doc = ParseJsonDocument(responseBody, apiKey);

            if (!doc.RootElement.TryGetProperty("content", out JsonElement content) ||
                content.ValueKind != JsonValueKind.Array)
            {
                throw new LlmApiException("Anthropic tool turn response contained no content blocks.");
            }

            var turnResult = new LlmToolTurnResult();
            var sb = new StringBuilder();
            foreach (JsonElement block in content.EnumerateArray())
            {
                string type = block.TryGetProperty("type", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.String
                    ? (tEl.GetString() ?? string.Empty)
                    : string.Empty;
                if (string.Equals(type, "text", StringComparison.OrdinalIgnoreCase) &&
                    block.TryGetProperty("text", out JsonElement txtEl) && txtEl.ValueKind == JsonValueKind.String)
                {
                    sb.Append(txtEl.GetString());
                }
                else if (string.Equals(type, "tool_use", StringComparison.OrdinalIgnoreCase))
                {
                    string name = block.TryGetProperty("name", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String ? (nEl.GetString() ?? string.Empty) : string.Empty;
                    string id = block.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String ? (idEl.GetString() ?? string.Empty) : Guid.NewGuid().ToString("N");
                    string inputJson = block.TryGetProperty("input", out JsonElement inEl) ? inEl.GetRawText() : "{}";
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        turnResult.ToolCalls.Add(new LlmToolCall { Id = id, Name = name, ArgumentsJson = inputJson });
                    }
                }
            }

            turnResult.Text = sb.ToString().Trim();
            if (doc.RootElement.TryGetProperty("usage", out JsonElement usageEl) && usageEl.ValueKind == JsonValueKind.Object)
            {
                turnResult.Usage.CacheReadTokens = ReadNonNegativeInt(usageEl, "cache_read_input_tokens");
                turnResult.Usage.CacheWriteTokens = ReadNonNegativeInt(usageEl, "cache_creation_input_tokens");
                turnResult.Usage.PromptTokens = ReadNonNegativeInt(usageEl, "input_tokens")
                    + turnResult.Usage.CacheReadTokens
                    + turnResult.Usage.CacheWriteTokens;
                turnResult.Usage.ResponseTokens = ReadNonNegativeInt(usageEl, "output_tokens");
            }
            return turnResult;
        }

        private async Task<LlmToolTurnResult> SendOpenAiToolTurnAsync(
            string apiKey,
            string normalizedModelId,
            string systemInstruction,
            IReadOnlyList<LlmToolTurnMessage> messages,
            IReadOnlyList<LlmToolDeclaration> tools,
            TimeSpan timeout,
            string? customEndpointUrl,
            CancellationToken cancellationToken,
            Action<string>? onStatusNotice = null,
            string? reasoningEffortOverride = null)
        {
            string baseEndpoint = string.IsNullOrWhiteSpace(customEndpointUrl) ? OpenAiBaseUrl : customEndpointUrl!.TrimEnd('/');
            string url = $"{baseEndpoint}/chat/completions";

            var tempDocs = new List<JsonDocument>();
            string requestJson;
            try
            {
                var msgList = new List<object>
                {
                    new { role = "system", content = (object)(systemInstruction ?? string.Empty) }
                };

                if (messages != null)
                {
                    foreach (LlmToolTurnMessage msg in messages)
                    {
                        string role = (msg.Role ?? "user").Trim().ToLowerInvariant();
                        if (role == "assistant")
                        {
                            if (msg.ToolCalls != null && msg.ToolCalls.Count > 0)
                            {
                                var calls = new List<object>(msg.ToolCalls.Count);
                                foreach (LlmToolCall tc in msg.ToolCalls)
                                {
                                    calls.Add(new
                                    {
                                        id = tc.Id,
                                        type = "function",
                                        function = new { name = tc.Name, arguments = tc.ArgumentsJson ?? "{}" }
                                    });
                                }
                                msgList.Add(new
                                {
                                    role = "assistant",
                                    content = string.IsNullOrWhiteSpace(msg.Text) ? (string?)null : msg.Text,
                                    tool_calls = calls
                                });
                            }
                            else
                            {
                                msgList.Add(new { role = "assistant", content = (object)(msg.Text ?? string.Empty) });
                            }
                        }
                        else if (role == "tool")
                        {
                            if (msg.ToolResults != null)
                            {
                                foreach (LlmToolResult tr in msg.ToolResults)
                                {
                                    msgList.Add(new
                                    {
                                        role = "tool",
                                        tool_call_id = tr.CallId,
                                        content = tr.ResultJson ?? "{}"
                                    });
                                }
                            }
                            if (!string.IsNullOrWhiteSpace(msg.ImageBase64))
                            {
                                string mime = string.IsNullOrWhiteSpace(msg.ImageMimeType) ? "image/png" : msg.ImageMimeType!;
                                var contentArr = new object[]
                                {
                                    new { type = "text", text = string.IsNullOrWhiteSpace(msg.Text) ? "Attached viewport render for visual verification." : msg.Text },
                                    new { type = "image_url", image_url = new { url = $"data:{mime};base64,{msg.ImageBase64}" } }
                                };
                                msgList.Add(new { role = "user", content = (object)contentArr });
                            }
                        }
                        else
                        {
                            string mime = string.IsNullOrWhiteSpace(msg.ImageMimeType) ? "image/png" : msg.ImageMimeType!;
                            if (!string.IsNullOrWhiteSpace(msg.ImageBase64) &&
                                mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                            {
                                var contentArr = new object[]
                                {
                                    new { type = "text", text = msg.Text ?? string.Empty },
                                    new { type = "image_url", image_url = new { url = $"data:{mime};base64,{msg.ImageBase64}" } }
                                };
                                msgList.Add(new { role = "user", content = (object)contentArr });
                            }
                            else
                            {
                                msgList.Add(new { role = "user", content = (object)(msg.Text ?? string.Empty) });
                            }
                        }
                    }
                }

                var effortProfile = ResolveEffortProfile(normalizedModelId, HasRecentToolError(messages), reasoningEffortOverride);
                var payload = new Dictionary<string, object>
                {
                    ["model"] = normalizedModelId,
                    ["temperature"] = 0.1,
                    ["messages"] = msgList
                };
                bool isOpenAiReasoning = normalizedModelId.StartsWith("o1", StringComparison.OrdinalIgnoreCase) ||
                                         normalizedModelId.StartsWith("o3", StringComparison.OrdinalIgnoreCase) ||
                                         normalizedModelId.StartsWith("o4", StringComparison.OrdinalIgnoreCase) ||
                                         normalizedModelId.StartsWith("gpt-5", StringComparison.OrdinalIgnoreCase);
                payload[isOpenAiReasoning ? "max_completion_tokens" : "max_tokens"] = effortProfile.ToolMaxOutputTokens;
                if (isOpenAiReasoning)
                {
                    payload["reasoning_effort"] = effortProfile.OpenAiReasoningEffort;
                }

                if (tools != null && tools.Count > 0)
                {
                    var decls = new List<object>(tools.Count);
                    foreach (LlmToolDeclaration t in tools)
                    {
                        decls.Add(new
                        {
                            type = "function",
                            function = new
                            {
                                name = t.Name,
                                description = t.Description,
                                parameters = CloneJsonObjectOrEmpty(t.ParametersSchemaJson, tempDocs)
                            }
                        });
                    }
                    payload["tools"] = decls;
                }

                requestJson = JsonSerializer.Serialize(payload);
            }
            finally
            {
                foreach (JsonDocument d in tempDocs) d.Dispose();
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(requestJson, Encoding.UTF8, "application/json")
            };
            request.Headers.Add("Authorization", $"Bearer {apiKey}");

            string responseBody = await SendAndReadBodyAsync(request, apiKey, timeout, cancellationToken, "OpenAI", normalizedModelId, onStatusNotice).ConfigureAwait(false);
            using JsonDocument doc = ParseJsonDocument(responseBody, apiKey);

            if (!doc.RootElement.TryGetProperty("choices", out JsonElement choices) ||
                choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0)
            {
                throw new LlmApiException("OpenAI tool turn response contained no choices.");
            }

            JsonElement msgObj = choices[0].GetProperty("message");
            var turnResult = new LlmToolTurnResult
            {
                Text = msgObj.TryGetProperty("content", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.String
                    ? (cEl.GetString() ?? string.Empty).Trim()
                    : string.Empty
            };

            if (msgObj.TryGetProperty("tool_calls", out JsonElement tcArr) && tcArr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement tcEl in tcArr.EnumerateArray())
                {
                    string callId = tcEl.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String
                        ? (idEl.GetString() ?? Guid.NewGuid().ToString("N"))
                        : Guid.NewGuid().ToString("N");
                    if (tcEl.TryGetProperty("function", out JsonElement fnEl) && fnEl.ValueKind == JsonValueKind.Object)
                    {
                        string name = fnEl.TryGetProperty("name", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String ? (nEl.GetString() ?? string.Empty) : string.Empty;
                        string args = fnEl.TryGetProperty("arguments", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.String ? (aEl.GetString() ?? "{}") : "{}";
                        if (!string.IsNullOrWhiteSpace(name))
                        {
                            turnResult.ToolCalls.Add(new LlmToolCall { Id = callId, Name = name, ArgumentsJson = args });
                        }
                    }
                }
            }

            if (doc.RootElement.TryGetProperty("usage", out JsonElement usageEl) && usageEl.ValueKind == JsonValueKind.Object)
            {
                turnResult.Usage.PromptTokens = ReadNonNegativeInt(usageEl, "prompt_tokens");
                turnResult.Usage.ResponseTokens = ReadNonNegativeInt(usageEl, "completion_tokens");
            }
            return turnResult;
        }

        private static JsonElement CloneJsonElement(string rawJson, List<JsonDocument> trackedDocs)
        {
            var doc = JsonDocument.Parse(rawJson);
            trackedDocs.Add(doc);
            return doc.RootElement.Clone();
        }

        private static JsonElement CloneJsonObjectOrEmpty(string? rawJson, List<JsonDocument> trackedDocs)
        {
            if (!string.IsNullOrWhiteSpace(rawJson))
            {
                try
                {
                    var doc = JsonDocument.Parse(rawJson!);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        trackedDocs.Add(doc);
                        return doc.RootElement.Clone();
                    }
                    doc.Dispose();
                }
                catch { }
            }
            var fallback = JsonDocument.Parse("{\"type\":\"object\",\"properties\":{}}");
            trackedDocs.Add(fallback);
            return fallback.RootElement.Clone();
        }

        private static JsonElement CloneJsonObjectOrWrap(string? rawJson, List<JsonDocument> trackedDocs)
        {
            if (!string.IsNullOrWhiteSpace(rawJson))
            {
                try
                {
                    var doc = JsonDocument.Parse(rawJson!);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        trackedDocs.Add(doc);
                        return doc.RootElement.Clone();
                    }
                    doc.Dispose();
                }
                catch { }
            }
            string wrapped = JsonSerializer.Serialize(new { result = rawJson ?? string.Empty });
            var wrapDoc = JsonDocument.Parse(wrapped);
            trackedDocs.Add(wrapDoc);
            return wrapDoc.RootElement.Clone();
        }

        private async Task<(string Text, int PromptTokens, int ResponseTokens)> GenerateGraphJsonCoreAsync(
            string cleanKey,
            string modelId,
            string systemInstruction,
            string userPrompt,
            JsonElement responseJsonSchema,
            TimeSpan? timeout,
            CancellationToken cancellationToken,
            string normalizedProvider,
            string? customEndpointUrl,
            string? imageBase64Png)
        {
            if (normalizedProvider == "Anthropic")
            {
                string augmentedSystem = $"{systemInstruction}\n\nReturn ONLY raw JSON strictly conforming to this JSON Schema (no markdown fences or prose):\n{responseJsonSchema.GetRawText()}";
                return await SendAnthropicAsync(cleanKey, modelId, augmentedSystem, userPrompt, temperature: 0.1, stripCodeFences: true, timeout, customEndpointUrl, cancellationToken, imageBase64Png).ConfigureAwait(false);
            }

            if (normalizedProvider == "OpenAI")
            {
                string augmentedSystem = $"{systemInstruction}\n\nReturn ONLY a JSON object strictly conforming to this JSON Schema:\n{responseJsonSchema.GetRawText()}";
                return await SendOpenAiAsync(cleanKey, modelId, augmentedSystem, userPrompt, temperature: 0.1, jsonMode: true, timeout, customEndpointUrl, cancellationToken, imageBase64Png).ConfigureAwait(false);
            }

            var effortProfile = ResolveEffortProfile(modelId);
            bool useLevelGraph = UsesGeminiThinkingLevel(modelId);
            var generationConfig = new Dictionary<string, object>
            {
                ["maxOutputTokens"] = effortProfile.GraphMaxOutputTokens,
                ["responseMimeType"] = "application/json",
                ["responseJsonSchema"] = responseJsonSchema
            };
            if (!useLevelGraph)
                generationConfig["temperature"] = 0.1;
            if (useLevelGraph)
                generationConfig["thinkingConfig"] = new { thinkingLevel = MapToGeminiThinkingLevel(effortProfile.Effort) };
            else if (SupportsGeminiThinkingBudget(modelId))
                generationConfig["thinkingConfig"] = new { thinkingBudget = effortProfile.GeminiThinkingBudget };

            try
            {
                return await SendGeminiGenerateContentAsync(
                    cleanKey,
                    modelId,
                    systemInstruction,
                    userPrompt,
                    generationConfig,
                    stripCodeFences: true,
                    timeout,
                    customEndpointUrl,
                    cancellationToken,
                    imageBase64Png).ConfigureAwait(false);
            }
            catch (LlmApiException ex) when (ex.StatusCode == HttpStatusCode.BadRequest && !string.IsNullOrWhiteSpace(imageBase64Png) && !IsSchemaFieldError(ex.Message))
            {
                // Fallback when the chosen model/endpoint does not accept image inputs: retry text-only.
                return await GenerateGraphJsonCoreAsync(
                    cleanKey,
                    modelId,
                    systemInstruction,
                    userPrompt,
                    responseJsonSchema,
                    timeout,
                    cancellationToken,
                    normalizedProvider,
                    customEndpointUrl,
                    imageBase64Png: null).ConfigureAwait(false);
            }
            catch (LlmApiException ex) when (ex.StatusCode == HttpStatusCode.BadRequest && IsSchemaFieldError(ex.Message))
            {
                // Fallback for Gemini endpoints/models that reject responseJsonSchema or strict JSON Schema keywords:
                // keep responseMimeType = application/json and enforce the schema in systemInstruction + local validator.
                string fallbackSystem = $"{systemInstruction}\n\nReturn ONLY a raw JSON object strictly conforming to this JSON Schema (no markdown fences):\n{responseJsonSchema.GetRawText()}";
                object fallbackConfig = new
                {
                    temperature = 0.1,
                    responseMimeType = "application/json"
                };

                try
                {
                    return await SendGeminiGenerateContentAsync(
                        cleanKey,
                        modelId,
                        fallbackSystem,
                        userPrompt,
                        fallbackConfig,
                        stripCodeFences: true,
                        timeout,
                        customEndpointUrl,
                        cancellationToken,
                        imageBase64Png).ConfigureAwait(false);
                }
                catch (LlmApiException imgEx) when (imgEx.StatusCode == HttpStatusCode.BadRequest && !string.IsNullOrWhiteSpace(imageBase64Png))
                {
                    return await SendGeminiGenerateContentAsync(
                        cleanKey,
                        modelId,
                        fallbackSystem,
                        userPrompt,
                        fallbackConfig,
                        stripCodeFences: true,
                        timeout,
                        customEndpointUrl,
                        cancellationToken,
                        imageBase64Png: null).ConfigureAwait(false);
                }
            }
        }

        private async Task<(string Text, int PromptTokens, int ResponseTokens)> SendGeminiGenerateContentAsync(
            string apiKey,
            string modelId,
            string systemInstruction,
            string userPrompt,
            object generationConfig,
            bool stripCodeFences,
            TimeSpan? timeout,
            string? customEndpointUrl,
            CancellationToken cancellationToken,
            string? imageBase64Png = null)
        {
            ValidateKeyAndModel(apiKey, modelId, out string normalizedModelId);
            string baseEndpoint = string.IsNullOrWhiteSpace(customEndpointUrl) ? _baseUrl : customEndpointUrl!.TrimEnd('/');
            string url = $"{baseEndpoint}/models/{Uri.EscapeDataString(normalizedModelId)}:generateContent";

            object[] userParts = string.IsNullOrWhiteSpace(imageBase64Png)
                ? new object[] { new { text = userPrompt } }
                : new object[]
                {
                    new { text = userPrompt },
                    new { inline_data = new { mime_type = "image/png", data = imageBase64Png } }
                };

            var payload = new
            {
                systemInstruction = new
                {
                    parts = new[]
                    {
                        new { text = systemInstruction }
                    }
                },
                contents = new[]
                {
                    new
                    {
                        role = "user",
                        parts = userParts
                    }
                },
                generationConfig
            };

            string requestJson = JsonSerializer.Serialize(payload);
            TimeSpan effectiveTimeout = timeout ?? TimeSpan.FromSeconds(Settings.AppSettings.DefaultRequestTimeoutSeconds);
            string responseBody;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(requestJson, Encoding.UTF8, "application/json")
                };
                request.Headers.Add("x-goog-api-key", apiKey.Trim());
                responseBody = await SendAndReadBodyAsync(request, apiKey, effectiveTimeout, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (LlmApiException apiEx) when (apiEx.StatusCode == HttpStatusCode.BadRequest && !IsSchemaFieldError(apiEx.Message) && requestJson.IndexOf("\"thinkingConfig\"", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                string fallbackJson = StripThinkingConfigFromJson(requestJson);
                using var fallbackRequest = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(fallbackJson, Encoding.UTF8, "application/json")
                };
                fallbackRequest.Headers.Add("x-goog-api-key", apiKey.Trim());
                responseBody = await SendAndReadBodyAsync(fallbackRequest, apiKey, effectiveTimeout, cancellationToken)
                    .ConfigureAwait(false);
            }

            return ExtractGeminiCandidateTextAndUsage(responseBody, apiKey, stripCodeFences);
        }

        private async Task<(string Text, int PromptTokens, int ResponseTokens)> SendAnthropicAsync(
            string apiKey,
            string modelId,
            string systemInstruction,
            string userPrompt,
            double temperature,
            bool stripCodeFences,
            TimeSpan? timeout,
            string? customEndpointUrl,
            CancellationToken cancellationToken,
            string? imageBase64Png = null)
        {
            ValidateKeyAndModel(apiKey, modelId, out string normalizedModelId);
            string baseEndpoint = string.IsNullOrWhiteSpace(customEndpointUrl) ? AnthropicBaseUrl : customEndpointUrl!.TrimEnd('/');
            string url = $"{baseEndpoint}/messages";

            object contentValue = string.IsNullOrWhiteSpace(imageBase64Png)
                ? (object)userPrompt
                : new object[]
                {
                    new
                    {
                        type = "image",
                        source = new { type = "base64", media_type = "image/png", data = imageBase64Png }
                    },
                    new { type = "text", text = userPrompt }
                };

            object systemBlock = string.IsNullOrWhiteSpace(systemInstruction)
                ? (object)string.Empty
                : new[]
                {
                    new Dictionary<string, object>
                    {
                        ["type"] = "text",
                        ["text"] = systemInstruction,
                        ["cache_control"] = new Dictionary<string, object> { ["type"] = "ephemeral" }
                    }
                };
            var payload = new
            {
                model = normalizedModelId,
                max_tokens = 4096,
                temperature,
                system = systemBlock,
                messages = new[]
                {
                    new { role = "user", content = contentValue }
                }
            };

            string requestJson = JsonSerializer.Serialize(payload);
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(requestJson, Encoding.UTF8, "application/json")
            };
            request.Headers.Add("x-api-key", apiKey.Trim());
            request.Headers.Add("anthropic-version", "2023-06-01");

            TimeSpan effectiveTimeout = timeout ?? TimeSpan.FromSeconds(Settings.AppSettings.DefaultRequestTimeoutSeconds);
            string responseBody = await SendAndReadBodyAsync(request, apiKey, effectiveTimeout, cancellationToken)
                .ConfigureAwait(false);

            return ExtractAnthropicTextAndUsage(responseBody, apiKey, stripCodeFences);
        }

        private async Task<(string Text, int PromptTokens, int ResponseTokens)> SendOpenAiAsync(
            string apiKey,
            string modelId,
            string systemInstruction,
            string userPrompt,
            double temperature,
            bool jsonMode,
            TimeSpan? timeout,
            string? customEndpointUrl,
            CancellationToken cancellationToken,
            string? imageBase64Png = null)
        {
            ValidateKeyAndModel(apiKey, modelId, out string normalizedModelId);
            string baseEndpoint = string.IsNullOrWhiteSpace(customEndpointUrl) ? OpenAiBaseUrl : customEndpointUrl!.TrimEnd('/');
            string url = $"{baseEndpoint}/chat/completions";

            object userContent = string.IsNullOrWhiteSpace(imageBase64Png)
                ? (object)userPrompt
                : new object[]
                {
                    new { type = "text", text = userPrompt },
                    new { type = "image_url", image_url = new { url = "data:image/png;base64," + imageBase64Png } }
                };

            object payload = jsonMode
                ? new
                {
                    model = normalizedModelId,
                    temperature,
                    response_format = new { type = "json_object" },
                    messages = new object[]
                    {
                        new { role = "system", content = (object)systemInstruction },
                        new { role = "user", content = userContent }
                    }
                }
                : new
                {
                    model = normalizedModelId,
                    temperature,
                    messages = new object[]
                    {
                        new { role = "system", content = (object)systemInstruction },
                        new { role = "user", content = userContent }
                    }
                };

            string requestJson = JsonSerializer.Serialize(payload);
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(requestJson, Encoding.UTF8, "application/json")
            };
            request.Headers.Add("Authorization", $"Bearer {apiKey.Trim()}");

            TimeSpan effectiveTimeout = timeout ?? TimeSpan.FromSeconds(Settings.AppSettings.DefaultRequestTimeoutSeconds);
            string responseBody = await SendAndReadBodyAsync(request, apiKey, effectiveTimeout, cancellationToken)
                .ConfigureAwait(false);

            return ExtractOpenAiTextAndUsage(responseBody, apiKey, jsonMode);
        }

        private static string SanitizeApiKey(string apiKey)
        {
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                throw new ArgumentException("API key must not be empty.", nameof(apiKey));
            }

            string cleaned = apiKey.Trim().Replace("\r", string.Empty).Replace("\n", string.Empty);
            if (cleaned.Length >= 2 &&
                ((cleaned[0] == '"' && cleaned[cleaned.Length - 1] == '"') ||
                 (cleaned[0] == '\'' && cleaned[cleaned.Length - 1] == '\'')))
            {
                cleaned = cleaned.Substring(1, cleaned.Length - 2).Trim();
            }

            if (string.IsNullOrWhiteSpace(cleaned))
            {
                throw new ArgumentException("API key must not be empty.", nameof(apiKey));
            }

            foreach (char c in cleaned)
            {
                if (c < 0x21 || c > 0x7E)
                {
                    throw new LlmApiException("API key contains invalid whitespace or non-ASCII characters. Re-copy the key without spaces or line breaks.");
                }
            }

            return cleaned;
        }

        private static bool IsSchemaFieldError(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
            {
                return false;
            }

            return message.IndexOf("responseJsonSchema", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   message.IndexOf("response_json_schema", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   message.IndexOf("additionalProperties", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static IReadOnlyList<string> ParseDataArrayModelIds(string body, string apiKey)
        {
            var models = new List<string>();
            using JsonDocument doc = ParseJsonDocument(body, apiKey);
            if (doc.RootElement.TryGetProperty("data", out JsonElement dataArray) &&
                dataArray.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in dataArray.EnumerateArray())
                {
                    if (item.TryGetProperty("id", out JsonElement idEl) &&
                        idEl.ValueKind == JsonValueKind.String)
                    {
                        string id = (idEl.GetString() ?? string.Empty).Trim();
                        if (!string.IsNullOrWhiteSpace(id))
                        {
                            models.Add(id);
                        }
                    }
                }
            }

            return models;
        }

        private static string FormatSuggestedModels(IReadOnlyList<string> available, string preferredPrefix)
        {
            if (available.Count == 0)
            {
                return string.Empty;
            }

            var picks = new List<string>(6);
            foreach (string m in available)
            {
                if (m.StartsWith(preferredPrefix, StringComparison.OrdinalIgnoreCase) &&
                    m.IndexOf("embedding", StringComparison.OrdinalIgnoreCase) < 0 &&
                    m.IndexOf("imagen", StringComparison.OrdinalIgnoreCase) < 0 &&
                    m.IndexOf("veo", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    picks.Add(m);
                    if (picks.Count == 6) break;
                }
            }

            if (picks.Count == 0)
            {
                for (int i = 0; i < Math.Min(6, available.Count); i++)
                {
                    picks.Add(available[i]);
                }
            }

            return " Try one of: " + string.Join(", ", picks);
        }

        private static void ValidateKeyAndModel(string apiKey, string modelId, out string normalizedModelId)
        {
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                throw new ArgumentException("API key must not be empty.", nameof(apiKey));
            }

            normalizedModelId = NormalizeModelId(modelId);
            if (string.IsNullOrWhiteSpace(normalizedModelId))
            {
                throw new ArgumentException("Model ID must not be empty.", nameof(modelId));
            }
        }

        public static string NormalizeProvider(string? provider)
        {
            if (string.IsNullOrWhiteSpace(provider))
            {
                return "Gemini";
            }

            string trimmed = provider!.Trim();
            if (trimmed.Equals("Anthropic", StringComparison.OrdinalIgnoreCase) ||
                trimmed.IndexOf("Claude", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "Anthropic";
            }

            if (trimmed.Equals("OpenAI", StringComparison.OrdinalIgnoreCase) ||
                trimmed.IndexOf("OpenAI", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "OpenAI";
            }

            return "Gemini";
        }

        internal static string NormalizeModelId(string modelId)
        {
            if (string.IsNullOrWhiteSpace(modelId))
            {
                return string.Empty;
            }

            string trimmed = modelId.Trim();
            const string prefix = "models/";
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed.Substring(prefix.Length);
            }

            return trimmed;
        }

        public static string ScrubSecret(string? message, string? secret)
        {
            if (string.IsNullOrEmpty(message))
            {
                return string.Empty;
            }

            if (string.IsNullOrWhiteSpace(secret))
            {
                return message!;
            }

            return message!.Replace(secret!.Trim(), "[REDACTED]");
        }

        private async Task<string> SendAndReadBodyAsync(
            HttpRequestMessage request,
            string apiKey,
            TimeSpan timeout,
            CancellationToken cancellationToken,
            string providerLabel = "",
            string modelLabel = "",
            Action<string>? onStatusNotice = null,
            int maxRetries = LlmRetryPolicy.DefaultMaxRetries)
        {
            byte[]? bodyBytes = request.Content != null
                ? await request.Content.ReadAsByteArrayAsync().ConfigureAwait(false)
                : null;
            string? mediaType = request.Content?.Headers?.ContentType?.MediaType;
            string? charSet = request.Content?.Headers?.ContentType?.CharSet;
            var reqHeaders = new List<(string Key, string[] Values)>();
            foreach (var h in request.Headers)
            {
                reqHeaders.Add((h.Key, new List<string>(h.Value).ToArray()));
            }
            var contentHeaders = new List<(string Key, string[] Values)>();
            if (request.Content != null)
            {
                foreach (var h in request.Content.Headers)
                {
                    if (!string.Equals(h.Key, "Content-Type", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(h.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
                    {
                        contentHeaders.Add((h.Key, new List<string>(h.Value).ToArray()));
                    }
                }
            }

            HttpRequestMessage CloneRequest()
            {
                var msg = new HttpRequestMessage(request.Method, request.RequestUri);
                foreach (var h in reqHeaders) msg.Headers.TryAddWithoutValidation(h.Key, h.Values);
                if (bodyBytes != null)
                {
                    var sc = new ByteArrayContent(bodyBytes);
                    if (!string.IsNullOrWhiteSpace(mediaType))
                    {
                        sc.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(mediaType)
                        {
                            CharSet = string.IsNullOrWhiteSpace(charSet) ? null : charSet
                        };
                    }
                    foreach (var ch in contentHeaders) sc.Headers.TryAddWithoutValidation(ch.Key, ch.Values);
                    msg.Content = sc;
                }
                return msg;
            }

            for (int attempt = 0; attempt <= maxRetries; attempt++)
            {
                int? delayMs = null;
                LlmApiException? terminalEx = null;

                using (await LlmSharedConcurrencyGate.AcquireAsync(cancellationToken).ConfigureAwait(false))
                using (var attemptRequest = CloneRequest())
                using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    timeoutCts.CancelAfter(timeout);
                    HttpResponseMessage response;
                    try
                    {
                        response = await _httpClient.SendAsync(attemptRequest, timeoutCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        string msg = $"LLM API request timed out after {timeout.TotalSeconds:F0}s.";
                        bool canRetry = attempt < maxRetries;
                        LlmDiagnosticsLog.Record(new LlmDiagnosticEvent
                        {
                            Provider = providerLabel,
                            ModelId = modelLabel,
                            HttpStatus = 408,
                            ReasonPhrase = "Timeout",
                            Attempt = attempt + 1,
                            Outcome = canRetry ? "retrying" : "failed",
                            RawMessage = msg
                        });
                        if (!canRetry)
                            throw new LlmApiException(msg, statusCode: HttpStatusCode.RequestTimeout, isTransient: true, innerException: ex);
                        delayMs = LlmRetryPolicy.ComputeBackoffDelayMs(attempt);
                        onStatusNotice?.Invoke($"Waiting for model capacity (timeout — retrying in {delayMs.Value / 1000.0:F1}s, attempt {attempt + 1}/{maxRetries})...");
                        goto WaitBeforeNextAttempt;
                    }
                    catch (HttpRequestException ex)
                    {
                        string detail = ex.InnerException != null && !string.IsNullOrWhiteSpace(ex.InnerException.Message)
                            ? $"{ex.Message} ({ex.InnerException.Message})"
                            : ex.Message;
                        string scrubbed = $"LLM API network error: {ScrubSecret(detail, apiKey)}";
                        bool canRetry = attempt < maxRetries;
                        LlmDiagnosticsLog.Record(new LlmDiagnosticEvent
                        {
                            Provider = providerLabel,
                            ModelId = modelLabel,
                            HttpStatus = null,
                            ReasonPhrase = "NetworkError",
                            Attempt = attempt + 1,
                            Outcome = canRetry ? "retrying" : "failed",
                            RawMessage = scrubbed
                        });
                        if (!canRetry)
                            throw new LlmApiException(scrubbed, statusCode: null, isTransient: true, innerException: ex);
                        delayMs = LlmRetryPolicy.ComputeBackoffDelayMs(attempt);
                        onStatusNotice?.Invoke($"Waiting for model capacity (network error — retrying in {delayMs.Value / 1000.0:F1}s, attempt {attempt + 1}/{maxRetries})...");
                        goto WaitBeforeNextAttempt;
                    }

                    using (response)
                    {
                        string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                        if (response.IsSuccessStatusCode)
                            return body;

                        int code = (int)response.StatusCode;
                        string reason = response.ReasonPhrase ?? response.StatusCode.ToString();
                        string safeSnippet = ScrubSecret(Truncate(body, 400), apiKey);
                        bool retryable = LlmRetryPolicy.IsRetryableStatus(code, body);
                        bool hasHint = LlmRetryPolicy.TryParseRetryAfterSeconds(response, body, out double hintSec);
                        double? retryHint = hasHint ? hintSec : (double?)null;
                        bool canRetry = retryable && attempt < maxRetries;

                        LlmDiagnosticsLog.Record(new LlmDiagnosticEvent
                        {
                            Provider = providerLabel,
                            ModelId = modelLabel,
                            HttpStatus = code,
                            ReasonPhrase = reason,
                            Attempt = attempt + 1,
                            RetryAfterSeconds = retryHint,
                            Outcome = canRetry ? "retrying" : (retryable ? "failed" : "non_transient"),
                            RawMessage = safeSnippet
                        });

                        string fullErr = $"LLM API returned HTTP {code} ({reason}): {safeSnippet}";
                        if (!canRetry)
                        {
                            terminalEx = new LlmApiException(fullErr, response.StatusCode, retryable);
                        }
                        else
                        {
                            delayMs = LlmRetryPolicy.ComputeBackoffDelayMs(attempt, retryHint);
                            onStatusNotice?.Invoke($"Waiting for model capacity (HTTP {code}{(retryHint.HasValue ? $", hint {retryHint.Value:F0}s" : "")} — retrying in {delayMs.Value / 1000.0:F1}s, attempt {attempt + 1}/{maxRetries})...");
                        }
                    }
                }

            WaitBeforeNextAttempt:
                if (terminalEx != null) throw terminalEx;
                if (delayMs.HasValue)
                    await Task.Delay(delayMs.Value, cancellationToken).ConfigureAwait(false);
            }

            throw new LlmApiException("LLM API request failed after retries.", statusCode: null, isTransient: true);
        }

        private static (bool IsAvailable, string Message) VerifyModelInDataArray(
            string body,
            string targetModel,
            string providerLabel,
            string apiKey)
        {
            using JsonDocument doc = ParseJsonDocument(body, apiKey);
            if (doc.RootElement.TryGetProperty("data", out JsonElement dataArray) &&
                dataArray.ValueKind == JsonValueKind.Array)
            {
                int count = 0;
                foreach (JsonElement item in dataArray.EnumerateArray())
                {
                    count++;
                    if (item.TryGetProperty("id", out JsonElement idEl) &&
                        idEl.ValueKind == JsonValueKind.String &&
                        string.Equals(idEl.GetString(), targetModel, StringComparison.OrdinalIgnoreCase))
                    {
                        return (true, $"Model '{targetModel}' verified via {providerLabel} ({count} models available).");
                    }
                }

                IReadOnlyList<string> ids = ParseDataArrayModelIds(body, apiKey);
                string suggestions = FormatSuggestedModels(ids, providerLabel == "Anthropic" ? "claude" : "gpt");
                return (false, $"Warning: '{targetModel}' was not returned by {providerLabel} models list ({count} models available).{suggestions}");
            }

            return (true, $"{providerLabel} endpoint reachable.");
        }

        private static JsonDocument ParseJsonDocument(string body, string apiKey)
        {
            try
            {
                return JsonDocument.Parse(body);
            }
            catch (JsonException ex)
            {
                throw new LlmApiException(
                    $"LLM API returned invalid JSON envelope: {ScrubSecret(ex.Message, apiKey)}",
                    innerException: ex);
            }
        }

        private static (string Text, int PromptTokens, int ResponseTokens) ExtractGeminiCandidateTextAndUsage(
            string responseBody,
            string apiKey,
            bool stripCodeFences)
        {
            using JsonDocument doc = ParseJsonDocument(responseBody, apiKey);

            if (!doc.RootElement.TryGetProperty("candidates", out JsonElement candidates) ||
                candidates.ValueKind != JsonValueKind.Array ||
                candidates.GetArrayLength() == 0)
            {
                throw new LlmApiException("Gemini API response contained no candidates.");
            }

            JsonElement firstCandidate = candidates[0];
            if (!firstCandidate.TryGetProperty("content", out JsonElement content) ||
                !content.TryGetProperty("parts", out JsonElement parts) ||
                parts.ValueKind != JsonValueKind.Array)
            {
                throw new LlmApiException("Gemini API candidate contained no content parts.");
            }

            var sb = new StringBuilder();
            foreach (JsonElement part in parts.EnumerateArray())
            {
                if (part.TryGetProperty("thought", out JsonElement thoughtEl) &&
                    thoughtEl.ValueKind == JsonValueKind.True)
                {
                    continue;
                }

                if (part.TryGetProperty("text", out JsonElement textEl) &&
                    textEl.ValueKind == JsonValueKind.String)
                {
                    sb.Append(textEl.GetString());
                }
            }

            int promptTokens = 0;
            int responseTokens = 0;
            if (doc.RootElement.TryGetProperty("usageMetadata", out JsonElement usageEl) &&
                usageEl.ValueKind == JsonValueKind.Object)
            {
                promptTokens = ReadNonNegativeInt(usageEl, "promptTokenCount");
                responseTokens = ReadNonNegativeInt(usageEl, "candidatesTokenCount");
                if (responseTokens == 0)
                {
                    int totalTokens = ReadNonNegativeInt(usageEl, "totalTokenCount");
                    if (totalTokens > promptTokens)
                    {
                        responseTokens = totalTokens - promptTokens;
                    }
                }
            }

            return (FinalizeExtractedText(sb.ToString(), stripCodeFences, "Gemini"), promptTokens, responseTokens);
        }

        private async Task<LlmToolTurnResult> SendGeminiToolTurnStreamAsync(
            string apiKey,
            string normalizedModelId,
            string baseEndpoint,
            string requestJson,
            bool hadThinkingConfig,
            TimeSpan timeout,
            CancellationToken cancellationToken,
            Action<string>? onTextDelta,
            Action<string>? onStatusNotice = null)
        {
            string streamUrl = $"{baseEndpoint}/models/{Uri.EscapeDataString(normalizedModelId)}:streamGenerateContent?alt=sse";
            string effectiveJson = requestJson;
            bool strippedThinking = false;
            const int maxRetries = LlmRetryPolicy.DefaultMaxRetries;

            for (int attempt = 0; attempt <= maxRetries; attempt++)
            {
                int? delayMs = null;
                LlmApiException? terminalEx = null;

                using (await LlmSharedConcurrencyGate.AcquireAsync(cancellationToken).ConfigureAwait(false))
                using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                using (var request = new HttpRequestMessage(HttpMethod.Post, streamUrl)
                {
                    Content = new StringContent(effectiveJson, Encoding.UTF8, "application/json")
                })
                {
                    timeoutCts.CancelAfter(timeout);
                    request.Headers.Add("x-goog-api-key", apiKey);

                    HttpResponseMessage response;
                    try
                    {
                        response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        string msg = $"LLM API streaming request timed out after {timeout.TotalSeconds:F0}s.";
                        bool canRetry = attempt < maxRetries;
                        LlmDiagnosticsLog.Record(new LlmDiagnosticEvent
                        {
                            Provider = "Gemini",
                            ModelId = normalizedModelId,
                            HttpStatus = 408,
                            ReasonPhrase = "StreamTimeout",
                            Attempt = attempt + 1,
                            Outcome = canRetry ? "retrying" : "failed",
                            RawMessage = msg
                        });
                        if (!canRetry)
                            throw new LlmApiException(msg, statusCode: HttpStatusCode.RequestTimeout, isTransient: true, innerException: ex);
                        delayMs = LlmRetryPolicy.ComputeBackoffDelayMs(attempt);
                        onStatusNotice?.Invoke($"Waiting for model capacity (stream timeout — retrying in {delayMs.Value / 1000.0:F1}s, attempt {attempt + 1}/{maxRetries})...");
                        goto WaitBeforeNextStreamAttempt;
                    }
                    catch (HttpRequestException ex)
                    {
                        string detail = ex.InnerException != null && !string.IsNullOrWhiteSpace(ex.InnerException.Message)
                            ? $"{ex.Message} ({ex.InnerException.Message})"
                            : ex.Message;
                        string scrubbed = $"LLM API network error: {ScrubSecret(detail, apiKey)}";
                        bool canRetry = attempt < maxRetries;
                        LlmDiagnosticsLog.Record(new LlmDiagnosticEvent
                        {
                            Provider = "Gemini",
                            ModelId = normalizedModelId,
                            HttpStatus = null,
                            ReasonPhrase = "StreamNetworkError",
                            Attempt = attempt + 1,
                            Outcome = canRetry ? "retrying" : "failed",
                            RawMessage = scrubbed
                        });
                        if (!canRetry)
                            throw new LlmApiException(scrubbed, statusCode: null, isTransient: true, innerException: ex);
                        delayMs = LlmRetryPolicy.ComputeBackoffDelayMs(attempt);
                        onStatusNotice?.Invoke($"Waiting for model capacity (network error — retrying in {delayMs.Value / 1000.0:F1}s, attempt {attempt + 1}/{maxRetries})...");
                        goto WaitBeforeNextStreamAttempt;
                    }

                    using (response)
                    {
                        if (!response.IsSuccessStatusCode)
                        {
                            string errBody = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                            int code = (int)response.StatusCode;
                            if (!strippedThinking && response.StatusCode == HttpStatusCode.BadRequest && hadThinkingConfig)
                            {
                                strippedThinking = true;
                                effectiveJson = StripThinkingConfigFromJson(requestJson);
                                continue;
                            }

                            string reason = response.ReasonPhrase ?? response.StatusCode.ToString();
                            string safeSnippet = ScrubSecret(Truncate(errBody, 400), apiKey);
                            bool retryable = LlmRetryPolicy.IsRetryableStatus(code, errBody);
                            bool hasHint = LlmRetryPolicy.TryParseRetryAfterSeconds(response, errBody, out double hintSec);
                            double? retryHint = hasHint ? hintSec : (double?)null;
                            bool canRetry = retryable && attempt < maxRetries;

                            LlmDiagnosticsLog.Record(new LlmDiagnosticEvent
                            {
                                Provider = "Gemini",
                                ModelId = normalizedModelId,
                                HttpStatus = code,
                                ReasonPhrase = reason,
                                Attempt = attempt + 1,
                                RetryAfterSeconds = retryHint,
                                Outcome = canRetry ? "retrying" : (retryable ? "failed" : "non_transient"),
                                RawMessage = safeSnippet
                            });

                            string fullErr = $"Gemini stream error HTTP {code} ({reason}): {safeSnippet}";
                            if (!canRetry)
                            {
                                terminalEx = new LlmApiException(fullErr, response.StatusCode, retryable);
                            }
                            else
                            {
                                delayMs = LlmRetryPolicy.ComputeBackoffDelayMs(attempt, retryHint);
                                onStatusNotice?.Invoke($"Waiting for model capacity (HTTP {code}{(retryHint.HasValue ? $", hint {retryHint.Value:F0}s" : "")} — retrying in {delayMs.Value / 1000.0:F1}s, attempt {attempt + 1}/{maxRetries})...");
                            }
                        }
                        else
                        {
                            using Stream stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                            using CancellationTokenRegistration reg = timeoutCts.Token.Register(() =>
                            {
                                try { stream.Dispose(); } catch { }
                            });
                            using var reader = new StreamReader(stream, Encoding.UTF8);

                            var lines = new List<string>();
                            string? line;
                            try
                            {
                                while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
                                {
                                    timeoutCts.Token.ThrowIfCancellationRequested();
                                    if (string.IsNullOrWhiteSpace(line)) continue;
                                    string trimmed = line!.TrimStart();
                                    if (!trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;
                                    string data = trimmed.Substring(5).Trim();
                                    if (string.IsNullOrWhiteSpace(data) || string.Equals(data, "[DONE]", StringComparison.OrdinalIgnoreCase))
                                        continue;

                                    ExtractDeltaAndNotify(data, onTextDelta);
                                    lines.Add("data: " + data);
                                }
                            }
                            catch (ObjectDisposedException ex) when (!cancellationToken.IsCancellationRequested)
                            {
                                throw new LlmApiException(
                                    $"LLM API stream timed out after {timeout.TotalSeconds:F0}s.",
                                    statusCode: null,
                                    isTransient: true,
                                    innerException: ex);
                            }
                            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
                            {
                                throw new LlmApiException(
                                    $"LLM API stream timed out after {timeout.TotalSeconds:F0}s.",
                                    statusCode: null,
                                    isTransient: true,
                                    innerException: ex);
                            }

                            var parsedStream = ParseGeminiSseLines(lines, onTextDelta: null);
                            if (parsedStream.Usage.CacheReadTokens > 0)
                                RecordGeminiCacheHitTelemetry(normalizedModelId, parsedStream.Usage.CacheReadTokens, parsedStream.Usage.PromptTokens);
                            return parsedStream;
                        }
                    }
                }

            WaitBeforeNextStreamAttempt:
                if (terminalEx != null) throw terminalEx;
                if (delayMs.HasValue)
                    await Task.Delay(delayMs.Value, cancellationToken).ConfigureAwait(false);
            }

            throw new LlmApiException("Gemini streaming failed after retries.", statusCode: null, isTransient: true);
        }

        private static void ExtractDeltaAndNotify(string chunkJson, Action<string>? onTextDelta)
        {
            if (onTextDelta == null || string.IsNullOrWhiteSpace(chunkJson)) return;
            try
            {
                using JsonDocument chunkDoc = JsonDocument.Parse(chunkJson);
                if (!chunkDoc.RootElement.TryGetProperty("candidates", out JsonElement cands) ||
                    cands.ValueKind != JsonValueKind.Array || cands.GetArrayLength() == 0) return;
                if (!cands[0].TryGetProperty("content", out JsonElement content) ||
                    !content.TryGetProperty("parts", out JsonElement parts) ||
                    parts.ValueKind != JsonValueKind.Array) return;
                foreach (JsonElement part in parts.EnumerateArray())
                {
                    bool isThought = part.TryGetProperty("thought", out JsonElement thEl) && thEl.ValueKind == JsonValueKind.True;
                    if (!isThought && part.TryGetProperty("text", out JsonElement txtEl) && txtEl.ValueKind == JsonValueKind.String)
                    {
                        string? delta = txtEl.GetString();
                        if (!string.IsNullOrEmpty(delta))
                        {
                            try { onTextDelta(delta!); } catch { }
                        }
                    }
                }
            }
            catch { }
        }

        public static LlmToolTurnResult ParseGeminiSseLines(
            IEnumerable<string> sseLines,
            Action<string>? onTextDelta = null)
        {
            var result = new LlmToolTurnResult();
            var sbText = new StringBuilder();
            var allParts = new List<JsonElement>();
            var tempDocs = new List<JsonDocument>();
            int callSeq = 0;

            try
            {
                foreach (string rawLine in sseLines ?? Array.Empty<string>())
                {
                    if (string.IsNullOrWhiteSpace(rawLine)) continue;
                    string trimmed = rawLine.Trim();
                    if (trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                        trimmed = trimmed.Substring(5).Trim();
                    if (string.IsNullOrWhiteSpace(trimmed) || string.Equals(trimmed, "[DONE]", StringComparison.OrdinalIgnoreCase))
                        continue;

                    using JsonDocument chunkDoc = JsonDocument.Parse(trimmed);
                    JsonElement root = chunkDoc.RootElement;

                    if (root.TryGetProperty("candidates", out JsonElement cands) &&
                        cands.ValueKind == JsonValueKind.Array && cands.GetArrayLength() > 0)
                    {
                        if (cands[0].TryGetProperty("content", out JsonElement content) &&
                            content.TryGetProperty("parts", out JsonElement partsEl) &&
                            partsEl.ValueKind == JsonValueKind.Array)
                        {
                            foreach (JsonElement part in partsEl.EnumerateArray())
                            {
                                allParts.Add(part.Clone());
                                bool isThought = part.TryGetProperty("thought", out JsonElement thEl) && thEl.ValueKind == JsonValueKind.True;
                                if (!isThought && part.TryGetProperty("text", out JsonElement txtEl) && txtEl.ValueKind == JsonValueKind.String)
                                {
                                    string? delta = txtEl.GetString();
                                    if (!string.IsNullOrEmpty(delta))
                                    {
                                        sbText.Append(delta);
                                        if (onTextDelta != null)
                                        {
                                            try { onTextDelta(delta!); } catch { }
                                        }
                                    }
                                }

                                if (part.TryGetProperty("functionCall", out JsonElement fcEl) && fcEl.ValueKind == JsonValueKind.Object)
                                {
                                    string fnName = fcEl.TryGetProperty("name", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String
                                        ? (nEl.GetString() ?? string.Empty)
                                        : string.Empty;
                                    string argsJson = fcEl.TryGetProperty("args", out JsonElement aEl)
                                        ? aEl.GetRawText()
                                        : "{}";
                                    string callId = fcEl.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(idEl.GetString())
                                        ? idEl.GetString()!
                                        : $"gem_call_{++callSeq}";
                                    string? thoughtSig = null;
                                    if (part.TryGetProperty("thoughtSignature", out JsonElement ts1) && ts1.ValueKind == JsonValueKind.String)
                                        thoughtSig = ts1.GetString();
                                    else if (part.TryGetProperty("thought_signature", out JsonElement ts2) && ts2.ValueKind == JsonValueKind.String)
                                        thoughtSig = ts2.GetString();

                                    if (!string.IsNullOrWhiteSpace(fnName))
                                    {
                                        result.ToolCalls.Add(new LlmToolCall
                                        {
                                            Id = callId,
                                            Name = fnName,
                                            ArgumentsJson = argsJson,
                                            ThoughtSignature = thoughtSig
                                        });
                                    }
                                }
                            }
                        }
                    }

                    if (root.TryGetProperty("usageMetadata", out JsonElement usageEl) && usageEl.ValueKind == JsonValueKind.Object)
                    {
                        int pt = ReadNonNegativeInt(usageEl, "promptTokenCount");
                        int rt = ReadNonNegativeInt(usageEl, "candidatesTokenCount");
                        int cached = ReadNonNegativeInt(usageEl, "cachedContentTokenCount");
                        if (pt > 0) result.Usage.PromptTokens = pt;
                        if (rt > 0) result.Usage.ResponseTokens = rt;
                        if (cached > 0)
                        {
                            result.Usage.CacheReadTokens = cached;
                        }
                        if (rt == 0)
                        {
                            int tot = ReadNonNegativeInt(usageEl, "totalTokenCount");
                            if (tot > result.Usage.PromptTokens && result.Usage.ResponseTokens == 0)
                                result.Usage.ResponseTokens = tot - result.Usage.PromptTokens;
                        }
                    }
                }

                result.Text = sbText.ToString().Trim();
                if (allParts.Count > 0)
                    result.RawProviderPartsJson = JsonSerializer.Serialize(allParts);
            }
            finally
            {
                foreach (JsonDocument d in tempDocs) d.Dispose();
            }

            if (string.IsNullOrEmpty(result.RawProviderPartsJson) && result.ToolCalls.Count == 0 && string.IsNullOrEmpty(result.Text))
                throw new LlmApiException("Gemini SSE stream contained no content or tool calls.");

            return result;
        }

        public static bool UsesGeminiThinkingLevel(string? normalizedModelId)
        {
            if (string.IsNullOrWhiteSpace(normalizedModelId)) return false;
            return normalizedModelId!.Trim().StartsWith("gemini-4", StringComparison.OrdinalIgnoreCase);
        }

        public static string MapToGeminiThinkingLevel(string? effort)
        {
            switch ((effort ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "low":
                    return "LOW";
                case "high":
                    return "HIGH";
                default:
                    return "MEDIUM";
            }
        }

        private static bool SupportsGeminiThinkingBudget(string normalizedModelId)
        {
            if (string.IsNullOrWhiteSpace(normalizedModelId)) return false;
            string m = normalizedModelId.Trim().ToLowerInvariant();
            return m.StartsWith("gemini-2.5", StringComparison.Ordinal) ||
                   m.StartsWith("gemini-3", StringComparison.Ordinal);
        }

        private static void RecordGeminiCacheHitTelemetry(string modelId, int cachedTokens, int promptTokens)
        {
            try
            {
                int pct = promptTokens > 0 ? (int)Math.Round(100.0 * cachedTokens / promptTokens) : 0;
                LlmDiagnosticsLog.Record(new LlmDiagnosticEvent
                {
                    Provider = "Gemini",
                    ModelId = modelId ?? string.Empty,
                    Outcome = "cache_hit",
                    RawMessage = $"Gemini implicit cache hit: {cachedTokens}/{promptTokens} tokens ({pct}%)"
                });
            }
            catch { }
        }

        private static bool HasRecentToolError(IReadOnlyList<LlmToolTurnMessage>? messages)
        {
            if (messages != null && messages.Count > 0)
            {
                LlmToolTurnMessage last = messages[messages.Count - 1];
                if (last?.ToolResults != null)
                {
                    foreach (LlmToolResult tr in last.ToolResults)
                    {
                        if (tr != null && tr.IsError) return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// Splits reasoning effort by turn:
        /// - Gemini 4 Hydrogen: Turn 1 uses HIGH for spatial planning, Turns 2+ drop to LOW (MEDIUM on error).
        /// - Other models: Turn 1 upgrades LOW -> MEDIUM (preserving HIGH), Turns 2+ drop to LOW (MEDIUM on error).
        /// </summary>
        public static string ResolveTurnReasoningEffort(
            string? normalizedModelId,
            int turnNumber,
            bool hasRecentError = false)
        {
            string lower = (normalizedModelId ?? string.Empty).ToLowerInvariant();
            if (UsesGeminiThinkingLevel(normalizedModelId) && lower.IndexOf("hydrogen", StringComparison.Ordinal) >= 0)
            {
                if (turnNumber <= 1) return "high";
                return hasRecentError ? "medium" : "low";
            }

            string configured = Settings.AppSettings.Load().GetEffortForModel(normalizedModelId);
            if (turnNumber <= 1)
            {
                return string.Equals(configured, "high", StringComparison.OrdinalIgnoreCase)
                    ? "high"
                    : "medium";
            }

            return hasRecentError ? "medium" : "low";
        }

        public static (string Effort, int GeminiThinkingBudget, int ToolMaxOutputTokens, int GraphMaxOutputTokens, string OpenAiReasoningEffort) ResolveEffortProfile(
            string? normalizedModelId,
            bool hasRecentError = false,
            string? explicitEffort = null)
        {
            string effort = !string.IsNullOrWhiteSpace(explicitEffort)
                ? Settings.AppSettings.NormalizeReasoningEffort(explicitEffort)
                : Settings.AppSettings.Load().GetEffortForModel(normalizedModelId);

            string lower = (normalizedModelId ?? string.Empty).ToLowerInvariant();
            bool isFlashOrLite = lower.Contains("flash") || lower.Contains("lite") || lower.Contains("hydrogen");
            bool isHeavyModel = lower.Contains("pro") || lower.Contains("carbon") || lower.Contains("neon") || lower.Contains("argon") || lower.Contains("ultra");

            switch (effort)
            {
                case "low":
                    return (
                        Effort: "low",
                        GeminiThinkingBudget: hasRecentError ? 512 : (isFlashOrLite ? 0 : 256),
                        ToolMaxOutputTokens: 2048,
                        GraphMaxOutputTokens: 4096,
                        OpenAiReasoningEffort: "low");
                case "high":
                    return (
                        Effort: "high",
                        GeminiThinkingBudget: 4096,
                        ToolMaxOutputTokens: 8192,
                        GraphMaxOutputTokens: 8192,
                        OpenAiReasoningEffort: "high");
                default:
                    return (
                        Effort: "medium",
                        GeminiThinkingBudget: hasRecentError ? 2048 : (isHeavyModel ? 1536 : 1024),
                        ToolMaxOutputTokens: 4096,
                        GraphMaxOutputTokens: 6144,
                        OpenAiReasoningEffort: "medium");
            }
        }

        private static int ComputeAdaptiveThinkingBudget(string normalizedModelId, IReadOnlyList<LlmToolTurnMessage>? messages)
        {
            return ResolveEffortProfile(normalizedModelId, HasRecentToolError(messages)).GeminiThinkingBudget;
        }

        private static string StripThinkingConfigFromJson(string requestJson)
        {
            try
            {
                var root = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(requestJson);
                if (root != null && root.TryGetValue("generationConfig", out JsonElement gcEl) && gcEl.ValueKind == JsonValueKind.Object)
                {
                    var gcDict = new Dictionary<string, object>();
                    foreach (JsonProperty p in gcEl.EnumerateObject())
                    {
                        if (!string.Equals(p.Name, "thinkingConfig", StringComparison.OrdinalIgnoreCase))
                            gcDict[p.Name] = p.Value.Clone();
                    }
                    var updated = new Dictionary<string, object>();
                    foreach (var kv in root)
                    {
                        updated[kv.Key] = string.Equals(kv.Key, "generationConfig", StringComparison.OrdinalIgnoreCase)
                            ? (object)gcDict
                            : kv.Value.Clone();
                    }
                    return JsonSerializer.Serialize(updated);
                }
            }
            catch { }
            return requestJson;
        }

        private static (string Text, int PromptTokens, int ResponseTokens) ExtractAnthropicTextAndUsage(
            string responseBody,
            string apiKey,
            bool stripCodeFences)
        {
            using JsonDocument doc = ParseJsonDocument(responseBody, apiKey);

            if (!doc.RootElement.TryGetProperty("content", out JsonElement content) ||
                content.ValueKind != JsonValueKind.Array ||
                content.GetArrayLength() == 0)
            {
                throw new LlmApiException("Anthropic API response contained no content blocks.");
            }

            var sb = new StringBuilder();
            foreach (JsonElement block in content.EnumerateArray())
            {
                if (block.TryGetProperty("type", out JsonElement typeEl) &&
                    string.Equals(typeEl.GetString(), "text", StringComparison.OrdinalIgnoreCase) &&
                    block.TryGetProperty("text", out JsonElement textEl) &&
                    textEl.ValueKind == JsonValueKind.String)
                {
                    sb.Append(textEl.GetString());
                }
            }

            int promptTokens = 0;
            int responseTokens = 0;
            if (doc.RootElement.TryGetProperty("usage", out JsonElement usageEl) &&
                usageEl.ValueKind == JsonValueKind.Object)
            {
                promptTokens = ReadNonNegativeInt(usageEl, "input_tokens")
                    + ReadNonNegativeInt(usageEl, "cache_read_input_tokens")
                    + ReadNonNegativeInt(usageEl, "cache_creation_input_tokens");
                responseTokens = ReadNonNegativeInt(usageEl, "output_tokens");
            }

            return (FinalizeExtractedText(sb.ToString(), stripCodeFences, "Anthropic"), promptTokens, responseTokens);
        }

        private static (string Text, int PromptTokens, int ResponseTokens) ExtractOpenAiTextAndUsage(
            string responseBody,
            string apiKey,
            bool stripCodeFences)
        {
            using JsonDocument doc = ParseJsonDocument(responseBody, apiKey);

            if (!doc.RootElement.TryGetProperty("choices", out JsonElement choices) ||
                choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0)
            {
                throw new LlmApiException("OpenAI API response contained no choices.");
            }

            JsonElement first = choices[0];
            if (!first.TryGetProperty("message", out JsonElement msg) ||
                !msg.TryGetProperty("content", out JsonElement contentEl) ||
                contentEl.ValueKind != JsonValueKind.String)
            {
                throw new LlmApiException("OpenAI API choice contained no message content.");
            }

            int promptTokens = 0;
            int responseTokens = 0;
            if (doc.RootElement.TryGetProperty("usage", out JsonElement usageEl) &&
                usageEl.ValueKind == JsonValueKind.Object)
            {
                promptTokens = ReadNonNegativeInt(usageEl, "prompt_tokens");
                responseTokens = ReadNonNegativeInt(usageEl, "completion_tokens");
            }

            return (FinalizeExtractedText(contentEl.GetString() ?? string.Empty, stripCodeFences, "OpenAI"), promptTokens, responseTokens);
        }

        private static int ReadNonNegativeInt(JsonElement obj, string propertyName)
        {
            if (obj.TryGetProperty(propertyName, out JsonElement val) &&
                val.ValueKind == JsonValueKind.Number &&
                val.TryGetInt32(out int parsed) &&
                parsed > 0)
            {
                return parsed;
            }

            return 0;
        }

        private static string FinalizeExtractedText(string raw, bool stripCodeFences, string providerLabel)
        {
            string text = raw.Trim();
            if (stripCodeFences)
            {
                text = StripCodeFences(text);
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                throw new LlmApiException($"{providerLabel} API returned empty response text.");
            }

            return text;
        }

        private static string StripCodeFences(string text)
        {
            if (!text.StartsWith("```", StringComparison.Ordinal))
            {
                return text;
            }

            int firstNewline = text.IndexOf('\n');
            if (firstNewline < 0)
            {
                return text;
            }

            string body = text.Substring(firstNewline + 1);
            int lastFence = body.LastIndexOf("```", StringComparison.Ordinal);
            if (lastFence >= 0)
            {
                body = body.Substring(0, lastFence);
            }

            return body.Trim();
        }

        private static string Truncate(string? value, int maxLength)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            return value!.Length <= maxLength ? value : value.Substring(0, maxLength) + "...";
        }
    }
}
