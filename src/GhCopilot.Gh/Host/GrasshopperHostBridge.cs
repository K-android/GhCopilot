using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GhCopilot.Core.Graph;
using GhCopilot.Core.Host;
using GhCopilot.Core.Index;
using GhCopilot.Core.Llm;
using GhCopilot.Core.Rhino;
using GhCopilot.Core.Settings;
using GhCopilot.Gh.Canvas;
using GhCopilot.Gh.Index;
using GhCopilot.UI;
using Grasshopper;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Special;
using Rhino;
using Rhino.DocObjects;

namespace GhCopilot.Gh.Host
{
    /// <summary>
    /// Exposes live Grasshopper host state, preview actions, index management, recipes,
    /// multi-provider BYOK generation, and canvas awareness.
    /// </summary>
    public sealed partial class GrasshopperHostBridge : IGrasshopperHostBridge, IGrasshopperFileBridge, IGrasshopperBakeBridge, IGrasshopperCanvasOrganizerBridge, IGrasshopperNavigatorBridge, IGrasshopperCanvasCaptureBridge, IChatHostBridge, IHeadlessChatBridge, IHeadlessProgressSource
    {
        private readonly object _previewLock = new object();
        private readonly object _indexLock = new object();
        private readonly LlmClient _llmClient = new LlmClient();
        private GroupPreview? _activePreview;
        private IndexStore? _indexStore;
        private int _lastIndexedProxyCount = -1;
        public event EventHandler? PreviewStateChanged;

        public bool IsCanvasCreated => Instances.ActiveCanvas != null;

        public int LoadedProxyCount => Instances.ComponentServer?.ObjectProxies?.Count ?? 0;

        public bool HasActivePreview
        {
            get
            {
                lock (_previewLock)
                {
                    return _chatPreview != null || (_activePreview != null && _activePreview.IsActive);
                }
            }
        }

        public string GetRuntimeStatusSummary()
        {
            string indexStatus;
            lock (_indexLock)
            {
                indexStatus = _indexStore is null
                    ? "Index=Not loaded"
                    : $"Index={_indexStore.AllComponents.Count} (FromCache={_indexStore.LoadedFromCache})";
            }

            AppSettings settings = AppSettings.Load();
            return $"Grasshopper ActiveCanvas={(IsCanvasCreated ? "Ready" : "Not open")}, Proxies={LoadedProxyCount}, {indexStatus}, Provider={settings.Provider}, Model={settings.ModelId}, ActivePreview={HasActivePreview}";
        }

        public IndexStore EnsureIndexLoaded()
        {
            lock (_indexLock)
            {
                int currentProxyCount = Instances.ComponentServer?.ObjectProxies?.Count ?? 0;
                if (_indexStore != null && _lastIndexedProxyCount == currentProxyCount)
                {
                    return _indexStore;
                }

                string cacheKey = ProxyScanner.BuildCurrentSessionCacheKey();
                _indexStore = IndexStore.LoadOrBuild(
                    IndexStore.GetDefaultCacheFilePath(),
                    cacheKey,
                    ProxyScanner.ScanCurrentSession);
                _lastIndexedProxyCount = currentProxyCount;

                return _indexStore;
            }
        }

        public string DumpIndexToJson()
        {
            IndexStore store = EnsureIndexLoaded();
            IReadOnlyList<ComponentRecord> sampleShortlist = Retriever.Retrieve(
                store.AllComponents,
                "slider addition panel circle line point extrude",
                40);
            ParamHydrator.HydrateShortlist(sampleShortlist);

            string dumpPath = IndexStore.GetDefaultDumpFilePath();
            store.SaveToFile(dumpPath);

            int nativeCount = store.AllComponents.Count(c => string.Equals(c.Source, "native", StringComparison.OrdinalIgnoreCase));
            int pluginCount = store.AllComponents.Count(c => string.Equals(c.Source, "plugin", StringComparison.OrdinalIgnoreCase));
            int userObjectCount = store.AllComponents.Count(c =>
                string.Equals(c.Source, "userobject", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(c.Source, "cluster", StringComparison.OrdinalIgnoreCase));

            return $"Dumped {store.AllComponents.Count} components (native={nativeCount}, plugin={pluginCount}, userobject/cluster={userObjectCount}, loadedFromCache={store.LoadedFromCache}) to:\n{dumpPath}";
        }

        public string ReloadCompanyLibrary()
        {
            lock (_indexLock)
            {
                _indexStore = null;
                _lastIndexedProxyCount = -1;
            }

            IndexStore store = EnsureIndexLoaded();
            CompanyLibraryScanResult scan = UserObjectFolderLoader.LastScanResult;
            int companyCount = store.AllComponents.Count(c => c.IsCompany);

            if (!scan.IsReachable)
            {
                return $"Company library warning: {string.Join("; ", scan.Warnings)}";
            }

            return scan.Warnings.Count > 0
                ? $"Loaded {companyCount} company item(s) ({store.AllComponents.Count} total). Warnings: {string.Join("; ", scan.Warnings)}"
                : $"Loaded {companyCount} company item(s) ({store.AllComponents.Count} total).";
        }

        public string SaveSelectionAsRecipe(string recipeName, string description)
        {
            if (string.IsNullOrWhiteSpace(recipeName))
            {
                return "Enter a recipe name or description in the Prompt box first.";
            }

            IndexStore store = EnsureIndexLoaded();
            string status = "Scheduled recipe capture on Grasshopper UI thread.";

            UiThread.MutateActiveDocument(
                doc =>
                {
                    CanvasSnapshot snapshot = CanvasSerializer.SerializeSelection(doc, store, includeNonSelectedNeighbors: false);
                    if (snapshot.SelectedInstanceGuids.Count == 0)
                    {
                        status = "Select at least one component on the Grasshopper canvas to save as a recipe.";
                        return;
                    }

                    RecipeRecord recipe = RecipeStore.CreateFromCanvasSnapshot(recipeName, description, snapshot);
                    if (recipe.Spec.Nodes.Count == 0)
                    {
                        status = "None of the selected components could be mapped to indexed proxies.";
                        return;
                    }

                    RecipeStore.SaveRecipe(recipe);
                    status = $"Saved recipe '{recipe.Name}' ({recipe.Spec.Nodes.Count} node(s), {recipe.Spec.Wires.Count} wire(s)) to {RecipeStore.GetDefaultRecipesPath()}.";
                },
                err => status = err);

            return status;
        }

        public void SaveApiKeyAndModel(string? apiKey, string? modelId)
        {
            AppSettings settings = AppSettings.Load();
            if (!string.IsNullOrWhiteSpace(modelId))
            {
                settings.ModelId = modelId!.Trim();
            }
            settings.Save();

            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                SecretStore.SaveApiKey(apiKey!.Trim());
            }
        }

        public string GetConfiguredModelId()
        {
            return AppSettings.Load().ModelId;
        }

        public async Task<string> VerifyConfiguredModelAsync(CancellationToken cancellationToken = default)
        {
            AppSettings settings = AppSettings.Load();
            if (!SecretStore.TryLoadApiKey(out string? apiKey) || string.IsNullOrWhiteSpace(apiKey))
            {
                return $"Model check skipped: no API key saved (or {SecretStore.EnvVarName} not set).";
            }

            string? endpoint = settings.GetEffectiveEndpointUrl();
            (_, string message) = await _llmClient
                .VerifyConfiguredModelAsync(apiKey!, settings.ModelId, cancellationToken, settings.Provider, endpoint)
                .ConfigureAwait(false);

            return message;
        }

        public void ShowModelessCopilotWindow()
        {
            UiThread.InvokeOnUi(CopilotPanel.ShowModelessForm);
        }

        public async Task<string> GenerateGraphFromPromptAsync(string prompt, CancellationToken cancellationToken = default)
        {
            CopilotGenerationResponse response = await RunPromptAsync(prompt, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccess)
            {
                return response.StatusLine;
            }

            var sb = new StringBuilder();
            sb.AppendLine(response.StatusLine);
            if (!string.IsNullOrWhiteSpace(response.Explanation))
            {
                sb.AppendLine($"Explanation: {response.Explanation}");
            }

            if (response.ValidatorWarnings.Count > 0)
            {
                sb.AppendLine($"Validator warnings ({response.ValidatorWarnings.Count}): {string.Join("; ", response.ValidatorWarnings)}");
            }

            if (response.RuntimeMessages.Count > 0)
            {
                sb.AppendLine($"Remaining runtime messages:\n- {string.Join("\n- ", response.RuntimeMessages)}");
            }

            return sb.ToString().TrimEnd();
        }

        public async Task<CopilotGenerationResponse> RunPromptAsync(string prompt, CancellationToken cancellationToken = default)
        {
            return await SendChatAsync(prompt, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        public async Task<CopilotGenerationResponse> ExplainSelectionAsync(
            string? userHint = null,
            CancellationToken cancellationToken = default)
        {
            return await SendChatAsync(userHint ?? string.Empty, ChatAction.ExplainSelection, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        public async Task<CopilotGenerationResponse> FixSelectionAsync(
            string? userHint = null,
            CancellationToken cancellationToken = default)
        {
            return await SendChatAsync(userHint ?? string.Empty, ChatAction.FixSelection, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        public string SpawnDemoGraph()
        {
            if (HasActivePreview || _chatGate.CurrentCount == 0)
            {
                return "Finish the pending turn first.";
            }

            string result = "Scheduled Phase 1 demo spawn on Grasshopper UI thread.";

            UiThread.MutateActiveDocument(
                doc =>
                {
                    try
                    {
                        RejectExistingPreviewIfActive(doc);

                        GraphSpec demo = CanvasSpawner.CreatePhase1DemoSpec();
                        GroupPreview preview = CanvasSpawner.Spawn(
                            doc,
                            demo,
                            CanvasSpawner.ResolveDemoProxy,
                            out List<string> warnings);

                        lock (_previewLock)
                        {
                            _activePreview = preview;
                        }

                        result = warnings.Count == 0
                            ? $"Spawned Phase 1 demo ({demo.Nodes.Count} nodes, {demo.Wires.Count} wires) inside preview group."
                            : $"Spawned Phase 1 demo with {warnings.Count} warning(s): {string.Join("; ", warnings)}";
                        OnPreviewStateChanged();
                    }
                    catch (Exception ex)
                    {
                        result = $"Spawn failed: {ex.Message}";
                    }
                },
                err => result = err);

            return result;
        }

        public bool AcceptActivePreview()
        {
            if (_chatGate.CurrentCount == 0)
            {
                return false;
            }

            bool accepted = false;

            UiThread.MutateActiveDocument(doc =>
            {
                lock (_previewLock)
                {
                    if (_chatPreview != null)
                    {
                        if (!ReferenceEquals(doc, _chatPreview.Document)) return;
                        _chatPreview.Accept();
                        _chatPreview = null;
                        Session.RecordPreviewDecision(true);
                        accepted = true;
                        OnPreviewStateChanged();
                        return;
                    }
                    if (_activePreview != null && _activePreview.IsActive)
                    {
                        accepted = _activePreview.Accept(doc);
                        if (accepted)
                        {
                            _activePreview = null;
                            OnPreviewStateChanged();
                        }
                    }
                }
            });

            return accepted;
        }

        public bool RejectActivePreview()
        {
            if (_chatGate.CurrentCount == 0)
            {
                return false;
            }

            bool rejected = false;

            UiThread.MutateActiveDocument(doc =>
            {
                lock (_previewLock)
                {
                    if (_chatPreview != null)
                    {
                        if (!ReferenceEquals(doc, _chatPreview.Document)) return;
                        _chatPreview.Reject();
                        _chatPreview = null;
                        Session.LastSpawnedNodeIds.Clear();
                        Session.LastSpawnedNodeIds.AddRange(_previousChatScope);
                        Session.SpawnedNodeIds.RemoveWhere(id => doc.FindObject(id, false) == null);
                        Session.RecordPreviewDecision(false);
                        rejected = true;
                        OnPreviewStateChanged();
                        return;
                    }
                    if (_activePreview != null && _activePreview.IsActive)
                    {
                        rejected = _activePreview.Reject(doc);
                        if (rejected)
                        {
                            _activePreview = null;
                            OnPreviewStateChanged();
                        }
                    }
                }
            });

            return rejected;
        }

        private void OnPreviewStateChanged()
        {
            PreviewStateChanged?.Invoke(this, EventArgs.Empty);
        }

        private static IReadOnlyList<ComponentRecord> BuildShortlistForFix(
            IndexStore store,
            CanvasSnapshot snapshot,
            string? userHint,
            int maxShortlistSize = AppSettings.DefaultRetrievalMaxItems)
        {
            int limit = Math.Max(AppSettings.MinRetrievalMaxItems, Math.Min(AppSettings.MaxRetrievalMaxItems, maxShortlistSize));
            var result = new List<ComponentRecord>(limit);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (CanvasNodeSnapshot node in snapshot.Nodes)
            {
                ComponentRecord? record = !string.IsNullOrWhiteSpace(node.ShortId)
                    ? store.GetByShortId(node.ShortId)
                    : store.GetByGuid(node.ComponentGuid);

                if (record != null && seen.Add(record.ShortId))
                {
                    result.Add(record);
                }
            }

            string retrievalQuery = string.Join(" ", new[]
            {
                userHint ?? string.Empty,
                string.Join(" ", snapshot.Nodes.Select(n => n.Name)),
                string.Join(" ", snapshot.Nodes.SelectMany(n => n.RuntimeMessages.Select(m => m.Message)))
            });

            foreach (ComponentRecord candidate in Retriever.Retrieve(store.AllComponents, retrievalQuery, limit))
            {
                if (result.Count >= limit)
                {
                    break;
                }

                if (seen.Add(candidate.ShortId))
                {
                    result.Add(candidate);
                }
            }

            return result;
        }

        private static bool TryLoadConfig(out AppSettings settings, out string apiKey, out string? error)
        {
            settings = AppSettings.Load();
            if (!SecretStore.TryLoadApiKey(out string? loadedKey) || string.IsNullOrWhiteSpace(loadedKey))
            {
                apiKey = string.Empty;
                error = $"No API key configured for {settings.Provider}. Save a key in Settings or set {SecretStore.EnvVarName}.";
                return false;
            }

            apiKey = loadedKey!;
            error = null;
            return true;
        }

        private static CopilotGenerationResponse FailureResponse(string statusLine)
        {
            return new CopilotGenerationResponse
            {
                IsSuccess = false,
                StatusLine = statusLine
            };
        }

        private void RejectExistingPreviewIfActive(GH_Document doc)
        {
            lock (_previewLock)
            {
                if (_activePreview != null && _activePreview.IsActive)
                {
                    _activePreview.Reject(doc);
                    _activePreview = null;
                }
            }
        }

        public bool TryBackupActiveDocument(out string backupPath)
        {
            string localPath = string.Empty;
            bool saved = false;
            try
            {
                UiThread.MutateActiveDocument(doc =>
                {
                    string docName = !string.IsNullOrWhiteSpace(doc.DisplayName)
                        ? doc.DisplayName
                        : (!string.IsNullOrWhiteSpace(doc.FilePath) ? Path.GetFileNameWithoutExtension(doc.FilePath) : "GrasshopperDef");
                    localPath = LocalWorkspaceSafetyStore.BuildBackupPath("grasshopper", docName, ".gh");
                    var io = new GH_DocumentIO(doc);
                    saved = io.SaveQuiet(localPath);
                    if (saved)
                    {
                        LocalWorkspaceSafetyStore.PruneOldBackups(
                            Path.GetDirectoryName(localPath) ?? LocalWorkspaceSafetyStore.GetBackupsDir("grasshopper"),
                            15);
                    }
                });
            }
            catch
            {
                saved = false;
            }
            backupPath = saved ? localPath : string.Empty;
            return saved;
        }

        public bool TrySaveActiveDocument(string? requestedPath, bool overwrite, out string savedPath, out string error)
        {
            string localPath = string.Empty;
            string localErr = string.Empty;
            bool ok = false;
            try
            {
                UiThread.MutateActiveDocument(doc =>
                {
                    string? docDir = !string.IsNullOrWhiteSpace(doc.FilePath) ? Path.GetDirectoryName(doc.FilePath) : null;
                    string fallbackName = !string.IsNullOrWhiteSpace(doc.DisplayName) ? doc.DisplayName : "MantisDefinition";
                    localPath = LocalWorkspaceSafetyStore.ResolveSafeOutputPath(requestedPath, "gh", ".gh", fallbackName, overwrite, docDir);
                    var io = new GH_DocumentIO(doc);
                    ok = io.SaveQuiet(localPath);
                    if (!ok) localErr = $"GH_DocumentIO.SaveQuiet returned false for '{localPath}'.";
                });
            }
            catch (Exception ex)
            {
                ok = false;
                localErr = ex.Message;
            }
            savedPath = ok ? localPath : string.Empty;
            error = localErr;
            return ok;
        }

        public bool TryOpenDocument(string filePath, out string status, out string error)
        {
            string localStatus = string.Empty;
            string localErr = string.Empty;
            bool ok = false;
            try
            {
                string raw = (filePath ?? string.Empty).Trim().Trim('"');
                if (!File.Exists(raw))
                {
                    status = string.Empty;
                    error = $"Grasshopper file not found: '{raw}'.";
                    return false;
                }
                string ext = (Path.GetExtension(raw) ?? string.Empty).ToLowerInvariant();
                if (ext != ".gh" && ext != ".ghx")
                {
                    status = string.Empty;
                    error = $"Expected .gh or .ghx file, got '{ext}'.";
                    return false;
                }

                UiThread.MutateActiveDocument(_ =>
                {
                    var io = new GH_DocumentIO();
                    if (!io.Open(raw) || io.Document == null)
                    {
                        localErr = $"Failed to open Grasshopper document '{raw}'.";
                        return;
                    }
                    Instances.DocumentServer.AddDocument(io.Document);
                    if (Instances.ActiveCanvas != null)
                        Instances.ActiveCanvas.Document = io.Document;
                    localStatus = $"Opened Grasshopper definition '{Path.GetFileName(raw)}' ({io.Document.ObjectCount} object(s)).";
                    ok = true;
                });
            }
            catch (Exception ex)
            {
                ok = false;
                localErr = ex.Message;
            }
            status = localStatus;
            error = localErr;
            return ok;
        }

        public GhBakeResult BakeToRhino(string scope, string? targetLayer = null, string? bimCategory = null, bool autoLayer = true)
        {
            string normScope = (scope ?? "selected").Trim().ToLowerInvariant();
            if (normScope != "selected" && normScope != "connected" && normScope != "document")
                normScope = "selected";

            var result = new GhBakeResult { Scope = normScope };
            string uiErr = string.Empty;

            UiThread.MutateActiveDocument(
                doc =>
                {
                    RhinoDoc? rdoc = RhinoDoc.ActiveDoc;
                    if (rdoc is null)
                    {
                        uiErr = "No active Rhino document is open for baking.";
                        return;
                    }

                    var candidates = new List<IGH_DocumentObject>();
                    if (normScope == "selected")
                    {
                        candidates.AddRange(doc.SelectedObjects());
                    }
                    else if (normScope == "connected")
                    {
                        var seeds = doc.SelectedObjects().ToList();
                        if (seeds.Count == 0)
                        {
                            uiErr = "Select at least one component on the Grasshopper canvas to bake its connected graph.";
                            return;
                        }
                        var visited = new HashSet<Guid>();
                        var queue = new Queue<IGH_DocumentObject>();
                        foreach (var s in seeds)
                        {
                            if (s != null && visited.Add(s.InstanceGuid)) queue.Enqueue(s);
                        }

                        IEnumerable<IGH_Param> EnumParams(IGH_DocumentObject obj)
                        {
                            if (obj is IGH_Param p) yield return p;
                            else if (obj is IGH_Component comp)
                            {
                                foreach (var ip in comp.Params.Input) yield return ip;
                                foreach (var op in comp.Params.Output) yield return op;
                            }
                        }

                        while (queue.Count > 0)
                        {
                            var cur = queue.Dequeue();
                            candidates.Add(cur);
                            foreach (var prm in EnumParams(cur))
                            {
                                foreach (var src in prm.Sources)
                                {
                                    var owner = src.Attributes?.GetTopLevel?.DocObject ?? src;
                                    if (owner != null && visited.Add(owner.InstanceGuid)) queue.Enqueue(owner);
                                }
                                foreach (var rec in prm.Recipients)
                                {
                                    var owner = rec.Attributes?.GetTopLevel?.DocObject ?? rec;
                                    if (owner != null && visited.Add(owner.InstanceGuid)) queue.Enqueue(owner);
                                }
                            }
                        }
                    }
                    else
                    {
                        candidates.AddRange(doc.Objects);
                    }

                    var bakeTargets = new List<IGH_BakeAwareObject>();
                    foreach (var obj in candidates)
                    {
                        if (obj is null || obj is GH_Group) continue;
                        if (obj is IGH_BakeAwareObject bakeObj && bakeObj.IsBakeCapable)
                        {
                            if (normScope != "selected" && obj is IGH_PreviewObject prevObj && prevObj.Hidden)
                                continue;
                            bakeTargets.Add(bakeObj);
                        }
                    }

                    if (bakeTargets.Count == 0)
                    {
                        result.Warnings.Add(normScope == "selected"
                            ? "No selected Grasshopper components contain bakeable geometry."
                            : "No preview-visible Grasshopper objects matched the selected bake scope.");
                        result.Summary = result.Warnings[0];
                        return;
                    }

                    var layerSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (!rdoc.UndoRecordingEnabled)
                    {
                        rdoc.UndoRecordingEnabled = true;
                    }
                    uint undoSerial = !global::Rhino.Commands.Command.InCommand()
                        ? rdoc.BeginUndoRecord($"Mantis GH Bake ({normScope})")
                        : 0;
                    try
                    {
                        foreach (var bakeObj in bakeTargets)
                        {
                            if (!(bakeObj is IGH_DocumentObject docObj)) continue;
                            string label = string.IsNullOrWhiteSpace(docObj.NickName) ? docObj.Name : docObj.NickName;
                            BimLayerAssignment layerInfo = autoLayer
                                ? BimAutoLayerRouter.Resolve(bimCategory, label + " " + docObj.Name, targetLayer, null)
                                : new BimLayerAssignment
                                {
                                    LayerPath = string.IsNullOrWhiteSpace(targetLayer) ? "BIM::A-GENM" : targetLayer!.Trim(),
                                    BimCategory = string.IsNullOrWhiteSpace(bimCategory) ? "Generic Models" : bimCategory!.Trim(),
                                    ColorRgb = new[] { 107, 114, 128 }
                                };

                            int layerIdx = EnsureRhinoLayer(rdoc, layerInfo.LayerPath, layerInfo.ColorRgb);
                            var attrs = rdoc.CreateDefaultAttributes();
                            if (layerIdx >= 0) attrs.LayerIndex = layerIdx;
                            if (!string.IsNullOrWhiteSpace(label)) attrs.Name = label;
                            attrs.SetUserString(BimRoundTripMetadata.KeyCategory, layerInfo.BimCategory);
                            attrs.SetUserString(BimRoundTripMetadata.KeySyncId, Guid.NewGuid().ToString("N").Substring(0, 12));
                            attrs.SetUserString("BIM_SourceGhComponent", docObj.Name ?? label);

                            var bakedIds = new List<Guid>();
                            bakeObj.BakeGeometry(rdoc, attrs, bakedIds);
                            if (bakedIds.Count > 0)
                            {
                                layerSet.Add(layerInfo.LayerPath);
                                foreach (Guid bid in bakedIds)
                                {
                                    result.BakedObjectIds.Add(bid.ToString());
                                }
                            }
                        }
                        rdoc.Views?.Redraw();
                    }
                    finally
                    {
                        if (undoSerial > 0) rdoc.EndUndoRecord(undoSerial);
                        if (!rdoc.UndoRecordingEnabled) rdoc.UndoRecordingEnabled = true;
                    }

                    result.BakedCount = result.BakedObjectIds.Count;
                    result.TargetLayers = layerSet.OrderBy(l => l, StringComparer.OrdinalIgnoreCase).ToList();
                    result.Ok = result.BakedCount > 0;
                    result.Summary = result.Ok
                        ? $"Baked {result.BakedCount} object(s) from Grasshopper ({normScope}) into layer(s): {string.Join(", ", result.TargetLayers)}"
                        : "Selected components produced 0 bakeable Rhino objects.";
                },
                err => uiErr = err);

            if (!string.IsNullOrWhiteSpace(uiErr))
            {
                result.Ok = false;
                result.Summary = uiErr;
                result.Warnings.Add(uiErr);
            }
            return result;
        }

        private static int EnsureRhinoLayer(RhinoDoc doc, string layerPath, int[] colorRgb)
        {
            string[] segments = (layerPath ?? string.Empty).Split(new[] { "::" }, StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0) return -1;
            Guid parentId = Guid.Empty;
            string cur = string.Empty;
            int idx = -1;
            for (int i = 0; i < segments.Length; i++)
            {
                string seg = segments[i].Trim();
                if (string.IsNullOrEmpty(seg)) return -1;
                cur = string.IsNullOrEmpty(cur) ? seg : cur + "::" + seg;
                idx = doc.Layers.FindByFullPath(cur, -1);
                if (idx < 0)
                {
                    var layer = new Layer { Name = seg };
                    if (parentId != Guid.Empty) layer.ParentLayerId = parentId;
                    if (i == segments.Length - 1 && colorRgb != null && colorRgb.Length >= 3)
                    {
                        layer.Color = System.Drawing.Color.FromArgb(colorRgb[0], colorRgb[1], colorRgb[2]);
                    }
                    idx = doc.Layers.Add(layer);
                    if (idx < 0) return -1;
                }
                Layer l = doc.Layers.FindIndex(idx);
                parentId = l != null ? l.Id : Guid.Empty;
            }
            return idx;
        }

        public GhOrganizeResult CreateCanvasZoneOrLock(string kind, string name)
        {
            bool isLock = string.Equals((kind ?? string.Empty).Trim(), "lock", StringComparison.OrdinalIgnoreCase);
            string requestedName = (name ?? string.Empty).Trim();
            var result = new GhOrganizeResult();
            string uiErr = string.Empty;

            UiThread.MutateActiveDocument(
                doc =>
                {
                    string tag;
                    if (isLock)
                    {
                        string lockLabel = string.IsNullOrWhiteSpace(requestedName) ? "Protected Region" : requestedName;
                        tag = $"[LOCK] {lockLabel}";
                    }
                    else if (!string.IsNullOrWhiteSpace(requestedName) &&
                             !string.Equals(requestedName, "Workspace", StringComparison.OrdinalIgnoreCase))
                    {
                        tag = requestedName.StartsWith("Workspace", StringComparison.OrdinalIgnoreCase) ||
                              requestedName.StartsWith("[ZONE]", StringComparison.OrdinalIgnoreCase)
                            ? requestedName
                            : $"Workspace {requestedName}";
                    }
                    else
                    {
                        int existingZones = doc.Objects.OfType<GH_Group>().Count(g =>
                        {
                            string n = (g?.NickName ?? string.Empty).Trim();
                            return n.StartsWith("Workspace", StringComparison.OrdinalIgnoreCase) ||
                                   n.StartsWith("[ZONE]", StringComparison.OrdinalIgnoreCase) ||
                                   n.StartsWith("[WORKSPACE]", StringComparison.OrdinalIgnoreCase);
                        });
                        tag = $"Workspace {existingZones + 1}";
                    }

                    var selected = doc.SelectedObjects()
                        .Where(o => o != null && !(o is GH_Group))
                        .ToList();
                    if (selected.Count == 0)
                    {
                        var vis = Instances.ActiveCanvas?.Viewport?.VisibleRegion ?? System.Drawing.RectangleF.Empty;
                        if (!vis.IsEmpty)
                        {
                            selected = doc.Objects
                                .Where(o => o != null && !(o is GH_Group) && o.Attributes != null && vis.IntersectsWith(o.Attributes.Bounds))
                                .ToList();
                        }
                    }
                    if (selected.Count == 0)
                    {
                        uiErr = $"Select at least one component on the Grasshopper canvas to wrap in {tag}.";
                        return;
                    }

                    var grp = new GH_Group();
                    grp.CreateAttributes();
                    grp.NickName = tag;
                    grp.Border = GH_GroupBorder.Box;
                    grp.Colour = isLock
                        ? System.Drawing.Color.FromArgb(60, 239, 68, 68)
                        : System.Drawing.Color.FromArgb(36, 59, 130, 246);
                    doc.AddObject(grp, false);
                    doc.UndoUtil.RecordAddObjectEvent($"Mantis Create {tag}", grp);

                    foreach (var obj in selected)
                    {
                        grp.AddObject(obj.InstanceGuid);
                        if (isLock && obj is IGH_ActiveObject activeObj)
                        {
                            activeObj.Locked = activeObj.Locked; // Keep computing while protecting from AI edits
                        }
                    }
                    grp.ExpireCaches();
                    Instances.ActiveCanvas?.Refresh();

                    result.Ok = true;
                    result.GroupsCreated = 1;
                    result.NodesGrouped = selected.Count;
                    result.Summary = $"Wrapped {selected.Count} component(s) in '{tag}'.";
                },
                err => uiErr = err);

            if (!string.IsNullOrWhiteSpace(uiErr))
            {
                result.Ok = false;
                result.Summary = uiErr;
                result.Warnings.Add(uiErr);
            }
            return result;
        }

        public GhOrganizeResult OrganizeAndGroupCanvas(bool groupByStage = true)
        {
            var result = new GhOrganizeResult();
            string uiErr = string.Empty;

            UiThread.MutateActiveDocument(
                doc =>
                {
                    var alreadyGrouped = new HashSet<Guid>();
                    foreach (GH_Group existing in doc.Objects.OfType<GH_Group>())
                    {
                        if (existing?.ObjectIDs == null) continue;
                        foreach (Guid id in existing.ObjectIDs) alreadyGrouped.Add(id);
                    }

                    var loose = doc.Objects
                        .Where(o => o != null && !(o is GH_Group) && !alreadyGrouped.Contains(o.InstanceGuid))
                        .ToList();

                    if (loose.Count == 0)
                    {
                        result.Ok = true;
                        result.Summary = "All components on this canvas are already organized inside groups.";
                        return;
                    }

                    var buckets = new Dictionary<string, (System.Drawing.Color Color, List<IGH_DocumentObject> Items)>
                    {
                        ["Inputs & Params"] = (System.Drawing.Color.FromArgb(90, 59, 130, 246), new List<IGH_DocumentObject>()),
                        ["Scripts & Generators"] = (System.Drawing.Color.FromArgb(90, 139, 92, 246), new List<IGH_DocumentObject>()),
                        ["Outputs & Display"] = (System.Drawing.Color.FromArgb(90, 16, 185, 129), new List<IGH_DocumentObject>()),
                        ["Geometry & Logic"] = (System.Drawing.Color.FromArgb(90, 20, 184, 166), new List<IGH_DocumentObject>())
                    };

                    foreach (var obj in loose)
                    {
                        string objName = obj.Name ?? string.Empty;
                        string cat = obj.Category ?? string.Empty;
                        bool isInputOnly = obj is IGH_Param p && p.Sources.Count == 0;
                        bool isOutputSink = (obj is IGH_Component c && c.Params.Output.All(o => o.Recipients.Count == 0)) ||
                                            objName.IndexOf("Preview", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                            (obj is Grasshopper.Kernel.Special.GH_Panel pan && pan.Sources.Count > 0 && pan.Recipients.Count == 0);
                        bool isScript = objName.IndexOf("Script", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                        objName.IndexOf("Python", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                        cat.IndexOf("Script", StringComparison.OrdinalIgnoreCase) >= 0;

                        if (isScript) buckets["Scripts & Generators"].Items.Add(obj);
                        else if (isInputOnly || string.Equals(cat, "Params", StringComparison.OrdinalIgnoreCase) && objName.IndexOf("Slider", StringComparison.OrdinalIgnoreCase) >= 0)
                            buckets["Inputs & Params"].Items.Add(obj);
                        else if (isOutputSink) buckets["Outputs & Display"].Items.Add(obj);
                        else buckets["Geometry & Logic"].Items.Add(obj);
                    }

                    foreach (var kv in buckets)
                    {
                        if (kv.Value.Items.Count == 0) continue;
                        var grp = new GH_Group();
                        grp.CreateAttributes();
                        grp.NickName = kv.Key;
                        grp.Border = GH_GroupBorder.Box;
                        grp.Colour = kv.Value.Color;
                        doc.AddObject(grp, false);
                        doc.UndoUtil.RecordAddObjectEvent("Mantis Auto-Group " + kv.Key, grp);
                        foreach (var item in kv.Value.Items)
                        {
                            grp.AddObject(item.InstanceGuid);
                            result.NodesGrouped++;
                        }
                        grp.ExpireCaches();
                        result.GroupsCreated++;
                    }

                    Instances.ActiveCanvas?.Refresh();
                    result.Ok = true;
                    result.Summary = $"Organized {result.NodesGrouped} ungrouped component(s) into {result.GroupsCreated} group(s).";
                },
                err => uiErr = err);

            if (!string.IsNullOrWhiteSpace(uiErr))
            {
                result.Ok = false;
                result.Summary = uiErr;
                result.Warnings.Add(uiErr);
            }
            return result;
        }

        public GhSolveDiagnosticsReport DiagnoseCanvasSolve()
        {
            var report = new GhSolveDiagnosticsReport();
            string uiErr = string.Empty;

            UiThread.MutateActiveDocument(
                doc =>
                {
                    var loadedProxyGuids = new HashSet<Guid>();
                    var proxyLibs = new Dictionary<Guid, string>();
                    var libNames = new Dictionary<Guid, string>();
                    try
                    {
                        GH_ComponentServer? server = Instances.ComponentServer;
                        if (server?.Libraries != null)
                        {
                            foreach (GH_AssemblyInfo lib in server.Libraries)
                            {
                                if (lib != null && lib.Id != Guid.Empty && !string.IsNullOrWhiteSpace(lib.Name))
                                {
                                    libNames[lib.Id] = lib.Name;
                                }
                            }
                        }
                        if (server?.ObjectProxies != null)
                        {
                            foreach (IGH_ObjectProxy p in server.ObjectProxies)
                            {
                                if (p != null && p.Guid != Guid.Empty)
                                {
                                    loadedProxyGuids.Add(p.Guid);
                                    if (p.LibraryGuid != Guid.Empty && libNames.TryGetValue(p.LibraryGuid, out string? ln))
                                    {
                                        proxyLibs[p.Guid] = ln;
                                    }
                                }
                            }
                        }
                    }
                    catch { }

                    int idx = 0;
                    foreach (IGH_DocumentObject obj in doc.Objects)
                    {
                        if (obj is null || obj is GH_Group) continue;
                        idx++;
                        string nodeId = "obj_" + idx;
                        string instGuid = obj.InstanceGuid.ToString("D");
                        string dispName = !string.IsNullOrWhiteSpace(obj.NickName) && !string.Equals(obj.NickName, obj.Name, StringComparison.OrdinalIgnoreCase)
                            ? $"{obj.Name} ({obj.NickName})"
                            : (obj.Name ?? obj.GetType().Name);

                        string typeName = obj.GetType().Name ?? string.Empty;
                        bool looksPlaceholder = typeName.IndexOf("Placeholder", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                typeName.IndexOf("Unknown", StringComparison.OrdinalIgnoreCase) >= 0;
                        bool isSpecialBuiltIn = obj is GH_Scribble || obj is GH_Markup || obj is GH_Panel || obj is GH_NumberSlider ||
                                                typeName.IndexOf("Sketch", StringComparison.OrdinalIgnoreCase) >= 0;

                        if (looksPlaceholder || (!isSpecialBuiltIn && obj.ComponentGuid != Guid.Empty && loadedProxyGuids.Count > 0 && !loadedProxyGuids.Contains(obj.ComponentGuid)))
                        {
                            string hint = proxyLibs.TryGetValue(obj.ComponentGuid, out string? libHint)
                                ? libHint
                                : "Missing third-party Grasshopper plugin (.gha)";
                            report.MissingPlugins.Add(new GhMissingPluginInfo
                            {
                                Name = dispName,
                                ComponentGuid = obj.ComponentGuid.ToString("D"),
                                PluginHint = hint,
                                InstanceGuid = instGuid
                            });
                        }

                        if (obj is IGH_ActiveObject active)
                        {
                            IList<string>? errs = active.RuntimeMessages(GH_RuntimeMessageLevel.Error);
                            if (errs != null)
                            {
                                foreach (string msg in errs)
                                {
                                    if (string.IsNullOrWhiteSpace(msg)) continue;
                                    report.ErrorCount++;
                                    if (report.Issues.Count < 100)
                                    {
                                        report.Issues.Add(new GhSolveIssue
                                        {
                                            NodeId = nodeId,
                                            InstanceGuid = instGuid,
                                            Name = dispName,
                                            Level = "Error",
                                            Message = msg
                                        });
                                    }
                                }
                            }

                            IList<string>? warns = active.RuntimeMessages(GH_RuntimeMessageLevel.Warning);
                            if (warns != null)
                            {
                                foreach (string msg in warns)
                                {
                                    if (string.IsNullOrWhiteSpace(msg)) continue;
                                    report.WarningCount++;
                                    if (report.Issues.Count < 100)
                                    {
                                        report.Issues.Add(new GhSolveIssue
                                        {
                                            NodeId = nodeId,
                                            InstanceGuid = instGuid,
                                            Name = dispName,
                                            Level = "Warning",
                                            Message = msg
                                        });
                                    }
                                }
                            }
                        }
                    }

                    report.TotalComponents = idx;
                    report.MissingPluginCount = report.MissingPlugins.Count;
                    report.Ok = true;
                    report.Summary =
                        $"Solve Diagnosis ({report.TotalComponents} components): {report.ErrorCount} error(s), {report.WarningCount} warning(s), {report.MissingPluginCount} missing plugin(s).";
                },
                err => uiErr = err);

            if (!string.IsNullOrWhiteSpace(uiErr))
            {
                report.Ok = false;
                report.Summary = uiErr;
            }
            return report;
        }

        public GhCanvasMapResult InspectCanvasNavigation(string? searchQuery = null)
        {
            var result = new GhCanvasMapResult();
            string uiErr = string.Empty;
            string q = (searchQuery ?? string.Empty).Trim();

            UiThread.MutateActiveDocument(
                doc =>
                {
                    var objByGuid = new Dictionary<Guid, IGH_DocumentObject>();
                    foreach (IGH_DocumentObject o in doc.Objects)
                    {
                        if (o != null) objByGuid[o.InstanceGuid] = o;
                    }

                    int nonGroupCount = 0;
                    foreach (IGH_DocumentObject o in doc.Objects)
                    {
                        if (o != null && !(o is GH_Group)) nonGroupCount++;
                    }
                    result.TotalObjects = nonGroupCount;

                    // 1. Group Summary Cards
                    foreach (GH_Group grp in doc.Objects.OfType<GH_Group>())
                    {
                        if (grp is null) continue;
                        string nick = string.IsNullOrWhiteSpace(grp.NickName) ? "(Unnamed Group)" : grp.NickName.Trim();
                        string kind = "group";
                        if (nick.StartsWith("[LOCK]", StringComparison.OrdinalIgnoreCase) || nick.StartsWith("[LOCKED]", StringComparison.OrdinalIgnoreCase))
                            kind = "lock";
                        else if (nick.StartsWith("[ZONE]", StringComparison.OrdinalIgnoreCase) || nick.StartsWith("[WORKSPACE]", StringComparison.OrdinalIgnoreCase))
                            kind = "workspace";

                        int memberCount = 0;
                        int errCount = 0;
                        int warnCount = 0;
                        var sampleNames = new List<string>();
                        if (grp.ObjectIDs != null)
                        {
                            foreach (Guid mid in grp.ObjectIDs)
                            {
                                if (!objByGuid.TryGetValue(mid, out IGH_DocumentObject? member) || member is null) continue;
                                memberCount++;
                                if (sampleNames.Count < 4)
                                {
                                    sampleNames.Add(string.IsNullOrWhiteSpace(member.NickName) ? member.Name : member.NickName);
                                }
                                if (member is IGH_ActiveObject active)
                                {
                                    errCount += active.RuntimeMessages(GH_RuntimeMessageLevel.Error)?.Count ?? 0;
                                    warnCount += active.RuntimeMessages(GH_RuntimeMessageLevel.Warning)?.Count ?? 0;
                                }
                            }
                        }

                        var b = grp.Attributes?.Bounds ?? System.Drawing.RectangleF.Empty;
                        result.Groups.Add(new GhGroupSummaryCard
                        {
                            InstanceGuid = grp.InstanceGuid.ToString("D"),
                            Name = nick,
                            Kind = kind,
                            MemberCount = memberCount,
                            ErrorCount = errCount,
                            WarningCount = warnCount,
                            CenterX = b.X + (b.Width * 0.5f),
                            CenterY = b.Y + (b.Height * 0.5f),
                            Summary = sampleNames.Count > 0 ? string.Join(", ", sampleNames) : "Empty group"
                        });
                    }

                    // 2. Named "Doors" & Hidden Wireless Wires
                    var seenDoors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var namedStandaloneInputs = new Dictionary<string, List<IGH_Param>>(StringComparer.OrdinalIgnoreCase);
                    var namedStandaloneOutputs = new Dictionary<string, List<IGH_Param>>(StringComparer.OrdinalIgnoreCase);
                    var genericParamNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    {
                        "Geometry", "Brep", "Curve", "Point", "Vector", "Plane", "Number", "Integer", "Text", "Boolean", "Mesh", "Surface", "Data", "Relay", "Panel", "Number Slider"
                    };

                    void ScanParamForDoors(IGH_DocumentObject owner, IGH_Param prm)
                    {
                        if (prm is null) return;
                        string ownerLabel = string.IsNullOrWhiteSpace(owner.NickName) || string.Equals(owner.NickName, owner.Name, StringComparison.OrdinalIgnoreCase)
                            ? (owner.Name ?? "Node")
                            : $"{owner.Name} ({owner.NickName})";

                        if (prm.WireDisplay == GH_ParamWireDisplay.hidden && prm.Sources != null)
                        {
                            foreach (IGH_Param src in prm.Sources)
                            {
                                if (src is null) continue;
                                IGH_DocumentObject srcOwner = src.Attributes?.GetTopLevel?.DocObject ?? src;
                                string srcLabel = string.IsNullOrWhiteSpace(srcOwner.NickName) ? (srcOwner.Name ?? "Source") : srcOwner.NickName;
                                string dKey = $"W|{srcOwner.InstanceGuid:N}|{owner.InstanceGuid:N}|{prm.NickName}";
                                if (seenDoors.Add(dKey) && result.Doors.Count < 40)
                                {
                                    result.Doors.Add(new GhDoorLink
                                    {
                                        Name = string.IsNullOrWhiteSpace(prm.NickName) ? $"{srcLabel} -> {ownerLabel}" : prm.NickName,
                                        FromGuid = srcOwner.InstanceGuid.ToString("D"),
                                        FromLabel = srcLabel,
                                        ToGuid = owner.InstanceGuid.ToString("D"),
                                        ToLabel = ownerLabel,
                                        IsWireless = true
                                    });
                                }
                            }
                        }

                        string nick = (prm.NickName ?? string.Empty).Trim();
                        bool explicitDoor = nick.StartsWith("[DOOR]", StringComparison.OrdinalIgnoreCase) ||
                                            nick.StartsWith("DOOR:", StringComparison.OrdinalIgnoreCase) ||
                                            nick.StartsWith("->", StringComparison.OrdinalIgnoreCase);
                        if (owner is IGH_Param && !string.IsNullOrWhiteSpace(nick) && (explicitDoor || (nick.Length >= 3 && !genericParamNames.Contains(nick))))
                        {
                            if (prm.Sources != null && prm.Sources.Count > 0 && (prm.Recipients == null || prm.Recipients.Count == 0))
                            {
                                if (!namedStandaloneInputs.TryGetValue(nick, out var listIn))
                                    namedStandaloneInputs[nick] = listIn = new List<IGH_Param>();
                                listIn.Add(prm);
                            }
                            else if (prm.Recipients != null && prm.Recipients.Count > 0 && (prm.Sources == null || prm.Sources.Count == 0))
                            {
                                if (!namedStandaloneOutputs.TryGetValue(nick, out var listOut))
                                    namedStandaloneOutputs[nick] = listOut = new List<IGH_Param>();
                                listOut.Add(prm);
                            }
                        }
                    }

                    foreach (IGH_DocumentObject obj in doc.Objects)
                    {
                        if (obj is IGH_Param sp)
                        {
                            ScanParamForDoors(obj, sp);
                        }
                        else if (obj is IGH_Component comp)
                        {
                            foreach (IGH_Param ip in comp.Params.Input) ScanParamForDoors(obj, ip);
                        }
                    }

                    foreach (var kv in namedStandaloneInputs)
                    {
                        if (!namedStandaloneOutputs.TryGetValue(kv.Key, out var outs)) continue;
                        foreach (IGH_Param sender in kv.Value)
                        {
                            foreach (IGH_Param receiver in outs)
                            {
                                string dKey = $"P|{sender.InstanceGuid:N}|{receiver.InstanceGuid:N}";
                                if (seenDoors.Add(dKey) && result.Doors.Count < 50)
                                {
                                    result.Doors.Add(new GhDoorLink
                                    {
                                        Name = kv.Key,
                                        FromGuid = sender.InstanceGuid.ToString("D"),
                                        FromLabel = kv.Key + " (Out)",
                                        ToGuid = receiver.InstanceGuid.ToString("D"),
                                        ToLabel = kv.Key + " (In)",
                                        IsWireless = false
                                    });
                                }
                            }
                        }
                    }

                    // 3. Canvas Search Matches
                    var matches = new List<(int Priority, GhCanvasSearchMatch Match)>();
                    foreach (IGH_DocumentObject obj in doc.Objects)
                    {
                        if (obj is null || obj is GH_Group) continue;
                        string name = obj.Name ?? string.Empty;
                        string nick = obj.NickName ?? string.Empty;
                        string cat = obj.Category ?? string.Empty;
                        string sub = obj.SubCategory ?? string.Empty;
                        string panelTxt = obj is GH_Panel pan ? (pan.UserText ?? string.Empty) : string.Empty;

                        bool hasErr = false;
                        bool hasWarn = false;
                        var msgList = new List<string>();
                        if (obj is IGH_ActiveObject active)
                        {
                            var errs = active.RuntimeMessages(GH_RuntimeMessageLevel.Error);
                            var warns = active.RuntimeMessages(GH_RuntimeMessageLevel.Warning);
                            hasErr = errs != null && errs.Count > 0;
                            hasWarn = warns != null && warns.Count > 0;
                            if (errs != null) msgList.AddRange(errs);
                            if (warns != null) msgList.AddRange(warns);
                        }

                        if (!string.IsNullOrEmpty(q))
                        {
                            bool hit = name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                       nick.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                       cat.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                       sub.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                       panelTxt.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                       msgList.Any(m => m != null && m.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0);
                            if (!hit) continue;
                        }
                        else if (!hasErr && !hasWarn && !GhCopilot.Gh.Script.PythonScriptSpawner.IsScriptObject(obj))
                        {
                            continue;
                        }

                        int priority = hasErr ? 3 : (hasWarn ? 2 : (GhCopilot.Gh.Script.PythonScriptSpawner.IsScriptObject(obj) ? 1 : 0));
                        matches.Add((priority, new GhCanvasSearchMatch
                        {
                            InstanceGuid = obj.InstanceGuid.ToString("D"),
                            Name = name,
                            NickName = nick,
                            Category = cat,
                            HasError = hasErr,
                            HasWarning = hasWarn,
                            X = obj.Attributes?.Pivot.X ?? 0f,
                            Y = obj.Attributes?.Pivot.Y ?? 0f
                        }));
                    }

                    result.Matches = matches
                        .OrderByDescending(m => m.Priority)
                        .ThenBy(m => m.Match.Name, StringComparer.OrdinalIgnoreCase)
                        .Take(40)
                        .Select(m => m.Match)
                        .ToList();

                    result.Ok = true;
                    result.Summary = $"Canvas: {result.TotalObjects} objects, {result.Groups.Count} groups, {result.Doors.Count} doors/wireless links, {result.Matches.Count} match(es).";
                },
                err => uiErr = err);

            if (!string.IsNullOrWhiteSpace(uiErr))
            {
                result.Ok = false;
                result.Summary = uiErr;
            }
            return result;
        }

        public bool FocusCanvasObject(string instanceGuid, out string status, bool selectObject = true, float? zoom = null)
        {
            if (!Guid.TryParse((instanceGuid ?? string.Empty).Trim(), out Guid targetGuid) || targetGuid == Guid.Empty)
            {
                status = "Invalid component InstanceGuid.";
                return false;
            }

            bool ok = false;
            string localStatus = string.Empty;

            UiThread.MutateActiveDocument(
                doc =>
                {
                    IGH_DocumentObject? obj = doc.FindObject(targetGuid, false);
                    if (obj is null)
                    {
                        obj = doc.Objects.FirstOrDefault(o => o != null && o.InstanceGuid == targetGuid);
                    }
                    if (obj is null)
                    {
                        localStatus = $"Canvas object '{targetGuid}' was not found in the active Grasshopper document.";
                        return;
                    }

                    if (selectObject)
                    {
                        doc.DeselectAll();
                        if (obj.Attributes != null) obj.Attributes.Selected = true;
                    }

                    var canvas = Instances.ActiveCanvas;
                    if (canvas?.Viewport != null && obj.Attributes != null)
                    {
                        var bounds = obj.Attributes.Bounds;
                        var center = bounds.IsEmpty
                            ? obj.Attributes.Pivot
                            : new System.Drawing.PointF(bounds.X + bounds.Width * 0.5f, bounds.Y + bounds.Height * 0.5f);
                        if (zoom.HasValue && zoom.Value > 0f)
                        {
                            float z = Math.Max(0.25f, Math.Min(2.5f, zoom.Value));
                            canvas.Viewport.Zoom = z;
                        }
                        canvas.Viewport.MidPoint = center;
                        canvas.Refresh();
                    }

                    ok = true;
                    string label = string.IsNullOrWhiteSpace(obj.NickName) ? (obj.Name ?? targetGuid.ToString("D")) : obj.NickName;
                    localStatus = $"Focused '{label}' on Grasshopper canvas.";
                },
                err => localStatus = err);

            status = localStatus;
            return ok;
        }

        public GhCanvasCaptureResult CaptureGrasshopperCanvas(
            string scope = "extents",
            IReadOnlyList<string>? nodeGuids = null,
            int maxWidth = 1024)
        {
            var result = new GhCanvasCaptureResult
            {
                Scope = string.IsNullOrWhiteSpace(scope) ? "extents" : scope.Trim().ToLowerInvariant()
            };

            string uiErr = string.Empty;
            UiThread.InvokeOnUi(() =>
            {
                try
                {
                    var canvas = Instances.ActiveCanvas;
                    GH_Document? doc = canvas?.Document;
                    if (canvas == null || canvas.Viewport == null || doc == null)
                    {
                        result.Ok = false;
                        result.Error = "No active Grasshopper document/canvas is open.";
                        return;
                    }

                    result.DocumentName = !string.IsNullOrWhiteSpace(doc.DisplayName)
                        ? doc.DisplayName
                        : Path.GetFileName(doc.FilePath ?? string.Empty);

                    string scopeNorm = result.Scope;
                    var targetBounds = System.Drawing.RectangleF.Empty;
                    if (scopeNorm == "selected")
                    {
                        foreach (IGH_DocumentObject obj in doc.Objects)
                        {
                            if (obj?.Attributes != null && obj.Attributes.Selected)
                            {
                                var b = obj.Attributes.Bounds;
                                targetBounds = targetBounds.IsEmpty ? b : System.Drawing.RectangleF.Union(targetBounds, b);
                            }
                        }
                    }
                    else if (scopeNorm == "nodes" && nodeGuids != null && nodeGuids.Count > 0)
                    {
                        var wanted = new HashSet<string>(nodeGuids.Where(g => !string.IsNullOrWhiteSpace(g)).Select(g => g.Trim()), StringComparer.OrdinalIgnoreCase);
                        foreach (IGH_DocumentObject obj in doc.Objects)
                        {
                            if (obj?.Attributes != null && wanted.Contains(obj.InstanceGuid.ToString("D")))
                            {
                                var b = obj.Attributes.Bounds;
                                targetBounds = targetBounds.IsEmpty ? b : System.Drawing.RectangleF.Union(targetBounds, b);
                            }
                        }
                    }
                    else if (scopeNorm == "viewport")
                    {
                        targetBounds = canvas.Viewport.VisibleRegion;
                    }
                    else
                    {
                        targetBounds = doc.BoundingBox(false);
                    }

                    var prevMid = canvas.Viewport.MidPoint;
                    float prevZoom = canvas.Viewport.Zoom;
                    bool adjustedViewport = false;
                    try
                    {
                        int cw = Math.Max(320, canvas.ClientSize.Width > 0 ? canvas.ClientSize.Width : 1024);
                        int ch = Math.Max(220, canvas.ClientSize.Height > 0 ? canvas.ClientSize.Height : 640);

                        if (scopeNorm != "viewport" && !targetBounds.IsEmpty)
                        {
                            var padded = System.Drawing.RectangleF.Inflate(targetBounds, 50f, 50f);
                            float zx = padded.Width > 1f ? cw / padded.Width : 1.0f;
                            float zy = padded.Height > 1f ? ch / padded.Height : 1.0f;
                            float fitZoom = Math.Max(0.15f, Math.Min(1.5f, Math.Min(zx, zy)));
                            canvas.Viewport.Zoom = fitZoom;
                            canvas.Viewport.MidPoint = new System.Drawing.PointF(
                                padded.X + padded.Width * 0.5f,
                                padded.Y + padded.Height * 0.5f);
                            canvas.Refresh();
                            adjustedViewport = true;
                        }

                        using var rawBmp = new System.Drawing.Bitmap(cw, ch);
                        canvas.DrawToBitmap(rawBmp, new System.Drawing.Rectangle(0, 0, cw, ch));

                        int cappedW = Math.Max(320, Math.Min(1600, maxWidth <= 0 ? 1024 : maxWidth));
                        double scale = cw > cappedW ? (double)cappedW / cw : 1.0;
                        int outW = Math.Max(160, (int)Math.Round(cw * scale));
                        int outH = Math.Max(120, (int)Math.Round(ch * scale));

                        using var finalBmp = new System.Drawing.Bitmap(outW, outH);
                        using (var g = System.Drawing.Graphics.FromImage(finalBmp))
                        {
                            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                            g.DrawImage(rawBmp, 0, 0, outW, outH);
                        }

                        using var ms = new MemoryStream();
                        finalBmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                        result.Base64Png = Convert.ToBase64String(ms.ToArray());
                        result.Width = outW;
                        result.Height = outH;
                        result.Ok = !string.IsNullOrEmpty(result.Base64Png);
                        result.Summary = $"Captured Grasshopper canvas ({scopeNorm}, {outW}x{outH}px) for '{result.DocumentName}'.";
                    }
                    finally
                    {
                        if (adjustedViewport)
                        {
                            try
                            {
                                canvas.Viewport.Zoom = prevZoom;
                                canvas.Viewport.MidPoint = prevMid;
                                canvas.Refresh();
                            }
                            catch { }
                        }
                    }
                }
                catch (Exception ex)
                {
                    uiErr = ex.Message;
                }
            });

            if (!string.IsNullOrEmpty(uiErr))
            {
                result.Ok = false;
                result.Error = uiErr;
            }
            return result;
        }
    }
}
