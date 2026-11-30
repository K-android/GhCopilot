# GH Copilot

A standalone hybrid **Rhino 8 / 9 + Grasshopper 1 & 2 + Rhino.Inside.Revit** AI copilot (`.rhp` + `.gha` + `Copilot.Core`) with BYOK multi-provider support (**Google Gemini**, **Anthropic Claude**, and **OpenAI**), **Direct Rhino 3D Mode** (no Grasshopper required), a **WhatsApp-style Plan-First chat UI**, **live multimodal Rhino viewport vision**, **component-first Grasshopper 1/2 & third-party plugin wiring** (up to 200 nodes), and first-class **Rhino.Inside.Revit** support.

---

## Key Capabilities

### 1. Direct Rhino 8 / 9 Mode (No Grasshopper Required)
Create, deform, boolean, inspect, visualize, and verify native Rhino geometry directly via `RhinoDoc` in a single native Rhino `Ctrl+Z` undo transaction (up to **250 operations per turn** across **60 typed operations** plus sandboxed **`run_rhino_python`**):
- **Curves & Profiles**: `add_point`, `add_line`, `add_arc` (3-point or center/radius/sweep), `add_circle`, `add_ellipse`, `add_polygon` (3–128 sides), `add_rectangle`, `add_polyline` (polylines & smooth NURBS curves), `add_helix` (cylindrical & conical spirals), `offset_curve`.
- **Surfaces, Solids, Sweeps & Shells**: `add_box`, `add_sphere`, `add_cylinder`, `add_cone`, `add_torus`, `extrude`, `loft`, `revolve`, `sweep1`, `pipe` (uniform or tapered), `planar_srf` (with inner holes), `cap_planar_holes`, `offset_surface`.
- **Booleans, Fillets & Contour Slicing**: `boolean_union`, `boolean_difference`, `boolean_intersection`, `fillet_edges` (fillet or chamfer), `contour_slice` (contour curves or extruded floor slabs/ribs).
- **Transforms, Space Morphs & Arrays**: `move`, `rotate`, `scale`, `mirror`, `twist`, `taper`, `copy`, `array_linear`, `array_polar` (up to 500 instances), `delete`.
- **Spatial Inspection, Healing, Analysis & BIM Round-Trip**: Live spatial telemetry (`BoundingBox`, solid/open Brep closure, naked-edge counts, selection summary), `join_breps`, `flip_normals`, `rebuild_curve`, `set_user_text`, `analyze_geometry`, `check_intersections`, sandboxed `run_rhino_python` (with safety validator + live `DotNetApiReflector` error hints), `lookup_rhino_api` (live RhinoCommon / Grasshopper .NET reflection), and `inspect_bim_sync_state` (`BIMCommandCenter_*` UserText round-trip tracking with Revit).
- **Safe Virtual Dry-Run, Rolling Backups & Local File Authoring (`LocalWorkspaceSafetyStore`)**: Simulates destructive/large plans inside `RhinoDoc.CreateHeadless(null)` before execution, saves automatic rolling `.3dm` & `.gh` backups under `%LOCALAPPDATA%\BIMCommandCenter\backups\` (up to 15 retained per host), and exposes safe local file operations (`export_to_3dm`, `import_3dm`, `save_gh_file`, `open_gh_file`, `save_python_script`) with `_v2` auto-versioning and protected system-folder guards.
- **Layers, Visual Verification & 3D Diff Preview**: `create_layer` (nested `Parent::Child`), `set_layer`, `set_color`, `rename`, `select`, `hide`, `show`, `set_display_mode`, `zoom`, `set_view`, `set_camera`, **`capture_rhino_viewport`** (live multimodal PNG capture returned to the reasoning loop + chat card), and non-destructive **`RhinoDiffPreviewConduit`** 3D viewport previews (emerald new geometry / translucent red replaced geometry with **Keep / Revert** UI).

### 2. Grasshopper & Third-Party Plugin Component-First Wiring
- **Component-First Policy**: Prioritizes `[COMPANY]` clusters/user objects, native Grasshopper components, installed third-party plugins (**LunchBox**, **Pufferfish**, **Weaverbird**, **Human**, **Elefront**, **Kangaroo**, **Karamba**, etc.), and **Rhino.Inside.Revit** (`Revit>*`) components instead of falling back to Python scripts. Python 3 `script` generation is omitted from the initial schema unless you explicitly ask for Python.
- **200-Node Graphs & Guaranteed Inputs**: Supports up to **200 nodes** per definition (`140`-item retrieval limit), always reserves shortlist slots for `Number Slider`, `Panel`, `Boolean Toggle`, `Value List`, and `Params > Geometry` selection inputs (`Geometry`, `Curve`, `Brep`, `Surface`, `Mesh`, `Point`), and supports Grasshopper's native `Panel` (`Text`) → numeric/point/boolean/domain wiring.
- **Rhino.Inside.Revit (`Revit>*`) Support**: Automatically detects late-loaded `RhinoInside.Revit.GH` proxies, routes Revit/BIM prompts to Grasshopper in `Auto` mode, and boosts `Revit>*` components (`Add Wall`, `Add Floor`, `Query Elements`, `Query Levels`, `Element Parameter`, `Add DirectShape Geometry`, etc.).
- **Incremental Canvas Editing**: Snapshots selected or active canvas nodes, applies validated `GraphPatch` edits (`add_node`, `delete_node`, `set_param`, `wire`, `unwire`) with pin-level `Flatten`/`Graft`/`Simplify`/`Reverse`, and wraps each turn in **Accept / Reject** with one undo record and up to 3 automatic runtime-error repair attempts.

### 3. WhatsApp-Style Chat UI, Plan-First Architect & Viewport Vision
- **Conversational Messaging UI**: Dark chat bubbles, live AI thinking stages, elapsed timer & ETA, starter prompt chips (auto-hidden once chat starts), and **Auto / Rhino Direct / Grasshopper** mode switcher.
- **Plan-First Architect (`☑ Plan First`)**: Confirms intent, outlines a step-by-step component/geometry plan (with optional compact schematic diagrams when helpful), and asks targeted clarifying questions before building. Click **✓ Approve & Build** or reply `"build it"` to execute.
- **Live Viewport Vision**: Captures the active Rhino viewport before and after turns for the LLM to inspect and verify geometry (without cluttering chat bubbles with screenshots). Use **👁️ Verify Viewport** anytime to ask the AI to inspect the live scene.
- **Generous Request Timeout**: Defaults to **180s** (configurable in Settings).

### 4. Standalone-First + Optional Headless Bridge
- **Standalone by Default**: Runs independently inside **Rhino 8** and **Rhino.Inside.Revit** with zero dependency on Revit add-ins or BIM Control Room.
- **Headless NamedPipe Bridge (`GhCopilot.Headless.<PID>`)**: Automatically exposes a local NamedPipe server (`HeadlessBridgeServer` + `GhCopilotHeadless` command) with an integrated **post-execution verification & auto-repair loop** so external orchestrators — specifically **Mantis** in **BIM Command Center v2.0** (consuming the shared **`Copilot.Core`** assembly) — can route Rhino/Grasshopper prompts to the active Rhino or Rhino.Inside.Revit session.
- **Shared Key & Endpoint Settings**: Uses `SharedCopilotPaths` and DPAPI-encrypted `SecretStore` (`%LOCALAPPDATA%\GhCopilot\`) and supports `--company-endpoint <url>` in the installer so shared credentials and optional Control Room endpoints stay synchronized.

---

## One-Click Install

1. Download **`dist/GhCopilot-Setup-0.1.0.exe`** (no PowerShell, Yak CLI, or manual `Unblock-File` required).
2. Close **Rhino 8** and **Autodesk Revit** (if using Rhino.Inside.Revit), then double-click **`GhCopilot-Setup-0.1.0.exe`** and click **Install / Update GH Copilot** (or run silently with `--install`).
   - If any plugin file is still locked, Setup uses Windows Restart Manager to report the exact locking process and PID.
   - Optionally enter your **API Key** (saved DPAPI-encrypted to `%LOCALAPPDATA%\GhCopilot\api-key.dpapi`), **Model ID** (`gemini-2.5-flash`), and **Shared Library Folder**.
3. Open **Rhino 8** (or **Rhino.Inside.Revit**) and run the **`GhCopilot`** command — the dockable **GH Copilot** panel and Grasshopper **`GH Copilot`** menu load automatically on startup.

See [docs/INSTALL.md](docs/INSTALL.md) and [docs/CHAT.md](docs/CHAT.md) for full details and troubleshooting.

---

## Solution Architecture

- `src/GhCopilot.Core/` (`Copilot.Core.csproj` → `Copilot.Core.dll`, targeting `net8.0;net7.0;net48`, shared by both **GH Copilot** and **BIM Command Center**): Zero Rhino/Grasshopper dependencies — `IndexStore`, `Retriever` (BM25 + plugin/Revit/company boosting), `CompanyLibraryScanner`, `RhinoKnowledgePack` (18 built-in Rhino/GH starter skills), `BimRoundTripMetadata`, `BuiltInEvalSuite` (24-case offline + `RunLiveToolSelectionEvalAsync` harness across Rhino & Revit), `GraphSpec`, `GraphPatch`, `TypeCompat`, `GraphValidator`, `SchemaBuilder`, `PromptBuilder`, `ChatPromptBuilder`, `RhinoActionPlan`, `RhinoPromptBuilder`, `IActionPlan`, `HeadlessProtocol`, `LocalWorkspaceSafetyStore`, `DotNetApiReflector`, `LlmClient` (multimodal Gemini/Claude/OpenAI with inline tool-result viewport images, native PDF document/inlineData support, and token/duration tracking), `RepairLoop`, `SecretStore` (DPAPI), `SharedCopilotPaths`, `AppSettings`, `PayloadAuditLogger`.
- `src/GhCopilot.Rhino/` (`net48;net7.0-windows;net8.0-windows` → `.rhp`, Rhino 7/8/9): Native Rhino `PlugIn` (`LoadTime.AtStartup`), `GhCopilot` command, `GhCopilotHeadlessCommand`, `HeadlessBridgeServer` (routing Rhino Direct, GH1, and GH2), `RhinoHostBridge`, `RhinoActionExecutor`, `RhinoDiffPreviewConduit` (3D Keep/Revert overlay), and dockable `CopilotDockPanel`.
- `src/GhCopilot.Gh/` (`net48;net7.0-windows;net8.0-windows` → `.gha`): Grasshopper 1 adapter (`GH_AssemblyInfo`, `GH_AssemblyPriority`, `ProxyScanner`, `ParamHydrator`, `UserObjectFolderLoader`, `GrasshopperHostBridge`, `ChatTurnTransaction`, `CanvasSpawner`, `WireConnector`, `GroupPreview`, `CanvasSerializer`, `RhinoViewportInspector`, `PythonScriptSpawner`, and `Eto.Forms` UI).
- `src/GhCopilot.Gh2/` (`net8.0-windows` → `.rhp` for Rhino 9 / .NET 10): Native Grasshopper 2 adapter (`Gh2CopilotPlugin`, `Gh2ProxyScanner`, `Gh2CanvasSerializer`, `Gh2CanvasSpawner`, `Grasshopper2HostBridge`) consuming `Grasshopper2.dll` (`9.0.x`) and shared `Copilot.Core`.
- `src/GhCopilot.Tests/` (`xunit`): Automated unit tests (`dotnet test`, 243 passing tests).
- `tools/`: `deploy.ps1`, `build-yak.ps1`, `build-installer.ps1`, `UiSmokeTest/`, and `Installer/`.
- `docs/`: [CHAT.md](docs/CHAT.md), [INSTALL.md](docs/INSTALL.md), [EVALS.md](docs/EVALS.md), and [OPEN_QUESTIONS.md](docs/OPEN_QUESTIONS.md).

---

## Build From Source

```powershell
dotnet build GhCopilot.sln -c Release
dotnet test GhCopilot.sln -c Release --no-build
powershell -ExecutionPolicy Bypass -File tools\build-installer.ps1 -Configuration Release -Version 0.1.0
```
