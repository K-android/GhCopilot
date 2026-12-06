# GH Copilot (Mantis Engine)

A standalone hybrid **Rhino 7 / 8 / 9 + Grasshopper 1 & 2 + Rhino.Inside.Revit** AI copilot (`.rhp` + `.gha` + `Copilot.Core`) with BYOK multi-provider support (**Google Gemini**, **Anthropic Claude**, **OpenAI**, and **Ollama / Local AI**), **Direct Rhino 3D Mode** (no Grasshopper required), **17 native Rhino/Grasshopper LLM tools** (+ **10 read-only `/learn` tools**), a **Plan-First chat UI**, **live multimodal Rhino viewport & native Grasshopper canvas vision**, **24 curated Rhino/GH Knowledge Skills**, **Image-to-Rhino editable blockouts**, **component-first Grasshopper 1/2 & third-party plugin wiring**, and first-class **Rhino.Inside.Revit** support.

---

## Key Capabilities

### 1. Direct Rhino 7 / 8 / 9 Mode & 17 Native Mantis LLM Tools
Create, deform, boolean, clean up, inspect, visualize, and verify native Rhino & Grasshopper work inside a single native Rhino `Ctrl+Z` undo transaction (`execute_rhino_ops` supporting up to **250 operations per turn** across **49 typed op handlers**, plus sandboxed **`run_rhino_python`** and **17 native LLM tool declarations** via `RhinoToolSchemaFactory`):
- **Curves & Profiles**: `add_point`, `add_line`, `add_arc` (3-point or center/radius/sweep), `add_circle`, `add_ellipse`, `add_polygon` (3–128 sides), `add_rectangle`, `add_polyline` (polylines & smooth NURBS curves), `add_helix` (cylindrical & conical spirals), `offset_curve`.
- **Surfaces, Solids, Sweeps & Shells**: `add_box`, `add_sphere`, `add_cylinder`, `add_cone`, `add_torus`, `extrude`, `loft`, `revolve`, `sweep1`, `pipe` (uniform or tapered), `planar_srf` (with inner holes), `cap_planar_holes`, `offset_surface`.
- **Booleans, Fillets & Contour Slicing**: `boolean_union`, `boolean_difference`, `boolean_intersection`, `fillet_edges` (fillet or chamfer), `contour_slice` (contour curves or extruded floor slabs/ribs).
- **Transforms, Space Morphs & Arrays**: `move`, `rotate`, `scale`, `mirror`, `twist`, `taper`, `copy`, `array_linear`, `array_polar` (up to 500 instances), `delete`.
- **Model Cleanup, Live Scripts & BIM Auto-Layers**: Deduplicate/heal geometry (`cleanup_rhino_model`), embed reusable scripts directly into `.3dm` document UserText (`save_live_script` / `LiveScriptModels`), and route geometry onto clean BIM layer hierarchies (`BimAutoLayerRouter`) with round-trip Revit UserText tracking (`inspect_bim_sync_state`).
- **Image-to-Rhino Editable Blockout Spec (`build_from_image_spec`)**: Reconstruct hard-surface reference images into editable Rhino primitive assemblies (`box`, `cylinder`, `sphere`, `cone`, `pipe`) validated by `ImageToRhinoSpecValidator` & `ImageToRhinoSpecCompiler`.
- **Spatial Inspection, Reflection & Safe Sandbox (`LocalWorkspaceSafetyStore`)**: Live spatial telemetry (`inspect_rhino_scene`, `inspect_rhino_selection`), sandboxed `run_rhino_python` (safety validator + `DotNetApiReflector` hints), live RhinoCommon reflection (`lookup_rhino_api`), headless `RhinoDoc.CreateHeadless(null)` dry-runs, automatic rolling `.3dm`/`.gh` backups under `%LOCALAPPDATA%\BIMCommandCenter\backups\`, and confined file operations (`export_to_3dm`, `import_3dm`, `save_gh_file`, `open_gh_file`, `save_python_script`) with `_v2` versioning.
- **Ask-First Disambiguation, Plan-First Approval (`IsPlanProposal`) & Smart Auto Routing**: Enforces strict ask-first clarification via `ask_user_options` whenever prompts are vague or ambiguous, forwards `isPlanProposal` over the headless bridge for interactive **Approve & Build / Reject** controls, waits up to `90s` (`GH1`) / `60s` (`GH2`) for cold Grasshopper startup, and keeps Rhino Direct as default on `"revit transfer"` prompts unless Grasshopper / Rhino.Inside.Revit is explicitly requested.
- **Dual Viewport & Native Grasshopper Canvas Vision + 3D Diff Preview**: `capture_rhino_viewport` supports both **`mode='current'`** (user camera) and **`mode='framed_objects'`** (`objectIds` tight framing with optional `hideGrid` and automatic camera restore), `capture_grasshopper_canvas` captures high-res GH canvas snapshots (`IGrasshopperCanvasCaptureBridge` + `DrawToBitmap` with zoom/midpoint restore), and `RhinoDiffPreviewConduit` shows non-destructive emerald/red 3D diff previews with **Keep / Revert**.

### 2. Grasshopper 1 & 2 Authoring, 3-Scope Bake & Canvas Zones
- **Component-First Policy**: Prioritizes `[COMPANY]` clusters/user objects, native Grasshopper components, installed third-party plugins (**LunchBox**, **Pufferfish**, **Weaverbird**, **Human**, **Elefront**, **Kangaroo**, **Karamba**, etc.), and **Rhino.Inside.Revit** (`Revit>*`) components instead of falling back to ad-hoc script components.
- **200-Node Graphs & Guaranteed Inputs**: Supports up to **200 nodes** per definition (`140`-item retrieval limit), always reserves shortlist slots for `Number Slider`, `Panel`, `Boolean Toggle`, `Value List`, and `Params > Geometry` inputs (`Geometry`, `Curve`, `Brep`, `Surface`, `Mesh`, `Point`).
- **Canvas Map, Zones, Stage Doors, Locks & 3-Scope Bake**: Inspects solve errors/runtime messages and group topology (`navigate_grasshopper_canvas`), organizes graphs into clean stage zones/entry-exit `Data` doors (`organize_grasshopper_canvas`), locks/unlocks components, and supports **3-scope baking** (`bake_grasshopper_to_rhino`: active group, selected components, or entire canvas).
- **Rhino.Inside.Revit (`Revit>*`) & GH2 Support**: Automatically detects late-loaded `RhinoInside.Revit.GH` proxies, calls `EnsureHeadlessServerRunning` inside RiR sessions, boosts `Revit>*` components, and targets Grasshopper 2 (`.ghz`) on Rhino 9 via `GhCopilot.Gh2`.
- **Incremental Canvas Editing**: Applies validated `GraphPatch` edits (`add_node`, `delete_node`, `set_param`, `wire`, `unwire`) with pin-level `Flatten`/`Graft`/`Simplify`/`Reverse`, wrapped in **Accept / Reject** with one undo record and up to 3 automatic runtime-error repair attempts.

### 3. Multi-File Knowledge Pack, `/learn`, `/prefs` & Workspace Isolation
- **24 Built-in Rhino/GH Knowledge Skills (`RhinoKnowledgePack`)**:
  - **18 Built-in Starter Pack** recipes covering Extrusion-vs-Brep pitfalls, failed booleans, naked-edge healing, contour ribs, GH data trees, and RiR interoperability.
  - **6 Multi-File Mantis Pro Skills** (`facade-panelization`, `rhino-2d-drawings`, `cnc-cut-parts`, `rhino-inside-revit`, `grasshopper-authoring`, `image-to-rhino`) bundling **12 `references/*.md` playbooks** loaded on demand via `read_knowledge_skill` and ranked via field-weighted + smoothed IDF retrieval.
- **`/learn` Read-Only Tutoring Mode**: Restricts headless sessions to the **10 read-only tools** (`BuildReadOnlyLearnToolDeclarations`) so Mantis explains, inspects, and teaches without mutating the Rhino document or Grasshopper canvas (`HeadlessPromptRequest.LearnMode`).
- **Persistent `/prefs` (`UserPreferencesSkillStore`) & Per-Document Isolation (`DocumentWorkspaceStore`)**: Stores global user preferences in `%LOCALAPPDATA%\BIMCommandCenter\user-skills\user-preferences\SKILL.md` (with automatic secret redaction) and isolates per-document notes/artifacts under `%LOCALAPPDATA%\BIMCommandCenter\workspaces\<docKey>\`.

### 4. Shared Bridge Mode (`Archie ↔ Mantis`) & R2R Strategy Core
- **Cross-App Negotiation Without Rhino.Inside:** Participates in multi-hop **Archie ↔ Mantis Bridge Mode** sessions coordinated through `%LOCALAPPDATA%\BIMCommandCenter\bridge_exchange\<sessionId>\` (`BridgeExchangeModels`, `BridgeEntryRouter`, `BridgeExchangeStore`) using native **`handoff_to_archie`** tool calls.
- **Strict Read-Only, Approved Import & Parity Verification Phases:** Runs negotiation turns in **`bridge_read`** mode (auto-rolling back any accidental `RhinoDoc` edits in `run_rhino_python` while preserving `.sat`/`manifest.json` disk exports), and executes Revit → Rhino imports strictly after explicit user confirmation via **`bridge_write`** with `BIM_SyncId` `UserText` metadata stamping and post-import count/bounds/centroid parity checks.
- **Ported R2R Classification & Compatibility Engine (`BridgeTransferStrategyEngine`):** Includes the 5-factor weighted `BridgeAecClassifier`, `BridgeStrategyRuleEngine` (mixed-geometry bucketing, system-only category rules, and `DirectShape` fallback recommendations), and `EvaluateSyncStates` hash matching.

### 5. Standalone-First + Headless NamedPipe Bridge & MCP
- **Standalone & Integrated**: Runs independently inside Rhino 7 / 8 / 9 and Rhino.Inside.Revit, or connects over `GhCopilot.Headless.<PID>` NamedPipes (`HeadlessBridgeServer` + `GhCopilotHeadless`) as the spatial engine for **Mantis** in **BIM Command Center v2.0**.
- **Scoped External MCP & Session Hygiene**: Supports standard `mcpServers` object format (`ScopedMcpClient`) and `/compact` context compression, alongside DPAPI-encrypted `SecretStore` keys (`SharedCopilotPaths`) and `180s` configurable timeouts.

---

## One-Click Install

1. Install via **BIM Command Center**'s unified zero-admin setup (**`BIMCommandCenter_Setup_v2.0.0.exe`**, which bundles Rhino 7 / 8 / 9, Grasshopper 1 & 2, Revit 2023–2026, and Desktop Hub), or build/install standalone using **`dist/GhCopilot-Setup-0.1.0.exe`** (when built locally).
2. Close **Rhino** and **Autodesk Revit** before installing/updating so no plugin `.rhp`/`.gha` assemblies are locked.
3. Open **Rhino 7 / 8 / 9** (or **Rhino.Inside.Revit**) and run **`GhCopilot`** — or drive it directly from the **BIM Command Center** **Mantis** studio.

See [docs/INSTALL.md](docs/INSTALL.md) and [docs/CHAT.md](docs/CHAT.md) for full details and troubleshooting.

---

## Solution Architecture

- `src/GhCopilot.Core/` (`Copilot.Core.csproj` → `Copilot.Core.dll`, targeting `net8.0;net7.0;net48`, shared by **GH Copilot** and **BIM Command Center**): Zero Rhino/Grasshopper dependencies — `IndexStore`, `Retriever` (BM25 + plugin/Revit/company boosting), `CompanyLibraryScanner`, `RhinoKnowledgePack` (24 built-in skills: 18 Starter + 6 multi-file Mantis Pro bundles + `ReadSkillFile`), `RhinoToolSchemaFactory` (native tools + `handoff_to_archie` Bridge declaration + 10 read-only `/learn` tools), `BridgeExchangeModels` (`BridgeEntryRouter`, `BridgeExchangeStore`), `BridgeTransferStrategyEngine` (`BridgeAecClassifier`, `BridgeStrategyRuleEngine`, `BridgeExchangeManifest`), `ImageToRhinoSpec` (`ImageBlockoutSpec` validator & compiler), `BimAutoLayerRouter`, `BimRoundTripMetadata`, `LiveScriptModels`, `RhinoSpatialMath`, `BuiltInEvalSuite`, `GraphSpec`, `GraphPatch`, `TypeCompat`, `GraphValidator`, `SchemaBuilder`, `PromptBuilder`, `ChatPromptBuilder`, `RhinoActionPlan`, `RhinoPromptBuilder`, `HeadlessProtocol`, `DocumentWorkspaceStore`, `UserPreferencesSkillStore`, `LocalWorkspaceSafetyStore`, `DotNetApiReflector`, `ScopedMcpClient`, `LlmClient` (multimodal Gemini/Claude/OpenAI + native PDF/image support), `RepairLoop`, `SecretStore` (DPAPI), `SharedCopilotPaths`, `AppSettings`, and `PayloadAuditLogger`.
- `src/GhCopilot.Rhino/` (`net48;net7.0-windows;net8.0-windows` → `.rhp`, Rhino 7/8/9): Native Rhino `PlugIn` (`LoadTime.AtStartup`), `GhCopilot` command, `GhCopilotHeadlessCommand`, `HeadlessBridgeServer` (routing Rhino Direct, `/learn` read-only mode, GH1, and GH2), `RhinoHostBridge`, `RhinoActionExecutor`, `RhinoDiffPreviewConduit`, and dockable `CopilotDockPanel`.
- `src/GhCopilot.Gh/` (`net48;net7.0-windows;net8.0-windows` → `.gha`): Grasshopper 1 adapter (`GH_AssemblyInfo`, `GH_AssemblyPriority`, `ProxyScanner`, `ParamHydrator`, `UserObjectFolderLoader`, `GrasshopperHostBridge` with `IGrasshopperCanvasCaptureBridge`, `ChatTurnTransaction`, `CanvasSpawner`, `WireConnector`, `GroupPreview`, `CanvasSerializer`, `RhinoViewportInspector` with `current` / `framed_objects` capture modes, `PythonScriptSpawner`, and `Eto.Forms` UI).
- `src/GhCopilot.Gh2/` (`net8.0-windows` → `.rhp` for Rhino 9 / .NET 10): Native Grasshopper 2 adapter (`Gh2CopilotPlugin`, `Gh2ProxyScanner`, `Gh2CanvasSerializer`, `Gh2CanvasSpawner`, `Grasshopper2HostBridge`) consuming `Grasshopper2.dll` (`9.0.x`) and shared `Copilot.Core`.
- `src/GhCopilot.Tests/` (`xunit`): Automated unit tests (`dotnet test`, **283 passing tests**, including `BridgeExchangeTests.cs` & `BridgeTransferStrategyTests.cs`).
- `tools/`: `deploy.ps1`, `build-yak.ps1`, `build-installer.ps1`, `UiSmokeTest/`, and `Installer/`.
- `docs/`: [CHAT.md](docs/CHAT.md), [INSTALL.md](docs/INSTALL.md), [EVALS.md](docs/EVALS.md), and [OPEN_QUESTIONS.md](docs/OPEN_QUESTIONS.md).

---

## Build From Source

```powershell
dotnet build GhCopilot.sln -c Release
dotnet test GhCopilot.sln -c Release --no-build
powershell -ExecutionPolicy Bypass -File tools\build-installer.ps1 -Configuration Release -Version 0.1.0
```
