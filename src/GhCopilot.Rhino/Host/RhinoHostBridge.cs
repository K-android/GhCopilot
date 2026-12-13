using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GhCopilot.Core.Graph;
using GhCopilot.Core.Host;
using GhCopilot.Core.Llm;
using GhCopilot.Core.Mcp;
using GhCopilot.Core.Rhino;
using GhCopilot.Core.Settings;
using GhCopilot.Gh.Canvas;
using Rhino;

namespace GhCopilot.Rhino.Host
{
    /// <summary>
    /// Executes natural-language commands, conversational queries, and demo geometry directly against
    /// <see cref="RhinoDoc.ActiveDoc"/> without requiring Grasshopper to be opened.
    /// </summary>
    internal sealed class RhinoHostBridge : IRhinoHostBridge, IHeadlessChatBridge, IHeadlessProgressSource, IActionPlanHost<RhinoActionPlan>
    {
        private static readonly JsonSerializerOptions PlanJsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };

        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
        private readonly LlmClient _llmClient = new LlmClient();
        private readonly RhinoActionExecutor _executor = new RhinoActionExecutor();
        private readonly ScopedMcpManager _mcpManager = new ScopedMcpManager();
        private readonly RhinoDiffPreviewConduit _diffPreview = new RhinoDiffPreviewConduit();

        public ChatSession Session => CopilotHostRegistry.SharedSession;

        public bool CanUndoLastTurn => _executor.CanUndoLastTurn || _diffPreview.HasActivePreview;
        public bool HasActiveDiffPreview => _diffPreview.HasActivePreview;

        public string AcceptDiffPreview()
        {
            string msg = "No active 3D diff preview.";
            RhinoApp.InvokeOnUiThread((Action)(() =>
            {
                msg = _diffPreview.Accept(RhinoDoc.ActiveDoc);
            }));
            RhinoStateChanged?.Invoke(this, EventArgs.Empty);
            return msg;
        }

        public string RejectDiffPreview()
        {
            string msg = "No active 3D diff preview.";
            RhinoApp.InvokeOnUiThread((Action)(() =>
            {
                msg = _diffPreview.Reject(RhinoDoc.ActiveDoc);
            }));
            RhinoStateChanged?.Invoke(this, EventArgs.Empty);
            return msg;
        }

        public bool HasActiveDocument
        {
            get
            {
                try
                {
                    return RhinoDoc.ActiveDoc != null;
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        public event Action<int>? TokenEstimateChanged;
        public event Action<string>? ProgressStageChanged;
        public event EventHandler? RhinoStateChanged;

        public string GetRhinoStatusSummary()
        {
            try
            {
                RhinoDoc? doc = RhinoDoc.ActiveDoc;
                if (doc is null)
                {
                    return "No active Rhino document";
                }

                string name = string.IsNullOrWhiteSpace(doc.Name) ? "(untitled)" : doc.Name;
                return $"Doc={name}, Units={doc.ModelUnitSystem}, CanUndo={CanUndoLastTurn}";
            }
            catch (Exception)
            {
                return "Rhino host initialized";
            }
        }

        public void NewChat()
        {
            if (!_gate.Wait(0))
            {
                throw new InvalidOperationException("Wait for the current Rhino request to finish.");
            }

            try
            {
                Session.Clear();
                _executor.ResetTracking();
                RhinoStateChanged?.Invoke(this, EventArgs.Empty);
            }
            finally
            {
                _gate.Release();
            }
        }

        public string UndoLastRhinoTurn()
        {
            bool undone = false;
            RhinoApp.InvokeOnUiThread((Action)(() =>
            {
                RhinoDoc? doc = RhinoDoc.ActiveDoc;
                if (doc != null)
                {
                    undone = _executor.UndoLastTurn(doc);
                }
            }));

            RhinoStateChanged?.Invoke(this, EventArgs.Empty);
            return undone
                ? "Undid the last direct Rhino action (Ctrl+Z)."
                : "Nothing to undo in the active Rhino document.";
        }

        public string SpawnRhinoDemo()
        {
            RhinoExecutionResult? exec = null;
            RhinoApp.InvokeOnUiThread((Action)(() =>
            {
                exec = RhinoCommandScope.ExecuteInRhinoCommand(doc =>
                    doc != null ? _executor.SpawnDemoScene(doc) : null);
            }));

            RhinoStateChanged?.Invoke(this, EventArgs.Empty);
            if (exec is null)
            {
                return "No active Rhino document is open.";
            }

            return $"Spawned Rhino Demo directly ({exec.CreatedCount} object(s) created on layer 'GH Copilot Demo').";
        }

        public ActionPlanValidationResult Validate(RhinoActionPlan plan)
        {
            return RhinoActionPlanValidator.Validate(plan).ToHostResult();
        }

        public ActionPlanExecutionResult Execute(RhinoActionPlan plan)
        {
            if (plan is null)
            {
                var nullResult = new ActionPlanExecutionResult { IsSuccess = false };
                nullResult.Errors.Add("Action plan must not be null.");
                return nullResult;
            }

            ActionPlanValidationResult validation = Validate(plan);
            if (!validation.IsValid)
            {
                var invalidResult = new ActionPlanExecutionResult { IsSuccess = false };
                invalidResult.Errors.AddRange(validation.Errors);
                return invalidResult;
            }

            RhinoExecutionResult? exec = null;
            string? docError = null;
            RhinoApp.InvokeOnUiThread((Action)(() =>
            {
                exec = RhinoCommandScope.ExecuteInRhinoCommand(doc =>
                {
                    if (doc is null)
                    {
                        docError = "No active Rhino document is open.";
                        return (RhinoExecutionResult?)null;
                    }
                    return _executor.Execute(doc, plan);
                });
            }));

            RhinoStateChanged?.Invoke(this, EventArgs.Empty);

            if (docError != null || exec is null)
            {
                var errResult = new ActionPlanExecutionResult { IsSuccess = false };
                errResult.Errors.Add(docError ?? "Rhino execution failed.");
                return errResult;
            }

            var hostResult = new ActionPlanExecutionResult
            {
                IsSuccess = true,
                Summary = BuildExecutionStatusLine(exec),
                AffectedCount = exec.CreatedCount + exec.ModifiedCount + exec.DeletedCount
            };
            foreach (Guid id in exec.CreatedIds)
            {
                hostResult.AffectedIds.Add(id.ToString("N"));
            }
            hostResult.Warnings.AddRange(exec.Warnings);
            return hostResult;
        }

        public bool Rollback()
        {
            bool undone = false;
            RhinoApp.InvokeOnUiThread((Action)(() =>
            {
                RhinoDoc? doc = RhinoDoc.ActiveDoc;
                if (doc != null)
                {
                    undone = _executor.UndoLastTurn(doc);
                }
            }));

            RhinoStateChanged?.Invoke(this, EventArgs.Empty);
            return undone;
        }

        public Task<CopilotGenerationResponse> SendHeadlessChatAsync(
            string prompt,
            bool skipPlanFirst = true,
            bool captureViewport = false,
            CancellationToken cancellationToken = default)
        {
            return SendRhinoChatCoreAsync(
                prompt,
                explainOnly: false,
                skipPlanFirstOverride: skipPlanFirst,
                captureViewportOverride: captureViewport,
                attachedImageBase64: null,
                attachedImageMimeType: null,
                learnMode: false,
                cancellationToken);
        }

        public Task<CopilotGenerationResponse> SendHeadlessChatWithImageAsync(
            string prompt,
            bool skipPlanFirst,
            bool captureViewport,
            string? imageBase64,
            string? imageMimeType,
            CancellationToken cancellationToken = default)
        {
            return SendRhinoChatCoreAsync(
                prompt,
                explainOnly: false,
                skipPlanFirstOverride: skipPlanFirst,
                captureViewportOverride: captureViewport,
                attachedImageBase64: imageBase64,
                attachedImageMimeType: imageMimeType,
                learnMode: false,
                cancellationToken);
        }

        public Task<CopilotGenerationResponse> SendHeadlessChatWithOptionsAsync(
            string prompt,
            bool skipPlanFirst,
            bool captureViewport,
            string? imageBase64,
            string? imageMimeType,
            bool learnMode,
            CancellationToken cancellationToken = default,
            string? bridgeMode = null)
        {
            return SendRhinoChatCoreAsync(
                prompt,
                explainOnly: false,
                skipPlanFirstOverride: skipPlanFirst,
                captureViewportOverride: captureViewport,
                attachedImageBase64: imageBase64,
                attachedImageMimeType: imageMimeType,
                learnMode: learnMode,
                cancellationToken,
                bridgeMode);
        }

        public Task<CopilotGenerationResponse> SendRhinoChatAsync(
            string prompt,
            bool explainOnly = false,
            CancellationToken cancellationToken = default)
        {
            return SendRhinoChatCoreAsync(
                prompt,
                explainOnly,
                skipPlanFirstOverride: false,
                captureViewportOverride: null,
                attachedImageBase64: null,
                attachedImageMimeType: null,
                learnMode: false,
                cancellationToken);
        }

        public Task<CopilotGenerationResponse> SendRhinoChatAsync(
            string prompt,
            bool explainOnly,
            bool skipPlanFirstOverride,
            bool? captureViewportOverride,
            CancellationToken cancellationToken = default)
        {
            return SendRhinoChatCoreAsync(
                prompt,
                explainOnly,
                skipPlanFirstOverride,
                captureViewportOverride,
                attachedImageBase64: null,
                attachedImageMimeType: null,
                learnMode: false,
                cancellationToken);
        }

        private async Task<CopilotGenerationResponse> SendRhinoChatCoreAsync(
            string prompt,
            bool explainOnly,
            bool skipPlanFirstOverride,
            bool? captureViewportOverride,
            string? attachedImageBase64,
            string? attachedImageMimeType,
            bool learnMode,
            CancellationToken cancellationToken,
            string? bridgeMode = null)
        {
            string trimmed = (prompt ?? string.Empty).Trim();
            if (!await _gate.WaitAsync(3000, cancellationToken).ConfigureAwait(false))
            {
                return FailureResponse("A Rhino Copilot request is already running.");
            }

            int totalTokens = 0;
            int actualPromptTokens = 0;
            int actualResponseTokens = 0;
            long totalDurationMs = 0;
            string userText = explainOnly
                ? (string.IsNullOrEmpty(trimmed) ? "Explain active Rhino scene & viewport" : "Explain: " + trimmed)
                : trimmed;

            try
            {
                if (!explainOnly && string.IsNullOrWhiteSpace(trimmed))
                {
                    return FailureResponse("Enter a message first.");
                }

                AppSettings settings = AppSettings.Load();
                if (!SecretStore.TryLoadApiKey(out string? apiKey) || string.IsNullOrWhiteSpace(apiKey))
                {
                    return FailureResponse($"No API key configured for {settings.Provider}. Save a key in Settings or set {SecretStore.EnvVarName}.");
                }

                string? endpoint = settings.GetEffectiveEndpointUrl();
                bool captureBeforeImage = captureViewportOverride ?? (explainOnly || ChatPromptBuilder.ExplicitlyRequestsViewportVision(trimmed));
                bool captureAfterImage = captureViewportOverride ?? settings.AutoVerifyViewportAfterBuild;

                ReportStage(captureBeforeImage
                    ? "🔭 Inspecting active Rhino 8 scene, layers & live viewport image..."
                    : "🔭 Inspecting active Rhino 8 scene & layers...");
                (RhinoViewportSnapshot snapshot, IReadOnlyList<string> lastCreated) = await InvokeOnUiAsync(() =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return (
                        RhinoViewportInspector.InspectActiveDoc(captureImage: captureBeforeImage),
                        _executor.DescribeLastCreated(RhinoDoc.ActiveDoc));
                }).ConfigureAwait(false);

                if (explainOnly)
                {
                    if (!snapshot.HasActiveDocument)
                    {
                        return FailureResponse("No active Rhino document is open to inspect.");
                    }

                    string explainSystem = RhinoPromptBuilder.BuildExplainSystem();
                    string explainPayload = RhinoPromptBuilder.BuildPayload(Session, snapshot, userText, lastCreated);
                    totalTokens = EstimateSend(explainSystem, explainPayload, null);
                    ReportStage($"💭 Thinking: inspecting live Rhino viewport with {settings.ModelId}...");

                    LlmCallResult explainCall = await _llmClient.GenerateTextWithUsageAsync(
                        apiKey!,
                        settings.ModelId,
                        explainSystem,
                        explainPayload,
                        TimeSpan.FromSeconds(settings.RequestTimeoutSeconds),
                        cancellationToken,
                        settings.Provider,
                        endpoint,
                        captureBeforeImage ? snapshot.ViewportImageBase64Png : null).ConfigureAwait(false);

                    PayloadAuditLogger.LogTurnCompletion(
                        "RhinoExplain",
                        explainCall.Usage.Provider,
                        settings.ModelId,
                        settings.SendCanvasData,
                        explainSystem,
                        explainPayload,
                        explainCall.Usage.PromptTokens,
                        explainCall.Usage.ResponseTokens,
                        explainCall.Usage.DurationMs);

                    string explainSummary = RhinoViewportSnapshot.BuildDiffSummary(null, snapshot);
                    Session.LastViewportVerification = explainSummary;

                    return FinishTurn(userText, new CopilotGenerationResponse
                    {
                        IsSuccess = true,
                        StatusLine = "Rhino viewport & scene explained.",
                        Explanation = explainCall.Text,
                        EstimatedInputTokens = totalTokens,
                        PromptTokens = explainCall.Usage.PromptTokens,
                        ResponseTokens = explainCall.Usage.ResponseTokens,
                        DurationMs = explainCall.Usage.DurationMs,
                        ModelId = explainCall.Usage.ModelId,
                        Provider = explainCall.Usage.Provider,
                        ViewportImageBase64Png = snapshot.ViewportImageBase64Png,
                        ViewportVerificationSummary = explainSummary
                    });
                }

                bool approvingPendingPlan = !string.IsNullOrWhiteSpace(Session.PendingPlanSummary) &&
                                            ChatPromptBuilder.IsApprovalOrBuildConfirmation(trimmed);

                bool referencesLiveModelOrSelection = snapshot.SelectedObjectCount > 0 ||
                    System.Text.RegularExpressions.Regex.IsMatch(
                        trimmed,
                        @"\b(?:select(?:ed|ion)?|model|solid|brep|polysurface|surface|mesh|wall|walls|roof|layer|layers|object|objects|edge|edges|naked|manifold|revit|directshape|read|see|inspect|check|diagnos|reject|why|geometry|bounds|viewport|screen|block)\b",
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                if (!approvingPendingPlan && !referencesLiveModelOrSelection && ChatPromptBuilder.IsConversationalOnlyPrompt(trimmed))
                {
                    string convSystem = RhinoPromptBuilder.BuildConversationalSystem();
                    string convPayload = RhinoPromptBuilder.BuildPayload(Session, snapshot, trimmed, lastCreated);
                    totalTokens = EstimateSend(convSystem, convPayload, null);
                    ReportStage(captureBeforeImage
                        ? $"✉️ Asking {settings.ModelId} (with live viewport view)..."
                        : $"✉️ Asking {settings.ModelId}...");

                    LlmCallResult convCall = await _llmClient.GenerateTextWithUsageAsync(
                        apiKey!,
                        settings.ModelId,
                        convSystem,
                        convPayload,
                        TimeSpan.FromSeconds(settings.RequestTimeoutSeconds),
                        cancellationToken,
                        settings.Provider,
                        endpoint,
                        captureBeforeImage ? snapshot.ViewportImageBase64Png : null).ConfigureAwait(false);

                    PayloadAuditLogger.LogTurnCompletion(
                        "RhinoConversational",
                        convCall.Usage.Provider,
                        settings.ModelId,
                        settings.SendCanvasData,
                        convSystem,
                        convPayload,
                        convCall.Usage.PromptTokens,
                        convCall.Usage.ResponseTokens,
                        convCall.Usage.DurationMs);

                    string convSummary = RhinoViewportSnapshot.BuildDiffSummary(null, snapshot);
                    Session.LastViewportVerification = convSummary;

                    return FinishTurn(userText, new CopilotGenerationResponse
                    {
                        IsSuccess = true,
                        StatusLine = "Replied directly (no Rhino scene changes).",
                        Explanation = convCall.Text,
                        EstimatedInputTokens = totalTokens,
                        PromptTokens = convCall.Usage.PromptTokens,
                        ResponseTokens = convCall.Usage.ResponseTokens,
                        DurationMs = convCall.Usage.DurationMs,
                        ModelId = convCall.Usage.ModelId,
                        Provider = convCall.Usage.Provider,
                        ViewportImageBase64Png = snapshot.ViewportImageBase64Png,
                        ViewportVerificationSummary = convSummary
                    });
                }

                bool isSingleDirectOp = ChatPromptBuilder.IsSimpleSingleRhinoOpPrompt(trimmed);
                if (!skipPlanFirstOverride &&
                    ChatPromptBuilder.ShouldPlanBeforeBuilding(
                        trimmed,
                        Session,
                        settings.PlanFirstMode,
                        forcePlanFirstAlways: settings.ForcePlanFirstAlways,
                        isSingleDirectRhinoOp: isSingleDirectOp))
                {
                    string planSystem = ChatPromptBuilder.BuildPlanAndClarifySystem(CopilotWorkMode.RhinoDirect);
                    string planPayload = RhinoPromptBuilder.BuildPayload(Session, snapshot, trimmed, lastCreated);
                    totalTokens = EstimateSend(planSystem, planPayload, null);
                    ReportStage($"🧠 Drafting Rhino plan & clarifying questions with {settings.ModelId}...");

                    LlmCallResult planCall = await _llmClient.GenerateTextWithUsageAsync(
                        apiKey!,
                        settings.ModelId,
                        planSystem,
                        planPayload,
                        TimeSpan.FromSeconds(settings.RequestTimeoutSeconds),
                        cancellationToken,
                        settings.Provider,
                        endpoint,
                        captureBeforeImage ? snapshot.ViewportImageBase64Png : null).ConfigureAwait(false);

                    PayloadAuditLogger.LogTurnCompletion(
                        "RhinoPlanFirst",
                        planCall.Usage.Provider,
                        settings.ModelId,
                        settings.SendCanvasData,
                        planSystem,
                        planPayload,
                        planCall.Usage.PromptTokens,
                        planCall.Usage.ResponseTokens,
                        planCall.Usage.DurationMs);

                    Session.PendingPlanSummary = planCall.Text;
                    string planViewSummary = RhinoViewportSnapshot.BuildDiffSummary(null, snapshot);
                    Session.LastViewportVerification = planViewSummary;

                    return FinishTurn(userText, new CopilotGenerationResponse
                    {
                        IsSuccess = true,
                        IsPlanProposal = true,
                        StatusLine = "Plan ready — tap Approve & Build or reply to refine.",
                        Explanation = planCall.Text,
                        EstimatedInputTokens = totalTokens,
                        PromptTokens = planCall.Usage.PromptTokens,
                        ResponseTokens = planCall.Usage.ResponseTokens,
                        DurationMs = planCall.Usage.DurationMs,
                        ModelId = planCall.Usage.ModelId,
                        Provider = planCall.Usage.Provider,
                        ViewportImageBase64Png = snapshot.ViewportImageBase64Png,
                        ViewportVerificationSummary = planViewSummary
                    });
                }

                if (!snapshot.HasActiveDocument)
                {
                    if (learnMode ||
                        trimmed.EndsWith("?", StringComparison.Ordinal) ||
                        System.Text.RegularExpressions.Regex.IsMatch(trimmed, @"^(?:what|why|how|when|where|which|who|shld|should|can|could|would|explain|help|tell\s+me)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                    {
                        string noDocSystem = RhinoPromptBuilder.BuildConversationalSystem() +
                            "\nNOTE: No `.3dm` Rhino document is currently open. Answer the user's question directly and mention opening/creating a `.3dm` document if live geometry edits are needed.";
                        string noDocPayload = RhinoPromptBuilder.BuildPayload(Session, snapshot, trimmed, lastCreated);
                        LlmCallResult noDocCall = await _llmClient.GenerateTextWithUsageAsync(
                            apiKey!,
                            settings.ModelId,
                            noDocSystem,
                            noDocPayload,
                            TimeSpan.FromSeconds(settings.RequestTimeoutSeconds),
                            cancellationToken,
                            settings.Provider,
                            endpoint,
                            attachedImageBase64).ConfigureAwait(false);

                        return FinishTurn(userText, new CopilotGenerationResponse
                        {
                            IsSuccess = true,
                            StatusLine = "Replied directly (no active .3dm document open).",
                            Explanation = noDocCall.Text,
                            PromptTokens = noDocCall.Usage.PromptTokens,
                            ResponseTokens = noDocCall.Usage.ResponseTokens,
                            DurationMs = noDocCall.Usage.DurationMs,
                            ModelId = noDocCall.Usage.ModelId,
                            Provider = noDocCall.Usage.Provider
                        });
                    }
                    return FailureResponse("No active Rhino document is open.");
                }

                string effectiveUser = ChatPromptBuilder.BuildEffectiveExecutionPrompt(trimmed, Session);

                string? effectiveImageBase64 = !string.IsNullOrWhiteSpace(attachedImageBase64)
                    ? attachedImageBase64
                    : (captureBeforeImage ? snapshot.ViewportImageBase64Png : null);
                string? effectiveImageMime = !string.IsNullOrWhiteSpace(attachedImageBase64)
                    ? (string.IsNullOrWhiteSpace(attachedImageMimeType) ? "image/png" : attachedImageMimeType)
                    : (captureBeforeImage && !string.IsNullOrWhiteSpace(snapshot.ViewportImageBase64Png) ? "image/png" : null);

                CopilotGenerationResponse? toolLoopResponse = await TryRunNativeToolLoopAsync(
                    apiKey!,
                    settings,
                    endpoint,
                    snapshot,
                    lastCreated,
                    userText,
                    effectiveUser,
                    captureAfterImage,
                    effectiveImageBase64,
                    effectiveImageMime,
                    learnMode,
                    cancellationToken,
                    bridgeMode).ConfigureAwait(false);
                if (toolLoopResponse != null)
                {
                    return toolLoopResponse;
                }

                if (learnMode)
                {
                    return FailureResponse("Read-only /learn mode requires tool calling support on the configured model provider.");
                }

                JsonElement schema = RhinoActionSchema.Build();
                string schemaRaw = schema.GetRawText();
                string system = RhinoPromptBuilder.BuildSystem();
                string basePayload = RhinoPromptBuilder.BuildPayload(Session, snapshot, effectiveUser, lastCreated);
                string currentPayload = basePayload;
                string lastRaw = string.Empty;
                var lastErrors = new List<string>();
                RhinoActionPlan? validPlan = null;
                int attemptsUsed = 0;

                for (int attempt = 0; attempt <= RepairLoop.MaxValidatorRetries; attempt++)
                {
                    attemptsUsed = attempt + 1;
                    if (attempt > 0)
                    {
                        ReportStage($"🔄 Self-correcting Rhino action plan (attempt {attempt + 1}/{RepairLoop.MaxValidatorRetries + 1})...");
                        currentPayload = RhinoPromptBuilder.BuildValidationRepairPrompt(basePayload, lastRaw, lastErrors);
                    }
                    else
                    {
                        ReportStage($"💭 Thinking: planning Rhino actions with {settings.ModelId}...");
                    }

                    totalTokens += EstimateSend(system, currentPayload, schemaRaw);
                    string auditAction = attempt == 0 ? "RhinoDirect" : $"RhinoDirectRetry{attempt}";

                    LlmCallResult callResult = await _llmClient.GenerateGraphJsonWithUsageAsync(
                        apiKey!,
                        settings.ModelId,
                        system,
                        currentPayload,
                        schema,
                        TimeSpan.FromSeconds(settings.RequestTimeoutSeconds),
                        cancellationToken,
                        settings.Provider,
                        endpoint,
                        attempt == 0 ? effectiveImageBase64 : null).ConfigureAwait(false);

                    lastRaw = callResult.Text;
                    actualPromptTokens += callResult.Usage.PromptTokens;
                    actualResponseTokens += callResult.Usage.ResponseTokens;
                    totalDurationMs += callResult.Usage.DurationMs;

                    PayloadAuditLogger.LogTurnCompletion(
                        auditAction,
                        callResult.Usage.Provider,
                        settings.ModelId,
                        settings.SendCanvasData,
                        system,
                        currentPayload,
                        callResult.Usage.PromptTokens,
                        callResult.Usage.ResponseTokens,
                        callResult.Usage.DurationMs);

                    ReportStage("✅ Validating Rhino operations & coordinates...");
                    try
                    {
                        RhinoActionPlan parsed = JsonSerializer.Deserialize<RhinoActionPlan>(lastRaw, PlanJsonOptions)
                            ?? throw new JsonException("Empty RhinoActionPlan.");
                        RhinoActionValidationResult validation = RhinoActionPlanValidator.Validate(parsed);
                        if (validation.IsValid)
                        {
                            validPlan = parsed;
                            break;
                        }

                        lastErrors = new List<string>(validation.Errors);
                    }
                    catch (JsonException ex)
                    {
                        lastErrors = new List<string> { "JSON parse error: " + ex.Message };
                    }
                }

                if (validPlan is null)
                {
                    return new CopilotGenerationResponse
                    {
                        IsSuccess = false,
                        StatusLine = "Rhino action plan failed validation; nothing modified.",
                        ValidatorWarnings = lastErrors,
                        AttemptsUsed = attemptsUsed,
                        EstimatedInputTokens = totalTokens,
                        PromptTokens = actualPromptTokens,
                        ResponseTokens = actualResponseTokens,
                        DurationMs = totalDurationMs,
                        ModelId = settings.ModelId,
                        Provider = settings.Provider
                    };
                }

                if (validPlan.Ops.Count == 0)
                {
                    return FinishTurn(userText, new CopilotGenerationResponse
                    {
                        IsSuccess = true,
                        StatusLine = "Replied without changing the Rhino document.",
                        Explanation = validPlan.Explanation,
                        AttemptsUsed = attemptsUsed,
                        EstimatedInputTokens = totalTokens,
                        PromptTokens = actualPromptTokens,
                        ResponseTokens = actualResponseTokens,
                        DurationMs = totalDurationMs,
                        ModelId = settings.ModelId,
                        Provider = settings.Provider
                    });
                }

                ReportStage($"⚡ Applying {validPlan.Ops.Count} operation(s) directly to Rhino...");
                (RhinoExecutionResult execResult, RhinoViewportSnapshot afterViewport) = await InvokeInCommandOnUiAsync(doc =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    RhinoDoc liveDoc = doc ?? throw new InvalidOperationException("Active Rhino document is unavailable.");
                    RhinoExecutionResult exec = _executor.Execute(liveDoc, validPlan);
                    RhinoViewportSnapshot after = RhinoViewportInspector.InspectActiveDoc(captureImage: captureAfterImage);
                    return (exec, after);
                }).ConfigureAwait(false);

                RhinoStateChanged?.Invoke(this, EventArgs.Empty);

                string summaryLine = BuildExecutionStatusLine(execResult);
                string afterSummary = RhinoViewportSnapshot.BuildDiffSummary(snapshot, afterViewport);
                string explanation = string.IsNullOrWhiteSpace(validPlan.Explanation)
                    ? summaryLine
                    : validPlan.Explanation + (execResult.AppliedNotes.Count > 0 ? $"\n({summaryLine})" : string.Empty);

                Session.PendingPlanSummary = string.Empty;
                Session.HasBuiltInCurrentSession = true;
                Session.LastExecutedSummary = explanation;
                Session.LastViewportVerification = afterSummary;

                return FinishTurn(userText, new CopilotGenerationResponse
                {
                    IsSuccess = true,
                    StatusLine = summaryLine,
                    Explanation = explanation,
                    RuntimeMessages = execResult.Warnings.ToList(),
                    NodeCount = execResult.CreatedCount + execResult.ModifiedCount + execResult.DeletedCount,
                    AttemptsUsed = attemptsUsed,
                    EstimatedInputTokens = totalTokens,
                    PromptTokens = actualPromptTokens,
                    ResponseTokens = actualResponseTokens,
                    DurationMs = totalDurationMs,
                    ModelId = settings.ModelId,
                    Provider = settings.Provider,
                    ViewportImageBase64Png = afterViewport.ViewportImageBase64Png,
                    ViewportVerificationSummary = afterSummary,
                    BackupFilePath = execResult.BackupFilePath ?? string.Empty,
                    SavedFilePaths = execResult.SavedFilePaths.ToList(),
                    DryRunSummary = execResult.DryRunSummary ?? string.Empty
                });
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new CopilotGenerationResponse
                {
                    IsSuccess = false,
                    StatusLine = "Rhino Direct failed: " + ex.Message,
                    EstimatedInputTokens = totalTokens,
                    PromptTokens = actualPromptTokens,
                    ResponseTokens = actualResponseTokens,
                    DurationMs = totalDurationMs
                };
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task<CopilotGenerationResponse?> TryRunNativeToolLoopAsync(
            string apiKey,
            AppSettings settings,
            string? endpoint,
            RhinoViewportSnapshot beforeSnapshot,
            IReadOnlyList<string> lastCreated,
            string userText,
            string effectiveUser,
            bool captureAfterImage,
            string? attachedImageBase64,
            string? attachedImageMimeType,
            bool learnMode,
            CancellationToken cancellationToken,
            string? bridgeMode = null)
        {
            bool isBridgeRead = string.Equals(bridgeMode, "bridge_read", StringComparison.OrdinalIgnoreCase);
            bool isBridgeWrite = string.Equals(bridgeMode, "bridge_write", StringComparison.OrdinalIgnoreCase);
            bool isBridgeMode = isBridgeRead || isBridgeWrite;

            bool isGemini = string.Equals(LlmClient.NormalizeProvider(settings.Provider), "Gemini", StringComparison.OrdinalIgnoreCase);
            List<LlmToolDeclaration> bucketedNative = RhinoToolSchemaFactory.BuildBucketedToolDeclarations(
                effectiveUser,
                isBridgeMode: isBridgeMode,
                readOnlyBridge: isBridgeRead,
                learnMode: learnMode);
            List<LlmToolDeclaration> nativeTools = (isGemini && !learnMode)
                ? RhinoToolSchemaFactory.BuildStaticAlphabeticalToolDeclarations(
                    isBridgeMode: isBridgeMode,
                    readOnlyBridge: isBridgeRead,
                    learnMode: false)
                : bucketedNative;
            List<LlmToolDeclaration> mcpTools = (learnMode || isBridgeRead)
                ? new List<LlmToolDeclaration>()
                : await _mcpManager
                    .DiscoverToolsAsync(McpServerScope.Rhino, cancellationToken)
                    .ConfigureAwait(false);

            var allTools = new List<LlmToolDeclaration>(nativeTools.Count + mcpTools.Count);
            allTools.AddRange(nativeTools);
            allTools.AddRange(mcpTools);
            List<string>? allowedFunctionNames = (isGemini && !learnMode)
                ? bucketedNative.Select(d => d.Name).Concat(mcpTools.Select(m => m.Name)).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                : null;

            DocumentWorkspaceInfo? docWorkspace = null;
            try
            {
                string docPath = string.Empty;
                await InvokeOnUiAsync(() =>
                {
                    docPath = RhinoDoc.ActiveDoc?.Path ?? string.Empty;
                    return true;
                }).ConfigureAwait(false);
                docWorkspace = DocumentWorkspaceStore.ResolveWorkspace("rhino", beforeSnapshot.DocumentName, docPath);
            }
            catch { }

            ReportStage(isBridgeRead
                ? $"🌉 Bridge Read-Only (Mantis): loaded {nativeTools.Count} inspection/export tool(s)..."
                : (isBridgeWrite
                    ? $"🌉 Bridge Import (Mantis): loaded {nativeTools.Count} Rhino tool(s)..."
                    : (learnMode
                        ? $"📖 Learn Mode (Read-Only): loaded {nativeTools.Count} inspection tool(s)..."
                        : (mcpTools.Count > 0
                            ? $"🔍 Loaded {nativeTools.Count} Mantis tool(s) + {mcpTools.Count} Rhino MCP tool(s)..."
                            : $"🔍 Loaded {nativeTools.Count} Mantis tool(s)..."))));

            string systemPrompt = BuildNativeToolLoopSystem(mcpTools.Count > 0, learnMode, bridgeMode);
            string activeContextHeader = BuildCompactActiveContextHeader(beforeSnapshot);
            string initialPayload = activeContextHeader + "\n" + RhinoPromptBuilder.BuildPayload(Session, beforeSnapshot, effectiveUser, lastCreated);
            if (effectiveUser.IndexOf("[PROVEN RHINO/GH KNOWLEDGE SKILLS", StringComparison.OrdinalIgnoreCase) < 0)
            {
                List<RhinoKnowledgeEntry> matchedKnowledge = RhinoKnowledgePack.RetrieveTopK(effectiveUser, topK: 2);
                if (matchedKnowledge.Count > 0)
                {
                    initialPayload += "\n\n" + RhinoKnowledgePack.FormatCompactRulesForPrompt(matchedKnowledge, maxEntries: 2);
                }
            }
            string userPrefsPrompt = UserPreferencesSkillStore.FormatForPrompt();
            if (!string.IsNullOrWhiteSpace(userPrefsPrompt))
            {
                initialPayload += "\n\n" + userPrefsPrompt;
            }
            if (docWorkspace != null)
            {
                initialPayload += $"\n[DOCUMENT WORKSPACE]: id={docWorkspace.WorkspaceId} | root={docWorkspace.RootDirectory}";
            }

            string checkpointKey = string.IsNullOrWhiteSpace(beforeSnapshot?.DocumentName) ? "default" : beforeSnapshot.DocumentName.Trim();
            AgentRunCheckpoint? activeCp = AgentRunCheckpointStore.GetActiveCheckpoint("rhino", checkpointKey);
            if (activeCp != null && AgentRunCheckpointStore.IsResumePrompt(userText))
            {
                initialPayload += "\n\n" + AgentRunCheckpointStore.FormatResumeContext(activeCp);
            }
            string checkpointOrigPrompt = (activeCp != null && AgentRunCheckpointStore.IsResumePrompt(userText) && !string.IsNullOrWhiteSpace(activeCp.OriginalPrompt))
                ? activeCp.OriginalPrompt
                : userText;

            var messages = new List<LlmToolTurnMessage>
            {
                new LlmToolTurnMessage
                {
                    Role = "user",
                    Text = initialPayload,
                    ImageBase64 = attachedImageBase64,
                    ImageMimeType = attachedImageMimeType
                }
            };

            int promptTokens = 0;
            int responseTokens = 0;
            long durationMs = 0;
            int totalCreated = 0;
            int totalModified = 0;
            int totalDeleted = 0;
            int totalAttempts = 0;
            int repairAttempts = 0;
            int autoVisualChecksDone = 0;
            var allWarnings = new List<string>();
            var allNotes = new List<string>();
            var addedPreviewGeoms = new List<global::Rhino.Geometry.GeometryBase>();
            var removedPreviewGeoms = new List<global::Rhino.Geometry.GeometryBase>();
            string? finishedSummary = null;
            var finishedNextSteps = new List<string>();
            string? userChoiceJson = null;
            string? handoffJson = null;
            bool anyExecutionAttempted = false;
            RhinoExecutionResult? lastExecResult = null;
            string backupFilePath = string.Empty;
            var savedFilePaths = new List<string>();
            var createdObjectIds = new List<string>();
            string dryRunSummary = string.Empty;
            string? lastLiveScriptJson = null;
            string lastThoughtOrPlan = string.Empty;
            var keyFindings = new List<string>();
            int completedTurns = 0;

            await InvokeOnUiAsync(() =>
            {
                _diffPreview.Clear();
                _diffPreview.SetStatusAura(RhinoDoc.ActiveDoc, "generating", "MANTIS GENERATING...");
                RhinoDoc.ActiveDoc?.Views?.Redraw();
                return true;
            }).ConfigureAwait(false);

            const int MaxTurns = 12;
            try
            {
            for (int turn = 1; turn <= MaxTurns; turn++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                totalAttempts = turn;
                ReportStage($"💭 Step {turn}: Reasoning with {settings.ModelId}...");

                LlmToolTurnResult turnResult;
                var streamBuf = new System.Text.StringBuilder();
                var streamLock = new object();
                DateTime lastStreamFlushUtc = DateTime.MinValue;
                try
                {
                    LlmMessageCompactor.CompactInPlace(messages, keepRecentMessages: 6, maxOldToolJsonChars: 900, compactTriggerChars: 24000);
                    bool hasRecentErr = messages.Count > 0 && messages[messages.Count - 1].ToolResults != null && messages[messages.Count - 1].ToolResults.Any(tr => tr.IsError);
                    string turnEffort = LlmClient.ResolveTurnReasoningEffort(settings.ModelId, turn, hasRecentErr);
                    turnResult = await _llmClient.GenerateToolTurnAsync(
                        apiKey,
                        settings.ModelId,
                        systemPrompt,
                        messages,
                        allTools,
                        TimeSpan.FromSeconds(settings.RequestTimeoutSeconds),
                        cancellationToken,
                        settings.Provider,
                        endpoint,
                        onTextDelta: delta =>
                        {
                            string snapshot = string.Empty;
                            bool shouldFlush = false;
                            lock (streamLock)
                            {
                                streamBuf.Append(delta);
                                if ((DateTime.UtcNow - lastStreamFlushUtc).TotalMilliseconds >= 250)
                                {
                                    lastStreamFlushUtc = DateTime.UtcNow;
                                    snapshot = streamBuf.ToString().Trim();
                                    shouldFlush = !string.IsNullOrWhiteSpace(snapshot);
                                }
                            }
                            if (shouldFlush)
                                ReportStage("🧠 Thought: " + snapshot);
                        },
                        onStatusNotice: msg => ReportStage("⏳ " + msg),
                        reasoningEffortOverride: turnEffort,
                        allowedFunctionNames: allowedFunctionNames).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(turnResult.FallbackNotice))
                    {
                        allNotes.Add(turnResult.FallbackNotice);
                        ReportStage("⚡ " + turnResult.FallbackNotice);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (turn == 1 && !anyExecutionAttempted)
                {
                    // Fallback gracefully to legacy JSON structured-output mode if the provider/proxy rejects tools.
                    PayloadAuditLogger.LogTurnCompletion(
                        "RhinoToolFallback",
                        settings.Provider,
                        settings.ModelId,
                        settings.SendCanvasData,
                        systemPrompt,
                        ex.Message,
                        0,
                        0,
                        0);
                    ReportStage("↩️ Falling back to structured Rhino JSON mode...");
                    return null;
                }

                promptTokens += turnResult.Usage.PromptTokens;
                responseTokens += turnResult.Usage.ResponseTokens;
                durationMs += turnResult.Usage.DurationMs;
                completedTurns = turn;

                if (!string.IsNullOrWhiteSpace(turnResult.Text))
                {
                    lastThoughtOrPlan = turnResult.Text.Trim();
                    if (turnResult.HasToolCalls)
                        ReportStage("🧠 Thought: " + lastThoughtOrPlan);
                }

                messages.Add(new LlmToolTurnMessage
                {
                    Role = "assistant",
                    Text = turnResult.Text,
                    ToolCalls = turnResult.ToolCalls,
                    RawProviderPartsJson = turnResult.RawProviderPartsJson
                });

                if (!turnResult.HasToolCalls)
                {
                    finishedSummary = string.IsNullOrWhiteSpace(turnResult.Text)
                        ? finishedSummary
                        : turnResult.Text;
                    break;
                }

                var toolResults = new List<LlmToolResult>();
                string? turnCapturedImageBase64 = null;
                string? turnImageCaption = null;
                int turnMutatedCount = 0;
                foreach (LlmToolCall call in turnResult.ToolCalls)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string toolName = (call.Name ?? string.Empty).Trim();

                    if (string.Equals(toolName, RhinoToolSchemaFactory.ToolFinishWithResponse, StringComparison.OrdinalIgnoreCase))
                    {
                        finishedSummary = ReadSummaryField(call.ArgumentsJson, turnResult.Text);
                        finishedNextSteps = ReadStringListField(call.ArgumentsJson, "suggestedNextSteps");
                        toolResults.Add(new LlmToolResult
                        {
                            CallId = call.Id,
                            ToolName = toolName,
                            ResultJson = JsonSerializer.Serialize(new { ok = true }),
                            IsError = false
                        });
                    }
                    else if (string.Equals(toolName, RhinoToolSchemaFactory.ToolAskUserOptions, StringComparison.OrdinalIgnoreCase))
                    {
                        userChoiceJson = call.ArgumentsJson;
                        finishedSummary = FormatUserOptionsAsMarkdown(call.ArgumentsJson, turnResult.Text);
                        toolResults.Add(new LlmToolResult
                        {
                            CallId = call.Id,
                            ToolName = toolName,
                            ResultJson = JsonSerializer.Serialize(new { ok = true }),
                            IsError = false
                        });
                    }
                    else if (string.Equals(toolName, RhinoToolSchemaFactory.ToolHandoffToArchie, StringComparison.OrdinalIgnoreCase))
                    {
                        handoffJson = call.ArgumentsJson;
                        finishedSummary = FormatBridgeHandoffSummary(call.ArgumentsJson, turnResult.Text);
                        toolResults.Add(new LlmToolResult
                        {
                            CallId = call.Id,
                            ToolName = toolName,
                            ResultJson = JsonSerializer.Serialize(new { ok = true, handedOffTo = "archie" }),
                            IsError = false
                        });
                    }
                    else if (string.Equals(toolName, RhinoToolSchemaFactory.ToolInspectRhinoSelection, StringComparison.OrdinalIgnoreCase))
                    {
                        bool includeNearby = true;
                        double margin = 0.5;
                        string? layerFilter = null;
                        int maxNearby = 60;

                        try
                        {
                            if (!string.IsNullOrWhiteSpace(call.ArgumentsJson))
                            {
                                using JsonDocument argsDoc = JsonDocument.Parse(call.ArgumentsJson);
                                JsonElement root = argsDoc.RootElement;
                                if (root.TryGetProperty("includeNearby", out JsonElement incEl) &&
                                    (incEl.ValueKind == JsonValueKind.True || incEl.ValueKind == JsonValueKind.False))
                                {
                                    includeNearby = incEl.GetBoolean();
                                }
                                if (root.TryGetProperty("margin", out JsonElement mEl) && mEl.TryGetDouble(out double parsedMargin))
                                {
                                    margin = parsedMargin;
                                }
                                if (root.TryGetProperty("layerFilter", out JsonElement lfEl) && lfEl.ValueKind == JsonValueKind.String)
                                {
                                    layerFilter = lfEl.GetString();
                                }
                                if (root.TryGetProperty("maxNearby", out JsonElement mnEl) && mnEl.TryGetInt32(out int parsedMax))
                                {
                                    maxNearby = parsedMax;
                                }
                            }
                        }
                        catch
                        {
                            // Use defaults if optional arguments fail to parse.
                        }

                        ReportStage("🔎 Inspecting selected Rhino geometry & nearby intersecting objects...");
                        string selJson = await InvokeOnUiAsync(() =>
                            RhinoSpatialInspector.InspectSelectionAndNearbyJson(
                                RhinoDoc.ActiveDoc,
                                includeNearby,
                                margin,
                                layerFilter,
                                maxNearby)).ConfigureAwait(false);

                        toolResults.Add(new LlmToolResult
                        {
                            CallId = call.Id,
                            ToolName = toolName,
                            ResultJson = selJson,
                            IsError = false
                        });
                    }
                    else if (string.Equals(toolName, RhinoToolSchemaFactory.ToolRunRhinoPython, StringComparison.OrdinalIgnoreCase))
                    {
                        anyExecutionAttempted = true;
                        string code = string.Empty;
                        string scriptPath = string.Empty;
                        var patchOps = new List<ScriptPatchOp>();
                        string description = "RhinoCommon geometry edit";
                        bool rollbackOnInvalid = true;

                        try
                        {
                            if (!string.IsNullOrWhiteSpace(call.ArgumentsJson))
                            {
                                using JsonDocument argsDoc = JsonDocument.Parse(call.ArgumentsJson);
                                JsonElement root = argsDoc.RootElement;
                                if (root.TryGetProperty("code", out JsonElement codeEl) && codeEl.ValueKind == JsonValueKind.String)
                                {
                                    code = codeEl.GetString() ?? string.Empty;
                                }
                                if (root.TryGetProperty("scriptPath", out JsonElement spEl) && spEl.ValueKind == JsonValueKind.String)
                                {
                                    scriptPath = spEl.GetString() ?? string.Empty;
                                }
                                if (root.TryGetProperty("patches", out JsonElement patchesEl) && patchesEl.ValueKind == JsonValueKind.Array)
                                {
                                    foreach (JsonElement pEl in patchesEl.EnumerateArray())
                                    {
                                        if (pEl.ValueKind != JsonValueKind.Object) continue;
                                        string oldTxt = pEl.TryGetProperty("oldText", out JsonElement ot) && ot.ValueKind == JsonValueKind.String ? (ot.GetString() ?? "")
                                            : (pEl.TryGetProperty("old", out JsonElement o2) && o2.ValueKind == JsonValueKind.String ? (o2.GetString() ?? "") : "");
                                        string newTxt = pEl.TryGetProperty("newText", out JsonElement nt) && nt.ValueKind == JsonValueKind.String ? (nt.GetString() ?? "")
                                            : (pEl.TryGetProperty("new", out JsonElement n2) && n2.ValueKind == JsonValueKind.String ? (n2.GetString() ?? "") : "");
                                        if (!string.IsNullOrEmpty(oldTxt))
                                            patchOps.Add(new ScriptPatchOp { OldText = oldTxt, NewText = newTxt });
                                    }
                                }
                                if (root.TryGetProperty("description", out JsonElement descEl) && descEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(descEl.GetString()))
                                {
                                    description = descEl.GetString()!;
                                }
                                if (root.TryGetProperty("rollbackOnInvalidGeometry", out JsonElement rbEl) &&
                                    (rbEl.ValueKind == JsonValueKind.True || rbEl.ValueKind == JsonValueKind.False))
                                {
                                    rollbackOnInvalid = rbEl.GetBoolean();
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            toolResults.Add(new LlmToolResult
                            {
                                CallId = call.Id,
                                ToolName = toolName,
                                ResultJson = JsonSerializer.Serialize(new { ok = false, error = "Invalid run_rhino_python arguments: " + ex.Message }),
                                IsError = true
                            });
                            continue;
                        }

                        string savedScriptPath = scriptPath.Trim();
                        if (string.IsNullOrWhiteSpace(code) && !string.IsNullOrWhiteSpace(savedScriptPath))
                        {
                            if (!ScriptScratchpadHelper.TryApplyPatches(savedScriptPath, patchOps, out code, out string patchErr))
                            {
                                toolResults.Add(new LlmToolResult
                                {
                                    CallId = call.Id,
                                    ToolName = toolName,
                                    ResultJson = JsonSerializer.Serialize(new { ok = false, scriptPath = savedScriptPath, error = patchErr }),
                                    IsError = true
                                });
                                continue;
                            }
                        }
                        else if (!string.IsNullOrWhiteSpace(code))
                        {
                            savedScriptPath = ScriptScratchpadHelper.SaveScript(code, "rhino_py", ".py");
                        }
                        else
                        {
                            toolResults.Add(new LlmToolResult
                            {
                                CallId = call.Id,
                                ToolName = toolName,
                                ResultJson = JsonSerializer.Serialize(new { ok = false, error = "Provide either 'code' or 'scriptPath'." }),
                                IsError = true
                            });
                            continue;
                        }

                        ReportStage(isBridgeRead
                            ? $"🐍 Running Bridge Read script (undo-guarded): {description}..."
                            : $"🐍 Running RhinoCommon script: {description}...");
                        (RhinoPythonRunResult pyRes, string? autoBak) = await InvokeOnUiAsync(() =>
                        {
                            (RhinoPythonRunResult r, string? bak) inner = RhinoCommandScope.ExecuteInRhinoCommand(liveDoc =>
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                string? bak = !isBridgeRead && string.IsNullOrWhiteSpace(backupFilePath) && liveDoc != null
                                    ? RhinoActionExecutor.TryCreateAutoBackup3dm(liveDoc)
                                    : null;
                                RhinoPythonRunResult r = RhinoPythonScriptRunner.Execute(liveDoc, code, description, rollbackOnInvalid);
                                return (r, bak);
                            });

                            if (isBridgeRead &&
                                inner.r.CreatedCount + inner.r.ModifiedCount + inner.r.DeletedCount > 0)
                            {
                                RhinoDoc? activeDoc = RhinoDoc.ActiveDoc;
                                if (activeDoc != null && activeDoc.Undo())
                                {
                                    inner.r.CreatedCount = 0;
                                    inner.r.ModifiedCount = 0;
                                    inner.r.DeletedCount = 0;
                                    inner.r.CreatedIds.Clear();
                                    inner.r.AddedPreviewGeometry.Clear();
                                    inner.r.RemovedPreviewGeometry.Clear();
                                    inner.r.Stdout = string.IsNullOrWhiteSpace(inner.r.Stdout)
                                        ? "[Bridge Read Guard] Automatically rolled back accidental RhinoDoc edits (disk exports preserved)."
                                        : inner.r.Stdout + "\n[Bridge Read Guard] Automatically rolled back accidental RhinoDoc edits (disk exports preserved).";
                                }
                            }

                            return inner;
                        }).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(autoBak))
                        {
                            backupFilePath = autoBak!;
                        }

                        if (pyRes.Ok)
                        {
                            totalCreated += pyRes.CreatedCount;
                            totalModified += pyRes.ModifiedCount;
                            totalDeleted += pyRes.DeletedCount;
                            turnMutatedCount += pyRes.CreatedCount + pyRes.ModifiedCount + pyRes.DeletedCount;
                            foreach (Guid cid in pyRes.CreatedIds)
                            {
                                string s = cid.ToString();
                                if (createdObjectIds.Count < 30 && !createdObjectIds.Contains(s)) createdObjectIds.Add(s);
                            }
                            if (pyRes.AddedPreviewGeometry.Count > 0) addedPreviewGeoms.AddRange(pyRes.AddedPreviewGeometry);
                            if (pyRes.RemovedPreviewGeometry.Count > 0) removedPreviewGeoms.AddRange(pyRes.RemovedPreviewGeometry);
                            if (!string.IsNullOrWhiteSpace(description))
                            {
                                allNotes.Add($"{description} (created={pyRes.CreatedCount}, modified={pyRes.ModifiedCount}, deleted={pyRes.DeletedCount})");
                            }
                        }
                        else if (!string.IsNullOrWhiteSpace(pyRes.Error))
                        {
                            allWarnings.Add("Python script error: " + pyRes.Error);
                        }

                        toolResults.Add(new LlmToolResult
                        {
                            CallId = call.Id,
                            ToolName = toolName,
                            ResultJson = JsonSerializer.Serialize(new
                            {
                                ok = pyRes.Ok,
                                scriptPath = savedScriptPath,
                                rolledBack = pyRes.RolledBack,
                                error = pyRes.Error,
                                stdout = pyRes.Stdout,
                                created = pyRes.CreatedCount,
                                modified = pyRes.ModifiedCount,
                                deleted = pyRes.DeletedCount,
                                createdIds = pyRes.CreatedIds.Take(40).Select(id => id.ToString()).ToList(),
                                invalidGeometryCount = pyRes.InvalidGeometryCount,
                                openBrepCount = pyRes.OpenBrepCount
                            }),
                            IsError = !pyRes.Ok
                        });
                    }
                    else if (string.Equals(toolName, RhinoToolSchemaFactory.ToolSaveLiveScript, StringComparison.OrdinalIgnoreCase))
                    {
                        LiveScriptDefinition? lsDef = null;
                        string parseErr = string.Empty;
                        try
                        {
                            if (!string.IsNullOrWhiteSpace(call.ArgumentsJson))
                            {
                                lsDef = JsonSerializer.Deserialize<LiveScriptDefinition>(
                                    call.ArgumentsJson,
                                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                            }
                        }
                        catch (Exception ex)
                        {
                            parseErr = ex.Message;
                        }

                        if (lsDef == null || string.IsNullOrWhiteSpace(lsDef.Code))
                        {
                            toolResults.Add(new LlmToolResult
                            {
                                CallId = call.Id,
                                ToolName = toolName,
                                ResultJson = JsonSerializer.Serialize(new { ok = false, error = "Invalid save_live_script arguments: " + (string.IsNullOrWhiteSpace(parseErr) ? "code is required." : parseErr) }),
                                IsError = true
                            });
                            continue;
                        }

                        ReportStage($"🎛️ Building Live Script '{lsDef.Title}'...");
                        (LiveScriptRunResult lsRes, string? autoBak) = await InvokeInCommandOnUiAsync(liveDoc =>
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            string? bak = string.IsNullOrWhiteSpace(backupFilePath) && liveDoc != null
                                ? RhinoActionExecutor.TryCreateAutoBackup3dm(liveDoc)
                                : null;
                            LiveScriptRunResult r = RhinoLiveScriptManager.SaveAndRun(liveDoc, lsDef);
                            return (r, bak);
                        }).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(autoBak)) backupFilePath = autoBak!;

                        if (lsRes.Ok && lsRes.Definition != null)
                        {
                            lastLiveScriptJson = LiveScriptCodec.Serialize(lsRes.Definition);
                            totalCreated += lsRes.CreatedCount;
                            turnMutatedCount += Math.Max(1, lsRes.CreatedCount);
                            allNotes.Add($"Live Script '{lsRes.Definition.Title}' (id={lsRes.Definition.Id}, objects={lsRes.CreatedCount}, sliders={lsRes.Definition.Params?.Count ?? 0})");
                        }
                        else if (!string.IsNullOrWhiteSpace(lsRes.Error))
                        {
                            allWarnings.Add("Live Script error: " + lsRes.Error);
                        }

                        toolResults.Add(new LlmToolResult
                        {
                            CallId = call.Id,
                            ToolName = toolName,
                            ResultJson = JsonSerializer.Serialize(new
                            {
                                ok = lsRes.Ok,
                                id = lsRes.Definition?.Id ?? string.Empty,
                                title = lsRes.Definition?.Title ?? lsDef.Title,
                                created = lsRes.CreatedCount,
                                sliders = lsRes.Definition?.Params?.Count ?? 0,
                                stdout = lsRes.Stdout,
                                error = lsRes.Error
                            }),
                            IsError = !lsRes.Ok
                        });
                    }
                    else if (string.Equals(toolName, RhinoToolSchemaFactory.ToolBakeGrasshopperToRhino, StringComparison.OrdinalIgnoreCase))
                    {
                        anyExecutionAttempted = true;
                        string scope = "selected";
                        string? targetLayer = null;
                        string? bimCategory = null;
                        bool autoLayer = true;
                        try
                        {
                            if (!string.IsNullOrWhiteSpace(call.ArgumentsJson))
                            {
                                using JsonDocument argsDoc = JsonDocument.Parse(call.ArgumentsJson);
                                JsonElement root = argsDoc.RootElement;
                                if (root.TryGetProperty("scope", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.String) scope = sEl.GetString() ?? "selected";
                                if (root.TryGetProperty("layer", out JsonElement lEl) && lEl.ValueKind == JsonValueKind.String) targetLayer = lEl.GetString();
                                if (root.TryGetProperty("bimCategory", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.String) bimCategory = cEl.GetString();
                                if (root.TryGetProperty("autoLayer", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.False) autoLayer = false;
                            }
                        }
                        catch { }

                        if (!(CopilotHostRegistry.GrasshopperBridge is IGrasshopperBakeBridge bakeBridge))
                        {
                            toolResults.Add(new LlmToolResult
                            {
                                CallId = call.Id,
                                ToolName = toolName,
                                ResultJson = JsonSerializer.Serialize(new { ok = false, error = "Grasshopper Bake bridge is unavailable. Open Grasshopper first." }),
                                IsError = true
                            });
                            continue;
                        }

                        ReportStage($"🧱 Baking Grasshopper ({scope}) to Rhino...");
                        GhBakeResult bakeRes = bakeBridge.BakeToRhino(scope, targetLayer, bimCategory, autoLayer);
                        if (bakeRes.Ok)
                        {
                            totalCreated += bakeRes.BakedCount;
                            turnMutatedCount += bakeRes.BakedCount;
                            if (bakeRes.BakedObjectIds != null && bakeRes.BakedObjectIds.Count > 0)
                            {
                                createdObjectIds.AddRange(bakeRes.BakedObjectIds);
                            }
                            allNotes.Add(bakeRes.Summary);
                        }
                        else if (!string.IsNullOrWhiteSpace(bakeRes.Summary))
                        {
                            allWarnings.Add(bakeRes.Summary);
                        }

                        toolResults.Add(new LlmToolResult
                        {
                            CallId = call.Id,
                            ToolName = toolName,
                            ResultJson = JsonSerializer.Serialize(bakeRes),
                            IsError = !bakeRes.Ok
                        });
                    }
                    else if (string.Equals(toolName, RhinoToolSchemaFactory.ToolCleanupRhinoModel, StringComparison.OrdinalIgnoreCase))
                    {
                        bool applyFixes = false;
                        bool remDup = true, remSliver = true, healOpen = false, autoLayer = true, purgeEmpty = true;
                        try
                        {
                            if (!string.IsNullOrWhiteSpace(call.ArgumentsJson))
                            {
                                using JsonDocument argsDoc = JsonDocument.Parse(call.ArgumentsJson);
                                JsonElement root = argsDoc.RootElement;
                                if (root.TryGetProperty("applyFixes", out JsonElement aEl)) applyFixes = aEl.ValueKind == JsonValueKind.True;
                                if (root.TryGetProperty("removeDuplicates", out JsonElement dEl)) remDup = dEl.ValueKind != JsonValueKind.False;
                                if (root.TryGetProperty("removeSlivers", out JsonElement sEl)) remSliver = sEl.ValueKind != JsonValueKind.False;
                                if (root.TryGetProperty("healOpenBreps", out JsonElement hEl)) healOpen = hEl.ValueKind == JsonValueKind.True;
                                if (root.TryGetProperty("autoLayerDefaults", out JsonElement lEl)) autoLayer = lEl.ValueKind != JsonValueKind.False;
                                if (root.TryGetProperty("purgeEmptyLayers", out JsonElement pEl)) purgeEmpty = pEl.ValueKind != JsonValueKind.False;
                            }
                        }
                        catch { }

                        if (applyFixes) anyExecutionAttempted = true;
                        ReportStage(applyFixes ? "🧹 Cleaning messy Rhino model..." : "🔎 Auditing Rhino model for cleanup issues...");
                        RhinoCleanupReport cleanReport = applyFixes
                            ? await InvokeInCommandOnUiAsync(liveDoc =>
                                RhinoModelCleanupService.AuditOrClean(
                                    liveDoc, applyFixes, remDup, remSliver, healOpen, autoLayer, purgeEmpty)).ConfigureAwait(false)
                            : await InvokeOnUiAsync(() =>
                                RhinoModelCleanupService.AuditOrClean(
                                    RhinoDoc.ActiveDoc, applyFixes, remDup, remSliver, healOpen, autoLayer, purgeEmpty)).ConfigureAwait(false);

                        if (string.IsNullOrWhiteSpace(backupFilePath) && !string.IsNullOrWhiteSpace(cleanReport.BackupFilePath))
                        {
                            backupFilePath = cleanReport.BackupFilePath;
                        }
                        if (applyFixes && cleanReport.FixedCount > 0)
                        {
                            totalModified += cleanReport.FixedCount;
                            turnMutatedCount += cleanReport.FixedCount;
                            allNotes.Add(cleanReport.Summary);
                        }

                        toolResults.Add(new LlmToolResult
                        {
                            CallId = call.Id,
                            ToolName = toolName,
                            ResultJson = JsonSerializer.Serialize(cleanReport),
                            IsError = !cleanReport.Ok
                        });
                    }
                    else if (string.Equals(toolName, RhinoToolSchemaFactory.ToolOrganizeGrasshopperCanvas, StringComparison.OrdinalIgnoreCase))
                    {
                        string orgAction = "group";
                        string orgName = string.Empty;
                        try
                        {
                            if (!string.IsNullOrWhiteSpace(call.ArgumentsJson))
                            {
                                using JsonDocument argsDoc = JsonDocument.Parse(call.ArgumentsJson);
                                JsonElement root = argsDoc.RootElement;
                                if (root.TryGetProperty("action", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.String) orgAction = aEl.GetString() ?? "group";
                                if (root.TryGetProperty("name", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String) orgName = nEl.GetString() ?? string.Empty;
                            }
                        }
                        catch { }

                        if (!(CopilotHostRegistry.GrasshopperBridge is IGrasshopperCanvasOrganizerBridge orgBridge))
                        {
                            toolResults.Add(new LlmToolResult
                            {
                                CallId = call.Id,
                                ToolName = toolName,
                                ResultJson = JsonSerializer.Serialize(new { ok = false, error = "Grasshopper canvas organizer bridge is unavailable. Open Grasshopper first." }),
                                IsError = true
                            });
                            continue;
                        }

                        ReportStage($"🗂️ Organizing Grasshopper canvas ({orgAction})...");
                        GhOrganizeResult orgRes = (string.Equals(orgAction, "lock", StringComparison.OrdinalIgnoreCase) ||
                                                   string.Equals(orgAction, "zone", StringComparison.OrdinalIgnoreCase))
                            ? orgBridge.CreateCanvasZoneOrLock(orgAction, orgName)
                            : orgBridge.OrganizeAndGroupCanvas(true);

                        if (orgRes.Ok && !string.IsNullOrWhiteSpace(orgRes.Summary))
                        {
                            allNotes.Add(orgRes.Summary);
                        }

                        toolResults.Add(new LlmToolResult
                        {
                            CallId = call.Id,
                            ToolName = toolName,
                            ResultJson = JsonSerializer.Serialize(orgRes),
                            IsError = !orgRes.Ok
                        });
                    }
                    else if (string.Equals(toolName, RhinoToolSchemaFactory.ToolNavigateGrasshopperCanvas, StringComparison.OrdinalIgnoreCase))
                    {
                        string navAction = "inspect";
                        string query = string.Empty;
                        string targetGuid = string.Empty;
                        bool selectObj = true;
                        float? zoomVal = null;
                        try
                        {
                            if (!string.IsNullOrWhiteSpace(call.ArgumentsJson))
                            {
                                using JsonDocument argsDoc = JsonDocument.Parse(call.ArgumentsJson);
                                JsonElement root = argsDoc.RootElement;
                                if (root.TryGetProperty("action", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.String) navAction = aEl.GetString() ?? "inspect";
                                if (root.TryGetProperty("query", out JsonElement qEl) && qEl.ValueKind == JsonValueKind.String) query = qEl.GetString() ?? string.Empty;
                                if (root.TryGetProperty("guid", out JsonElement gEl) && gEl.ValueKind == JsonValueKind.String) targetGuid = gEl.GetString() ?? string.Empty;
                                if (root.TryGetProperty("select", out JsonElement sEl)) selectObj = sEl.ValueKind != JsonValueKind.False;
                                if (root.TryGetProperty("zoom", out JsonElement zEl) && zEl.ValueKind == JsonValueKind.Number && zEl.TryGetSingle(out float zf)) zoomVal = zf;
                            }
                        }
                        catch { }

                        if (!(CopilotHostRegistry.GrasshopperBridge is IGrasshopperNavigatorBridge navBridge))
                        {
                            toolResults.Add(new LlmToolResult
                            {
                                CallId = call.Id,
                                ToolName = toolName,
                                ResultJson = JsonSerializer.Serialize(new { ok = false, error = "Grasshopper navigator bridge is unavailable. Open Grasshopper first." }),
                                IsError = true
                            });
                            continue;
                        }

                        if (string.Equals(navAction, "focus", StringComparison.OrdinalIgnoreCase))
                        {
                            if (learnMode)
                            {
                                toolResults.Add(new LlmToolResult
                                {
                                    CallId = call.Id,
                                    ToolName = toolName,
                                    ResultJson = JsonSerializer.Serialize(new { ok = false, error = "Read-only Learn Mode only permits navigate_grasshopper_canvas(action='inspect')." }),
                                    IsError = true
                                });
                                continue;
                            }
                            GhCanvasMapResult? lookupMap = null;
                            if (string.IsNullOrWhiteSpace(targetGuid) && !string.IsNullOrWhiteSpace(query))
                            {
                                lookupMap = navBridge.InspectCanvasNavigation(query);
                                string qLower = query.Trim().ToLowerInvariant();
                                targetGuid = lookupMap.Groups?.FirstOrDefault(g =>
                                        !string.IsNullOrWhiteSpace(g.InstanceGuid) &&
                                        (g.Name ?? string.Empty).IndexOf(qLower, StringComparison.OrdinalIgnoreCase) >= 0)?.InstanceGuid
                                    ?? lookupMap.Matches?.FirstOrDefault(m => !string.IsNullOrWhiteSpace(m.InstanceGuid))?.InstanceGuid
                                    ?? lookupMap.Doors?.FirstOrDefault(d =>
                                        !string.IsNullOrWhiteSpace(d.ToGuid) &&
                                        (d.Name ?? string.Empty).IndexOf(qLower, StringComparison.OrdinalIgnoreCase) >= 0)?.ToGuid
                                    ?? lookupMap.Groups?.FirstOrDefault(g => !string.IsNullOrWhiteSpace(g.InstanceGuid))?.InstanceGuid
                                    ?? string.Empty;
                            }

                            if (string.IsNullOrWhiteSpace(targetGuid))
                            {
                                toolResults.Add(new LlmToolResult
                                {
                                    CallId = call.Id,
                                    ToolName = toolName,
                                    ResultJson = JsonSerializer.Serialize(new { ok = false, error = "No matching Grasshopper group, door, or component found.", map = lookupMap }),
                                    IsError = true
                                });
                                continue;
                            }

                            ReportStage($"🧭 Focusing Grasshopper canvas object ({targetGuid})...");
                            bool focused = navBridge.FocusCanvasObject(targetGuid, out string focusStatus, selectObj, zoomVal);
                            if (focused) allNotes.Add(focusStatus);
                            toolResults.Add(new LlmToolResult
                            {
                                CallId = call.Id,
                                ToolName = toolName,
                                ResultJson = JsonSerializer.Serialize(new { ok = focused, status = focusStatus, guid = targetGuid }),
                                IsError = !focused
                            });
                        }
                        else
                        {
                            ReportStage("🗺️ Mapping Grasshopper canvas groups, doors & components...");
                            GhCanvasMapResult mapRes = navBridge.InspectCanvasNavigation(query);
                            toolResults.Add(new LlmToolResult
                            {
                                CallId = call.Id,
                                ToolName = toolName,
                                ResultJson = JsonSerializer.Serialize(mapRes),
                                IsError = !mapRes.Ok
                            });
                        }
                    }
                    else if (string.Equals(toolName, RhinoToolSchemaFactory.ToolCaptureRhinoViewport, StringComparison.OrdinalIgnoreCase))
                    {
                        string? reqView = null;
                        string? reqZoom = null;
                        string? reqMode = "current";
                        var reqObjectIds = new List<string>();
                        bool hideGrid = false;
                        int reqWidth = 768;
                        try
                        {
                            if (!string.IsNullOrWhiteSpace(call.ArgumentsJson))
                            {
                                using JsonDocument argsDoc = JsonDocument.Parse(call.ArgumentsJson);
                                JsonElement root = argsDoc.RootElement;
                                if (root.TryGetProperty("viewName", out JsonElement vEl) && vEl.ValueKind == JsonValueKind.String) reqView = vEl.GetString();
                                if (root.TryGetProperty("zoomTarget", out JsonElement zEl) && zEl.ValueKind == JsonValueKind.String) reqZoom = zEl.GetString();
                                if (root.TryGetProperty("mode", out JsonElement mEl) && mEl.ValueKind == JsonValueKind.String) reqMode = mEl.GetString();
                                if (root.TryGetProperty("hideGrid", out JsonElement hEl) && (hEl.ValueKind == JsonValueKind.True || hEl.ValueKind == JsonValueKind.False)) hideGrid = hEl.GetBoolean();
                                if (root.TryGetProperty("width", out JsonElement wEl) && wEl.TryGetInt32(out int parsedW)) reqWidth = parsedW;
                                if (root.TryGetProperty("objectIds", out JsonElement idsEl) && idsEl.ValueKind == JsonValueKind.Array)
                                {
                                    foreach (JsonElement idItem in idsEl.EnumerateArray())
                                    {
                                        if (idItem.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(idItem.GetString()))
                                            reqObjectIds.Add(idItem.GetString()!);
                                    }
                                }
                            }
                        }
                        catch { }

                        ReportStage($"👁️ Capturing Rhino viewport ({reqMode ?? "current"}) for visual verification...");
                        (string? imgB64, string vName, string dispMode, string camSum) = await InvokeOnUiAsync(() =>
                            RhinoViewportInspector.CaptureViewportForVerification(
                                reqView,
                                reqZoom,
                                reqWidth,
                                reqMode,
                                reqObjectIds.Count > 0 ? reqObjectIds : null,
                                hideGrid)).ConfigureAwait(false);

                        bool gotImg = !string.IsNullOrWhiteSpace(imgB64);
                        string savedCapturePath = string.Empty;
                        if (gotImg)
                        {
                            turnCapturedImageBase64 = imgB64;
                            turnImageCaption = $"Live Rhino viewport render ({vName}, {dispMode}, mode={reqMode ?? "current"}). Inspect visually before finishing.";
                            if (docWorkspace != null)
                            {
                                try
                                {
                                    byte[] pngBytes = Convert.FromBase64String(imgB64!);
                                    string fname = $"rhino-view-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}.png";
                                    savedCapturePath = DocumentWorkspaceStore.SaveBinaryArtifact(docWorkspace, "captures", fname, pngBytes);
                                }
                                catch { }
                            }
                        }

                        toolResults.Add(new LlmToolResult
                        {
                            CallId = call.Id,
                            ToolName = toolName,
                            ResultJson = JsonSerializer.Serialize(new
                            {
                                ok = gotImg,
                                viewName = vName,
                                displayMode = dispMode,
                                mode = reqMode ?? "current",
                                camera = camSum,
                                imageAttached = gotImg,
                                savedPath = savedCapturePath
                            }),
                            IsError = !gotImg
                        });
                    }
                    else if (string.Equals(toolName, RhinoToolSchemaFactory.ToolCaptureGrasshopperCanvas, StringComparison.OrdinalIgnoreCase))
                    {
                        string ghScope = "extents";
                        int ghWidth = 1024;
                        var nodeGuids = new List<string>();
                        try
                        {
                            if (!string.IsNullOrWhiteSpace(call.ArgumentsJson))
                            {
                                using JsonDocument argsDoc = JsonDocument.Parse(call.ArgumentsJson);
                                JsonElement root = argsDoc.RootElement;
                                if (root.TryGetProperty("scope", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.String) ghScope = sEl.GetString() ?? "extents";
                                if (root.TryGetProperty("width", out JsonElement wEl) && wEl.TryGetInt32(out int pw)) ghWidth = pw;
                                if (root.TryGetProperty("nodeGuids", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.Array)
                                {
                                    foreach (JsonElement item in nEl.EnumerateArray())
                                    {
                                        if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                                            nodeGuids.Add(item.GetString()!);
                                    }
                                }
                            }
                        }
                        catch { }

                        if (!(CopilotHostRegistry.GrasshopperBridge is IGrasshopperCanvasCaptureBridge ghCapBridge))
                        {
                            toolResults.Add(new LlmToolResult
                            {
                                CallId = call.Id,
                                ToolName = toolName,
                                ResultJson = JsonSerializer.Serialize(new { ok = false, error = "Grasshopper canvas capture bridge is unavailable. Open Grasshopper first." }),
                                IsError = true
                            });
                            continue;
                        }

                        ReportStage($"🖼️ Capturing Grasshopper canvas ({ghScope})...");
                        GhCanvasCaptureResult capRes = ghCapBridge.CaptureGrasshopperCanvas(ghScope, nodeGuids.Count > 0 ? nodeGuids : null, ghWidth);
                        if (capRes.Ok && !string.IsNullOrWhiteSpace(capRes.Base64Png))
                        {
                            turnCapturedImageBase64 = capRes.Base64Png;
                            turnImageCaption = capRes.Summary;
                            if (docWorkspace != null)
                            {
                                try
                                {
                                    byte[] pngBytes = Convert.FromBase64String(capRes.Base64Png);
                                    string fname = $"gh-canvas-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}.png";
                                    capRes.SavedPath = DocumentWorkspaceStore.SaveBinaryArtifact(docWorkspace, "captures", fname, pngBytes);
                                }
                                catch { }
                            }
                        }

                        toolResults.Add(new LlmToolResult
                        {
                            CallId = call.Id,
                            ToolName = toolName,
                            ResultJson = JsonSerializer.Serialize(new
                            {
                                ok = capRes.Ok,
                                documentName = capRes.DocumentName,
                                scope = capRes.Scope,
                                width = capRes.Width,
                                height = capRes.Height,
                                summary = capRes.Summary,
                                savedPath = capRes.SavedPath,
                                error = capRes.Error,
                                imageAttached = capRes.Ok && !string.IsNullOrWhiteSpace(capRes.Base64Png)
                            }),
                            IsError = !capRes.Ok
                        });
                    }
                    else if (string.Equals(toolName, RhinoToolSchemaFactory.ToolInspectBimSyncState, StringComparison.OrdinalIgnoreCase))
                    {
                        bool selOnly = false;
                        bool stampBase = false;
                        try
                        {
                            if (!string.IsNullOrWhiteSpace(call.ArgumentsJson))
                            {
                                using JsonDocument argsDoc = JsonDocument.Parse(call.ArgumentsJson);
                                JsonElement root = argsDoc.RootElement;
                                if (root.TryGetProperty("selectionOnly", out JsonElement sEl) &&
                                    (sEl.ValueKind == JsonValueKind.True || sEl.ValueKind == JsonValueKind.False))
                                    selOnly = sEl.GetBoolean();
                                if (root.TryGetProperty("stampBaseline", out JsonElement stEl) &&
                                    (stEl.ValueKind == JsonValueKind.True || stEl.ValueKind == JsonValueKind.False))
                                    stampBase = stEl.GetBoolean();
                            }
                        }
                        catch { }

                        ReportStage(stampBase ? "🏷️ Stamping BIM round-trip sync baseline..." : "🔄 Inspecting BIM round-trip sync metadata & drift...");
                        string syncJson = stampBase
                            ? await InvokeInCommandOnUiAsync(liveDoc =>
                                RhinoBimSyncInspector.InspectOrStampJson(liveDoc, selOnly, stampBase)).ConfigureAwait(false)
                            : await InvokeOnUiAsync(() =>
                                RhinoBimSyncInspector.InspectOrStampJson(RhinoDoc.ActiveDoc, selOnly, stampBase)).ConfigureAwait(false);

                        toolResults.Add(new LlmToolResult
                        {
                            CallId = call.Id,
                            ToolName = toolName,
                            ResultJson = syncJson,
                            IsError = false
                        });
                    }
                    else if (string.Equals(toolName, RhinoToolSchemaFactory.ToolLookupRhinoApi, StringComparison.OrdinalIgnoreCase))
                    {
                        string query = string.Empty;
                        try
                        {
                            if (!string.IsNullOrWhiteSpace(call.ArgumentsJson))
                            {
                                using JsonDocument argsDoc = JsonDocument.Parse(call.ArgumentsJson);
                                if (argsDoc.RootElement.TryGetProperty("query", out JsonElement qEl) && qEl.ValueKind == JsonValueKind.String)
                                    query = qEl.GetString() ?? string.Empty;
                            }
                        }
                        catch { }

                        ReportStage($"📚 Reflecting RhinoCommon API: {query}...");
                        string sigs = DotNetApiReflector.LookupSymbols(query, new[] { "RhinoCommon", "Grasshopper" });
                        toolResults.Add(new LlmToolResult
                        {
                            CallId = call.Id,
                            ToolName = toolName,
                            ResultJson = JsonSerializer.Serialize(new
                            {
                                ok = !sigs.StartsWith("No loaded public", StringComparison.OrdinalIgnoreCase),
                                query,
                                signatures = sigs
                            }),
                            IsError = false
                        });
                    }
                    else if (string.Equals(toolName, RhinoToolSchemaFactory.ToolReadKnowledgeSkill, StringComparison.OrdinalIgnoreCase))
                    {
                        string slugOrId = string.Empty;
                        string? relFile = null;
                        try
                        {
                            if (!string.IsNullOrWhiteSpace(call.ArgumentsJson))
                            {
                                using JsonDocument argsDoc = JsonDocument.Parse(call.ArgumentsJson);
                                JsonElement root = argsDoc.RootElement;
                                if (root.TryGetProperty("slugOrId", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.String) slugOrId = sEl.GetString() ?? string.Empty;
                                else if (root.TryGetProperty("slug", out JsonElement s2El) && s2El.ValueKind == JsonValueKind.String) slugOrId = s2El.GetString() ?? string.Empty;
                                if (root.TryGetProperty("filePath", out JsonElement fEl) && fEl.ValueKind == JsonValueKind.String) relFile = fEl.GetString();
                            }
                        }
                        catch { }

                        ReportStage($"📖 Reading Knowledge skill '{slugOrId}'...");
                        if (string.Equals(slugOrId.Trim(), "user-preferences", StringComparison.OrdinalIgnoreCase))
                        {
                            string prefsMd = UserPreferencesSkillStore.LoadMarkdown();
                            toolResults.Add(new LlmToolResult
                            {
                                CallId = call.Id,
                                ToolName = toolName,
                                ResultJson = JsonSerializer.Serialize(new
                                {
                                    ok = true,
                                    slug = "user-preferences",
                                    path = "SKILL.md",
                                    content = string.IsNullOrWhiteSpace(prefsMd)
                                        ? UserPreferencesSkillStore.BuildDefaultTemplate()
                                        : prefsMd
                                }),
                                IsError = false
                            });
                        }
                        else
                        {
                            RhinoSkillReadResult skillRes = RhinoKnowledgePack.ReadSkillFile(slugOrId, relFile);
                            toolResults.Add(new LlmToolResult
                            {
                                CallId = call.Id,
                                ToolName = toolName,
                                ResultJson = JsonSerializer.Serialize(skillRes),
                                IsError = !skillRes.Ok
                            });
                        }
                    }
                    else if (string.Equals(toolName, RhinoToolSchemaFactory.ToolBuildFromImageSpec, StringComparison.OrdinalIgnoreCase))
                    {
                        if (learnMode)
                        {
                            toolResults.Add(new LlmToolResult
                            {
                                CallId = call.Id,
                                ToolName = toolName,
                                ResultJson = JsonSerializer.Serialize(new { ok = false, error = "Read-only Learn Mode blocks build_from_image_spec mutations." }),
                                IsError = true
                            });
                            continue;
                        }

                        string specJson = string.Empty;
                        bool saveToWorkspace = true;
                        try
                        {
                            if (!string.IsNullOrWhiteSpace(call.ArgumentsJson))
                            {
                                using JsonDocument argsDoc = JsonDocument.Parse(call.ArgumentsJson);
                                JsonElement root = argsDoc.RootElement;
                                if (root.TryGetProperty("specJson", out JsonElement sjEl) && sjEl.ValueKind == JsonValueKind.String) specJson = sjEl.GetString() ?? string.Empty;
                                if (root.TryGetProperty("saveToWorkspace", out JsonElement swEl) && (swEl.ValueKind == JsonValueKind.True || swEl.ValueKind == JsonValueKind.False)) saveToWorkspace = swEl.GetBoolean();
                            }
                        }
                        catch { }

                        ImageBlockoutValidationResult specVal = ImageToRhinoSpecValidator.Validate(specJson);
                        if (!specVal.IsValid || specVal.Spec == null)
                        {
                            toolResults.Add(new LlmToolResult
                            {
                                CallId = call.Id,
                                ToolName = toolName,
                                ResultJson = JsonSerializer.Serialize(new
                                {
                                    ok = false,
                                    errors = specVal.Errors,
                                    warnings = specVal.Warnings
                                }),
                                IsError = true
                            });
                            continue;
                        }

                        anyExecutionAttempted = true;
                        RhinoActionPlan compiledPlan = ImageToRhinoSpecCompiler.ToRhinoActionPlan(specVal.Spec);
                        string savedSpecPath = string.Empty;
                        if (saveToWorkspace && docWorkspace != null)
                        {
                            try
                            {
                                string specSlug = Regex.Replace(specVal.Spec.Name.ToLowerInvariant(), @"[^a-z0-9]+", "-").Trim('-');
                                if (string.IsNullOrEmpty(specSlug)) specSlug = "blockout";
                                savedSpecPath = DocumentWorkspaceStore.SaveTextArtifact(docWorkspace, "image-specs", $"{specSlug}.json", specJson);
                                if (!string.IsNullOrWhiteSpace(savedSpecPath) && !savedFilePaths.Contains(savedSpecPath))
                                    savedFilePaths.Add(savedSpecPath);
                            }
                            catch { }
                        }

                        ReportStage($"🧱 Building editable 3D blockout '{specVal.Spec.Name}' ({specVal.Spec.Components.Count} parts)...");
                        (RhinoExecutionResult exec, int invalidCount, int openBreps) = await InvokeInCommandOnUiAsync(liveDoc =>
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            RhinoDoc doc = liveDoc ?? throw new InvalidOperationException("Active Rhino document is unavailable.");
                            RhinoExecutionResult res = _executor.Execute(doc, compiledPlan);
                            (int inv, int open, _) = MeasureDocGeometryHealth(doc);
                            return (res, inv, open);
                        }).ConfigureAwait(false);

                        lastExecResult = exec;
                        totalCreated += exec.CreatedCount;
                        totalModified += exec.ModifiedCount;
                        totalDeleted += exec.DeletedCount;
                        turnMutatedCount += exec.CreatedCount + exec.ModifiedCount + exec.DeletedCount;
                        foreach (Guid cid in exec.CreatedIds)
                        {
                            string s = cid.ToString();
                            if (createdObjectIds.Count < 30 && !createdObjectIds.Contains(s)) createdObjectIds.Add(s);
                        }
                        if (exec.Warnings.Count > 0) allWarnings.AddRange(exec.Warnings);
                        if (exec.AppliedNotes.Count > 0) allNotes.AddRange(exec.AppliedNotes);

                        RhinoVerificationReport verification = RhinoVerificationEngine.Verify(
                            compiledPlan,
                            exec.CreatedCount,
                            exec.ModifiedCount,
                            exec.DeletedCount,
                            invalidCount,
                            openBreps,
                            exec.Warnings);

                        toolResults.Add(new LlmToolResult
                        {
                            CallId = call.Id,
                            ToolName = toolName,
                            ResultJson = JsonSerializer.Serialize(new
                            {
                                ok = verification.Passed,
                                created = exec.CreatedCount,
                                componentCount = specVal.Spec.Components.Count,
                                dimensionMode = specVal.Spec.DimensionMode,
                                savedSpecPath,
                                verification,
                                warnings = exec.Warnings
                            }),
                            IsError = !verification.Passed
                        });
                    }
                    else if (string.Equals(toolName, RhinoToolSchemaFactory.ToolInspectRhinoScene, StringComparison.OrdinalIgnoreCase))
                    {
                        ReportStage("🔎 Inspecting live Rhino document & geometry health...");
                        string inspectJson = await InvokeOnUiAsync(() =>
                        {
                            RhinoViewportSnapshot live = RhinoViewportInspector.InspectActiveDoc(captureImage: false);
                            (int invalidCount, int openBreps, int totalObjs) = MeasureDocGeometryHealth(RhinoDoc.ActiveDoc);
                            IReadOnlyList<string> createdNow = _executor.DescribeLastCreated(RhinoDoc.ActiveDoc);
                            return JsonSerializer.Serialize(new
                            {
                                ok = live.HasActiveDocument,
                                documentName = live.DocumentName,
                                modelUnits = live.ModelUnits,
                                activeViewName = live.ActiveViewName,
                                totalObjects = totalObjs,
                                selectedObjectCount = live.SelectedObjectCount,
                                invalidGeometryCount = invalidCount,
                                openBrepCount = openBreps,
                                visibleLayers = live.VisibleLayers,
                                lastCreated = createdNow,
                                sceneBoundingBox = live.SceneBoundingBox
                            });
                        }).ConfigureAwait(false);

                        toolResults.Add(new LlmToolResult
                        {
                            CallId = call.Id,
                            ToolName = toolName,
                            ResultJson = inspectJson,
                            IsError = false
                        });
                    }
                    else if (string.Equals(toolName, RhinoToolSchemaFactory.ToolExecuteRhinoOps, StringComparison.OrdinalIgnoreCase))
                    {
                        anyExecutionAttempted = true;
                        if (!RhinoToolSchemaFactory.TryParseRhinoActionPlanFromToolArgs(call.ArgumentsJson, out RhinoActionPlan? parsedPlan, out string parseError) || parsedPlan == null)
                        {
                            toolResults.Add(new LlmToolResult
                            {
                                CallId = call.Id,
                                ToolName = toolName,
                                ResultJson = JsonSerializer.Serialize(new { ok = false, error = parseError }),
                                IsError = true
                            });
                            continue;
                        }

                        if (parsedPlan.Ops.Count == 0)
                        {
                            toolResults.Add(new LlmToolResult
                            {
                                CallId = call.Id,
                                ToolName = toolName,
                                ResultJson = JsonSerializer.Serialize(new { ok = true, created = 0, modified = 0, deleted = 0 }),
                                IsError = false
                            });
                            continue;
                        }

                        ReportStage($"⚡ Executing {parsedPlan.Ops.Count} Rhino operation(s)...");
                        bool runDryFirst = RhinoActionExecutor.ShouldAutoBackup(parsedPlan);
                        (RhinoExecutionResult exec, int invalidCount, int openBreps, string dryMsg) = await InvokeInCommandOnUiAsync(liveDoc =>
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            RhinoDoc doc = liveDoc ?? throw new InvalidOperationException("Active Rhino document is unavailable.");
                            string simText = runDryFirst ? _executor.DryRunInHeadlessDoc(doc, parsedPlan) : string.Empty;
                            RhinoExecutionResult res = _executor.Execute(doc, parsedPlan);
                            (int inv, int open, _) = MeasureDocGeometryHealth(doc);
                            return (res, inv, open, simText);
                        }).ConfigureAwait(false);

                        if (!string.IsNullOrWhiteSpace(exec.BackupFilePath) && string.IsNullOrWhiteSpace(backupFilePath))
                            backupFilePath = exec.BackupFilePath;
                        if (!string.IsNullOrWhiteSpace(dryMsg))
                            dryRunSummary = dryMsg;
                        foreach (string sf in exec.SavedFilePaths)
                        {
                            if (!string.IsNullOrWhiteSpace(sf) && !savedFilePaths.Contains(sf))
                                savedFilePaths.Add(sf);
                        }

                        ReportStage("🛡️ Verifying Rhino geometry...");
                        RhinoVerificationReport verification = RhinoVerificationEngine.Verify(
                            parsedPlan,
                            exec.CreatedCount + exec.SavedFilePaths.Count,
                            exec.ModifiedCount,
                            exec.DeletedCount,
                            invalidCount,
                            openBreps,
                            exec.Warnings);

                        if (!verification.Passed && repairAttempts < 2 && exec.MadeDocumentChanges)
                        {
                            repairAttempts++;
                            ReportStage($"🔄 Rolling back & repairing invalid Rhino geometry (attempt {repairAttempts}/2)...");
                            await InvokeOnUiAsync(() =>
                            {
                                RhinoDoc? doc = RhinoDoc.ActiveDoc;
                                if (doc != null)
                                {
                                    _executor.UndoLastTurn(doc);
                                }
                                return true;
                            }).ConfigureAwait(false);

                            toolResults.Add(new LlmToolResult
                            {
                                CallId = call.Id,
                                ToolName = toolName,
                                ResultJson = JsonSerializer.Serialize(new
                                {
                                    ok = false,
                                    rolledBack = true,
                                    verification
                                }),
                                IsError = true
                            });
                            continue;
                        }

                        lastExecResult = exec;
                        totalCreated += exec.CreatedCount;
                        totalModified += exec.ModifiedCount;
                        totalDeleted += exec.DeletedCount;
                        turnMutatedCount += exec.CreatedCount + exec.ModifiedCount + exec.DeletedCount;
                        foreach (Guid cid in exec.CreatedIds)
                        {
                            string s = cid.ToString();
                            if (createdObjectIds.Count < 30 && !createdObjectIds.Contains(s)) createdObjectIds.Add(s);
                        }
                        if (exec.CreatedIds.Count > 0 && addedPreviewGeoms.Count < 40)
                        {
                            List<global::Rhino.Geometry.GeometryBase> createdCopies = await InvokeOnUiAsync(() =>
                            {
                                var list = new List<global::Rhino.Geometry.GeometryBase>();
                                RhinoDoc? doc = RhinoDoc.ActiveDoc;
                                if (doc != null)
                                {
                                    foreach (Guid cid in exec.CreatedIds.Take(40))
                                    {
                                        global::Rhino.DocObjects.RhinoObject? co = doc.Objects.FindId(cid);
                                        if (co?.Geometry != null && co.Geometry.IsValid)
                                        {
                                            global::Rhino.Geometry.GeometryBase? dup = co.Geometry.Duplicate();
                                            if (dup != null) list.Add(dup);
                                        }
                                    }
                                }
                                return list;
                            }).ConfigureAwait(false);
                            addedPreviewGeoms.AddRange(createdCopies);
                        }
                        if (exec.Warnings.Count > 0) allWarnings.AddRange(exec.Warnings);
                        if (exec.AppliedNotes.Count > 0) allNotes.AddRange(exec.AppliedNotes);

                        toolResults.Add(new LlmToolResult
                        {
                            CallId = call.Id,
                            ToolName = toolName,
                            ResultJson = JsonSerializer.Serialize(new
                            {
                                ok = verification.Passed,
                                created = exec.CreatedCount,
                                modified = exec.ModifiedCount,
                                deleted = exec.DeletedCount,
                                verification,
                                warnings = exec.Warnings,
                                notes = exec.AppliedNotes
                            }),
                            IsError = !verification.Passed
                        });
                    }
                    else if (toolName.StartsWith("mcp__", StringComparison.Ordinal))
                    {
                        anyExecutionAttempted = true;
                        ReportStage($"🔌 Calling Rhino MCP tool '{toolName}'...");
                        (bool ok, string mcpResult) = await _mcpManager
                            .CallToolAsync(toolName, call.ArgumentsJson, cancellationToken)
                            .ConfigureAwait(false);

                        toolResults.Add(new LlmToolResult
                        {
                            CallId = call.Id,
                            ToolName = toolName,
                            ResultJson = mcpResult,
                            IsError = !ok
                        });
                    }
                    else
                    {
                        toolResults.Add(new LlmToolResult
                        {
                            CallId = call.Id,
                            ToolName = toolName,
                            ResultJson = JsonSerializer.Serialize(new { ok = false, error = $"Unknown tool '{toolName}'." }),
                            IsError = true
                        });
                    }
                }

                if (turnMutatedCount > 0 &&
                    string.IsNullOrWhiteSpace(turnCapturedImageBase64) &&
                    finishedSummary == null &&
                    autoVisualChecksDone < 2 &&
                    settings.AutoVerifyViewportAfterBuild)
                {
                    autoVisualChecksDone++;
                    ReportStage("👁️ Auto-capturing post-edit Rhino viewport for closed-loop visual check...");
                    (string? autoImg, string autoView, string autoMode, _) = await InvokeOnUiAsync(() =>
                        RhinoViewportInspector.CaptureViewportForVerification("active", "none", 768)).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(autoImg))
                    {
                        turnCapturedImageBase64 = autoImg;
                        turnImageCaption = $"Auto-captured post-edit viewport ({autoView}, {autoMode}). Visually inspect whether the geometry edit truly matches the user's intent (no protruding parts, clean alignment, proper proportions) before calling finish_with_response; if anything looks visibly wrong, repair it now.";
                    }
                }

                messages.Add(new LlmToolTurnMessage
                {
                    Role = "tool",
                    Text = turnImageCaption ?? string.Empty,
                    ImageBase64 = turnCapturedImageBase64,
                    ImageMimeType = string.IsNullOrWhiteSpace(turnCapturedImageBase64) ? null : "image/png",
                    ToolResults = toolResults
                });

                foreach (LlmToolResult tr in toolResults)
                {
                    if (string.Equals(tr.ToolName, RhinoToolSchemaFactory.ToolFinishWithResponse, StringComparison.OrdinalIgnoreCase))
                        continue;
                    string compactJson = (tr.ResultJson ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
                    if (compactJson.Length > 340) compactJson = compactJson.Substring(0, 340) + "...";
                    if (!string.IsNullOrWhiteSpace(compactJson))
                    {
                        keyFindings.Add($"[{tr.ToolName}{(tr.IsError ? " ERR" : "")}] {compactJson}");
                        if (keyFindings.Count > 10) keyFindings.RemoveAt(0);
                    }
                }

                AgentRunCheckpointStore.SaveProgress(new AgentRunCheckpoint
                {
                    Host = "rhino",
                    SessionKey = checkpointKey,
                    DocumentTitle = beforeSnapshot?.DocumentName ?? string.Empty,
                    OriginalPrompt = checkpointOrigPrompt,
                    Status = "in_progress",
                    TurnCount = turn,
                    LastThoughtOrPlan = lastThoughtOrPlan,
                    CompletedSteps = new List<string>(allNotes),
                    KeyFindings = new List<string>(keyFindings),
                    MutatedElementIds = new List<string>(createdObjectIds)
                });

                if (finishedSummary != null)
                {
                    break;
                }
            }
            }
            catch (OperationCanceledException)
            {
                AgentRunCheckpointStore.MarkInterrupted("rhino", checkpointKey, $"Interrupted after {completedTurns} turn(s).");
                if (!string.IsNullOrWhiteSpace(userText))
                {
                    try
                    {
                        string progressNote = allNotes.Count > 0
                            ? "Completed before stop/timeout: " + string.Join("; ", allNotes.Take(6))
                            : (!string.IsNullOrWhiteSpace(lastThoughtOrPlan) ? "Latest plan saved: " + lastThoughtOrPlan : string.Empty);
                        Session.CompleteTurn(
                            userText,
                            "[Interrupted before completion — checkpoint saved. " + progressNote + " Prior requirements remain active.]",
                            AppSettings.DefaultMaxContextTokens);
                    }
                    catch { }
                }
                try
                {
                    global::Rhino.RhinoApp.InvokeOnUiThread((Action)(() =>
                        _diffPreview.SetStatusAura(RhinoDoc.ActiveDoc, "idle")));
                }
                catch { }
                throw;
            }
            catch (Exception ex)
            {
                AgentRunCheckpointStore.MarkInterrupted("rhino", checkpointKey, ex.Message);
                try
                {
                    global::Rhino.RhinoApp.InvokeOnUiThread((Action)(() =>
                        _diffPreview.SetStatusAura(RhinoDoc.ActiveDoc, "idle")));
                }
                catch { }
                throw;
            }

            int totalMutatedAll = totalCreated + totalModified + totalDeleted;
            bool shouldCaptureFinalImage = captureAfterImage || totalMutatedAll > 0;
            (RhinoViewportSnapshot afterViewport, bool diffPreviewActive, string diffPreviewSummary) = await InvokeOnUiAsync(() =>
            {
                RhinoDoc? doc = RhinoDoc.ActiveDoc;
                if (totalMutatedAll > 0 && (addedPreviewGeoms.Count > 0 || removedPreviewGeoms.Count > 0))
                {
                    string diffLabel = $"+{totalCreated} created, ~{totalModified} modified, -{totalDeleted} removed";
                    _diffPreview.Activate(doc, addedPreviewGeoms, removedPreviewGeoms, diffLabel);
                }
                _diffPreview.SetStatusAura(doc, "ready", "MANTIS READY", autoClearSeconds: 6);
                RhinoViewportSnapshot afterSnap = RhinoViewportInspector.InspectActiveDoc(captureImage: shouldCaptureFinalImage);
                return (afterSnap, _diffPreview.HasActivePreview, _diffPreview.ActiveSummary);
            }).ConfigureAwait(false);

            foreach (var g in addedPreviewGeoms) { try { g.Dispose(); } catch { } }
            foreach (var g in removedPreviewGeoms) { try { g.Dispose(); } catch { } }

            RhinoStateChanged?.Invoke(this, EventArgs.Empty);

            var aggregateExec = new RhinoExecutionResult
            {
                CreatedCount = totalCreated,
                ModifiedCount = totalModified,
                DeletedCount = totalDeleted,
                ViewportUpdated = lastExecResult?.ViewportUpdated ?? false
            };

            string statusLine = (totalCreated + totalModified + totalDeleted) > 0 || aggregateExec.ViewportUpdated
                ? BuildExecutionStatusLine(aggregateExec)
                : "Completed Mantis tool workflow.";

            string afterSummary = RhinoViewportSnapshot.BuildDiffSummary(beforeSnapshot, afterViewport);
            string finalExplanation = !string.IsNullOrWhiteSpace(finishedSummary)
                ? finishedSummary!
                : (allNotes.Count > 0 ? statusLine + "\n" + string.Join("\n", allNotes.Take(6)) : statusLine);

            if (totalCreated + totalModified + totalDeleted > 0)
            {
                Session.PendingPlanSummary = string.Empty;
                Session.HasBuiltInCurrentSession = true;
            }
            Session.LastExecutedSummary = finalExplanation;
            Session.LastViewportVerification = afterSummary;

            PayloadAuditLogger.LogTurnCompletion(
                "RhinoToolLoop",
                settings.Provider,
                settings.ModelId,
                settings.SendCanvasData,
                systemPrompt,
                initialPayload,
                promptTokens,
                responseTokens,
                durationMs);

            AgentRunCheckpointStore.ClearCheckpoint("rhino", checkpointKey);
            return FinishTurn(userText, new CopilotGenerationResponse
            {
                IsSuccess = true,
                StatusLine = statusLine,
                Explanation = finalExplanation,
                RuntimeMessages = allWarnings,
                NodeCount = totalCreated + totalModified + totalDeleted,
                AttemptsUsed = totalAttempts,
                EstimatedInputTokens = ChatPromptBuilder.EstimateTokens(systemPrompt, initialPayload, null),
                PromptTokens = promptTokens,
                ResponseTokens = responseTokens,
                DurationMs = durationMs,
                ModelId = settings.ModelId,
                Provider = settings.Provider,
                ViewportImageBase64Png = afterViewport.ViewportImageBase64Png,
                ViewportVerificationSummary = afterSummary,
                UserChoiceJson = userChoiceJson,
                HandoffJson = handoffJson,
                HasDiffPreview = diffPreviewActive,
                DiffPreviewSummary = diffPreviewSummary,
                BackupFilePath = backupFilePath,
                SavedFilePaths = savedFilePaths,
                DryRunSummary = dryRunSummary,
                LiveScriptJson = lastLiveScriptJson,
                CreatedObjectIds = createdObjectIds,
                SuggestedNextSteps = finishedNextSteps
            });
        }

        private static string BuildNativeToolLoopSystem(bool hasExternalMcpTools, bool learnMode = false, string? bridgeMode = null)
        {
            if (learnMode)
            {
                return "You are Mantis in READ-ONLY LEARN MODE (tutoring & conceptual explanation for Rhino and Grasshopper).\n" +
                    "STRICT RULES:\n" +
                    "- Explain concepts, definitions, Data Trees, scripts, or scene structure clearly without executing any mutations.\n" +
                    "- You only have read-only inspection, API reflection, knowledge skill reading, and viewport/GH canvas capture tools.\n" +
                    "- For Grasshopper questions, trace inputs -> operation -> outputs, explain Item/List/Tree access, Graft/Flatten/Simplify, and call 'navigate_grasshopper_canvas(action=\"inspect\")' or 'capture_grasshopper_canvas' when inspecting an open graph.\n" +
                    "- Never claim an unapplied suggestion or code snippet was tested or executed; label all proposed changes as unapplied.\n" +
                    "- Finish by calling 'finish_with_response' with a concise explanation.";
            }

            string baseDoc = RhinoPromptBuilder.BuildSystem();
            string mcpHint = hasExternalMcpTools
                ? "\nYou ALSO have external Rhino-scoped MCP tools (prefixed with 'mcp__') for specialized capabilities; call them whenever helpful."
                : string.Empty;

            bool isBridgeRead = string.Equals(bridgeMode, "bridge_read", StringComparison.OrdinalIgnoreCase);
            bool isBridgeWrite = string.Equals(bridgeMode, "bridge_write", StringComparison.OrdinalIgnoreCase);
            string bridgeHint = string.Empty;
            if (isBridgeRead)
            {
                bridgeHint = "\n\nSHARED BRIDGE MODE (ARCHIE <-> MANTIS — READ/EXPORT PHASE):\n" +
                    "- You are collaborating with Archie (Revit) in a multi-hop semantic bridge session using R2R transfer strategies (no Rhino.Inside needed).\n" +
                    "- STRICT READ-ONLY MODEL GUARD: You MUST NOT permanently modify RhinoDoc geometry in this phase. Any accidental doc mutations in 'run_rhino_python' are automatically rolled back.\n" +
                    "- Inspect Rhino selection/layers/UserText (`inspect_rhino_selection`, `inspect_rhino_scene`, `inspect_bim_sync_state`) and use `run_rhino_python` ONLY to inspect Breps/Meshes/Extrusions/Blocks/Curves, compute repetition signatures, bounding boxes, orientation flags (`isClosed`, `isHorizontal`, `isVertical`, `isPlanar`, `dx/dy/dz/thickness/area/volume`, `originDistanceMeters`, `isFarFromOrigin`), export ACIS `.sat` files (centroid-local at `(0,0,0)` for family/repeating geometry or world coordinates for DirectShape, or closed `boundaryLoops` / `centerlineStart`+`centerlineEnd` for native Floor/Wall), and write an R2R-compatible `manifest.json` (`sourceUnits`, `items[]` matching `BridgeManifestItem`) into `BRIDGE_EXCHANGE_DIR`.\n" +
                    "- Stamp/preserve `BIM_SyncId`, `BIM_Category`, `BIM_Level`, `BIM_Family`, `BIM_Type`, `BIM_ConstraintNotes`, plus all object `UserText` in each manifest item so Archie can run R2R rule checks, ExtensibleStorage incremental sync, and per-element DirectShape fallback.\n" +
                    "- Pass structured findings (`summary`, `manifestPath`, `artifacts`, `questionOrInstruction`) to Archie via `handoff_to_archie` (or call `ask_user_options` ONLY if a Rhino-side user clarification is strictly needed before handoff).\n" +
                    "- PATH / SURFACE ARRAY 5-STEP PIPELINE: When arraying a Rhino element (e.g. Y-section) along a curved snake/ribbon host: (1) DECODE via `mh.extract_centerline(host)` + `mh.object_anchor(elem)` (never sample bounding-box edges); (2) compute parallel-transport frames (never Frenet on S-curves) with `mh.frames_along(spine, count=..., spacing=..., surface=host)`; (3) ask any missing spacing/face/seating/anchor parameters via `ask_user_options`; (4) export exact 3D frames (`xAxis/yAxis/zAxis/seatDepthMm/anchorOffsetMm`) via `mh.export_array_manifest(...)`; (5) include a clean ```svg``` diagram of path/normals/seating when handing off or summarizing.";
            }
            else if (isBridgeWrite)
            {
                bridgeHint = "\n\nSHARED BRIDGE MODE (ARCHIE <-> MANTIS — APPROVED RHINO IMPORT PHASE):\n" +
                    "- The user explicitly approved importing Archie's Revit exchange package from `BRIDGE_EXCHANGE_DIR` into Rhino.\n" +
                    "- Import the exported geometry (`.sat`/`.3dm`/`.obj` or parametric curves/metadata in the manifest), organize objects into clean semantic Rhino layers matching Revit Category/Level, stamp `BIM_SyncId`, `BIM_RevitElementId`, `BIM_RevitUniqueId`, `BIM_Category`, `BIM_Level`, `BIM_Family`, `BIM_Type` on object `UserText`, verify visually/topologically, and call `finish_with_response`.";
            }

            return baseDoc + "\n\nNATIVE TOOL CALLING WORKFLOW (GROUND -> PLAN -> EXECUTE -> VISUAL VERIFY):\n" +
                "1. GROUND FIRST (NEVER GUESS): Whenever the user mentions existing geometry ('this roof', 'these walls', 'selected', 'protruding', 'trim', 'cut', 'fix', 'align', or attaches a screenshot), call 'inspect_rhino_selection' FIRST. It returns exact selected GUIDs, solid/open Brep status, layers, bounding boxes, AND nearby/overlapping objects with spatial relation tags (extends_above_selection_z, extends_outside_selection_xy, intersects_selection_bbox). Use 'inspect_bim_sync_state' whenever checking or stamping Rhino <-> Revit BIM round-trip metadata (BIM_SyncId, BIM_Category, BIM_Level, BIM_GeometryHash). Use 'inspect_rhino_scene' for broader document metadata. Call 'read_knowledge_skill(slugOrId, filePath)' whenever a matched skill lists reference markdown guides.\n" +
                "2. CONFIDENCE GATE & DISAMBIGUATION (NEVER GUESS): If target geometry, layer/host, units/dimensions, or execution mode (Rhino 3D vs Grasshopper vs Script) is not 100% explicit in <ActiveContext> or the user prompt (and the user did NOT say 'assume dimensions', 'use defaults', or 'sample'), OR if the request has 2+ materially different interpretations, you MUST call 'ask_user_options' on Turn 1 BEFORE mutating geometry with 2-5 crisp clickable choices (1..N + allowCustomAnswer=true). Conversely, execute immediately when specs are explicit.\n" +
                "3. PICK THE RIGHT EXECUTION TOOL:\n" +
                "   - Use 'execute_rhino_ops' for clean primitives, simple transforms, layers, naming, colors, viewport operations, AND standalone local file authoring/loading ('export_to_3dm', 'import_3dm', 'save_python_script', 'save_gh_file', 'open_gh_file'). When the user asks to save/export locally without a full path, omit filePath or pass just a filename to save safely into %LOCALAPPDATA%\\DEX\\exports\\.\n" +
                "   - Use 'build_from_image_spec' for rebuilding isolated hard-surface objects from attached reference images into editable primitives (box/cylinder/sphere/cone/pipe with absolute coordinates) — read 'image-to-rhino' skill references first and limit visual iterations to 2 passes.\n" +
                "   - Use 'run_rhino_python' (RhinoCommon Python, undo-wrapped with auto-rollback) for ANY complex spatial/Boolean/trimming/splitting/containment task (such as trimming protruding walls to a curved or sloped roof Brep, clipping elements outside a roof footprint, capping planar holes on trimmed solids, or iterating over specific object GUIDs from 'inspect_rhino_selection'). Call 'lookup_rhino_api' before writing non-trivial RhinoCommon methods so signatures match the loaded Rhino version. In Python, 'doc' (RhinoDoc.ActiveDoc), 'Rhino', 'rg' (Rhino.Geometry), and 'sc' are pre-imported; use System.Guid.Parse(id_str) to fetch exact objects, always check Brep/Extrusion conversion via ToBrep(), keep original layers/attributes when replacing geometry (doc.Objects.Replace or AddBrep with obj.Attributes + Delete), never call doc.Undo(), doc.Redo(), or modify UndoRecordingEnabled inside Python scripts (Mantis wraps edits in native Rhino commands automatically), and print concise counts/diagnostics.\n" +
                "     * FAR-FROM-ORIGIN & CURVED NURBS IN-MEMORY SANDBOX: Whenever 'inspect_rhino_selection' reports farFromOrigin=true OR when creating hollow sections / offsetting / running Booleans on curved multi-face NURBS Breps, NEVER run raw Brep.CreateOffsetBrep or 3D Booleans directly in world coordinates or on multiple curved Breps in one shot (they hang or time out). Instead: (1) first decode geometry topology quickly with mh.decode_brep(b) or pick fast Sweep1/annular joining (mh.make_hollow_rhs / mh.make_hollow_chs); (2) use mh.hollow_brep(b, thickness, open_ends=True), which automatically moves to (0,0,0), shells/offsets at origin, validates IsValid && IsSolid, and moves back.\n" +
                "     * WORK IN CHECKPOINTED 1-BY-1 STEPS FOR 2+ CURVED BREPS: When a task hollows, offsets, or Boolean-edits 2 or more curved/complex Breps, NEVER batch all of them into one heavy run_rhino_python call (if one hangs, nothing checkpoints). Process 1 curved Brep per tool call (decode -> hollow/verify Brep 1 -> commit -> next turn hollow/verify Brep 2) so every finished Brep is checkpointed cleanly to disk.\n" +
                "     * PRE-INJECTED GEOMETRY HELPERS ('mh') & TERSE CODE: Use pre-injected 'mh' in run_rhino_python instead of writing long boilerplate: mh.get_breps(ids), mh.decode_brep(b), mh.hollow_brep(b, thickness, open_ends=True), mh.extract_centerline(b), mh.frames_along(crv, count=..., spacing=..., surface=b), mh.object_anchor(elem, 'base'), mh.export_array_manifest(path, elem, frames, ...), mh.import_file(path, layer_path, user_text), mh.import_bridge_manifest(manifest_path), mh.to_origin(breps), mh.from_origin(geoms, vec), mh.make_hollow_rhs(rail, width, height, thickness), mh.make_hollow_chs(rail, outer_diam, thickness), mh.safe_replace(obj_or_id, new_brep). NEVER run RhinoApp.RunScript('_-Import ...') or rs.Command('_-Import ...') (interactive format prompts hang Rhino's UI thread) — always use mh.import_file or mh.import_bridge_manifest for .sat/.obj/.3dm imports. Write compact 15-line scripts without comment essays or docstrings. When fixing a prior run_rhino_python error, pass its returned scriptPath + minimal patches ([{oldText, newText}]) instead of re-emitting the whole script. Keep live thoughts to 1 short sentence and finish_with_response crisp (2-4 tight bullets).\n" +
                "   - Use 'save_live_script' whenever the user asks for a 'Live Script', reusable parametric .3dm assembly/frame with sliders, or edits parameters of an existing Live Script. Inside Live Script code, read values directly from pre-injected PARAMS dict / named parameter variables (never hardcode slider defaults) so sliders regenerate cleanly inside the .3dm.\n" +
                "   - Use 'bake_grasshopper_to_rhino' to bake Grasshopper geometry into Rhino across 3 scopes ('selected', 'connected', 'document') with optional BIM discipline auto-layering or explicit target layer.\n" +
                "   - Use 'cleanup_rhino_model' to audit (applyFixes=false) or clean (applyFixes=true) messy models (duplicates, micro-slivers, open Breps, Default-layer routing, empty layers).\n" +
                "   - Use 'organize_grasshopper_canvas' to tidy & color-group the Grasshopper canvas ('group') or create editable workspace/lock zones ('zone' / 'lock') around selected GH nodes.\n" +
                "   - Use 'navigate_grasshopper_canvas' to inspect the Canvas Map ('inspect' groups/doors/components) or jump/pan/zoom/focus a GH node, group, or door ('focus'), and 'capture_grasshopper_canvas' to visually inspect the open GH canvas layout.\n" +
                "4. CLOSED-LOOP TOPOLOGY + VISUAL SELF-VERIFICATION: Inspect returned created/modified/deleted counts, stdout, invalidGeometryCount/openBrepCount, AND the attached post-edit viewport render (or call 'capture_rhino_viewport' with mode='current' or mode='framed_objects'). Visually confirm that the edit actually solved the problem (e.g. no protruding walls remain, cuts are clean). If anything looks wrong, rolled back, or left invalid/open geometry, diagnose why and fix it autonomously before finishing. Never stop mid-task expecting the user to type 'continue'." +
                mcpHint + bridgeHint + "\n" +
                "5. FINISH CLEANLY & SUGGEST NEXT MOVES: Once both topology and visual render look right, call 'finish_with_response' with a concise summary of what was inspected, modified, and verified (or 'ask_user_options' if a user decision is needed). When spatial orientation, path frames, cross-sections, or geometry layouts need visual clarity, include a clean inline ```svg``` diagram (using `<svg viewBox=\"0 0 640 320\" xmlns=\"http://www.w3.org/2000/svg\">...</svg>`). For open-ended modeling, parametric, cleanup, or multi-step tasks, also populate 'suggestedNextSteps' with 2-3 concrete, model-specific follow-up actions the user could run next (e.g. panelizing/thickening a surface, adding structural ribs, running model cleanup, baking to layers, or syncing to Revit). Omit 'suggestedNextSteps' for trivial single-fact lookups.";
        }

        private static string BuildCompactActiveContextHeader(RhinoViewportSnapshot? snap)
        {
            bool ghOpen = CopilotHostRegistry.GrasshopperBridge != null;
            var obj = new Dictionary<string, object>
            {
                ["document"] = snap?.DocumentName ?? string.Empty,
                ["units"] = snap?.ModelUnits ?? string.Empty,
                ["activeView"] = snap?.ActiveViewName ?? string.Empty,
                ["selectedCount"] = snap?.SelectedObjectCount ?? 0,
                ["selectedTypes"] = snap?.SelectedCountsByType ?? new Dictionary<string, int>(),
                ["grasshopperOpen"] = ghOpen
            };
            return "<ActiveContext>\n" + JsonSerializer.Serialize(obj) + "\n</ActiveContext>";
        }

        private static string FormatBridgeHandoffSummary(string argsJson, string fallbackText)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(argsJson);
                JsonElement root = doc.RootElement;
                string summary = root.TryGetProperty("summary", out JsonElement sEl) ? sEl.GetString() ?? string.Empty : string.Empty;
                string question = root.TryGetProperty("questionOrInstruction", out JsonElement qiEl)
                    ? qiEl.GetString() ?? string.Empty
                    : (root.TryGetProperty("nextQuestion", out JsonElement qEl) ? qEl.GetString() ?? string.Empty : string.Empty);
                if (!string.IsNullOrWhiteSpace(summary) && !string.IsNullOrWhiteSpace(question))
                    return $"**Handoff to Archie:** {summary}\n\n*Next:* {question}";
                if (!string.IsNullOrWhiteSpace(summary))
                    return $"**Handoff to Archie:** {summary}";
            }
            catch { }
            return string.IsNullOrWhiteSpace(fallbackText) ? "Handed off to Archie." : fallbackText;
        }

        private static string FormatUserOptionsAsMarkdown(string argsJson, string fallbackText)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(argsJson))
                {
                    using JsonDocument doc = JsonDocument.Parse(argsJson);
                    JsonElement root = doc.RootElement;
                    string summary = root.TryGetProperty("summary", out JsonElement sEl) ? (sEl.GetString() ?? "Decision Needed") : "Decision Needed";
                    string diag = root.TryGetProperty("diagnosis", out JsonElement dEl) ? (dEl.GetString() ?? "") : "";
                    string question = root.TryGetProperty("question", out JsonElement qEl) ? (qEl.GetString() ?? "Which option would you like to run?") : "Which option would you like to run?";
                    var sb = new System.Text.StringBuilder();
                    sb.AppendLine($"**{summary}**");
                    if (!string.IsNullOrWhiteSpace(diag)) sb.AppendLine($"\nDiagnosis: {diag}");
                    sb.AppendLine($"\n{question}");
                    if (root.TryGetProperty("options", out JsonElement opts) && opts.ValueKind == JsonValueKind.Array)
                    {
                        int n = 1;
                        foreach (JsonElement opt in opts.EnumerateArray())
                        {
                            string id = opt.TryGetProperty("id", out JsonElement idEl) ? (idEl.GetString() ?? n.ToString()) : n.ToString();
                            string label = opt.TryGetProperty("label", out JsonElement lEl) ? (lEl.GetString() ?? "") : "";
                            string desc = opt.TryGetProperty("description", out JsonElement descEl) ? (descEl.GetString() ?? "") : "";
                            if (!string.IsNullOrWhiteSpace(label))
                            {
                                sb.AppendLine($"- **{id}. {label}** — {desc}");
                                n++;
                            }
                        }
                    }
                    sb.AppendLine("- **Other** — Reply with your own instruction.");
                    return sb.ToString().Trim();
                }
            }
            catch { }
            return string.IsNullOrWhiteSpace(fallbackText) ? "Please choose an option to continue." : fallbackText;
        }

        private static string ReadSummaryField(string argsJson, string fallbackText)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(argsJson))
                {
                    using JsonDocument doc = JsonDocument.Parse(argsJson);
                    if (doc.RootElement.TryGetProperty("summary", out JsonElement sEl) &&
                        sEl.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(sEl.GetString()))
                    {
                        return sEl.GetString()!;
                    }
                }
            }
            catch
            {
            }

            return string.IsNullOrWhiteSpace(fallbackText) ? "Completed Rhino request." : fallbackText;
        }

        private static (int InvalidCount, int OpenBrepCount, int TotalCount) MeasureDocGeometryHealth(RhinoDoc? doc)
        {
            if (doc is null) return (0, 0, 0);
            int invalidCount = 0;
            int openBreps = 0;
            int total = 0;
            foreach (global::Rhino.DocObjects.RhinoObject obj in doc.Objects)
            {
                if (obj is null || obj.IsDeleted) continue;
                total++;
                if (obj.Geometry != null && !obj.Geometry.IsValid) invalidCount++;
                if (obj.Geometry is global::Rhino.Geometry.Brep b && !b.IsSolid) openBreps++;
            }
            return (invalidCount, openBreps, total);
        }

        private static string BuildExecutionStatusLine(RhinoExecutionResult exec)
        {
            var parts = new List<string>();
            if (exec.CreatedCount > 0) parts.Add($"{exec.CreatedCount} created");
            if (exec.ModifiedCount > 0) parts.Add($"{exec.ModifiedCount} modified");
            if (exec.DeletedCount > 0) parts.Add($"{exec.DeletedCount} deleted");
            if (exec.ViewportUpdated) parts.Add("viewport updated");

            if (parts.Count == 0)
            {
                return exec.Warnings.Count > 0
                    ? "Completed with warnings (no objects modified)."
                    : "Executed Rhino actions.";
            }

            return "Applied directly to Rhino: " + string.Join(", ", parts) + ".";
        }

        private static Task<T> InvokeOnUiAsync<T>(Func<T> func)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            RhinoApp.InvokeOnUiThread((Action)(() =>
            {
                try
                {
                    tcs.TrySetResult(func());
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }));
            return tcs.Task;
        }

        private static Task<T> InvokeInCommandOnUiAsync<T>(Func<RhinoDoc?, T> func)
            => InvokeOnUiAsync(() => RhinoCommandScope.ExecuteInRhinoCommand(func));

        private void ReportStage(string thought)
        {
            ProgressStageChanged?.Invoke(thought);
        }

        private int EstimateSend(string system, string payload, string? schema)
        {
            int estimate = ChatPromptBuilder.EstimateTokens(system, payload, schema);
            TokenEstimateChanged?.Invoke(estimate);
            return estimate;
        }

        private CopilotGenerationResponse FinishTurn(string user, CopilotGenerationResponse response)
        {
            int maxCtx = AppSettings.DefaultMaxContextTokens;
            try { maxCtx = AppSettings.Load().MaxContextTokens; } catch { }
            Session.CompleteTurn(user, string.IsNullOrWhiteSpace(response.Explanation) ? response.StatusLine : response.Explanation, maxCtx);
            Session.LastMessages.Clear();
            Session.LastMessages.AddRange(response.ValidatorWarnings);
            Session.LastMessages.AddRange(response.RuntimeMessages);
            return response;
        }

        private static List<string> ReadStringListField(string? argsJson, string fieldName)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(argsJson) || string.IsNullOrWhiteSpace(fieldName)) return result;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(argsJson!);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty(fieldName, out JsonElement arr) &&
                    arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in arr.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            string s = (item.GetString() ?? string.Empty).Trim();
                            if (!string.IsNullOrWhiteSpace(s) && !result.Contains(s))
                                result.Add(s);
                            if (result.Count >= 4) break;
                        }
                    }
                }
            }
            catch { }
            return result;
        }

        private static CopilotGenerationResponse FailureResponse(string statusLine)
        {
            return new CopilotGenerationResponse
            {
                IsSuccess = false,
                StatusLine = statusLine
            };
        }
    }
}
