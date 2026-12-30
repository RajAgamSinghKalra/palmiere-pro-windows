using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;
using PalmierPro.Windows.Services;

namespace PalmierPro.Windows.Mcp;

[McpServerToolType]
public sealed class CompatibilityTools
{
    private static Task<CompatibilityToolResult> Call(
        CompatibilityToolDispatcher dispatcher,
        string name,
        JsonElement? arguments,
        CancellationToken cancellationToken) => dispatcher.CallAsync(name, arguments, cancellationToken);

    [McpServerTool(Name = "manage_markers", Destructive = true)]
    [Description("List, create, update or delete native sequence markers. Uses frame positions and stable Premiere marker IDs; review status and arbitrary hex colors are unavailable.")]
    public static Task<CompatibilityToolResult> ManageMarkers(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "manage_markers", arguments, ct);

    [McpServerTool(Name = "capture_frame")]
    [Description("Capture and import a frame when a supported Premiere capture adapter is available.")]
    public static Task<CompatibilityToolResult> CaptureFrame(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "capture_frame", arguments, ct);

    [McpServerTool(Name = "manage_clip_links", Destructive = true)]
    [Description("Manage clip linking where the connected Premiere adapter supports it.")]
    public static Task<CompatibilityToolResult> ManageClipLinks(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "manage_clip_links", arguments, ct);

    [McpServerTool(Name = "swap_clip_media", Destructive = true)]
    [Description("Replace a clip's source media while preserving edits where supported by Premiere.")]
    public static Task<CompatibilityToolResult> SwapClipMedia(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "swap_clip_media", arguments, ct);

    [McpServerTool(Name = "copy_clip_settings", Destructive = true)]
    [Description("Copy supported static clip settings between clips.")]
    public static Task<CompatibilityToolResult> CopyClipSettings(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "copy_clip_settings", arguments, ct);

    [McpServerTool(Name = "manage_project")]
    [Description("List, open, create, or close a project through the connected Premiere adapter.")]
    public static Task<CompatibilityToolResult> ManageProject(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "manage_project", arguments, ct);

    [McpServerTool(Name = "get_timeline", ReadOnly = true, Idempotent = true)]
    [Description("Return the active timeline in Palmier's compact compatibility format.")]
    public static Task<CompatibilityToolResult> GetTimeline(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "get_timeline", arguments, ct);

    [McpServerTool(Name = "inspect_timeline", ReadOnly = true)]
    [Description("Render selected timeline frames on demand; images are never sent without this explicit call.")]
    public static Task<CompatibilityToolResult> InspectTimeline(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "inspect_timeline", arguments, ct);

    [McpServerTool(Name = "create_timeline", Destructive = true)]
    [Description("Create a Premiere sequence with Palmier-compatible settings.")]
    public static Task<CompatibilityToolResult> CreateTimeline(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "create_timeline", arguments, ct);

    [McpServerTool(Name = "set_active_timeline")]
    [Description("Activate a Premiere sequence.")]
    public static Task<CompatibilityToolResult> SetActiveTimeline(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "set_active_timeline", arguments, ct);

    [McpServerTool(Name = "set_project_settings", Destructive = true)]
    [Description("Update compatible project or sequence settings.")]
    public static Task<CompatibilityToolResult> SetProjectSettings(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "set_project_settings", arguments, ct);

    [McpServerTool(Name = "export_project")]
    [Description("Export the active Premiere sequence using a supported preset.")]
    public static Task<CompatibilityToolResult> ExportProject(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "export_project", arguments, ct);

    [McpServerTool(Name = "manage_exports")]
    [Description("Inspect, cancel, or reveal export jobs.")]
    public static Task<CompatibilityToolResult> ManageExports(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "manage_exports", arguments, ct);

    [McpServerTool(Name = "get_media", ReadOnly = true, Idempotent = true)]
    [Description("Return compact project media metadata.")]
    public static Task<CompatibilityToolResult> GetMedia(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "get_media", arguments, ct);

    [McpServerTool(Name = "inspect_media", ReadOnly = true)]
    [Description("Inspect explicitly selected media frames or metadata.")]
    public static Task<CompatibilityToolResult> InspectMedia(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "inspect_media", arguments, ct);

    [McpServerTool(Name = "search_media", ReadOnly = true)]
    [Description("Search indexed clip metadata, transcripts, markers, and local visual embeddings.")]
    public static Task<CompatibilityToolResult> SearchMedia(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "search_media", arguments, ct);

    [McpServerTool(Name = "import_media")]
    [Description("Import staged or local media into the active Premiere project.")]
    public static Task<CompatibilityToolResult> ImportMedia(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "import_media", arguments, ct);

    [McpServerTool(Name = "organize_media", Destructive = true)]
    [Description("Create, rename, move, or remove Premiere project bins.")]
    public static Task<CompatibilityToolResult> OrganizeMedia(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "organize_media", arguments, ct);

    [McpServerTool(Name = "manage_tracks", Destructive = true)]
    [Description("Add, rename, configure, reorder, or remove timeline tracks.")]
    public static Task<CompatibilityToolResult> ManageTracks(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "manage_tracks", arguments, ct);

    [McpServerTool(Name = "add_clips", Destructive = true)]
    [Description("Add clips to timeline tracks as one Undoable edit.")]
    public static Task<CompatibilityToolResult> AddClips(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "add_clips", arguments, ct);

    [McpServerTool(Name = "insert_clips", Destructive = true)]
    [Description("Insert clips while shifting later material.")]
    public static Task<CompatibilityToolResult> InsertClips(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "insert_clips", arguments, ct);

    [McpServerTool(Name = "move_clips", Destructive = true)]
    [Description("Move clips between times or tracks.")]
    public static Task<CompatibilityToolResult> MoveClips(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "move_clips", arguments, ct);

    [McpServerTool(Name = "remove_clips", Destructive = true)]
    [Description("Remove selected clips as one Undoable edit.")]
    public static Task<CompatibilityToolResult> RemoveClips(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "remove_clips", arguments, ct);

    [McpServerTool(Name = "split_clips", Destructive = true)]
    [Description("Split clips at timeline positions.")]
    public static Task<CompatibilityToolResult> SplitClips(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "split_clips", arguments, ct);

    [McpServerTool(Name = "ripple_delete_ranges", Destructive = true)]
    [Description("Delete timeline ranges and close the resulting gaps.")]
    public static Task<CompatibilityToolResult> RippleDeleteRanges(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "ripple_delete_ranges", arguments, ct);

    [McpServerTool(Name = "set_clip_properties", Destructive = true)]
    [Description("Update clip timing, transform, opacity, speed, audio, or linking properties.")]
    public static Task<CompatibilityToolResult> SetClipProperties(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "set_clip_properties", arguments, ct);

    [McpServerTool(Name = "set_keyframes", Destructive = true)]
    [Description("Create, update, or remove supported clip-property keyframes.")]
    public static Task<CompatibilityToolResult> SetKeyframes(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "set_keyframes", arguments, ct);

    [McpServerTool(Name = "apply_layout", Destructive = true)]
    [Description("Apply a multi-clip spatial layout.")]
    public static Task<CompatibilityToolResult> ApplyLayout(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "apply_layout", arguments, ct);

    [McpServerTool(Name = "sync_clips", Destructive = true)]
    [Description("Synchronize selected clips using supported audio or timecode analysis.")]
    public static Task<CompatibilityToolResult> SyncClips(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "sync_clips", arguments, ct);

    [McpServerTool(Name = "undo", Destructive = true)]
    [Description("Undo the latest Palmier-originated Premiere transaction.")]
    public static Task<CompatibilityToolResult> Undo(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "undo", arguments, ct);

    [McpServerTool(Name = "manage_multicam", Destructive = true)]
    [Description("Create or update a multicamera workflow.")]
    public static Task<CompatibilityToolResult> ManageMulticam(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "manage_multicam", arguments, ct);

    [McpServerTool(Name = "change_cam", Destructive = true)]
    [Description("Change the active multicamera angle over a range.")]
    public static Task<CompatibilityToolResult> ChangeCam(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "change_cam", arguments, ct);

    [McpServerTool(Name = "get_multicam", ReadOnly = true)]
    [Description("Inspect multicamera clips and active angles.")]
    public static Task<CompatibilityToolResult> GetMulticam(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "get_multicam", arguments, ct);

    [McpServerTool(Name = "get_transcript", ReadOnly = true)]
    [Description("Return locally indexed transcript words and speakers for a requested range.")]
    public static Task<CompatibilityToolResult> GetTranscript(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "get_transcript", arguments, ct);

    [McpServerTool(Name = "remove_words", Destructive = true)]
    [Description("Remove transcript-selected words and corresponding timeline ranges.")]
    public static Task<CompatibilityToolResult> RemoveWords(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "remove_words", arguments, ct);

    [McpServerTool(Name = "remove_silence", Destructive = true)]
    [Description("Remove locally detected silence ranges.")]
    public static Task<CompatibilityToolResult> RemoveSilence(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "remove_silence", arguments, ct);

    [McpServerTool(Name = "detect_beats", ReadOnly = true)]
    [Description("Detect musical beats locally for selected audio.")]
    public static Task<CompatibilityToolResult> DetectBeats(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "detect_beats", arguments, ct);

    [McpServerTool(Name = "add_texts", Destructive = true)]
    [Description("Add text graphics to the Premiere timeline.")]
    public static Task<CompatibilityToolResult> AddTexts(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "add_texts", arguments, ct);

    [McpServerTool(Name = "update_text", Destructive = true)]
    [Description("Update text or caption content and style.")]
    public static Task<CompatibilityToolResult> UpdateText(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "update_text", arguments, ct);

    [McpServerTool(Name = "add_captions", Destructive = true)]
    [Description("Create captions from local transcript data.")]
    public static Task<CompatibilityToolResult> AddCaptions(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "add_captions", arguments, ct);

    [McpServerTool(Name = "apply_color", Destructive = true)]
    [Description("Apply supported color adjustments to clips.")]
    public static Task<CompatibilityToolResult> ApplyColor(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "apply_color", arguments, ct);

    [McpServerTool(Name = "apply_effect", Destructive = true)]
    [Description("Apply or update a supported Premiere or Palmier effect.")]
    public static Task<CompatibilityToolResult> ApplyEffect(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "apply_effect", arguments, ct);

    [McpServerTool(Name = "inspect_color", ReadOnly = true)]
    [Description("Inspect local color statistics for selected frames.")]
    public static Task<CompatibilityToolResult> InspectColor(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "inspect_color", arguments, ct);

    [McpServerTool(Name = "denoise_audio", Destructive = true)]
    [Description("Denoise selected audio using an installed local provider.")]
    public static Task<CompatibilityToolResult> DenoiseAudio(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "denoise_audio", arguments, ct);

    [McpServerTool(Name = "list_models", ReadOnly = true, Idempotent = true)]
    [Description("List installed local and host-agent generation or transcription models.")]
    public static Task<CompatibilityToolResult> ListModels(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "list_models", arguments, ct);

    [McpServerTool(Name = "generate_video")]
    [Description("Route video generation through an installed local provider or request a host-agent generation handoff.")]
    public static Task<CompatibilityToolResult> GenerateVideo(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "generate_video", arguments, ct);

    [McpServerTool(Name = "generate_image")]
    [Description("Route image generation through an installed local provider or request a host-agent generation handoff.")]
    public static Task<CompatibilityToolResult> GenerateImage(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "generate_image", arguments, ct);

    [McpServerTool(Name = "generate_audio")]
    [Description("Route audio generation through an installed local provider or request a host-agent generation handoff.")]
    public static Task<CompatibilityToolResult> GenerateAudio(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "generate_audio", arguments, ct);

    [McpServerTool(Name = "upscale_media")]
    [Description("Upscale staged media using an installed local provider.")]
    public static Task<CompatibilityToolResult> UpscaleMedia(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "upscale_media", arguments, ct);

    [McpServerTool(Name = "send_feedback")]
    [Description("Record a local, privacy-filtered compatibility issue in the diagnostics database.")]
    public static Task<CompatibilityToolResult> SendFeedback(CompatibilityToolDispatcher d, JsonElement? arguments = null, CancellationToken ct = default) => Call(d, "send_feedback", arguments, ct);
}
