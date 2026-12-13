using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GhCopilot.Core.Llm;
using GhCopilot.Core.Host;
using GhCopilot.Core.Rhino;
using Rhino;

namespace GhCopilot.Rhino.Host
{
    /// <summary>
    /// Runs an opt-in local named-pipe listener so external tools (or Rhino command scripts)
    /// can trigger GH Copilot prompts headlessly in Rhino 8 or Rhino.Inside.Revit and receive structured JSON.
    /// </summary>
    internal sealed class HeadlessBridgeServer : IDisposable
    {
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };

        private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        private static readonly object _activeRunLock = new object();
        private static CancellationTokenSource? _activePromptCts;
        private static string _activeRequestId = string.Empty;
        private static bool _cancelledByUser;
        private static CopilotWorkMode? _lastResolvedWorkMode;

        private readonly int _pid;
        private readonly string _pipeName;
        private readonly object _loopLock = new object();
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private Task? _listenTask;
        private Task? _watchdogTask;
        private bool _powerSubscribed;
        private bool _disposed;

        public HeadlessBridgeServer()
        {
            using Process current = Process.GetCurrentProcess();
            _pid = current.Id;
            _pipeName = HeadlessEndpointDiscovery.BuildPipeName(_pid);
        }

        public string PipeName => _pipeName;

        public bool IsHealthy
        {
            get
            {
                if (_disposed || _cts.IsCancellationRequested) return false;
                Task? t = _listenTask;
                return t != null && !t.IsCompleted && !t.IsFaulted && !t.IsCanceled;
            }
        }

        public void Start()
        {
            lock (_loopLock)
            {
                if (_disposed) return;

                PublishEndpointInfo();

                if (_listenTask == null || _listenTask.IsCompleted || _listenTask.IsFaulted || _listenTask.IsCanceled)
                {
                    _listenTask = Task.Run(() => ListenLoopAsync(_cts.Token));
                }

                if (_watchdogTask == null || _watchdogTask.IsCompleted)
                {
                    _watchdogTask = Task.Run(() => WatchdogLoopAsync(_cts.Token));
                }

                if (!_powerSubscribed)
                {
                    try
                    {
                        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
                        _powerSubscribed = true;
                    }
                    catch { }
                }
            }
        }

        private void OnPowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
        {
            if (_disposed || e == null || e.Mode != Microsoft.Win32.PowerModes.Resume) return;
            try
            {
                StartupDiagnostics.Write("Windows resumed from sleep — refreshing Mantis headless endpoint.");
                PublishEndpointInfo();
                Start();
            }
            catch (Exception ex)
            {
                StartupDiagnostics.Write("PowerMode Resume refresh warning.", ex);
            }
        }

        private async Task WatchdogLoopAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested && !_disposed)
            {
                try
                {
                    await Task.Delay(30000, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (_disposed || cancellationToken.IsCancellationRequested) break;

                try
                {
                    string epPath = HeadlessEndpointDiscovery.GetEndpointFilePath(_pid);
                    if (!File.Exists(epPath))
                    {
                        StartupDiagnostics.Write("Headless endpoint file missing on disk — re-publishing.");
                        PublishEndpointInfo();
                    }

                    lock (_loopLock)
                    {
                        if (!_disposed && !cancellationToken.IsCancellationRequested &&
                            (_listenTask == null || _listenTask.IsCompleted || _listenTask.IsFaulted || _listenTask.IsCanceled))
                        {
                            StartupDiagnostics.Write("Headless pipe listener exited unexpectedly — restarting.");
                            _listenTask = Task.Run(() => ListenLoopAsync(_cts.Token));
                        }
                    }
                }
                catch (Exception ex)
                {
                    StartupDiagnostics.Write("Headless watchdog iteration warning.", ex);
                }
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_powerSubscribed)
            {
                try
                {
                    Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
                }
                catch { }
                _powerSubscribed = false;
            }
            try
            {
                _cts.Cancel();
            }
            catch (Exception)
            {
                // Ignore cancel errors during shutdown.
            }

            HeadlessEndpointDiscovery.RemoveEndpoint(_pid);
            _cts.Dispose();
        }

        public static string DetectHostType()
        {
            try
            {
                using Process current = Process.GetCurrentProcess();
                if (current.ProcessName.IndexOf("revit", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return "RhinoInsideRevit";
                }
            }
            catch (Exception)
            {
                // Fallback below.
            }

            try
            {
                int exeVer = RhinoApp.ExeVersion;
                if (exeVer >= 9) return "Rhino9";
                if (exeVer == 7) return "Rhino7";
            }
            catch (Exception)
            {
                // Fallback below.
            }

            return "Rhino8";
        }

        public static async Task<HeadlessPromptResponse> ExecuteRequestAsync(
            HeadlessPromptRequest? request,
            CancellationToken cancellationToken = default)
        {
            string host = DetectHostType();
            string requestedModeNorm = (request?.Mode ?? string.Empty).Trim().ToLowerInvariant();
            bool allowEmptyPrompt = requestedModeNorm == "ping"
                || requestedModeNorm == "cancel"
                || requestedModeNorm == "rhino_context"
                || requestedModeNorm == "preview_accept"
                || requestedModeNorm == "preview_reject"
                || requestedModeNorm == "live_script_list"
                || requestedModeNorm == "gh_bake"
                || requestedModeNorm == "rhino_cleanup"
                || requestedModeNorm == "gh_organize"
                || requestedModeNorm == "compact_session";
            if (request is null || (!allowEmptyPrompt && string.IsNullOrWhiteSpace(request.Prompt)))
            {
                var emptyErr = new HeadlessPromptResponse
                {
                    Status = "error",
                    Summary = "Prompt must not be empty.",
                    Host = host
                };
                emptyErr.Errors.Add("Prompt must not be empty.");
                return emptyErr;
            }

            if (requestedModeNorm == "cancel")
            {
                bool cancelledAny = false;
                string activeReqId;
                lock (_activeRunLock)
                {
                    activeReqId = _activeRequestId;
                    _cancelledByUser = true;
                    if (_activePromptCts != null)
                    {
                        try { _activePromptCts.Cancel(); cancelledAny = true; } catch { }
                    }
                }
                if (!string.IsNullOrWhiteSpace(activeReqId))
                {
                    try
                    {
                        new MantisLiveProgressWriter(activeReqId).Finish(false, "Stopped by user.");
                    }
                    catch { }
                }
                return new HeadlessPromptResponse
                {
                    Status = "ok",
                    Summary = cancelledAny ? "Cancelled active Mantis run." : "No active Mantis run to cancel.",
                    Explanation = cancelledAny ? "Cancellation signal sent to Mantis." : "Mantis is idle.",
                    Host = host
                };
            }

            if (requestedModeNorm == "ping")
            {
                bool isBusy;
                lock (_activeRunLock)
                {
                    isBusy = _activePromptCts != null;
                }
                bool hasRhino = CopilotHostRegistry.RhinoBridge != null;
                bool hasDoc = false;
                try { hasDoc = RhinoDoc.ActiveDoc != null; } catch { }
                bool gh1Open = CopilotHostRegistry.GrasshopperBridge?.IsCanvasCreated == true;
                bool gh2Open = CopilotHostRegistry.Grasshopper2Bridge?.IsCanvasCreated == true;
                return new HeadlessPromptResponse
                {
                    Status = "ok",
                    Summary = "pong",
                    Explanation = $"rhino={hasRhino};doc={hasDoc};gh1={gh1Open};gh2={gh2Open};busy={isBusy}",
                    Host = host
                };
            }

            if (requestedModeNorm == "preview_accept" || requestedModeNorm == "preview_reject")
            {
                bool isReject = requestedModeNorm == "preview_reject";
                if (CopilotHostRegistry.GrasshopperBridge is IGrasshopperHostBridge ghPreview && ghPreview.HasActivePreview)
                {
                    bool ghDone = isReject ? ghPreview.RejectActivePreview() : ghPreview.AcceptActivePreview();
                    string ghMsg = ghDone
                        ? (isReject ? "Undid Grasshopper changes." : "Accepted Grasshopper changes.")
                        : "No active Grasshopper preview to update.";
                    return new HeadlessPromptResponse
                    {
                        Status = ghDone ? "ok" : "error",
                        Summary = ghMsg,
                        Explanation = ghMsg,
                        Host = "Grasshopper",
                        HasDiffPreview = false
                    };
                }

                if (CopilotHostRegistry.RhinoBridge is RhinoHostBridge diffRhino)
                {
                    string msg = isReject
                        ? diffRhino.RejectDiffPreview()
                        : diffRhino.AcceptDiffPreview();
                    return new HeadlessPromptResponse
                    {
                        Status = "ok",
                        Summary = msg,
                        Explanation = msg,
                        Host = host,
                        HasDiffPreview = false
                    };
                }

                var noDiffBridge = new HeadlessPromptResponse
                {
                    Status = "error",
                    Summary = "Rhino Direct host bridge is unavailable.",
                    Host = host
                };
                noDiffBridge.Errors.Add(noDiffBridge.Summary);
                return noDiffBridge;
            }

            if (requestedModeNorm == "rhino_context")
            {
                string ctxJson = "{}";
                bool hasDoc = false;
                RhinoApp.InvokeOnUiThread((Action)(() =>
                {
                    RhinoDoc? doc = RhinoDoc.ActiveDoc;
                    hasDoc = doc != null;
                    GhCopilot.Core.Graph.RhinoViewportSnapshot snap =
                        GhCopilot.Gh.Canvas.RhinoViewportInspector.InspectActiveDoc(captureImage: false);
                    string geomHealth = RunQuickRhinoGeometryVerification();
                    ctxJson = JsonSerializer.Serialize(new
                    {
                        ok = snap.HasActiveDocument,
                        host,
                        documentName = snap.DocumentName,
                        modelUnits = snap.ModelUnits,
                        activeViewName = snap.ActiveViewName,
                        displayMode = snap.DisplayMode,
                        totalVisibleObjects = snap.TotalVisibleObjects,
                        selectedObjectCount = snap.SelectedObjectCount,
                        visibleLayers = snap.VisibleLayers,
                        objectCountsByType = snap.ObjectCountsByType,
                        sceneBoundingBox = snap.SceneBoundingBox,
                        sampleObjects = snap.SampleObjects,
                        geometryHealth = geomHealth
                    });
                }));

                return new HeadlessPromptResponse
                {
                    Status = hasDoc ? "ok" : "error",
                    Summary = ctxJson,
                    Explanation = ctxJson,
                    Host = host
                };
            }

            if (requestedModeNorm == "live_script_list")
            {
                string jsonOut = "{}";
                RhinoApp.InvokeOnUiThread((Action)(() =>
                {
                    var scripts = RhinoLiveScriptManager.ListLiveScripts(RhinoDoc.ActiveDoc);
                    jsonOut = JsonSerializer.Serialize(new { ok = true, scripts });
                }));
                return new HeadlessPromptResponse
                {
                    Status = "ok",
                    Summary = jsonOut,
                    Explanation = jsonOut,
                    Host = host
                };
            }

            if (requestedModeNorm == "live_script_run" || requestedModeNorm == "live_script_save")
            {
                LiveScriptRunResult runRes = new LiveScriptRunResult { Ok = false, Error = "Live Script payload empty." };
                try
                {
                    using JsonDocument pDoc = JsonDocument.Parse(request.Prompt);
                    JsonElement root = pDoc.RootElement;
                    if (requestedModeNorm == "live_script_save")
                    {
                        var def = JsonSerializer.Deserialize<LiveScriptDefinition>(request.Prompt, JsonOptions);
                        if (def != null)
                        {
                            RhinoApp.InvokeOnUiThread((Action)(() =>
                            {
                                runRes = RhinoCommandScope.ExecuteInRhinoCommand(doc =>
                                    RhinoLiveScriptManager.SaveAndRun(doc, def));
                            }));
                        }
                    }
                    else
                    {
                        string id = root.TryGetProperty("id", out JsonElement idEl) ? (idEl.GetString() ?? string.Empty) : string.Empty;
                        var updates = new System.Collections.Generic.Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
                        if (root.TryGetProperty("params", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var prop in pEl.EnumerateObject())
                            {
                                updates[prop.Name] = prop.Value.Clone();
                            }
                        }
                        System.Collections.Generic.List<LiveScriptModifier>? modUpdates = null;
                        if (root.TryGetProperty("modifiers", out JsonElement modEl) && modEl.ValueKind == JsonValueKind.Array)
                        {
                            modUpdates = JsonSerializer.Deserialize<System.Collections.Generic.List<LiveScriptModifier>>(modEl.GetRawText(), JsonOptions);
                        }
                        bool? pausedVal = null;
                        if (root.TryGetProperty("paused", out JsonElement pausedEl))
                        {
                            if (pausedEl.ValueKind == JsonValueKind.True) pausedVal = true;
                            else if (pausedEl.ValueKind == JsonValueKind.False) pausedVal = false;
                        }
                        RhinoApp.InvokeOnUiThread((Action)(() =>
                        {
                            runRes = RhinoCommandScope.ExecuteInRhinoCommand(doc =>
                                RhinoLiveScriptManager.UpdateAndRun(doc, id, updates, modUpdates, pausedVal));
                        }));
                    }
                }
                catch (Exception ex)
                {
                    runRes = new LiveScriptRunResult { Ok = false, Error = ex.Message };
                }

                string lsJson = runRes.Definition != null ? LiveScriptCodec.Serialize(runRes.Definition) : string.Empty;
                string payloadJson = JsonSerializer.Serialize(new
                {
                    ok = runRes.Ok,
                    script = runRes.Definition,
                    createdCount = runRes.CreatedCount,
                    stdout = runRes.Stdout,
                    error = runRes.Error
                });
                var respObj = new HeadlessPromptResponse
                {
                    Status = runRes.Ok ? "ok" : "error",
                    Summary = payloadJson,
                    Explanation = payloadJson,
                    ObjectsCreated = runRes.CreatedCount,
                    Host = host,
                    LiveScriptJson = lsJson
                };
                if (!runRes.Ok && !string.IsNullOrWhiteSpace(runRes.Error)) respObj.Errors.Add(runRes.Error);
                return respObj;
            }

            if (requestedModeNorm == "live_script_delete")
            {
                bool deleted = false;
                int delObjs = 0;
                try
                {
                    using JsonDocument pDoc = JsonDocument.Parse(request.Prompt);
                    JsonElement root = pDoc.RootElement;
                    string id = root.TryGetProperty("id", out JsonElement idEl) ? (idEl.GetString() ?? string.Empty) : string.Empty;
                    bool delGeom = !root.TryGetProperty("deleteGeometry", out JsonElement dgEl) || dgEl.ValueKind != JsonValueKind.False;
                    RhinoApp.InvokeOnUiThread((Action)(() =>
                    {
                        deleted = RhinoCommandScope.ExecuteInRhinoCommand(doc =>
                            RhinoLiveScriptManager.Delete(doc, id, delGeom, out delObjs));
                    }));
                }
                catch { }
                string payloadJson = JsonSerializer.Serialize(new { ok = deleted, deletedObjects = delObjs });
                return new HeadlessPromptResponse
                {
                    Status = deleted ? "ok" : "error",
                    Summary = payloadJson,
                    Explanation = payloadJson,
                    Host = host
                };
            }

            if (requestedModeNorm == "gh_bake")
            {
                IGrasshopperHostBridge? ghBridge = CopilotHostRegistry.GrasshopperBridge;
                if (ghBridge is null)
                {
                    ghBridge = await EnsureGrasshopperLoadedAsync(cancellationToken).ConfigureAwait(false);
                }
                if (!(ghBridge is IGrasshopperBakeBridge bakeBridge))
                {
                    var noBake = new HeadlessPromptResponse
                    {
                        Status = "error",
                        Summary = "Grasshopper Bake bridge is unavailable. Open Grasshopper first.",
                        Host = host
                    };
                    noBake.Errors.Add(noBake.Summary);
                    return noBake;
                }

                string scope = "selected";
                string? targetLayer = null;
                string? bimCat = null;
                bool autoLayer = true;
                try
                {
                    if (!string.IsNullOrWhiteSpace(request.Prompt))
                    {
                        using JsonDocument pDoc = JsonDocument.Parse(request.Prompt);
                        JsonElement root = pDoc.RootElement;
                        if (root.TryGetProperty("scope", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.String) scope = sEl.GetString() ?? "selected";
                        if (root.TryGetProperty("layer", out JsonElement lEl) && lEl.ValueKind == JsonValueKind.String) targetLayer = lEl.GetString();
                        if (root.TryGetProperty("bimCategory", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.String) bimCat = cEl.GetString();
                        if (root.TryGetProperty("autoLayer", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.False) autoLayer = false;
                    }
                }
                catch { }

                GhBakeResult bakeRes = bakeBridge.BakeToRhino(scope, targetLayer, bimCat, autoLayer);
                string bakeJson = JsonSerializer.Serialize(bakeRes);
                var outResp = new HeadlessPromptResponse
                {
                    Status = bakeRes.Ok ? "ok" : "error",
                    Summary = bakeJson,
                    Explanation = bakeRes.Summary,
                    ObjectsCreated = bakeRes.BakedCount,
                    Host = host
                };
                if (bakeRes.Warnings.Count > 0) outResp.Warnings.AddRange(bakeRes.Warnings);
                if (!bakeRes.Ok && !string.IsNullOrWhiteSpace(bakeRes.Summary)) outResp.Errors.Add(bakeRes.Summary);
                return outResp;
            }

            if (requestedModeNorm == "rhino_cleanup")
            {
                bool applyFixes = false;
                bool remDup = true, remSliver = true, healOpen = false, autoLayer = true, purgeEmpty = true;
                try
                {
                    if (!string.IsNullOrWhiteSpace(request.Prompt))
                    {
                        using JsonDocument pDoc = JsonDocument.Parse(request.Prompt);
                        JsonElement root = pDoc.RootElement;
                        if (root.TryGetProperty("applyFixes", out JsonElement aEl)) applyFixes = aEl.ValueKind == JsonValueKind.True;
                        if (root.TryGetProperty("removeDuplicates", out JsonElement dEl)) remDup = dEl.ValueKind != JsonValueKind.False;
                        if (root.TryGetProperty("removeSlivers", out JsonElement sEl)) remSliver = sEl.ValueKind != JsonValueKind.False;
                        if (root.TryGetProperty("healOpenBreps", out JsonElement hEl)) healOpen = hEl.ValueKind == JsonValueKind.True;
                        if (root.TryGetProperty("autoLayerDefaults", out JsonElement lEl)) autoLayer = lEl.ValueKind != JsonValueKind.False;
                        if (root.TryGetProperty("purgeEmptyLayers", out JsonElement pEl)) purgeEmpty = pEl.ValueKind != JsonValueKind.False;
                    }
                }
                catch { }

                RhinoCleanupReport cleanReport = new RhinoCleanupReport();
                RhinoApp.InvokeOnUiThread((Action)(() =>
                {
                    cleanReport = RhinoModelCleanupService.AuditOrClean(
                        RhinoDoc.ActiveDoc, applyFixes, remDup, remSliver, healOpen, autoLayer, purgeEmpty);
                }));
                string cleanJson = JsonSerializer.Serialize(cleanReport);
                return new HeadlessPromptResponse
                {
                    Status = cleanReport.Ok ? "ok" : "error",
                    Summary = cleanJson,
                    Explanation = cleanReport.Summary,
                    ObjectsModified = cleanReport.FixedCount,
                    BackupFilePath = cleanReport.BackupFilePath,
                    Host = host
                };
            }

            if (requestedModeNorm == "rhino_select_objects")
            {
                int selectedCount = 0;
                try
                {
                    using JsonDocument pDoc = JsonDocument.Parse(request.Prompt);
                    if (pDoc.RootElement.TryGetProperty("objectIds", out JsonElement idsEl) && idsEl.ValueKind == JsonValueKind.Array)
                    {
                        var guids = new System.Collections.Generic.List<Guid>();
                        foreach (JsonElement idItem in idsEl.EnumerateArray())
                        {
                            if (Guid.TryParse(idItem.GetString(), out Guid parsed)) guids.Add(parsed);
                        }
                        RhinoApp.InvokeOnUiThread((Action)(() =>
                        {
                            RhinoDoc? doc = RhinoDoc.ActiveDoc;
                            if (doc == null) return;
                            doc.Objects.UnselectAll();
                            global::Rhino.Geometry.BoundingBox unionBox = global::Rhino.Geometry.BoundingBox.Unset;
                            foreach (Guid g in guids)
                            {
                                global::Rhino.DocObjects.RhinoObject? obj = doc.Objects.FindId(g);
                                if (obj != null && !obj.IsDeleted)
                                {
                                    obj.Select(true);
                                    selectedCount++;
                                    var b = obj.Geometry?.GetBoundingBox(false) ?? global::Rhino.Geometry.BoundingBox.Unset;
                                    if (b.IsValid)
                                        unionBox = unionBox.IsValid ? global::Rhino.Geometry.BoundingBox.Union(unionBox, b) : b;
                                }
                            }
                            if (selectedCount > 0 && unionBox.IsValid)
                            {
                                doc.Views?.ActiveView?.ActiveViewport?.ZoomBoundingBox(unionBox);
                            }
                            doc.Views?.Redraw();
                        }));
                    }
                }
                catch { }
                return new HeadlessPromptResponse
                {
                    Status = selectedCount > 0 ? "ok" : "error",
                    Summary = JsonSerializer.Serialize(new { ok = selectedCount > 0, selectedCount }),
                    Explanation = selectedCount > 0 ? $"Selected & zoomed to {selectedCount} Rhino object(s)." : "No matching objects found.",
                    Host = host
                };
            }

            if (requestedModeNorm == "gh_organize")
            {
                IGrasshopperHostBridge? ghBridge = CopilotHostRegistry.GrasshopperBridge;
                if (ghBridge is null)
                {
                    ghBridge = await EnsureGrasshopperLoadedAsync(cancellationToken).ConfigureAwait(false);
                }
                if (!(ghBridge is IGrasshopperCanvasOrganizerBridge orgBridge))
                {
                    var noOrg = new HeadlessPromptResponse
                    {
                        Status = "error",
                        Summary = "Grasshopper canvas organizer bridge is unavailable. Open Grasshopper first.",
                        Host = host
                    };
                    noOrg.Errors.Add(noOrg.Summary);
                    return noOrg;
                }

                string orgAction = "group";
                string orgName = string.Empty;
                try
                {
                    if (!string.IsNullOrWhiteSpace(request.Prompt))
                    {
                        using JsonDocument pDoc = JsonDocument.Parse(request.Prompt);
                        JsonElement root = pDoc.RootElement;
                        if (root.TryGetProperty("action", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.String) orgAction = aEl.GetString() ?? "group";
                        if (root.TryGetProperty("name", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String) orgName = nEl.GetString() ?? string.Empty;
                    }
                }
                catch { }

                GhOrganizeResult orgRes = (string.Equals(orgAction, "lock", StringComparison.OrdinalIgnoreCase) ||
                                           string.Equals(orgAction, "zone", StringComparison.OrdinalIgnoreCase))
                    ? orgBridge.CreateCanvasZoneOrLock(orgAction, orgName)
                    : orgBridge.OrganizeAndGroupCanvas(true);
                string orgJson = JsonSerializer.Serialize(orgRes);
                var outResp = new HeadlessPromptResponse
                {
                    Status = orgRes.Ok ? "ok" : "error",
                    Summary = orgJson,
                    Explanation = orgRes.Summary,
                    Host = host
                };
                if (orgRes.Warnings.Count > 0) outResp.Warnings.AddRange(orgRes.Warnings);
                if (!orgRes.Ok && !string.IsNullOrWhiteSpace(orgRes.Summary)) outResp.Errors.Add(orgRes.Summary);
                return outResp;
            }

            if (requestedModeNorm == "gh_diagnose")
            {
                IGrasshopperHostBridge? ghBridge = CopilotHostRegistry.GrasshopperBridge;
                if (ghBridge is null)
                {
                    ghBridge = await EnsureGrasshopperLoadedAsync(cancellationToken).ConfigureAwait(false);
                }
                if (!(ghBridge is IGrasshopperNavigatorBridge navBridge))
                {
                    var noNav = new HeadlessPromptResponse
                    {
                        Status = "error",
                        Summary = "Grasshopper solve diagnostics bridge is unavailable. Open Grasshopper first.",
                        Host = host
                    };
                    noNav.Errors.Add(noNav.Summary);
                    return noNav;
                }

                GhSolveDiagnosticsReport diag = navBridge.DiagnoseCanvasSolve();
                string diagJson = JsonSerializer.Serialize(diag);
                var diagResp = new HeadlessPromptResponse
                {
                    Status = diag.Ok ? "ok" : "error",
                    Summary = diag.Summary,
                    Explanation = diagJson,
                    Host = host
                };
                if (!diag.Ok && !string.IsNullOrWhiteSpace(diag.Summary)) diagResp.Errors.Add(diag.Summary);
                return diagResp;
            }

            if (requestedModeNorm == "gh_navigate")
            {
                IGrasshopperHostBridge? ghBridge = CopilotHostRegistry.GrasshopperBridge;
                if (ghBridge is null)
                {
                    ghBridge = await EnsureGrasshopperLoadedAsync(cancellationToken).ConfigureAwait(false);
                }
                if (!(ghBridge is IGrasshopperNavigatorBridge navBridge))
                {
                    var noNav = new HeadlessPromptResponse
                    {
                        Status = "error",
                        Summary = "Grasshopper navigator bridge is unavailable. Open Grasshopper first.",
                        Host = host
                    };
                    noNav.Errors.Add(noNav.Summary);
                    return noNav;
                }

                string query = string.Empty;
                try
                {
                    if (!string.IsNullOrWhiteSpace(request.Prompt))
                    {
                        using JsonDocument pDoc = JsonDocument.Parse(request.Prompt);
                        if (pDoc.RootElement.TryGetProperty("query", out JsonElement qEl) && qEl.ValueKind == JsonValueKind.String)
                            query = qEl.GetString() ?? string.Empty;
                    }
                }
                catch { query = request.Prompt ?? string.Empty; }

                GhCanvasMapResult mapRes = navBridge.InspectCanvasNavigation(query);
                string mapJson = JsonSerializer.Serialize(mapRes);
                var mapResp = new HeadlessPromptResponse
                {
                    Status = mapRes.Ok ? "ok" : "error",
                    Summary = mapRes.Summary,
                    Explanation = mapJson,
                    Host = host
                };
                if (!mapRes.Ok && !string.IsNullOrWhiteSpace(mapRes.Summary)) mapResp.Errors.Add(mapRes.Summary);
                return mapResp;
            }

            if (requestedModeNorm == "gh_focus")
            {
                IGrasshopperHostBridge? ghBridge = CopilotHostRegistry.GrasshopperBridge;
                if (ghBridge is null)
                {
                    ghBridge = await EnsureGrasshopperLoadedAsync(cancellationToken).ConfigureAwait(false);
                }
                if (!(ghBridge is IGrasshopperNavigatorBridge navBridge))
                {
                    var noNav = new HeadlessPromptResponse
                    {
                        Status = "error",
                        Summary = "Grasshopper focus bridge is unavailable. Open Grasshopper first.",
                        Host = host
                    };
                    noNav.Errors.Add(noNav.Summary);
                    return noNav;
                }

                string targetGuid = string.Empty;
                bool selectObj = true;
                float? zoomVal = null;
                try
                {
                    if (!string.IsNullOrWhiteSpace(request.Prompt))
                    {
                        using JsonDocument pDoc = JsonDocument.Parse(request.Prompt);
                        JsonElement root = pDoc.RootElement;
                        if (root.TryGetProperty("guid", out JsonElement gEl) && gEl.ValueKind == JsonValueKind.String) targetGuid = gEl.GetString() ?? string.Empty;
                        if (root.TryGetProperty("select", out JsonElement sEl)) selectObj = sEl.ValueKind != JsonValueKind.False;
                        if (root.TryGetProperty("zoom", out JsonElement zEl) && zEl.ValueKind == JsonValueKind.Number && zEl.TryGetSingle(out float zf)) zoomVal = zf;
                    }
                }
                catch { targetGuid = request.Prompt ?? string.Empty; }

                bool focused = navBridge.FocusCanvasObject(targetGuid, out string focusStatus, selectObj, zoomVal);
                return new HeadlessPromptResponse
                {
                    Status = focused ? "ok" : "error",
                    Summary = focusStatus,
                    Explanation = JsonSerializer.Serialize(new { ok = focused, status = focusStatus, guid = targetGuid }),
                    Host = host
                };
            }

            if (requestedModeNorm == "rhino_blocks")
            {
                bool applyOrg = false;
                bool purgeUnused = true;
                bool routeLayers = true;
                try
                {
                    if (!string.IsNullOrWhiteSpace(request.Prompt))
                    {
                        using JsonDocument pDoc = JsonDocument.Parse(request.Prompt);
                        JsonElement root = pDoc.RootElement;
                        if (root.TryGetProperty("apply", out JsonElement aEl)) applyOrg = aEl.ValueKind == JsonValueKind.True;
                        if (root.TryGetProperty("purgeUnused", out JsonElement pEl)) purgeUnused = pEl.ValueKind != JsonValueKind.False;
                        if (root.TryGetProperty("routeLayers", out JsonElement rEl)) routeLayers = rEl.ValueKind != JsonValueKind.False;
                    }
                }
                catch { }

                RhinoBlockAuditReport blkReport = new RhinoBlockAuditReport();
                RhinoApp.InvokeOnUiThread((Action)(() =>
                {
                    blkReport = applyOrg
                        ? RhinoCommandScope.ExecuteInRhinoCommand(doc =>
                            RhinoBlockOrganizerService.AuditOrOrganize(doc, applyOrg, purgeUnused, routeLayers))
                        : RhinoBlockOrganizerService.AuditOrOrganize(RhinoDoc.ActiveDoc, applyOrg, purgeUnused, routeLayers);
                }));
                string blkJson = JsonSerializer.Serialize(blkReport);
                return new HeadlessPromptResponse
                {
                    Status = blkReport.Ok ? "ok" : "error",
                    Summary = blkReport.Summary,
                    Explanation = blkJson,
                    ObjectsModified = blkReport.FixedCount,
                    BackupFilePath = blkReport.BackupFilePath,
                    Host = host
                };
            }

            if (requestedModeNorm == "compact_session")
            {
                (int beforeTok, int afterTok, int folded) = CopilotHostRegistry.SharedSession.ForceCompact(1);
                string cJson = JsonSerializer.Serialize(new
                {
                    ok = true,
                    beforeTokens = beforeTok,
                    afterTokens = afterTok,
                    foldedTurns = folded,
                    summaryLength = CopilotHostRegistry.SharedSession.Summary.Length
                });
                lock (_activeRunLock)
                {
                    _lastResolvedWorkMode = null;
                }
                return new HeadlessPromptResponse
                {
                    Status = "ok",
                    Summary = cJson,
                    Explanation = $"Compacted Mantis Rhino/GH session: ~{beforeTok} -> ~{afterTok} tokens ({folded} turn(s) summarized).",
                    Host = host
                };
            }

            if (requestedModeNorm == "pipeline_rhino_python")
            {
                string pyCode = string.Empty;
                string pyDesc = "DEX Pipeline Rhino Python";
                bool rollbackOnInvalid = true;
                try
                {
                    using JsonDocument pDoc = JsonDocument.Parse(request.Prompt);
                    JsonElement root = pDoc.RootElement;
                    if (root.TryGetProperty("code", out JsonElement cEl)) pyCode = cEl.GetString() ?? string.Empty;
                    if (root.TryGetProperty("description", out JsonElement dEl)) pyDesc = dEl.GetString() ?? pyDesc;
                    if (root.TryGetProperty("rollbackOnInvalid", out JsonElement rEl) && rEl.ValueKind == JsonValueKind.False)
                        rollbackOnInvalid = false;
                }
                catch { pyCode = request.Prompt ?? string.Empty; }

                RhinoPythonRunResult pyRes = new RhinoPythonRunResult { Ok = false, Error = "Rhino Python code is empty." };
                if (!string.IsNullOrWhiteSpace(pyCode))
                {
                    RhinoApp.InvokeOnUiThread((Action)(() =>
                    {
                        pyRes = RhinoCommandScope.ExecuteInRhinoCommand(doc =>
                            RhinoPythonScriptRunner.Execute(doc, pyCode, pyDesc, rollbackOnInvalid));
                    }));
                }

                var createdStrIds = new System.Collections.Generic.List<string>();
                if (pyRes.CreatedIds != null)
                {
                    foreach (Guid g in pyRes.CreatedIds)
                        createdStrIds.Add(g.ToString());
                }

                string pyJson = JsonSerializer.Serialize(new
                {
                    ok = pyRes.Ok,
                    summary = pyRes.Ok
                        ? (!string.IsNullOrWhiteSpace(pyRes.Stdout) ? pyRes.Stdout.Trim() : $"Executed Rhino Python (created {pyRes.CreatedCount}, modified {pyRes.ModifiedCount})")
                        : (pyRes.Error ?? "Rhino Python failed."),
                    stdout = pyRes.Stdout ?? string.Empty,
                    error = pyRes.Error ?? string.Empty,
                    createdCount = pyRes.CreatedCount,
                    modifiedCount = pyRes.ModifiedCount,
                    createdObjectIds = createdStrIds
                });
                return new HeadlessPromptResponse
                {
                    Status = pyRes.Ok ? "ok" : "error",
                    Summary = pyJson,
                    Explanation = pyRes.Stdout ?? string.Empty,
                    ObjectsCreated = pyRes.CreatedCount,
                    ObjectsModified = pyRes.ModifiedCount,
                    CreatedObjectIds = createdStrIds,
                    Errors = string.IsNullOrWhiteSpace(pyRes.Error) ? new System.Collections.Generic.List<string>() : new System.Collections.Generic.List<string> { pyRes.Error! },
                    Host = host
                };
            }

            if (requestedModeNorm == "grant_path_permission")
            {
                bool granted = false;
                string msg = string.Empty;
                try
                {
                    using JsonDocument pDoc = JsonDocument.Parse(request.Prompt);
                    string reqPath = pDoc.RootElement.TryGetProperty("path", out JsonElement pEl) ? (pEl.GetString() ?? string.Empty) : string.Empty;
                    LocalWorkspaceSafetyStore.GrantTemporaryPathAccess(reqPath);
                    granted = true;
                    msg = $"Granted temporary session path access for '{reqPath}'.";
                }
                catch (Exception ex)
                {
                    msg = ex.Message;
                }
                return new HeadlessPromptResponse
                {
                    Status = granted ? "ok" : "error",
                    Summary = JsonSerializer.Serialize(new { ok = granted, message = msg }),
                    Explanation = msg,
                    Host = host
                };
            }

            if (requestedModeNorm == "rhino_ops")
            {
                if (!RhinoToolSchemaFactory.TryParseRhinoActionPlanFromToolArgs(request.Prompt, out RhinoActionPlan? parsedPlan, out string parseError) || parsedPlan == null)
                {
                    var invalidOps = new HeadlessPromptResponse
                    {
                        Status = "error",
                        Summary = parseError,
                        Host = host
                    };
                    invalidOps.Errors.Add(parseError);
                    return invalidOps;
                }

                if (CopilotHostRegistry.RhinoBridge is not IActionPlanHost<RhinoActionPlan> actionHost)
                {
                    var noHost = new HeadlessPromptResponse
                    {
                        Status = "error",
                        Summary = "Rhino Direct host bridge is unavailable.",
                        Host = host
                    };
                    noHost.Errors.Add(noHost.Summary);
                    return noHost;
                }

                ActionPlanExecutionResult execRes = actionHost.Execute(parsedPlan);
                string geomHealth = RunQuickRhinoGeometryVerification();
                var opsResp = new HeadlessPromptResponse
                {
                    Status = execRes.IsSuccess ? "ok" : "error",
                    Summary = string.IsNullOrWhiteSpace(execRes.Summary) ? (execRes.IsSuccess ? "Executed Rhino ops." : "Rhino ops failed.") : execRes.Summary,
                    Explanation = string.IsNullOrWhiteSpace(parsedPlan.Explanation) ? execRes.Summary : parsedPlan.Explanation,
                    ObjectsCreated = execRes.AffectedCount,
                    Host = host
                };
                opsResp.Errors.AddRange(execRes.Errors);
                opsResp.Warnings.AddRange(execRes.Warnings);
                opsResp.Steps.Add($"1. Executed {parsedPlan.Ops.Count} Rhino op(s) directly");
                if (!string.IsNullOrWhiteSpace(geomHealth))
                {
                    opsResp.Steps.Add("2. Verified RhinoDoc geometry: " + geomHealth);
                }
                return opsResp;
            }

            int timeoutSec = request.TimeoutSeconds > 0 ? Math.Max(15, Math.Min(900, request.TimeoutSeconds)) : 180;
            CancellationTokenSource? prevCts = null;
            using var runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            runCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
            string reqId = string.IsNullOrWhiteSpace(request.RequestId) ? Guid.NewGuid().ToString("N") : request.RequestId!.Trim();
            lock (_activeRunLock)
            {
                prevCts = _activePromptCts;
                _activePromptCts = runCts;
                _activeRequestId = reqId;
                _cancelledByUser = false;
            }
            if (prevCts != null)
            {
                try { prevCts.Cancel(); } catch { }
            }

            var progressWriter = new MantisLiveProgressWriter(reqId);
            Action<string> progressHandler = msg => progressWriter.ReportStage(msg);
            IHeadlessProgressSource? hookedRhino = CopilotHostRegistry.RhinoBridge as IHeadlessProgressSource;
            IHeadlessProgressSource? hookedGh = CopilotHostRegistry.GrasshopperBridge as IHeadlessProgressSource;
            if (hookedRhino != null) hookedRhino.ProgressStageChanged += progressHandler;
            if (hookedGh != null) hookedGh.ProgressStageChanged += progressHandler;
            bool finishedCleanly = false;
            string finishNote = string.Empty;

            try
            {
                progressWriter.ReportStage("🔗 Connected to Rhino engine; analyzing request...");
                string userIntentText = RhinoPromptBuilder.ExtractUserIntentText(
                    !string.IsNullOrWhiteSpace(request.RawPrompt) ? request.RawPrompt : request.Prompt);
                bool isBridgeRead = requestedModeNorm == "bridge_read";
                bool isBridgeWrite = requestedModeNorm == "bridge_write";
                bool isBridgeAny = isBridgeRead || isBridgeWrite;
                bool isAutoMode = string.IsNullOrWhiteSpace(requestedModeNorm) || requestedModeNorm == "auto";
                bool isGhOpenNow = CopilotHostRegistry.GrasshopperBridge?.IsCanvasCreated == true
                    || CopilotHostRegistry.Grasshopper2Bridge?.IsCanvasCreated == true;
                bool hasActiveSessionTarget;
                CopilotWorkMode? stickyMode;
                lock (_activeRunLock)
                {
                    stickyMode = _lastResolvedWorkMode;
                }
                hasActiveSessionTarget = stickyMode.HasValue ||
                    (CopilotHostRegistry.RhinoBridge is RhinoHostBridge rbSession && rbSession.Session.Messages.Count > 0);

                if (isAutoMode && !request.LearnMode && !isBridgeAny && RhinoPromptBuilder.ShouldAskExecutionTarget(userIntentText, isGhOpenNow, hasActiveSessionTarget))
                {
                    string diagMsg = isGhOpenNow
                        ? "Grasshopper canvas is currently open, and your request can be built either directly in Rhino 3D or as a parametric Grasshopper script."
                        : "Grasshopper is currently closed, and your request can be built directly in Rhino 3D or by launching Grasshopper to create a parametric script.";
                    string choiceJson = JsonSerializer.Serialize(new
                    {
                        summary = "Choose Rhino 3D or Grasshopper",
                        diagnosis = diagMsg,
                        feasibility = "needs_decision",
                        question = "Where should Mantis build this?",
                        allowCustomAnswer = true,
                        options = new[]
                        {
                            new
                            {
                                id = "rhino_direct",
                                label = "Build directly in Rhino 3D",
                                description = "Create editable native geometry directly in the active Rhino viewport (no Grasshopper needed).",
                                recommended = !isGhOpenNow
                            },
                            new
                            {
                                id = "grasshopper_script",
                                label = "Create a Grasshopper script (.gh)",
                                description = isGhOpenNow
                                    ? "Generate a parametric component graph on the open Grasshopper canvas."
                                    : "Launch Grasshopper, wait for the canvas to open, and generate a parametric component graph.",
                                recommended = isGhOpenNow
                            }
                        }
                    });
                    finishedCleanly = true;
                    finishNote = "Waiting for user choice (Rhino vs Grasshopper)...";
                    return new HeadlessPromptResponse
                    {
                        Status = "user_choices",
                        Summary = "Choose Rhino 3D or Grasshopper",
                        Host = host,
                        UserChoiceJson = choiceJson,
                        OriginalPrompt = userIntentText
                    };
                }

                CopilotWorkMode mode = (request.LearnMode || isBridgeAny)
                    ? CopilotWorkMode.RhinoDirect
                    : ResolveRequestedMode(request.Mode, userIntentText, stickyMode);
                if (!request.LearnMode && !isBridgeAny)
                {
                    lock (_activeRunLock)
                    {
                        _lastResolvedWorkMode = mode;
                    }
                }

                string effectiveExecutionPrompt = string.IsNullOrWhiteSpace(request.ConversationContext)
                    ? request.Prompt
                    : $"{request.Prompt}\n\n[RECENT CONVERSATION HISTORY — HONOR USER'S PRIOR CHOICES]:\n{request.ConversationContext!.Trim()}";

                if (mode == CopilotWorkMode.RhinoDirect)
                {
                    IRhinoHostBridge? rhinoBridge = CopilotHostRegistry.RhinoBridge;
                    if (rhinoBridge is null)
                    {
                        finishNote = "Rhino Direct host bridge is not initialized.";
                        var missing = new HeadlessPromptResponse
                        {
                            Status = "error",
                            Summary = finishNote,
                            Host = host
                        };
                        missing.Errors.Add(missing.Summary);
                        return missing;
                    }

                    var steps = new System.Collections.Generic.List<string>
                    {
                        isBridgeRead
                            ? "1. Resolved Bridge Mode (Read-Only inspection & staging)"
                            : (isBridgeWrite
                                ? "1. Resolved Bridge Mode (Approved Revit -> Rhino import)"
                                : (request.LearnMode
                                    ? "1. Resolved Read-Only /learn Tutoring Mode (zero mutations)"
                                    : "1. Resolved Rhino Direct execution mode"))
                    };

                    string? bridgeModeArg = isBridgeRead ? "bridge_read" : (isBridgeWrite ? "bridge_write" : null);
                    CopilotGenerationResponse resp = rhinoBridge is RhinoHostBridge directRhinoBridge
                        ? await directRhinoBridge.SendHeadlessChatWithOptionsAsync(
                            effectiveExecutionPrompt,
                            isBridgeAny ? true : request.SkipPlanFirst,
                            isBridgeRead ? false : request.CaptureViewport,
                            request.ImageBase64,
                            request.ImageMimeType,
                            request.LearnMode,
                            runCts.Token,
                            bridgeModeArg).ConfigureAwait(false)
                        : rhinoBridge is IHeadlessChatBridge headlessRhino
                            ? await headlessRhino.SendHeadlessChatAsync(
                                effectiveExecutionPrompt,
                                request.SkipPlanFirst,
                                request.CaptureViewport,
                                runCts.Token).ConfigureAwait(false)
                            : await rhinoBridge.SendRhinoChatAsync(
                                effectiveExecutionPrompt,
                                explainOnly: false,
                                runCts.Token).ConfigureAwait(false);

                    steps.Add(!string.IsNullOrWhiteSpace(resp.HandoffJson)
                        ? "2. Mantis completed hop & prepared handoff to Archie"
                        : (resp.IsPlanProposal
                            ? "2. Generated build plan (awaiting user approval)"
                            : (resp.IsSuccess
                                ? $"2. Executed Rhino actions ({resp.NodeCount} object(s))"
                                : $"2. Initial pass reported issues: {resp.StatusLine}")));

                    // Phase 1 Verify & Self-Repair Loop: if execution failed or returned validator errors in auto mode, attempt 1 targeted repair
                    if (!request.LearnMode && !isBridgeRead && string.IsNullOrWhiteSpace(resp.HandoffJson) && string.IsNullOrWhiteSpace(resp.UserChoiceJson) && !resp.IsSuccess && request.SkipPlanFirst && rhinoBridge is IHeadlessChatBridge repairRhino && !runCts.IsCancellationRequested)
                    {
                        string diag = string.Join("; ", resp.ValidatorWarnings.Count > 0 ? resp.ValidatorWarnings : new[] { resp.StatusLine ?? "Execution error" });
                        string repairPrompt = $"{effectiveExecutionPrompt}\n\n[AUTO-REPAIR DIAGNOSTIC FROM PREVIOUS ATTEMPT]: {diag}. Please correct the RhinoActionPlan using valid geometry/selectors and retry.";
                        steps.Add("3. Auto-repair loop retrying with Rhino diagnostic feedback");
                        CopilotGenerationResponse retryResp = await repairRhino.SendHeadlessChatAsync(
                            repairPrompt,
                            skipPlanFirst: true,
                            captureViewport: false,
                            runCts.Token).ConfigureAwait(false);
                        if (retryResp.IsSuccess)
                        {
                            retryResp.PromptTokens += resp.PromptTokens;
                            retryResp.ResponseTokens += resp.ResponseTokens;
                            retryResp.DurationMs += resp.DurationMs;
                            resp = retryResp;
                            steps.Add($"4. Verified repair succeeded ({resp.NodeCount} object(s))");
                        }
                        else
                        {
                            steps.Add("4. Auto-repair attempt did not fully resolve errors");
                        }
                    }
                    else if (resp.IsSuccess && !resp.IsPlanProposal)
                    {
                        string verifyMsg = RunQuickRhinoGeometryVerification();
                        if (!string.IsNullOrWhiteSpace(verifyMsg))
                        {
                            steps.Add("3. Verified RhinoDoc geometry: " + verifyMsg);
                        }
                    }

                    HeadlessPromptResponse mapped = MapResponse(resp, host);
                    mapped.OriginalPrompt = userIntentText;
                    mapped.Steps.AddRange(steps);
                    finishedCleanly = resp.IsSuccess || !string.IsNullOrWhiteSpace(resp.UserChoiceJson) || !string.IsNullOrWhiteSpace(resp.HandoffJson);
                    finishNote = !string.IsNullOrWhiteSpace(resp.HandoffJson)
                        ? "Handing off to Archie (Revit)..."
                        : (!string.IsNullOrWhiteSpace(resp.UserChoiceJson)
                            ? "Waiting for user input..."
                            : (resp.StatusLine ?? "Mantis finished."));
                    return mapped;
                }

                if (mode == CopilotWorkMode.Grasshopper2)
                {
                    progressWriter.ReportStage("⏳ Ensuring Grasshopper 2 canvas is open...");
                    IGrasshopperHostBridge? gh2Bridge = CopilotHostRegistry.Grasshopper2Bridge
                        ?? await EnsureGrasshopper2LoadedAsync(runCts.Token).ConfigureAwait(false);

                    if (gh2Bridge is null)
                    {
                        finishNote = "Grasshopper 2 host bridge is unavailable.";
                        var missingGh2 = new HeadlessPromptResponse
                        {
                            Status = "error",
                            Summary = "Grasshopper 2 host bridge is unavailable. Open Grasshopper 2 in Rhino 9 or send mode='grasshopper' / mode='rhino'.",
                            Host = host
                        };
                        missingGh2.Errors.Add(missingGh2.Summary);
                        return missingGh2;
                    }

                    var ghReq = new HeadlessPromptRequest
                    {
                        Prompt = effectiveExecutionPrompt,
                        Mode = request.Mode,
                        SkipPlanFirst = request.SkipPlanFirst,
                        CaptureViewport = request.CaptureViewport,
                        TimeoutSeconds = request.TimeoutSeconds,
                        ImageBase64 = request.ImageBase64,
                        ImageMimeType = request.ImageMimeType,
                        LearnMode = request.LearnMode,
                        RawPrompt = request.RawPrompt,
                        RequestId = reqId
                    };
                    CopilotGenerationResponse gh2Resp = await InvokeGhBridgeAsync(gh2Bridge, ghReq, runCts.Token).ConfigureAwait(false);
                    HeadlessPromptResponse gh2Mapped = MapResponse(gh2Resp, host);
                    gh2Mapped.OriginalPrompt = userIntentText;
                    gh2Mapped.Steps.Add("1. Resolved Grasshopper 2 execution mode");
                    gh2Mapped.Steps.Add(gh2Resp.IsPlanProposal
                        ? "2. Generated Grasshopper 2 build plan (awaiting user approval)"
                        : (gh2Resp.IsSuccess
                            ? $"2. Built/updated Grasshopper 2 definition ({gh2Resp.NodeCount} node(s))"
                            : $"2. Grasshopper 2 execution returned errors: {gh2Resp.StatusLine}"));
                    finishedCleanly = gh2Resp.IsSuccess;
                    finishNote = gh2Resp.StatusLine ?? "Grasshopper 2 finished.";
                    return gh2Mapped;
                }

                progressWriter.ReportStage("⏳ Waiting for Grasshopper canvas to be ready...");
                IGrasshopperHostBridge? ghBridge = CopilotHostRegistry.GrasshopperBridge;
                if (ghBridge is null || !ghBridge.IsCanvasCreated)
                {
                    ghBridge = await EnsureGrasshopperLoadedAsync(runCts.Token).ConfigureAwait(false);
                    if (ghBridge is IHeadlessProgressSource newGh && hookedGh == null)
                    {
                        hookedGh = newGh;
                        hookedGh.ProgressStageChanged += progressHandler;
                    }
                }

                bool fellBackToGh2 = false;
                if (ghBridge is null && CopilotHostRegistry.Grasshopper2Bridge != null)
                {
                    ghBridge = CopilotHostRegistry.Grasshopper2Bridge;
                    fellBackToGh2 = true;
                }

                if (ghBridge is null || !ghBridge.IsCanvasCreated)
                {
                    finishNote = "Grasshopper canvas did not open within 90 seconds.";
                    var missingGh = new HeadlessPromptResponse
                    {
                        Status = "error",
                        Summary = "Grasshopper canvas did not open within 90 seconds. Please open Grasshopper in Rhino and retry, or choose 'Build directly in Rhino 3D'.",
                        Host = host
                    };
                    missingGh.Errors.Add(missingGh.Summary);
                    return missingGh;
                }

                progressWriter.ReportStage("⚙️ Generating Grasshopper definition...");
                var gh1Req = new HeadlessPromptRequest
                {
                    Prompt = effectiveExecutionPrompt,
                    Mode = request.Mode,
                    SkipPlanFirst = request.SkipPlanFirst,
                    CaptureViewport = request.CaptureViewport,
                    TimeoutSeconds = request.TimeoutSeconds,
                    ImageBase64 = request.ImageBase64,
                    ImageMimeType = request.ImageMimeType,
                    LearnMode = request.LearnMode,
                    RawPrompt = request.RawPrompt,
                    RequestId = reqId
                };
                CopilotGenerationResponse ghResp = await InvokeGhBridgeAsync(ghBridge, gh1Req, runCts.Token).ConfigureAwait(false);
                HeadlessPromptResponse ghMapped = MapResponse(ghResp, host);
                ghMapped.OriginalPrompt = userIntentText;
                ghMapped.Steps.Add(fellBackToGh2
                    ? "1. Resolved Grasshopper 2 execution mode (fallback from GH1)"
                    : "1. Resolved Grasshopper execution mode");
                ghMapped.Steps.Add(ghResp.IsPlanProposal
                    ? $"2. Generated {(fellBackToGh2 ? "Grasshopper 2" : "Grasshopper")} build plan (awaiting user approval)"
                    : (ghResp.IsSuccess
                        ? $"2. Built/updated {(fellBackToGh2 ? "Grasshopper 2" : "Grasshopper")} definition ({ghResp.NodeCount} node(s))"
                        : $"2. {(fellBackToGh2 ? "Grasshopper 2" : "Grasshopper")} execution returned errors: {ghResp.StatusLine}"));
                finishedCleanly = ghResp.IsSuccess;
                finishNote = ghResp.StatusLine ?? "Grasshopper finished.";
                return ghMapped;
            }
            catch (OperationCanceledException)
            {
                bool userCancelled;
                lock (_activeRunLock)
                {
                    userCancelled = _cancelledByUser || cancellationToken.IsCancellationRequested;
                }
                string cpKey = "default";
                try
                {
                    RhinoApp.InvokeOnUiThread((Action)(() =>
                    {
                        string? dn = RhinoDoc.ActiveDoc?.Name;
                        if (!string.IsNullOrWhiteSpace(dn)) cpKey = dn!.Trim();
                    }));
                }
                catch { }
                string stopReason = userCancelled
                    ? "Stopped by user."
                    : $"Mantis timed out after {timeoutSec}s before finishing.";
                AgentRunCheckpoint? cp = AgentRunCheckpointStore.MarkInterrupted("rhino", cpKey, stopReason)
                    ?? AgentRunCheckpointStore.GetActiveCheckpoint("rhino", cpKey);

                if (userCancelled)
                {
                    finishNote = "Stopped by user.";
                    var cancelled = new HeadlessPromptResponse
                    {
                        Status = "cancelled",
                        Summary = "Stopped by user.",
                        Host = host,
                        CheckpointSavedSteps = cp != null ? Math.Max(cp.TurnCount, cp.CompletedSteps.Count) : 0,
                        CheckpointSummary = cp?.LastThoughtOrPlan ?? string.Empty
                    };
                    cancelled.Errors.Add(cancelled.Summary);
                    return cancelled;
                }

                finishNote = $"Timed out after {timeoutSec}s.";
                var timedOut = new HeadlessPromptResponse
                {
                    Status = "error",
                    Summary = $"Mantis timed out after {timeoutSec}s before finishing. Try raising AI Request Timeout in Settings (up to 900s) or splitting heavy geometry steps.",
                    Host = host,
                    CheckpointSavedSteps = cp != null ? Math.Max(cp.TurnCount, cp.CompletedSteps.Count) : 0,
                    CheckpointSummary = cp?.LastThoughtOrPlan ?? string.Empty
                };
                timedOut.Errors.Add(timedOut.Summary);
                return timedOut;
            }
            catch (Exception ex)
            {
                string cpKey = "default";
                try
                {
                    RhinoApp.InvokeOnUiThread((Action)(() =>
                    {
                        string? dn = RhinoDoc.ActiveDoc?.Name;
                        if (!string.IsNullOrWhiteSpace(dn)) cpKey = dn!.Trim();
                    }));
                }
                catch { }
                AgentRunCheckpoint? cp = AgentRunCheckpointStore.MarkInterrupted("rhino", cpKey, ex.Message)
                    ?? AgentRunCheckpointStore.GetActiveCheckpoint("rhino", cpKey);
                finishNote = ex.Message;
                var failed = new HeadlessPromptResponse
                {
                    Status = "error",
                    Summary = ex.Message,
                    Host = host,
                    CheckpointSavedSteps = cp != null ? Math.Max(cp.TurnCount, cp.CompletedSteps.Count) : 0,
                    CheckpointSummary = cp?.LastThoughtOrPlan ?? string.Empty
                };
                failed.Errors.Add(ex.Message);
                return failed;
            }
            finally
            {
                if (hookedRhino != null) hookedRhino.ProgressStageChanged -= progressHandler;
                if (hookedGh != null) hookedGh.ProgressStageChanged -= progressHandler;
                try { progressWriter.Finish(finishedCleanly, finishNote); } catch { }
                lock (_activeRunLock)
                {
                    if (ReferenceEquals(_activePromptCts, runCts))
                    {
                        _activePromptCts = null;
                        _activeRequestId = string.Empty;
                    }
                }
            }
        }

        private static Task<CopilotGenerationResponse> InvokeGhBridgeAsync(
            IGrasshopperHostBridge bridge,
            HeadlessPromptRequest request,
            CancellationToken cancellationToken)
        {
            if (bridge is IHeadlessChatBridge headlessGh)
            {
                return headlessGh.SendHeadlessChatAsync(
                    request.Prompt,
                    request.SkipPlanFirst,
                    request.CaptureViewport,
                    cancellationToken);
            }

            if (bridge is IChatHostBridge chatGh)
            {
                return chatGh.SendChatAsync(
                    request.Prompt,
                    ChatAction.Message,
                    useRhinoSelection: false,
                    cancellationToken);
            }

            return bridge.RunPromptAsync(request.Prompt, cancellationToken);
        }

        private static CopilotWorkMode ResolveRequestedMode(string? requestedMode, string prompt, CopilotWorkMode? stickyMode = null)
        {
            string normalized = (requestedMode ?? string.Empty).Trim().ToLowerInvariant();
            if (normalized == "rhino" || normalized == "rhinodirect")
            {
                return CopilotWorkMode.RhinoDirect;
            }

            if (normalized == "grasshopper2" || normalized == "gh2" || normalized == "ghz")
            {
                return CopilotWorkMode.Grasshopper2;
            }

            if (normalized == "grasshopper" || normalized == "gh" || normalized == "gh1")
            {
                return CopilotWorkMode.Grasshopper;
            }

            if (!string.IsNullOrWhiteSpace(prompt) &&
                (prompt.IndexOf("grasshopper 2", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 prompt.IndexOf(".ghz", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 System.Text.RegularExpressions.Regex.IsMatch(prompt, @"\bgh2\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)))
            {
                return CopilotWorkMode.Grasshopper2;
            }

            bool isGh1Open = CopilotHostRegistry.GrasshopperBridge?.IsCanvasCreated == true;
            bool isGh2Open = CopilotHostRegistry.Grasshopper2Bridge?.IsCanvasCreated == true;
            CopilotWorkMode autoMode = RhinoPromptBuilder.ResolveEffectiveMode(
                CopilotWorkMode.Auto,
                prompt,
                isGh1Open || isGh2Open || stickyMode == CopilotWorkMode.Grasshopper || stickyMode == CopilotWorkMode.Grasshopper2,
                useRhinoSelection: false);

            if (stickyMode == CopilotWorkMode.RhinoDirect && !RhinoPromptBuilder.HasExplicitGrasshopperIntent(prompt))
            {
                return CopilotWorkMode.RhinoDirect;
            }

            if (autoMode == CopilotWorkMode.Grasshopper && isGh2Open && !isGh1Open)
            {
                return CopilotWorkMode.Grasshopper2;
            }

            return autoMode;
        }

        private static async Task<IGrasshopperHostBridge?> EnsureGrasshopper2LoadedAsync(CancellationToken cancellationToken)
        {
            if (CopilotHostRegistry.Grasshopper2Bridge != null && CopilotHostRegistry.Grasshopper2Bridge.IsCanvasCreated)
            {
                return CopilotHostRegistry.Grasshopper2Bridge;
            }

            try
            {
                RhinoApp.InvokeOnUiThread((Action)(() =>
                {
                    try
                    {
                        RhinoApp.RunScript("_-G2 _Enter", false);
                    }
                    catch (Exception)
                    {
                        // Ignore headless command errors.
                    }
                }));
            }
            catch (Exception)
            {
                return null;
            }

            for (int i = 0; i < 240; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                IGrasshopperHostBridge? bridge = CopilotHostRegistry.Grasshopper2Bridge;
                if (bridge != null && bridge.IsCanvasCreated)
                {
                    await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                    return bridge;
                }

                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
            }

            return CopilotHostRegistry.Grasshopper2Bridge;
        }

        private static async Task<IGrasshopperHostBridge?> EnsureGrasshopperLoadedAsync(CancellationToken cancellationToken)
        {
            IGrasshopperHostBridge? existing = CopilotHostRegistry.GrasshopperBridge;
            if (existing != null && existing.IsCanvasCreated)
            {
                return existing;
            }

            try
            {
                RhinoApp.InvokeOnUiThread((Action)(() =>
                {
                    try
                    {
                        RhinoApp.RunScript("_Grasshopper", false);
                        if (CopilotHostRegistry.GrasshopperBridge != null && !CopilotHostRegistry.GrasshopperBridge.IsCanvasCreated)
                        {
                            RhinoApp.RunScript("_-Grasshopper _Window _Show _Enter", false);
                        }
                    }
                    catch (Exception)
                    {
                        // Ignore headless command errors.
                    }
                }));
            }
            catch (Exception)
            {
                return null;
            }

            for (int i = 0; i < 360; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                IGrasshopperHostBridge? bridge = CopilotHostRegistry.GrasshopperBridge;
                if (bridge != null && bridge.IsCanvasCreated)
                {
                    await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                    return bridge;
                }

                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
            }

            return CopilotHostRegistry.GrasshopperBridge;
        }

        private static string RunQuickRhinoGeometryVerification()
        {
            string summary = string.Empty;
            try
            {
                RhinoApp.InvokeOnUiThread((Action)(() =>
                {
                    RhinoDoc? doc = RhinoDoc.ActiveDoc;
                    if (doc is null) return;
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
                    summary = $"{total} doc object(s), {invalidCount} invalid, {openBreps} open Brep(s)";
                }));
            }
            catch (Exception)
            {
                // Best-effort verification.
            }
            return summary;
        }

        private static HeadlessPromptResponse MapResponse(CopilotGenerationResponse resp, string host)
        {
            var result = new HeadlessPromptResponse
            {
                Status = !string.IsNullOrWhiteSpace(resp.UserChoiceJson)
                    ? "user_choices"
                    : (resp.IsSuccess ? "ok" : "error"),
                Summary = resp.StatusLine ?? string.Empty,
                Explanation = resp.Explanation ?? string.Empty,
                ObjectsCreated = resp.NodeCount,
                ObjectsModified = 0,
                PromptTokens = resp.PromptTokens,
                ResponseTokens = resp.ResponseTokens,
                DurationMs = resp.DurationMs,
                ModelId = resp.ModelId ?? string.Empty,
                Provider = resp.Provider ?? string.Empty,
                Host = host,
                UserChoiceJson = resp.UserChoiceJson,
                ViewportImageBase64Png = resp.ViewportImageBase64Png,
                HasDiffPreview = resp.HasDiffPreview,
                DiffPreviewSummary = resp.DiffPreviewSummary ?? string.Empty,
                BackupFilePath = resp.BackupFilePath ?? string.Empty,
                SavedFilePaths = resp.SavedFilePaths ?? new System.Collections.Generic.List<string>(),
                DryRunSummary = resp.DryRunSummary ?? string.Empty,
                LiveScriptJson = resp.LiveScriptJson,
                CreatedObjectIds = resp.CreatedObjectIds ?? new System.Collections.Generic.List<string>(),
                SuggestedNextSteps = resp.SuggestedNextSteps ?? new System.Collections.Generic.List<string>(),
                HandoffJson = resp.HandoffJson,
                IsPlanProposal = resp.IsPlanProposal
            };

            if (!resp.IsSuccess && !string.IsNullOrWhiteSpace(resp.StatusLine))
            {
                result.Errors.Add(resp.StatusLine!);
            }

            foreach (string warn in resp.ValidatorWarnings)
            {
                if (!string.IsNullOrWhiteSpace(warn))
                {
                    result.Errors.Add(warn);
                }
            }

            foreach (string rt in resp.RuntimeMessages)
            {
                if (!string.IsNullOrWhiteSpace(rt))
                {
                    result.Warnings.Add(rt);
                }
            }

            return result;
        }

        public void PublishEndpointInfo()
        {
            try
            {
                string docName = string.Empty;
                try
                {
                    docName = RhinoDoc.ActiveDoc?.Name ?? string.Empty;
                }
                catch (Exception)
                {
                    // Ignore when no doc is initialized yet.
                }

                var info = new HeadlessEndpointInfo
                {
                    Pid = _pid,
                    PipeName = _pipeName,
                    Host = DetectHostType(),
                    RhinoVersion = typeof(RhinoApp).Assembly.GetName().Version?.ToString() ?? string.Empty,
                    DocumentName = docName,
                    StartedAtUtc = DateTime.UtcNow
                };

                HeadlessEndpointDiscovery.WriteEndpoint(info);
            }
            catch (Exception ex)
            {
                StartupDiagnostics.Write("Headless endpoint registration warning.", ex);
            }
        }

        private async Task ListenLoopAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                NamedPipeServerStream? server = null;
                try
                {
                    server = new NamedPipeServerStream(
                        _pipeName,
                        PipeDirection.InOut,
                        NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

                    await WaitForConnectionAsync(server, cancellationToken).ConfigureAwait(false);
                    NamedPipeServerStream connectedClient = server;
                    server = null;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using (connectedClient)
                            {
                                await HandleClientAsync(connectedClient, cancellationToken).ConfigureAwait(false);
                            }
                        }
                        catch (Exception ex)
                        {
                            StartupDiagnostics.Write("Headless client handler error.", ex);
                        }
                    });
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    StartupDiagnostics.Write("Headless pipe listener iteration error.", ex);
                    await Task.Delay(250, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    server?.Dispose();
                }
            }
        }

        private static Task WaitForConnectionAsync(NamedPipeServerStream server, CancellationToken cancellationToken)
        {
#if NET5_0_OR_GREATER
            return server.WaitForConnectionAsync(cancellationToken);
#else
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationTokenRegistration reg = cancellationToken.Register(() =>
            {
                try { server.Dispose(); } catch { }
                tcs.TrySetCanceled();
            });

            try
            {
                server.BeginWaitForConnection(ar =>
                {
                    try
                    {
                        server.EndWaitForConnection(ar);
                        tcs.TrySetResult(true);
                    }
                    catch (ObjectDisposedException)
                    {
                        tcs.TrySetCanceled();
                    }
                    catch (Exception ex)
                    {
                        tcs.TrySetException(ex);
                    }
                    finally
                    {
                        reg.Dispose();
                    }
                }, null);
            }
            catch (Exception ex)
            {
                reg.Dispose();
                tcs.TrySetException(ex);
            }

            return tcs.Task;
#endif
        }

        private static async Task HandleClientAsync(NamedPipeServerStream server, CancellationToken cancellationToken)
        {
            using var reader = new StreamReader(server, Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
            using var writer = new StreamWriter(server, Utf8NoBom, bufferSize: 4096, leaveOpen: true) { AutoFlush = true };

            string? requestLine = await reader.ReadLineAsync().ConfigureAwait(false);
            HeadlessPromptResponse response;
            if (string.IsNullOrWhiteSpace(requestLine))
            {
                response = new HeadlessPromptResponse
                {
                    Status = "error",
                    Summary = "Empty headless request.",
                    Host = DetectHostType()
                };
                response.Errors.Add(response.Summary);
            }
            else
            {
                try
                {
                    HeadlessPromptRequest? request = JsonSerializer.Deserialize<HeadlessPromptRequest>(requestLine!, JsonOptions);
                    response = await ExecuteRequestAsync(request, cancellationToken).ConfigureAwait(false);
                }
                catch (JsonException ex)
                {
                    response = new HeadlessPromptResponse
                    {
                        Status = "error",
                        Summary = "Invalid JSON request: " + ex.Message,
                        Host = DetectHostType()
                    };
                    response.Errors.Add(response.Summary);
                }
            }

            string responseJson = JsonSerializer.Serialize(response);
            await writer.WriteLineAsync(responseJson).ConfigureAwait(false);
            await writer.FlushAsync().ConfigureAwait(false);
        }
    }
}
