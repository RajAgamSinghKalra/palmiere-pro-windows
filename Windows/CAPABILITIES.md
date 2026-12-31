# Windows capability matrix

The service registers all 50 published upstream MCP tool names and nine Windows core tools. Tool arguments below belong in the `arguments` object used by the compatibility calls. The `get_capabilities` tool reports connectivity and provider availability. Supported adapters may have narrower modes than the published upstream schema.

| Feature area | Implemented Windows modes |
| --- | --- |
| Project and timelines | `manage_project` active list, open/create by absolute `.prproj` path, save, close with Premiere's dirty-project prompt. `create_timeline` new or clone by `from` sequence ID, `set_active_timeline`, `set_project_settings` integer FPS/explicit dimensions/aspect ratio and quality presets. |
| Live editing context | `get_context`, `get_context_delta`, `get_timeline`, host-side dry runs with `apply_timeline_operations`, authoritative revision acknowledgements. Clip IDs are scoped to the current timeline revision. |
| Media | `get_media`, `search_media` filename search, `import_media` with `source.path` or `paths`, `organize_media` top-level bins/rename/move, `inspect_media` with `mediaRef` or absolute `mediaPath`, `startSeconds`, `endSeconds`, `maxFrames`. The inspection returns FFprobe metadata and source preview images; existing Premiere source transcripts may be included for audio. |
| Editing | `manage_tracks` rename, `add_clips`/`insert_clips` one explicit `projectItemId` at `atTicks` on an existing `trackType`/`trackIndex`, `remove_clips`, `set_clip_properties` name/disabled/timing, constrained `ripple_delete_ranges` only when exact whole-clip ranges are supported. |
| Markers and visual inspection | `manage_markers` list/create/update/delete; marker native color indices can be updated. `inspect_timeline` supports `startFrame`, optional `endFrame` and `maxFrames` (1–12); `capture_frame` captures a composited timeline frame and imports it. Preview images are bounded to a 6 MiB combined response, with local staged paths included. |
| Effects and color | `discover_effects` native match/display names; `apply_effect` append/remove exact native effect name or update numeric static parameters. `set_keyframes` requires `clipIds`, `effectType`, `paramName`, `keyframes:[{timeTicks:string,value:number}]`; it creates keys on previously unanimated parameters. `copy_clip_settings` takes `sourceClipId`, `targetClipIds`, `components:[{type,params}]` for matching static numeric effect parameters. `apply_color` is limited to explicit Lumetri native parameters; `inspect_color` returns component/parameter metadata, not rendered color scopes. |
| Graphics and multicam | `add_texts` inserts an existing local `.mogrt` using `templatePath`, `atFrame`, `videoTrackIndex`, `audioTrackIndex`. `get_multicam` lists detected multicamera instances. |
| Audio | `get_transcript` reads an existing source transcript with `mediaRef` or `clipId`; `transcribe:true` optionally calls a supported native Premiere transcription API. `analyze_silence` uses local FFmpeg with `mediaPath` or `mediaRef`, threshold, minimum duration and optional source-time range. `detect_beats` returns transient onset estimates in source seconds; it does not predict musical beats, downbeats, or BPM. |
| Export | `export_project` uses `mode:"fcpxml"` or `mode:"video"`, explicit `outputPath`, optional `overwrite:true`; video requires existing `.epr` `presetPath` and AME. Native queue acceptance is reported as `queued`. `manage_exports` with `action:"list"` returns persistent SQLite receipts, including output existence; no AME completion inference or cancellation. |
| Generation providers | `list_models` checks fixed loopback Ollama and ComfyUI routes. `generate_image`, `generate_video`, `generate_audio`, and `upscale_media` support explicit local ComfyUI API-format `workflow` objects, `action:"status",promptId`, and `action:"fetch",promptId,outputIndex`. Completed outputs up to 16 MiB are staged for explicit import. No generation is available when ComfyUI is offline. |

## Outstanding upstream behaviors

- Cross-track/native clip moves, arbitrary split clips, full layout/sync workflows, direct undo API, clip linking and per-instance swap-media are unavailable. Premiere UI Undo is available for committed host transactions.
- Multicam creation and camera selection, timeline-relative word transcripts, `remove_words`, mutating `remove_silence`, caption creation, arbitrary editable text creation/update, and denoising require additional safe Premiere mappings or APIs.
- Arbitrary upstream grade presets, video scopes/reference statistics, full static settings cloning, and native hosted model generation do not have equivalent implementations. The ComfyUI adapter expects a user-supplied workflow and installed local models.
- The original macOS UI and proprietary subsequent release internals are outside the published Windows adapter source.

## Verification

The automated tests exercise service transport/replacement, revision handling, exports, provider request validation, signal analysis, actual FFmpeg frame extraction, and typed host-action fixtures. A successful mock host fixture establishes request/transaction behavior; the corresponding operation must also be exercised on a disposable Premiere project to confirm runtime assumptions.
