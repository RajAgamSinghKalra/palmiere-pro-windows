# Windows editing parity plan

## Baseline and target

Upstream `main` is synchronized through `4b4bd1d`. The published GPLv3 implementation ends at `last-gpl-source` (`8805801`), and the source directories at `4b4bd1d` are identical to that tag. The later proprietary releases have no published corresponding source. Their release numbers do not establish a Windows feature baseline.

The target is equivalent filmmaker-facing behavior and MCP contracts for the published source, using Premiere Pro 26.3+ on Windows. Premiere owns actual project and sequence state. The Windows service owns external MCP transport, request validation, revision tracking, orchestration, asset staging, provider integration, persistence, and logs. The UXP panel owns interactions with the Premiere project and its actions/transactions. Native macOS-specific features will be implemented using Windows services where practical and documented as constrained where Premiere offers no equivalent API.

## Implementation priorities

| Milestone | Scope | Acceptance criteria |
| --- | --- | --- |
| 1. Reliable live integration | Pairing, reconnect, project and sequence lifecycle events, capability discovery, accurate snapshots/deltas, session recovery and startup | A disposable Premiere project opens, the panel stays online, MCP reports the actual active sequence, disconnect/reconnect works, and stale edits are rejected. |
| 2. Core editing and media | `manage_project`, `get_timeline`, `inspect_timeline`, `create_timeline`, `set_active_timeline`, `set_project_settings`, `get_media`, `inspect_media`, `search_media`, `import_media`, `organize_media`, `manage_tracks`, `add_clips`, `insert_clips`, `move_clips`, `remove_clips`, `split_clips`, `ripple_delete_ranges`, `set_clip_properties`, `set_keyframes`, `apply_layout`, `sync_clips`, `undo`, `manage_clip_links`, `swap_clip_media`, `copy_clip_settings` | End-to-end workflows import sample media, create and edit sequences, preserve clip identity and linking, validate the whole request before mutation, report actual resulting state, and use atomic host transactions where supported. |
| 3. Markers, effects, and media inspection | `manage_markers`, `capture_frame`, `apply_color`, `apply_effect`, `inspect_color`, `denoise_audio`, `manage_multicam`, `change_cam`, `get_multicam` | Each operation has a verified mapping to host APIs or an explicit constrained result. Markers remain persistent, source/timeline frame capture is distinguishable, and effect parameters are verified after application. |
| 4. Speech, graphics, and captions | `get_transcript`, `remove_words`, `remove_silence`, `detect_beats`, `add_texts`, `update_text`, `add_captions` | Transcript timing and text operations are independently tested. Caption/text adapters preserve timing and styling where Premiere APIs permit, with provider-backed transcription and beat/silence detection. |
| 5. Export, generation, and providers | `export_project`, `manage_exports`, `list_models`, `generate_video`, `generate_image`, `generate_audio`, `upscale_media`, `send_feedback` | Export and generation expose inspectable jobs, terminal errors, cancellation, and output paths. Staged results import correctly into Premiere. Credentials stay local and actual provider support is advertised. |

The five additional published MCP tools since the original Windows fork are `manage_markers`, `capture_frame`, `manage_clip_links`, `swap_clip_media`, and `copy_clip_settings`. `manage_skills` belongs to the upstream in-app assistant, which would be a separate design decision for the Windows product. Existing tool schemas and receipts also need auditing against the published source. Notable changes include custom project aspect ratios and dimensions, marker windows, `volumeDb`, edge softness and rounding, fade controls, subtitle import and placement, text transform/style fields, and revised AI-generation options.

## Architecture and feasibility

- Keep the existing .NET MCP service, structured contracts, asset stager, authenticated localhost bridge, and TypeScript Premiere plugin. Share request schemas and operation-level capability information across the service and panel.
- Use stable project, sequence, track, clip, and asset identifiers. Return resulting revision, changed entities, warnings, skipped items, and failure codes. Reuse the same validation for dry runs and execution.
- Implement editing through documented Premiere UXP APIs. The pinned `@adobe/premierepro` 26.3 declarations expose project/sequence discovery and actions, insert/overwrite/remove, track item motion/trim, transactions, marker and effect APIs, keyframes, and encoder/export APIs. Verify the actual host behavior before enabling each tool.
- Track linking, ripple and split semantics, frame capture, multicam, and effect parameter mappings need host-specific prototypes. Validate exact behavior against disposable projects rather than assuming Swift implementation details transfer.
- Premiere exposes transcript import/export and some graphics/text-segment APIs. Caption creation, text styling, and native undo integration have incomplete or uncertain public UXP coverage. Evaluate host-supported alternatives, including subtitle import and MOGRTs, before promising equivalent outcomes.
- Upstream AVFoundation/Metal rendering, MLX speech resources, native UI, and provider integrations require Windows-native equivalents or dedicated service modules. This includes local model resource budgets, GPU acceleration, inference, job management, artifact staging, and provider configuration.

## Testing and release gates

1. Map each published MCP schema to a concrete adapter and publicly report supported, constrained, or unavailable semantics. Do not count stub registrations as implemented features.
2. Add deterministic service and adapter fixture tests for validation, malformed requests, range boundaries, stable identity, revision conflicts, transaction failure, cancellation, reconnect, persistence, and duplicate commands.
3. Run live Premiere 26.3+ integration tests on disposable projects with synthetic sample assets. Verify actual project, track, clip, playhead, marker, effect, export, and media state after calls, and test undo behavior where available.
4. Run the .NET solution tests, TypeScript checks, plugin regression tests, and build in CI. Exercise Windows startup and the UXP loader with reproducible scripts. Verify the health and MCP endpoints on loopback.
5. Publish each working capability in small, tested increments, with README support status and release notes. Retain explicit unsupported responses for host limitations and avoid declaring full parity until the behavior matrix is validated.
