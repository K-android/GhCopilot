using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GhCopilot.Core.Graph;
using GhCopilot.Core.Host;
using GhCopilot.Core.Index;
using GhCopilot.Core.Llm;
using GhCopilot.Core.Settings;
using GhCopilot.Gh.Canvas;
using GhCopilot.Gh.Index;
using Grasshopper;
using Grasshopper.Kernel;
using Rhino;

namespace GhCopilot.Gh.Host
{
    public sealed partial class GrasshopperHostBridge
    {
        private readonly SemaphoreSlim _chatGate = new SemaphoreSlim(1, 1);
        private ChatTurnTransaction? _chatPreview;
        private readonly List<Guid> _previousChatScope = new List<Guid>();
        private GH_Document? _chatDocument;
        public ChatSession Session => CopilotHostRegistry.SharedSession;
        public event Action<int>? TokenEstimateChanged;
        public event Action<string>? ProgressStageChanged;

        private void ReportStage(string thought)
        {
            ProgressStageChanged?.Invoke(thought);
        }

        public void NewChat()
        {
            if (!_chatGate.Wait(0)) throw new InvalidOperationException("Wait for the current request to finish.");
            try
            {
                if (HasActivePreview) throw new InvalidOperationException("Accept or reject the pending turn first.");
                Session.Clear();
                _chatDocument = null;
            }
            finally { _chatGate.Release(); }
        }

        public Task<CopilotGenerationResponse> SendChatAsync(string prompt, ChatAction action = ChatAction.Message,
            bool useRhinoSelection = false, CancellationToken cancellationToken = default)
        {
            return SendChatCoreAsync(prompt, action, useRhinoSelection, skipPlanFirstOverride: false, captureViewportOverride: null, cancellationToken);
        }

        public Task<CopilotGenerationResponse> SendHeadlessChatAsync(
            string prompt,
            bool skipPlanFirst = true,
            bool captureViewport = false,
            CancellationToken cancellationToken = default)
        {
            return SendChatCoreAsync(prompt, ChatAction.Message, useRhinoSelection: false, skipPlanFirstOverride: skipPlanFirst, captureViewportOverride: captureViewport, cancellationToken);
        }

        private async Task<CopilotGenerationResponse> SendChatCoreAsync(
            string prompt,
            ChatAction action,
            bool useRhinoSelection,
            bool skipPlanFirstOverride,
            bool? captureViewportOverride,
            CancellationToken cancellationToken)
        {
            prompt = prompt ?? string.Empty;
            if (!await _chatGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
                return FailureResponse("A chat request is already running.");
            ChatTurnTransaction? transaction = null;
            bool promptRequestsSelection = ChatPromptBuilder.RequestsRhinoSelectionInPrompt(prompt);
            bool effectiveUseRhinoSelection = useRhinoSelection || promptRequestsSelection;
            int tokens = 0;
            int actualPromptTokens = 0;
            int actualResponseTokens = 0;
            long totalDurationMs = 0;
            string user = action == ChatAction.Message ? prompt.Trim() : action + ": " + prompt.Trim();
            if (effectiveUseRhinoSelection) user += "\nExplicit permission: place appropriate geometry/selection input parameters and bind my currently selected Rhino objects if any are selected.";
            try
            {
                if (HasActivePreview && !AcceptActivePreview())
                {
                    return FailureResponse("Accept or reject the pending turn before sending another message.");
                }

                if (string.IsNullOrWhiteSpace(prompt) && action == ChatAction.Message)
                    return FailureResponse("Enter a message first. Supply missing inputs, or explicitly enable Use Rhino Selection.");

                if (!TryLoadConfig(out AppSettings settings, out string apiKey, out string? configError))
                {
                    if (action != ChatAction.SaveRecipe) return FailureResponse(configError!);
                    apiKey = string.Empty;
                    settings = AppSettings.Load();
                }

                string? endpoint = settings.GetEffectiveEndpointUrl();
                bool captureBeforeImage = captureViewportOverride ?? (action == ChatAction.ExplainSelection || ChatPromptBuilder.ExplicitlyRequestsViewportVision(prompt));
                bool captureAfterImage = captureViewportOverride ?? settings.AutoVerifyViewportAfterBuild;

                bool approvingPendingPlan = !string.IsNullOrWhiteSpace(Session.PendingPlanSummary) &&
                                            ChatPromptBuilder.IsApprovalOrBuildConfirmation(prompt);
                bool isConversationalFastPath = !approvingPendingPlan &&
                                                action == ChatAction.Message &&
                                                !effectiveUseRhinoSelection &&
                                                ChatPromptBuilder.IsConversationalOnlyPrompt(prompt);

                if (isConversationalFastPath)
                {
                    ReportStage(captureBeforeImage
                        ? "💭 Inspecting workspace & live viewport screenshot..."
                        : "💭 Inspecting workspace context...");
                    (CanvasSnapshot readOnlySnapshot, RhinoViewportSnapshot viewportContext) =
                        await TryCaptureOptionalSnapshotAsync(captureBeforeImage).ConfigureAwait(false);
                    string convSystem = ChatPromptBuilder.BuildConversationalSystem();
                    string convPayload = ChatPromptBuilder.BuildConversationalPayload(Session, readOnlySnapshot, user, viewportContext);
                    tokens = EstimateSend(convSystem, convPayload, null);
                    ReportStage(captureBeforeImage
                        ? $"✉️ Asking {settings.ModelId} (with live viewport view)..."
                        : $"✉️ Asking {settings.ModelId}...");
                    LlmCallResult callResult = await _llmClient.GenerateTextWithUsageAsync(
                        apiKey,
                        settings.ModelId,
                        convSystem,
                        convPayload,
                        TimeSpan.FromSeconds(settings.RequestTimeoutSeconds),
                        cancellationToken,
                        settings.Provider,
                        endpoint,
                        captureBeforeImage ? viewportContext.ViewportImageBase64Png : null).ConfigureAwait(false);
                    PayloadAuditLogger.LogTurnCompletion(
                        "ChatConversational",
                        callResult.Usage.Provider,
                        settings.ModelId,
                        settings.SendCanvasData,
                        convSystem,
                        convPayload,
                        callResult.Usage.PromptTokens,
                        callResult.Usage.ResponseTokens,
                        callResult.Usage.DurationMs);
                    string viewSummary = RhinoViewportSnapshot.BuildDiffSummary(null, viewportContext);
                    Session.LastViewportVerification = viewSummary;
                    if (ChatPromptBuilder.IsAdvisoryHowToPrompt(prompt) && !string.IsNullOrWhiteSpace(callResult.Text))
                    {
                        Session.PendingPlanSummary = callResult.Text;
                    }
                    return FinishChat(user, new CopilotGenerationResponse
                    {
                        IsSuccess = true,
                        Explanation = callResult.Text,
                        StatusLine = "Replied (no canvas changes).",
                        EstimatedInputTokens = tokens,
                        PromptTokens = callResult.Usage.PromptTokens,
                        ResponseTokens = callResult.Usage.ResponseTokens,
                        DurationMs = callResult.Usage.DurationMs,
                        ModelId = callResult.Usage.ModelId,
                        Provider = callResult.Usage.Provider,
                        ViewportImageBase64Png = viewportContext.ViewportImageBase64Png,
                        ViewportVerificationSummary = viewSummary
                    });
                }

                bool shouldCheckPlan = action == ChatAction.Message &&
                                       !effectiveUseRhinoSelection &&
                                       !skipPlanFirstOverride &&
                                       settings.PlanFirstMode;
                bool matchesCompanyCluster = false;
                if (shouldCheckPlan && !settings.ForcePlanFirstAlways)
                {
                    IndexStore preStore = EnsureIndexLoaded();
                    matchesCompanyCluster = ChatPromptBuilder.HasKnownCompanyClusterMatch(preStore.AllComponents, prompt);
                }

                if (shouldCheckPlan &&
                    ChatPromptBuilder.ShouldPlanBeforeBuilding(
                        prompt,
                        Session,
                        settings.PlanFirstMode,
                        forcePlanFirstAlways: settings.ForcePlanFirstAlways,
                        matchesKnownCompanyCluster: matchesCompanyCluster))
                {
                    ReportStage("📋 Inspecting canvas & installed plugins to draft plan...");
                    (CanvasSnapshot readOnlySnapshot, RhinoViewportSnapshot viewportContext) =
                        await TryCaptureOptionalSnapshotAsync(captureBeforeImage).ConfigureAwait(false);
                    IndexStore planStore = EnsureIndexLoaded();
                    string planQuery = ChatPromptBuilder.BuildRetrievalQuery(Session, user);
                    IReadOnlyList<ComponentRecord> planShortlist = BuildShortlistForFix(planStore, readOnlySnapshot, planQuery, Math.Min(50, settings.RetrievalMaxItems));
                    ParamHydrator.HydrateShortlist(planShortlist);
                    IReadOnlyList<string> installedPlugins = planStore.GetInstalledPluginNames();
                    string planSystem = ChatPromptBuilder.BuildPlanAndClarifySystem(CopilotWorkMode.Grasshopper, planShortlist, installedPlugins);
                    string planPayload = ChatPromptBuilder.BuildConversationalPayload(Session, readOnlySnapshot, user, viewportContext);
                    tokens = EstimateSend(planSystem, planPayload, null);
                    ReportStage($"🧠 Drafting plan & clarifying questions with {settings.ModelId}...");
                    LlmCallResult planCall = await _llmClient.GenerateTextWithUsageAsync(
                        apiKey,
                        settings.ModelId,
                        planSystem,
                        planPayload,
                        TimeSpan.FromSeconds(settings.RequestTimeoutSeconds),
                        cancellationToken,
                        settings.Provider,
                        endpoint,
                        captureBeforeImage ? viewportContext.ViewportImageBase64Png : null).ConfigureAwait(false);
                    PayloadAuditLogger.LogTurnCompletion(
                        "ChatPlanFirst",
                        planCall.Usage.Provider,
                        settings.ModelId,
                        settings.SendCanvasData,
                        planSystem,
                        planPayload,
                        planCall.Usage.PromptTokens,
                        planCall.Usage.ResponseTokens,
                        planCall.Usage.DurationMs);
                    Session.PendingPlanSummary = planCall.Text;
                    string viewSummary = RhinoViewportSnapshot.BuildDiffSummary(null, viewportContext);
                    Session.LastViewportVerification = viewSummary;
                    return FinishChat(user, new CopilotGenerationResponse
                    {
                        IsSuccess = true,
                        IsPlanProposal = true,
                        Explanation = planCall.Text,
                        StatusLine = "Plan ready — tap Approve & Build or reply to refine.",
                        EstimatedInputTokens = tokens,
                        PromptTokens = planCall.Usage.PromptTokens,
                        ResponseTokens = planCall.Usage.ResponseTokens,
                        DurationMs = planCall.Usage.DurationMs,
                        ModelId = planCall.Usage.ModelId,
                        Provider = planCall.Usage.Provider,
                        ViewportImageBase64Png = viewportContext.ViewportImageBase64Png,
                        ViewportVerificationSummary = viewSummary
                    });
                }

                string effectiveUser = action == ChatAction.Message
                    ? ChatPromptBuilder.BuildEffectiveExecutionPrompt(user, Session)
                    : user;

                ReportStage("🔭 Inspecting active Grasshopper definition...");
                bool forceWholeCanvas = ChatPromptBuilder.RequestsWholeCanvasInspection(effectiveUser);
                IReadOnlyList<Guid>? explicitFallback = forceWholeCanvas ? Array.Empty<Guid>() : null;
                bool selectionFirst = !forceWholeCanvas;
                IndexStore store = EnsureIndexLoaded();
                (CanvasSnapshot snapshot, RhinoViewportSnapshot viewportSnapshot) = await UiThread.MutateActiveDocumentAsync(doc =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (_chatDocument != null && !ReferenceEquals(_chatDocument, doc))
                        throw new InvalidOperationException("The active definition changed. Start a New Chat before continuing.");
                    _chatDocument = doc;
                    Session.SpawnedNodeIds.RemoveWhere(id => doc.FindObject(id, false) == null);
                    Session.LastSpawnedNodeIds.RemoveAll(id => doc.FindObject(id, false) == null);
                    return (
                        CaptureChatSnapshot(doc, store, explicitFallback, selectionFirst: selectionFirst, fallbackToAllCanvasObjects: true),
                        RhinoViewportInspector.InspectActiveDoc(captureImage: captureBeforeImage));
                }).ConfigureAwait(false);

                if (action == ChatAction.SaveRecipe)
                {
                    if (snapshot.Nodes.Count == 0) return FailureResponse("Select a subgraph to save, or open a definition first.");
                    string name = string.IsNullOrWhiteSpace(prompt) ? "Chat recipe" : prompt.Substring(0, Math.Min(48, prompt.Length));
                    RecipeRecord recipe = RecipeStore.CreateFromCanvasSnapshot(name, prompt, snapshot);
                    if (recipe.Spec.Nodes.Count == 0) return FailureResponse("The selected nodes are not indexed and cannot be saved as a recipe.");
                    RecipeStore.SaveRecipe(recipe);
                    return new CopilotGenerationResponse { IsSuccess = true, StatusLine = $"Saved recipe '{name}'.", Explanation = $"Saved recipe '{name}' ({recipe.Spec.Nodes.Count} node(s), {recipe.Spec.Wires.Count} wire(s))." };
                }

                if (action == ChatAction.FixSelection && snapshot.Nodes.Count == 0)
                    return FailureResponse("No Grasshopper components found on canvas to fix.");
                if (action == ChatAction.ExplainSelection &&
                    snapshot.Nodes.Count == 0 &&
                    (!viewportSnapshot.HasActiveDocument || viewportSnapshot.TotalVisibleObjects == 0))
                    return FailureResponse("No Grasshopper components or visible Rhino viewport objects found to explain.");

                ReportStage("🔍 Retrieving matching Grasshopper components & saved recipes...");
                string retrievalQuery = ChatPromptBuilder.BuildRetrievalQuery(Session, effectiveUser);
                IReadOnlyList<ComponentRecord> shortlist = BuildShortlistForFix(store, snapshot, retrievalQuery, settings.RetrievalMaxItems);
                ReportStage($"🔧 Hydrating {shortlist.Count} candidate component pins...");
                await UiThread.MutateActiveDocumentAsync(doc => { EnsureChatDocument(doc); ParamHydrator.HydrateShortlist(shortlist); return true; }).ConfigureAwait(false);

                if (action == ChatAction.FixSelection)
                {
                    ReportStage("🩺 Inspecting selected input states and runtime errors...");
                    ChatInputState inputs = await UiThread.MutateActiveDocumentAsync(doc =>
                    { EnsureChatDocument(doc); return ChatInputInspector.Inspect(doc, snapshot.SelectedInstanceGuids); }).ConfigureAwait(false);
                    if ((inputs.MissingInputs.Count > 0 || inputs.InvalidInputs.Count > 0) && !useRhinoSelection)
                        return FinishChat(user, InputResponse(inputs));
                }

                bool patchOnly = snapshot.Nodes.Count > 0;
                IReadOnlyList<RecipeRecord> matchingRecipes = !patchOnly && action == ChatAction.Message
                    ? RecipeStore.RetrieveMatchingRecipes(
                        RecipeStore.LoadAll(sharedLibraryFolder: settings.SharedLibraryFolder),
                        retrievalQuery,
                        maxRecipes: 2)
                    : Array.Empty<RecipeRecord>();

                string system = action == ChatAction.ExplainSelection
                    ? PromptBuilder.BuildExplainSystemInstruction()
                    : ChatPromptBuilder.BuildSystem(shortlist, patchOnly);
                if (!effectiveUseRhinoSelection)
                {
                    system += "\nNever silently read Rhino selection. Empty required inputs need user data, sliders/panels, or explicit selection consent.";
                }
                bool allowPythonInitially = ChatPromptBuilder.ExplicitlyRequestsPythonScript(effectiveUser);
                JsonElement schema = patchOnly
                    ? GraphPatchSchema.Build(shortlist)
                    : SchemaBuilder.BuildResponseJsonSchema(shortlist, includeScript: allowPythonInitially);
                string basePayload = ChatPromptBuilder.Build(Session, snapshot, null, effectiveUser, shortlist, matchingRecipes, viewportSnapshot);

                if (action == ChatAction.ExplainSelection)
                {
                    ReportStage(snapshot.Nodes.Count > 0
                        ? $"💭 Thinking: explaining {snapshot.Nodes.Count} component(s) & Rhino scene with {settings.ModelId}..."
                        : $"💭 Thinking: explaining Rhino viewport scene with {settings.ModelId}...");
                    tokens = EstimateSend(system, basePayload, null);
                    LlmCallResult explainCall = await _llmClient.GenerateTextWithUsageAsync(apiKey, settings.ModelId, system, basePayload,
                        TimeSpan.FromSeconds(settings.RequestTimeoutSeconds), cancellationToken, settings.Provider, endpoint,
                        captureBeforeImage ? viewportSnapshot.ViewportImageBase64Png : null).ConfigureAwait(false);
                    PayloadAuditLogger.LogTurnCompletion(
                        "ChatScopedSnapshot",
                        explainCall.Usage.Provider,
                        settings.ModelId,
                        settings.SendCanvasData,
                        system,
                        basePayload,
                        explainCall.Usage.PromptTokens,
                        explainCall.Usage.ResponseTokens,
                        explainCall.Usage.DurationMs);
                    string explainViewSummary = RhinoViewportSnapshot.BuildDiffSummary(null, viewportSnapshot);
                    Session.LastViewportVerification = explainViewSummary;
                    return FinishChat(user, new CopilotGenerationResponse
                    {
                        IsSuccess = true,
                        Explanation = explainCall.Text,
                        StatusLine = snapshot.Nodes.Count > 0 ? "Definition & viewport explained." : "Rhino viewport explained.",
                        EstimatedInputTokens = tokens,
                        PromptTokens = explainCall.Usage.PromptTokens,
                        ResponseTokens = explainCall.Usage.ResponseTokens,
                        DurationMs = explainCall.Usage.DurationMs,
                        ModelId = explainCall.Usage.ModelId,
                        Provider = explainCall.Usage.Provider,
                        ViewportImageBase64Png = viewportSnapshot.ViewportImageBase64Png,
                        ViewportVerificationSummary = explainViewSummary
                    });
                }

                (bool validOutput, GraphPatch? patch, GraphSpec? graph, string explanation, List<string> validationErrors, int initialTokens, int genPromptTokens, int genResponseTokens, long genDurationMs) =
                    await GenerateAndValidateChatTurnAsync(
                        apiKey, settings, endpoint, system, basePayload, schema, patchOnly, action, effectiveUseRhinoSelection,
                        allowPythonInitially, snapshot, shortlist, captureBeforeImage ? viewportSnapshot.ViewportImageBase64Png : null, cancellationToken).ConfigureAwait(false);
                tokens += initialTokens;
                actualPromptTokens += genPromptTokens;
                actualResponseTokens += genResponseTokens;
                totalDurationMs += genDurationMs;

                if (!validOutput)
                {
                    CopilotGenerationResponse failure = PatchFailure(validationErrors, tokens);
                    failure.PromptTokens = actualPromptTokens;
                    failure.ResponseTokens = actualResponseTokens;
                    failure.DurationMs = totalDurationMs;
                    failure.ModelId = settings.ModelId;
                    failure.Provider = settings.Provider;
                    return failure;
                }

                bool hasCanvasEdits = patchOnly
                    ? (patch!.Ops.Count > 0 || effectiveUseRhinoSelection)
                    : (graph!.Nodes.Count > 0 || graph.Script != null || effectiveUseRhinoSelection);

                if (!hasCanvasEdits)
                {
                    return FinishChat(user, new CopilotGenerationResponse
                    {
                        IsSuccess = true,
                        Explanation = explanation,
                        StatusLine = "Answered without canvas changes.",
                        EstimatedInputTokens = tokens,
                        PromptTokens = actualPromptTokens,
                        ResponseTokens = actualResponseTokens,
                        DurationMs = totalDurationMs,
                        ModelId = settings.ModelId,
                        Provider = settings.Provider
                    });
                }

                ReportStage("⚡ Applying live preview to Grasshopper canvas & solving...");
                bool shouldBackupGh = (patch != null && patch.Ops.Count > 0 &&
                                      (patch.Ops.Any(o => !string.IsNullOrWhiteSpace(o.Op) &&
                                            o.Op.IndexOf("delete", StringComparison.OrdinalIgnoreCase) >= 0) ||
                                       patch.Ops.Count >= 10))
                                      || (graph != null && graph.Nodes.Count >= 12);
                string ghBackupPath = string.Empty;
                if (shouldBackupGh && TryBackupActiveDocument(out string autoBak))
                {
                    ghBackupPath = autoBak;
                }

                string? zoneLayoutNote = null;
                if (patch != null)
                {
                    GraphAutoLayout.PackPatchNodesInsideZone(patch, snapshot, out zoneLayoutNote);
                }
                else if (graph != null && snapshot.Zones != null && snapshot.Zones.Count > 0)
                {
                    CanvasZoneBounds? wsZone = snapshot.Zones.FirstOrDefault(z =>
                        string.Equals(z.Kind, "workspace", StringComparison.OrdinalIgnoreCase));
                    if (wsZone != null)
                    {
                        var existingInZone = snapshot.Nodes
                            .Where(n => wsZone.ContainsPoint(n.X, n.Y))
                            .Select(n => (n.X, n.Y))
                            .ToList();
                        GraphAutoLayout.ApplyZoneBoundedLayout(graph, wsZone, existingInZone, out zoneLayoutNote);
                    }
                }

                _previousChatScope.Clear();
                _previousChatScope.AddRange(Session.LastSpawnedNodeIds);
                var scope = new List<Guid>(snapshot.SelectedInstanceGuids);
                ChatInputState state = await UiThread.MutateActiveDocumentAsync(doc =>
                {
                    EnsureChatDocument(doc);
                    cancellationToken.ThrowIfCancellationRequested();
                    CanvasSnapshot current = CaptureChatSnapshot(doc, store, explicitFallback, selectionFirst: selectionFirst, fallbackToAllCanvasObjects: true);
                    EnsureUnchanged(snapshot, current);
                    transaction = new ChatTurnTransaction(doc);
                    if (graph != null) transaction.ApplyGraph(graph, snapshot, id => ResolveChatProxy(store, id));
                    else transaction.Apply(patch!, snapshot, id => ResolveChatProxy(store, id));
                    scope.AddRange(transaction.AddedNodeIds);
                    scope = scope.Distinct().Where(id => doc.FindObject(id, false) != null).ToList();
                    if (effectiveUseRhinoSelection)
                    {
                        bool hasSelectedRhinoObjects = RhinoDoc.ActiveDoc?.Objects?.GetSelectedObjects(false, false)?.Any() == true;
                        if (useRhinoSelection || hasSelectedRhinoObjects)
                        {
                            var bindingErrors = new List<string>();
                            transaction.MutateInputs(scope, () => bindingErrors.AddRange(ChatInputInspector.BindRhinoSelection(doc, scope)));
                            doc.NewSolution(false);
                            ChatInputState bound = ChatInputInspector.Inspect(doc, scope);
                            if (useRhinoSelection)
                            {
                                bound.InvalidInputs.AddRange(bindingErrors);
                            }
                            return bound;
                        }
                    }
                    return ChatInputInspector.Inspect(doc, scope);
                }).ConfigureAwait(false);

                int repairs = 0;
                var repairNotes = new List<string>();
                while (repairs < 3 && RuntimeRepairPolicy.ShouldRepair(state.MissingInputs, state.InvalidInputs, state.RuntimeMessages))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ReportStage($"🛠️ Auto-repairing runtime error (attempt {repairs + 1}/3)...");
                    CanvasSnapshot repairSnapshot = await UiThread.MutateActiveDocumentAsync(doc =>
                    {
                        EnsureChatDocument(doc);
                        return CaptureChatSnapshot(doc, store, scope, selectionFirst: false);
                    }).ConfigureAwait(false);
                    string repairUser = "Fix only the runtime errors from this turn using patch ops; all required inputs have been checked. Original request: " + effectiveUser;
                    string repairSystem = ChatPromptBuilder.BuildSystem(shortlist, true);
                    if (!effectiveUseRhinoSelection)
                    {
                        repairSystem += "\nNever silently read Rhino selection. Empty required inputs need user data or explicit selection consent; do not invent replacement geometry to hide missing inputs.";
                    }
                    string repairPayload = ChatPromptBuilder.Build(Session, repairSnapshot, state.RuntimeMessages, repairUser, shortlist);
                    JsonElement repairSchema = GraphPatchSchema.Build(shortlist);
                    tokens += EstimateSend(repairSystem, repairPayload, repairSchema.GetRawText());
                    repairs++;
                    GraphPatch fix;
                    try
                    {
                        LlmCallResult fixCall = await _llmClient.GenerateGraphJsonWithUsageAsync(apiKey, settings.ModelId, repairSystem, repairPayload, repairSchema,
                            TimeSpan.FromSeconds(settings.RequestTimeoutSeconds), cancellationToken, settings.Provider, endpoint).ConfigureAwait(false);
                        actualPromptTokens += fixCall.Usage.PromptTokens;
                        actualResponseTokens += fixCall.Usage.ResponseTokens;
                        totalDurationMs += fixCall.Usage.DurationMs;
                        PayloadAuditLogger.LogTurnCompletion(
                            "ChatRuntimeRepairScopedSnapshot",
                            fixCall.Usage.Provider,
                            settings.ModelId,
                            settings.SendCanvasData,
                            repairSystem,
                            repairPayload,
                            fixCall.Usage.PromptTokens,
                            fixCall.Usage.ResponseTokens,
                            fixCall.Usage.DurationMs);
                        string sanitizedFix = GraphPatch.SanitizeLlmPatchJson(fixCall.Text);
                        fix = JsonSerializer.Deserialize<GraphPatch>(sanitizedFix) ?? throw new JsonException("Empty repair patch.");
                    }
                    catch (Exception ex) when (ex is JsonException || ex is LlmApiException)
                    { repairNotes.Add("Auto-repair stopped: " + ex.Message); break; }
                    PatchValidationResult validation = GraphPatchValidator.Validate(fix, repairSnapshot, shortlist);
                    if (!validation.IsValid) { repairNotes.AddRange(validation.Errors.Select(e => "Repair rejected: " + e)); break; }
                    state = await UiThread.MutateActiveDocumentAsync(doc =>
                    {
                        EnsureChatDocument(doc);
                        cancellationToken.ThrowIfCancellationRequested();
                        EnsureUnchanged(repairSnapshot, CaptureChatSnapshot(doc, store, scope, false));
                        // Inputs may have been cleared by the user while the request was in flight.
                        ChatInputState before = ChatInputInspector.Inspect(doc, scope);
                        if (!RuntimeRepairPolicy.ShouldRepair(before.MissingInputs, before.InvalidInputs, before.RuntimeMessages)) return before;
                        transaction!.Apply(fix, repairSnapshot, id => ResolveChatProxy(store, id));
                        scope.AddRange(transaction.AddedNodeIds);
                        scope = scope.Distinct().Where(id => doc.FindObject(id, false) != null).ToList();
                        return ChatInputInspector.Inspect(doc, scope);
                    }).ConfigureAwait(false);
                    repairNotes.Add($"Auto-repair {repairs}: {fix.Explanation}");
                }

                string solvedSummary = string.Empty;
                string subGroupTitle = GraphAutoLayout.BuildSubGroupTitle(explanation, prompt);
                solvedSummary = await UiThread.MutateActiveDocumentAsync(doc =>
                {
                    EnsureChatDocument(doc);
                    if (transaction != null && transaction.AddedNodeIds.Count >= 2)
                    {
                        transaction.WrapAddedNodesInGroup(subGroupTitle);
                    }
                    return CanvasSerializer.SummarizeSolvedOutputs(
                        doc,
                        transaction?.AddedNodeIds ?? (IReadOnlyList<Guid>)scope,
                        id => Session.GetNodeId(id));
                }).ConfigureAwait(false);

                if (captureAfterImage)
                {
                    ReportStage("👁️ Capturing live Rhino viewport to verify rendered geometry...");
                }
                RhinoViewportSnapshot afterViewport = await CaptureViewportAfterRenderAsync(captureAfterImage).ConfigureAwait(false);
                string afterSummary = RhinoViewportSnapshot.BuildDiffSummary(viewportSnapshot, afterViewport);

                Session.LastSpawnedNodeIds.Clear();
                Session.LastSpawnedNodeIds.AddRange(scope);
                foreach (Guid id in transaction!.AddedNodeIds) Session.SpawnedNodeIds.Add(id);
                Session.PendingPlanSummary = string.Empty;
                Session.HasBuiltInCurrentSession = true;
                Session.LastExecutedSummary = explanation;
                Session.LastViewportVerification = afterSummary;

                lock (_previewLock) _chatPreview = transaction;
                transaction = null; // ownership passes to Accept/Reject
                OnPreviewStateChanged();
                CopilotGenerationResponse result = InputResponse(state);
                result.IsSuccess = true;
                result.BackupFilePath = ghBackupPath;
                result.NodeCount = scope.Count;
                result.AttemptsUsed = 1 + repairs;
                result.EstimatedInputTokens = tokens;
                result.PromptTokens = actualPromptTokens;
                result.ResponseTokens = actualResponseTokens;
                result.DurationMs = totalDurationMs;
                result.ModelId = settings.ModelId;
                result.Provider = settings.Provider;
                result.ViewportImageBase64Png = afterViewport.ViewportImageBase64Png;
                result.ViewportVerificationSummary = afterSummary;
                string extraNotes = string.Join("\n\n", new[] { solvedSummary, string.IsNullOrWhiteSpace(zoneLayoutNote) ? string.Empty : $"*({zoneLayoutNote})*" }
                    .Where(s => !string.IsNullOrWhiteSpace(s)));
                result.Explanation = explanation
                    + (string.IsNullOrWhiteSpace(extraNotes) ? string.Empty : "\n\n" + extraNotes)
                    + (repairNotes.Count > 0 ? "\n" + string.Join("\n", repairNotes) : "");
                int unresolvedInputCount = state.MissingInputs.Count + state.InvalidInputs.Count;
                result.StatusLine = unresolvedInputCount > 0
                    ? $"Draft placed on canvas, but preview is incomplete ({unresolvedInputCount} missing/invalid input(s) — assign Rhino geometry or switch to Direct Rhino 3D). Auto-repair attempts: {repairs}/3."
                    : $"Preview ready on canvas; Accept, Reject, or text a follow-up edit. Auto-repair attempts: {repairs}/3.";
                if (unresolvedInputCount > 0) result.Explanation += "\n" + InputResponse(state).StatusLine;
                if (repairs == 3 && state.RuntimeMessages.Any(m => m.StartsWith("[Error]", StringComparison.Ordinal)))
                    result.Explanation += "\nStopped after 3 repair attempts. Remaining errors are shown below.";
                return FinishChat(user, result);
            }
            catch (Exception ex)
            {
                if (transaction != null)
                    await RollbackChatAsync(transaction).ConfigureAwait(false);
                if (ex is OperationCanceledException)
                {
                    throw;
                }
                return new CopilotGenerationResponse
                {
                    StatusLine = "Chat failed: " + ex.Message,
                    EstimatedInputTokens = tokens,
                    PromptTokens = actualPromptTokens,
                    ResponseTokens = actualResponseTokens,
                    DurationMs = totalDurationMs
                };
            }
            finally { _chatGate.Release(); }
        }

        private async Task<(bool IsValid, GraphPatch? Patch, GraphSpec? Graph, string Explanation, List<string> Errors, int TotalTokens, int PromptTokens, int ResponseTokens, long DurationMs)>
            GenerateAndValidateChatTurnAsync(
                string apiKey,
                AppSettings settings,
                string? endpoint,
                string system,
                string basePayload,
                JsonElement schema,
                bool patchOnly,
                ChatAction action,
                bool useRhinoSelection,
                bool allowPythonInitially,
                CanvasSnapshot snapshot,
                IReadOnlyList<ComponentRecord> shortlist,
                string? viewportImageBase64Png,
                CancellationToken cancellationToken)
        {
            JsonElement activeSchema = schema;
            string schemaRaw = activeSchema.GetRawText();
            string currentPayload = basePayload;
            string lastRaw = string.Empty;
            var lastErrors = new List<string>();
            int totalTokens = 0;
            int promptTokens = 0;
            int responseTokens = 0;
            long durationMs = 0;

            Dictionary<string, ComponentRecord> shortlistMap = BuildSafeShortlistMap(shortlist);
            Dictionary<string, ComponentRecord> externalNodes = snapshot.BuildExternalSelectionRecordMap();

            for (int attempt = 0; attempt <= RepairLoop.MaxValidatorRetries; attempt++)
            {
                if (!patchOnly && !allowPythonInitially && attempt == RepairLoop.MaxValidatorRetries)
                {
                    activeSchema = SchemaBuilder.BuildResponseJsonSchema(shortlist, includeScript: true);
                    schemaRaw = activeSchema.GetRawText();
                }

                if (attempt > 0)
                {
                    ReportStage($"🔄 Self-correcting validation/schema issue (attempt {attempt + 1}/{RepairLoop.MaxValidatorRetries + 1})...");
                    currentPayload = ChatPromptBuilder.BuildValidationRepairPrompt(basePayload, lastRaw, lastErrors, patchOnly);
                }
                else
                {
                    ReportStage($"💭 Thinking: designing {(patchOnly ? "incremental graph patch" : "parametric definition")} with {settings.ModelId} ({shortlist.Count} candidates)...");
                }

                totalTokens += EstimateSend(system, currentPayload, schemaRaw);
                string auditAction = attempt == 0 ? "ChatScopedSnapshot" : $"ChatValidationRepairAttempt{attempt}";
                LlmCallResult callResult = await _llmClient.GenerateGraphJsonWithUsageAsync(
                    apiKey,
                    settings.ModelId,
                    system,
                    currentPayload,
                    activeSchema,
                    TimeSpan.FromSeconds(settings.RequestTimeoutSeconds),
                    cancellationToken,
                    settings.Provider,
                    endpoint,
                    attempt == 0 ? viewportImageBase64Png : null).ConfigureAwait(false);
                lastRaw = callResult.Text;
                promptTokens += callResult.Usage.PromptTokens;
                responseTokens += callResult.Usage.ResponseTokens;
                durationMs += callResult.Usage.DurationMs;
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

                ReportStage("✅ Validating component references, pins, and wire topology...");

                if (patchOnly)
                {
                    try
                    {
                        string sanitizedRaw = GraphPatch.SanitizeLlmPatchJson(lastRaw);
                        GraphPatch patch = JsonSerializer.Deserialize<GraphPatch>(sanitizedRaw) ?? throw new JsonException("Empty patch.");
                        PatchValidationResult validation = GraphPatchValidator.Validate(patch, snapshot, shortlist);
                        if (validation.IsValid)
                        {
                            return (true, patch, null, patch.Explanation, new List<string>(), totalTokens, promptTokens, responseTokens, durationMs);
                        }

                        lastErrors = new List<string>(validation.Errors);
                    }
                    catch (JsonException ex)
                    {
                        lastErrors = new List<string> { "JSON schema error: " + ex.Message };
                    }
                }
                else
                {
                    try
                    {
                        GraphSpec graph = JsonSerializer.Deserialize<GraphSpec>(lastRaw, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                            ?? throw new JsonException("Empty graph.");
                        if (graph.Nodes == null || graph.Wires == null || graph.Nodes.Any(n => n == null) || graph.Wires.Any(w => w == null))
                        {
                            throw new JsonException("Graph nodes and wires must not contain null.");
                        }

                        if (action == ChatAction.Message &&
                            !useRhinoSelection &&
                            graph.Nodes.Count == 0 &&
                            graph.Script == null &&
                            !string.IsNullOrWhiteSpace(graph.Explanation))
                        {
                            return (true, null, graph, graph.Explanation, new List<string>(), totalTokens, promptTokens, responseTokens, durationMs);
                        }

                        ValidationResult validation = GraphValidator.Validate(graph, shortlistMap, externalNodes, settings.MaxGraphNodes);
                        if (validation.IsValid)
                        {
                            if (settings.AutoLayout && graph.Nodes.Count > 1 && GraphAutoLayout.NeedsAutoLayout(graph))
                            {
                                GraphAutoLayout.ApplyLayeredLayout(graph);
                            }

                            return (true, null, graph, graph.Explanation, new List<string>(), totalTokens, promptTokens, responseTokens, durationMs);
                        }

                        lastErrors = validation.Errors.Select(e => e.ToString()).ToList();
                    }
                    catch (JsonException ex)
                    {
                        lastErrors = new List<string> { "JSON parse error: " + ex.Message };
                    }
                }
            }

            return (false, null, null, string.Empty, lastErrors, totalTokens, promptTokens, responseTokens, durationMs);
        }

        private static Dictionary<string, ComponentRecord> BuildSafeShortlistMap(IReadOnlyList<ComponentRecord> shortlist)
        {
            var map = new Dictionary<string, ComponentRecord>(StringComparer.OrdinalIgnoreCase);
            foreach (ComponentRecord record in shortlist)
            {
                if (record != null && !string.IsNullOrWhiteSpace(record.ShortId) && !map.ContainsKey(record.ShortId))
                {
                    map[record.ShortId] = record;
                }
            }

            return map;
        }

        private Task<(CanvasSnapshot Canvas, RhinoViewportSnapshot Viewport)> TryCaptureOptionalSnapshotAsync(bool captureImage)
        {
            var tcs = new TaskCompletionSource<(CanvasSnapshot, RhinoViewportSnapshot)>(TaskCreationOptions.RunContinuationsAsynchronously);
            UiThread.InvokeOnUi(() =>
            {
                RhinoViewportSnapshot viewport = RhinoViewportInspector.InspectActiveDoc(captureImage: captureImage);
                try
                {
                    IndexStore store = EnsureIndexLoaded();
                    GH_Document? doc = Instances.ActiveCanvas?.Document;
                    if (doc == null)
                    {
                        tcs.TrySetResult((new CanvasSnapshot(), viewport));
                        return;
                    }

                    tcs.TrySetResult((CaptureChatSnapshot(doc, store, fallbackToAllCanvasObjects: true), viewport));
                }
                catch (Exception)
                {
                    tcs.TrySetResult((new CanvasSnapshot(), viewport));
                }
            });
            return tcs.Task;
        }

        private static Task<RhinoViewportSnapshot> CaptureViewportAfterRenderAsync(bool captureImage)
        {
            var tcs = new TaskCompletionSource<RhinoViewportSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            UiThread.InvokeOnUi(() =>
            {
                try
                {
                    RhinoDoc.ActiveDoc?.Views?.Redraw();
                    tcs.TrySetResult(RhinoViewportInspector.InspectActiveDoc(captureImage: captureImage));
                }
                catch (Exception)
                {
                    tcs.TrySetResult(new RhinoViewportSnapshot());
                }
            });
            return tcs.Task;
        }

        private CanvasSnapshot CaptureChatSnapshot(
            GH_Document doc,
            IndexStore store,
            IReadOnlyList<Guid>? scope = null,
            bool selectionFirst = true,
            bool fallbackToAllCanvasObjects = true)
        {
            if (!selectionFirst)
            {
                // Explicit IDs avoid changing the user's selection or widening the repair scope.
                return CanvasSerializer.SerializeObjects(doc, store, scope ?? Array.Empty<Guid>(), Session.GetNodeId);
            }

            return CanvasSerializer.SerializeSelection(
                doc,
                store,
                false,
                scope ?? Session.LastSpawnedNodeIds,
                Session.GetNodeId,
                selectionFirst: true,
                fallbackToAllCanvasObjects: fallbackToAllCanvasObjects);
        }

        private void EnsureChatDocument(GH_Document doc)
        {
            if (!ReferenceEquals(doc, _chatDocument)) throw new InvalidOperationException("Active definition changed; return to the original document before continuing.");
        }

        private static Task RollbackChatAsync(ChatTurnTransaction transaction)
        {
            // Cancellation/document switching must roll back the owning document, not whichever
            // definition happens to be active by the time the network operation finishes.
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            UiThread.InvokeOnUi(() =>
            {
                void Restore(GH_Document doc)
                {
                    try { transaction.Reject(); completion.TrySetResult(true); }
                    catch (Exception ex) { completion.TrySetException(ex); }
                }
                GH_Document original = transaction.Document;
                if (original.SolutionState == GH_ProcessStep.PreProcess || original.SolutionState == GH_ProcessStep.Process)
                    original.ScheduleSolution(5, Restore);
                else Restore(original);
            });
            return completion.Task;
        }

        private static void EnsureUnchanged(CanvasSnapshot before, CanvasSnapshot after)
        {
            if (JsonSerializer.Serialize(before) != JsonSerializer.Serialize(after))
                throw new InvalidOperationException("The scoped canvas changed while the model was responding. Nothing was applied; send again to refresh context.");
        }

        private static IGH_ObjectProxy? ResolveChatProxy(IndexStore store, string id)
        {
            ComponentRecord? record = store.GetByShortId(id);
            return record == null ? null : Instances.ComponentServer?.EmitObjectProxy(record.ComponentGuid)
                ?? UserObjectFolderLoader.TryGetCompanyProxy(record.ComponentGuid);
        }

        private int EstimateSend(string system, string payload, string? schema)
        {
            int estimate = ChatPromptBuilder.EstimateTokens(system, payload, schema);
            TokenEstimateChanged?.Invoke(estimate);
            return estimate;
        }

        private CopilotGenerationResponse FinishChat(string user, CopilotGenerationResponse response)
        {
            int maxCtx = AppSettings.DefaultMaxContextTokens;
            try { maxCtx = AppSettings.Load().MaxContextTokens; } catch { }
            Session.CompleteTurn(user, string.IsNullOrWhiteSpace(response.Explanation) ? response.StatusLine : response.Explanation, maxCtx);
            Session.LastMessages.Clear();
            Session.LastMessages.AddRange(response.ValidatorWarnings);
            Session.LastMessages.AddRange(response.RuntimeMessages);
            return response;
        }

        private static CopilotGenerationResponse PatchFailure(List<string> errors, int tokens) => new CopilotGenerationResponse
        { StatusLine = "Patch validation failed; no changes applied.", ValidatorWarnings = errors, EstimatedInputTokens = tokens };

        private static CopilotGenerationResponse InputResponse(ChatInputState state)
        {
            var messages = new List<string>(state.RuntimeMessages);
            messages.AddRange(state.MissingInputs.Select(s => "[Missing input] " + s));
            messages.AddRange(state.InvalidInputs.Select(s => "[Invalid input] " + s));
            bool blocked = state.MissingInputs.Count > 0 || state.InvalidInputs.Count > 0;
            return new CopilotGenerationResponse { RuntimeMessages = messages, StatusLine = blocked
                ? "Automatic repair paused. Insert valid data into the listed inputs, or explicitly enable Use Rhino Selection and send again."
                : "No missing or invalid required inputs." };
        }
    }
}