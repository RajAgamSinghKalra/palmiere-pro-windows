# Palmiere Pro Windows

Palmiere Pro Windows is an experimental Windows and Adobe Premiere Pro fork of [Palmier Pro](https://github.com/palmier-io/palmier-pro). It keeps the upstream macOS source intact and adds a Windows-native localhost MCP service plus an Adobe Premiere UXP panel under [`Windows/`](Windows/).

> **Status: early alpha.** The localhost connection, live Premiere context, revision-safe mutations, local-file import, logging, and a small set of timeline operations work. The original compatibility tool names are registered, but most Premiere adapters are not implemented yet. An unavailable operation returns `capability_not_implemented`; it is never reported as successful.

## Upstream source baseline

This fork incorporates upstream history through `4b4bd1d` (December 22, 2026). The latest published GPLv3 source is tagged [`last-gpl-source`](https://github.com/palmier-io/palmier-pro/tree/last-gpl-source) at `8805801` (August 24, 2026). Subsequent upstream releases, including v1.1.0, are proprietary binaries without published corresponding source.

The Windows adapter is an independent implementation. It registers all 50 MCP tool names from the published source. Supported and unavailable tools are reported separately by `get_capabilities`; individual adapters also report mode-specific constraints.

The [Windows parity plan](Windows/PARITY_PLAN.md) tracks implementation priorities, Premiere API constraints, and verification requirements.

## Supported configuration

- Windows 11
- Adobe Premiere Pro 26.3 or newer
- Adobe UXP Developer Tool 2.2 or newer for loading the development plugin
- .NET 10 SDK
- Node.js 20 or newer

The UXP manifest enforces Premiere `26.3.0` as its minimum host version. The .NET project uses a Windows 10 API target for runtime compatibility, but Premiere 26.3 determines the supported Windows 11 requirement.

## What changed from upstream

The original Swift/macOS editor remains in `Sources/`, `Metal/`, `Plugins/`, and `Tests/`. This fork adds the following Windows-specific implementation:

| Change | Location | Purpose |
| --- | --- | --- |
| Local Windows service | `Windows/PalmierPro.Service/` | Hosts MCP, the Premiere bridge, local status UI, SQLite state, pairing, staging, plugins, and structured logs. |
| Premiere UXP panel | `Windows/PalmierPro.Premiere/` | Runs inside Premiere, reads the active project and sequence, and executes supported Premiere operations. |
| Service tests | `Windows/PalmierPro.Service.Tests/` | Tests context revisions, stale-state behavior, and structured logging/redaction. |
| Windows solution | `Windows/PalmierPro.Windows.slnx` | Builds the .NET service and tests. |
| Build/run helpers | `Windows/scripts/` | Builds, runs, and prints the per-user pairing token. |
| Windows build exclusions | `.gitignore` | Excludes .NET output, Node dependencies, generated UXP output, and local runtime data. |
| Minimum Premiere version | `Windows/PalmierPro.Premiere/manifest.json` | Requires Premiere 26.3 or newer. |

The fork does not replace Premiere with the upstream standalone editor. Premiere remains the editing interface; the local service makes its documented UXP capabilities available to MCP clients.

## Architecture

The Adobe technology is **UXP** (Unified Extensibility Platform), not UDP or UXD.

```mermaid
flowchart LR
    Agent["Codex, Claude Code, Cursor, or another local MCP client"]
    MCP[".NET 10 localhost service<br/>127.0.0.1:19789/mcp"]
    Bridge["Authenticated WebSocket bridge<br/>127.0.0.1:19790/bridge"]
    UXP["TypeScript UXP panel"]
    Premiere["Adobe Premiere Pro 26.3+"]

    Agent <-->|"Streamable HTTP MCP"| MCP
    MCP <-->|"compact snapshots, deltas, commands"| Bridge
    Bridge <-->|"palmier.v1 + pairing token"| UXP
    UXP <-->|"documented Premiere UXP APIs"| Premiere
```

The UXP panel observes the active project, sequence, tracks, clips, selection, and playhead. It sends compact JSON snapshots to the service rather than media frames. The service maintains a monotonic revision, returns deltas, and rejects mutations based on stale revisions.

Both listeners bind to loopback only. Remote devices cannot connect directly. Local MCP clients do not need an inference-provider API key. The Premiere bridge does require a random per-user pairing token, protected at rest with Windows DPAPI.

## Build

From PowerShell:

```powershell
git clone https://github.com/RajAgamSinghKalra/palmiere-pro-windows.git
cd "palmiere-pro-windows\Windows"
.\scripts\build.ps1
```

The build runs the .NET solution tests and the UXP test suites. If using a portable .NET 10 SDK, pass `-DotnetPath` to `build.ps1`, `run-service.ps1` or `get-pairing-token.ps1`, or set `PALMIER_DOTNET_PATH` to its `dotnet.exe` path.

The build script runs the .NET tests, installs UXP dependencies, type-checks the panel, and creates `PalmierPro.Premiere/dist/index.js`.

## Run on localhost

1. Start the service:

   ```powershell
   cd "Windows"
   .\scripts\run-service.ps1
   ```

2. Verify the local status page at [http://127.0.0.1:19789](http://127.0.0.1:19789). The health endpoint is `http://127.0.0.1:19789/health`.

3. In another PowerShell window, print the pairing token:

   ```powershell
   cd "Windows"
   .\scripts\get-pairing-token.ps1
   ```

4. Open Adobe UXP Developer Tool, select **Add Plugin**, and choose:

   ```text
   Windows\PalmierPro.Premiere\manifest.json
   ```

5. With Premiere 26.3+ running, select **Load** in UXP Developer Tool. In Premiere, open **Window > UXP Plugins > Palmier Pro**.

6. Paste the pairing token into the Palmier Pro panel and select **Connect**. The panel should show **Online**.

The token is generated once per Windows user and stored at `%LOCALAPPDATA%\PalmierPro\bridge.token` in DPAPI-protected form. Do not commit or share the printed token.

## Connect a local MCP client

The Streamable HTTP endpoint is:

```text
http://127.0.0.1:19789/mcp
```

### Codex

```powershell
codex mcp add palmier-pro-windows --url http://127.0.0.1:19789/mcp
```

### Claude Code

```powershell
claude mcp add --transport http palmier-pro-windows http://127.0.0.1:19789/mcp
```

### Cursor

Add this to the user's Cursor MCP configuration:

```json
{
  "mcpServers": {
    "palmier-pro-windows": {
      "type": "http",
      "url": "http://127.0.0.1:19789/mcp"
    }
  }
}
```

Browser-hosted ChatGPT cannot directly reach a private loopback address. A separately configured secure tunnel or a local MCP-capable host is required for that scenario; this repository does not currently bundle or automatically configure such a tunnel.

## Implemented MCP behavior

Core tools currently exposed:

- `get_context`
- `get_context_delta`
- `apply_timeline_operations`
- `get_capabilities`
- `stage_asset`
- `plugin_search`
- `plugin_inspect`
- `discover_effects`
- `analyze_silence`

Implemented Premiere behavior currently includes:

- Active project and active sequence snapshots
- Compact video/audio track and clip digests
- Selection and playhead tracking
- Authoritative revision acknowledgements, context refresh on project or sequence changes, and playhead deltas
- Stale-revision rejection and host-side validation dry runs
- `set_playhead`
- Transaction-based video and audio track renaming
- Local-file import, active-project and sequence management, media inventory, filename search, and basic metadata inspection
- Sequence settings, bin creation/renaming and item moves, track renaming, and constrained clip insertion, overwrite, removal, timing changes and ripple deletion
- Native sequence markers and composited timeline-frame capture/import
- Composited timeline and raw-source preview inspection with bounded MCP PNG image responses
- Native effects, numeric component keyframes and color-property inspection; explicit static numeric setting copies
- Project saving/closing with Premiere's dirty-project prompt, timeline duplication, multicam inventory, and insertion of existing MOGRT templates
- Existing Premiere source transcript retrieval and optional native transcription, local FFmpeg silence/onset analysis
- Native FCPXML and preset-based AME export submission with persistent job receipts
- Local Ollama/ComfyUI model discovery and explicit ComfyUI workflow submission, status, and result staging when the provider is running
- Local-path and HTTPS asset staging with SHA-256 descriptions

The service also publishes 50 upstream compatibility aliases, including project, timeline, media, captions, color, effects, audio, generation, and export names. Any alias without a Premiere adapter returns `capability_not_implemented`. The newly added adapters have automated fixture coverage; operation-specific confirmation in a real Premiere project remains a release gate.

Current important limitations:

- The compatibility adapters support subsets of the original tool schemas; consult `get_capabilities` and the operation result for constraints. Clip IDs are scoped to the timeline revision when Premiere has no stable clip-instance ID.
- Multi-clip placement, cross-track clip moves, arbitrary range splitting, and Premiere-native clip linking remain unavailable. Marker review status and arbitrary hex colors are unavailable.
- Timeline-relative transcript mapping, word-aligned removal, arbitrary caption/text creation, true beat/downbeat analysis, and upstream hosted generation models remain unavailable. Local ComfyUI generation requires a running installation and a supplied API-format workflow. Premiere transcription language support depends on the host.
- Signed plugin installation, packaging, and a ChatGPT tunnel remain planned.
- Plugin discovery exists, and Wasmtime is included as a runtime dependency, but signed installation and sandbox execution are not complete.
- The panel never sends frames or media bytes unsolicited.

See the [Windows capability matrix](Windows/CAPABILITIES.md) for supported argument shapes, provider dependencies, and remaining limitations.

## Local data and security

Runtime data is stored per user:

```text
%LOCALAPPDATA%\PalmierPro\
  bridge.token
  data\palmier.db
  logs\
  plugins\
  staging\
```

Security properties implemented in this fork:

- Both HTTP and WebSocket listeners accept loopback traffic only.
- The WebSocket requires the `palmier.v1` protocol and a 256-bit pairing token.
- Pairing tokens use constant-time comparison and Windows DPAPI at rest.
- Mutations require the revision most recently read by the agent.
- HTTPS and local staged assets have a configurable 4 GiB limit and are hashed.
- Logs redact pairing tokens, authorization values, passwords, cookies, and token-shaped secrets.

## Logging and debugging

Service logs are JSON Lines files under:

```text
%LOCALAPPDATA%\PalmierPro\logs
```

They rotate at 5 MiB and retain the 14 newest files. The UXP panel writes daily `palmier-panel-YYYYMMDD.jsonl` files under its persistent plugin-data directory, normally:

```text
%APPDATA%\Adobe\UXP\PluginsStorage\PPRO\26\Developer\io.palmier.pro.windows\PluginData
```

Panel errors include a reference ID. Search for that ID in both log locations to correlate connection, authentication, snapshot, and command events. The panel retains seven daily log files.

## Development and tests

Run the complete Windows build:

```powershell
cd "Windows"
.\scripts\build.ps1
```

Run the UXP test directly:

```powershell
cd "Windows\PalmierPro.Premiere"
npm test
```

Run the service tests directly:

```powershell
cd "Windows"
dotnet test .\PalmierPro.Windows.slnx
```

## Upstream and license

This repository is a fork of [palmier-io/palmier-pro](https://github.com/palmier-io/palmier-pro). Upstream copyright and attribution are preserved.

Copyright (C) 2026 Palmier, Inc. and fork contributors.

Palmiere Pro Windows remains licensed under [GPLv3](LICENSE). Contributions to this fork must remain compatible with that license.

Upstream binary releases after v0.7.6 are proprietary and are governed by the upstream [binary license](BINARY_LICENSE.md). The Windows fork uses published GPLv3 source and its own Windows implementation.
