using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GhCopilot.Core.Graph;
using GhCopilot.Core.Host;
using GhCopilot.Core.Index;
using GhCopilot.Core.Llm;
using GhCopilot.Core.Settings;
using GhCopilot.Gh2.Canvas;
using GhCopilot.Gh2.Index;
using Grasshopper2.Doc;
using Grasshopper2.UI;
using Rhino;

namespace GhCopilot.Gh2.Host
{
    /// <summary>
    /// Host bridge connecting Grasshopper 2 (Rhino 9) to <see cref="Copilot.Core"/> and the Mantis headless pipe.
    /// Reuses <see cref="IndexStore"/>, <see cref="Retriever"/>, <see cref="RepairLoop"/>, and <see cref="LlmClient"/>.
    /// </summary>
    public sealed class Grasshopper2HostBridge : IGrasshopperHostBridge, IChatHostBridge, IHeadlessChatBridge
    {
        private readonly object _indexLock = new object();
        private readonly object _previewLock = new object();
        private readonly LlmClient _llmClient = new LlmClient();
        private IndexStore? _indexStore;
        private int _lastCount = -1;
        private (Document Doc, Gh2SpawnResult Spawn)? _activePreview;

        public ChatSession Session => CopilotHostRegistry.SharedSession;

        public event Action<int>? TokenEstimateChanged { add { } remove { } }
        public event Action<string>? ProgressStageChanged;
        public event EventHandler? PreviewStateChanged;

        public bool IsCanvasCreated => Gh2CanvasSerializer.GetActiveDocument() != null;

        public int LoadedProxyCount
        {
            get
            {
                try
                {
                    return EnsureIndexLoaded().AllComponents.Count;
                }
                catch (Exception)
                {
                    return 0;
                }
            }
        }

        public bool HasActivePreview
        {
            get
            {
                lock (_previewLock)
                {
                    return _activePreview != null;
                }
            }
        }

        public string GetRuntimeStatusSummary()
        {
            Document? doc = Gh2CanvasSerializer.GetActiveDocument();
            AppSettings settings = AppSettings.Load();
            return $"Grasshopper2 Document={(doc != null ? "Ready" : "Not open")}, Provider={settings.Provider}, Model={settings.ModelId}, ActivePreview={HasActivePreview}";
        }

        public IndexStore EnsureIndexLoaded()
        {
            lock (_indexLock)
            {
                if (_indexStore != null && _lastCount > 0)
                {
                    return _indexStore;
                }

                string cacheKey = Gh2ProxyScanner.BuildCurrentSessionCacheKey();
                _indexStore = IndexStore.LoadOrBuild(
                    Gh2ProxyScanner.GetDefaultGh2CacheFilePath(),
                    cacheKey,
                    Gh2ProxyScanner.ScanCurrentSession);
                _lastCount = _indexStore.AllComponents.Count;
                return _indexStore;
            }
        }

        public string SpawnDemoGraph() => "Grasshopper 2 demo is triggered from the canvas.";

        public bool AcceptActivePreview()
        {
            lock (_previewLock)
            {
                if (_activePreview is null) return false;
                _activePreview = null;
            }
            PreviewStateChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }

        public bool RejectActivePreview()
        {
            (Document Doc, Gh2SpawnResult Spawn)? pending;
            lock (_previewLock)
            {
                pending = _activePreview;
                _activePreview = null;
            }

            if (pending is null) return false;
            RunOnUiThread(() =>
            {
                pending.Value.Spawn.Reject(pending.Value.Doc);
                return true;
            });
            PreviewStateChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }

        public string DumpIndexToJson()
        {
            IndexStore store = EnsureIndexLoaded();
            string path = Gh2ProxyScanner.GetDefaultGh2DumpFilePath();
            store.SaveToFile(path);
            return $"Dumped {store.AllComponents.Count} Grasshopper 2 objects to:\n{path}";
        }

        public string ReloadCompanyLibrary()
        {
            lock (_indexLock)
            {
                _indexStore = null;
                _lastCount = -1;
            }
            IndexStore store = EnsureIndexLoaded();
            return $"Reloaded {store.AllComponents.Count} Grasshopper 2 components.";
        }

        public string SaveSelectionAsRecipe(string recipeName, string description)
            => "Recipe saving is supported from Grasshopper 1 or Knowledge Book playbooks.";

        public void SaveApiKeyAndModel(string? apiKey, string? modelId)
        {
            AppSettings settings = AppSettings.Load();
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                SecretStore.SaveApiKey(apiKey);
            }
            if (!string.IsNullOrWhiteSpace(modelId))
            {
                settings.ModelId = modelId!.Trim();
                settings.Save();
            }
        }

        public string GetConfiguredModelId() => AppSettings.Load().ModelId;

        public Task<string> VerifyConfiguredModelAsync(CancellationToken cancellationToken = default)
        {
            AppSettings settings = AppSettings.Load();
            return Task.FromResult($"GH2 configured for {settings.Provider} / {settings.ModelId}");
        }

        public void ShowModelessCopilotWindow()
        {
            RunOnUiThread(() =>
            {
                try { RhinoApp.RunScript("_GhCopilot", false); } catch { }
                return true;
            });
        }

        public void NewChat() => Session.Clear();

        public async Task<string> GenerateGraphFromPromptAsync(string prompt, CancellationToken cancellationToken = default)
        {
            CopilotGenerationResponse resp = await SendHeadlessChatAsync(prompt, skipPlanFirst: true, captureViewport: false, cancellationToken).ConfigureAwait(false);
            return resp.StatusLine;
        }

        public Task<CopilotGenerationResponse> RunPromptAsync(string prompt, CancellationToken cancellationToken = default)
            => SendHeadlessChatAsync(prompt, skipPlanFirst: true, captureViewport: false, cancellationToken);

        public Task<CopilotGenerationResponse> SendChatAsync(
            string prompt,
            ChatAction action = ChatAction.Message,
            bool useRhinoSelection = false,
            CancellationToken cancellationToken = default)
            => SendHeadlessChatAsync(prompt, skipPlanFirst: false, captureViewport: false, cancellationToken);

        public async Task<CopilotGenerationResponse> ExplainSelectionAsync(string? userHint = null, CancellationToken cancellationToken = default)
        {
            return await SendHeadlessChatAsync(
                string.IsNullOrWhiteSpace(userHint) ? "Explain the active Grasshopper 2 canvas selection." : userHint!,
                skipPlanFirst: true,
                captureViewport: false,
                cancellationToken).ConfigureAwait(false);
        }

        public Task<CopilotGenerationResponse> FixSelectionAsync(string? userHint = null, CancellationToken cancellationToken = default)
            => SendHeadlessChatAsync(
                string.IsNullOrWhiteSpace(userHint) ? "Fix runtime errors on the active Grasshopper 2 canvas." : userHint!,
                skipPlanFirst: true,
                captureViewport: false,
                cancellationToken);

        public async Task<CopilotGenerationResponse> SendHeadlessChatAsync(
            string prompt,
            bool skipPlanFirst = true,
            bool captureViewport = false,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(prompt))
            {
                return ErrorResponse("Prompt must not be empty.");
            }

            AppSettings settings = AppSettings.Load();
            SecretStore.TryLoadApiKey(out string? loadedKey);
            string apiKey = loadedKey ?? string.Empty;
            string? endpoint = settings.GetEffectiveEndpointUrl();

            ProgressStageChanged?.Invoke("Scanning Grasshopper 2 components...");
            IndexStore store = EnsureIndexLoaded();
            CanvasSnapshot snapshot = RunOnUiThread(() =>
            {
                Document? doc = Gh2CanvasSerializer.GetActiveDocument();
                return Gh2CanvasSerializer.Capture(doc, store, selectionFirst: true);
            });

            IReadOnlyList<ComponentRecord> shortlist = Retriever.Retrieve(
                store.AllComponents,
                prompt,
                settings.RetrievalMaxItems);

            ProgressStageChanged?.Invoke($"Generating Grasshopper 2 graph via {settings.ModelId}...");
            RepairLoopResult gen = await RepairLoop.GenerateAndValidateAsync(
                _llmClient,
                apiKey,
                settings.ModelId,
                prompt + "\n[Target environment: Grasshopper 2 (.ghz) on Rhino 9]",
                shortlist,
                timeout: TimeSpan.FromSeconds(settings.RequestTimeoutSeconds),
                cancellationToken: cancellationToken,
                sendCanvasDataEnabled: settings.SendCanvasData,
                provider: settings.Provider,
                customEndpointUrl: endpoint,
                selectedContext: snapshot.Nodes.Count > 0 ? snapshot : null,
                autoLayout: true,
                maxNodeCount: settings.MaxGraphNodes).ConfigureAwait(false);

            if (!gen.IsSuccess || gen.Spec is null)
            {
                return ErrorResponse("Grasshopper 2 graph generation failed: " + string.Join("; ", gen.Errors), gen.AttemptsUsed, settings);
            }

            ProgressStageChanged?.Invoke("Spawning Grasshopper 2 components and solving...");
            (bool ok, Gh2SpawnResult? spawn, string? spawnError) = RunOnUiThread(() =>
            {
                Document? doc = Gh2CanvasSerializer.GetActiveDocument();
                if (doc is null)
                {
                    try
                    {
                        Editor.ShowEditor(true, null);
                        doc = Gh2CanvasSerializer.GetActiveDocument();
                    }
                    catch (Exception)
                    {
                        // Ignore editor auto-open failures.
                    }
                }

                if (doc is null)
                {
                    return (false, (Gh2SpawnResult?)null, "No active Grasshopper 2 document is open in Rhino 9.");
                }

                Gh2SpawnResult res = Gh2CanvasSpawner.Spawn(
                    doc,
                    gen.Spec,
                    shortId => store.GetByShortId(shortId),
                    guid => Gh2ProxyScanner.TryResolveType(guid, out Type? t) ? t : null);

                lock (_previewLock)
                {
                    _activePreview = (doc, res);
                }

                return (true, res, (string?)null);
            });

            if (!ok || spawn is null)
            {
                return ErrorResponse(spawnError ?? "Failed to spawn on Grasshopper 2 canvas.", gen.AttemptsUsed, settings);
            }

            return new CopilotGenerationResponse
            {
                IsSuccess = true,
                StatusLine = $"Built Grasshopper 2 definition ({spawn.AddedObjectIds.Count} object(s), {spawn.WireCount} wire(s)).",
                Explanation = string.IsNullOrWhiteSpace(gen.Spec.Explanation)
                    ? $"Created {spawn.AddedObjectIds.Count} Grasshopper 2 object(s) and {spawn.WireCount} wire(s)."
                    : gen.Spec.Explanation,
                NodeCount = spawn.AddedObjectIds.Count,
                WireCount = spawn.WireCount,
                AttemptsUsed = gen.AttemptsUsed,
                ValidatorWarnings = spawn.Warnings,
                RuntimeMessages = spawn.RuntimeMessages,
                ModelId = settings.ModelId,
                Provider = settings.Provider
            };
        }

        private static T RunOnUiThread<T>(Func<T> func)
        {
            T result = default!;
            Exception? captured = null;
            RhinoApp.InvokeOnUiThread((Action)(() =>
            {
                try
                {
                    result = func();
                }
                catch (Exception ex)
                {
                    captured = ex;
                }
            }));
            if (captured != null) throw captured;
            return result;
        }

        private static CopilotGenerationResponse ErrorResponse(string message, int attempts = 1, AppSettings? settings = null)
        {
            return new CopilotGenerationResponse
            {
                IsSuccess = false,
                StatusLine = message,
                AttemptsUsed = attempts,
                ValidatorWarnings = new List<string> { message },
                ModelId = settings?.ModelId ?? string.Empty,
                Provider = settings?.Provider ?? string.Empty
            };
        }
    }
}
