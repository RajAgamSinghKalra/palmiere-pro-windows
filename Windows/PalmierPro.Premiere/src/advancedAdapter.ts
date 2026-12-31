import { canonicalClipId } from "./timelineAdapter";

type Premiere = import("@adobe/premierepro").premierepro;
type Json = Record<string, unknown>;
type Result = { success: boolean; summary: string; errorCode: string | null; data: Json; changed: boolean };

/** Verified read-only multicam discovery. Premiere exposes detection, but not angle enumeration/switching. */
export async function handleAdvancedTool(ppro: Premiere, tool: string, args: Json): Promise<Result | undefined> {
  if (!["get_multicam", "manage_multicam", "change_cam", "add_texts", "update_text", "add_captions"].includes(tool)) return undefined;
  if (tool === "add_texts") {
    try { return await addMogrt(ppro, args); }
    catch (error) { return failure("invalid_or_rejected_request", error instanceof Error ? error.message : String(error)); }
  }
  if (tool !== "get_multicam") {
    const reason = tool === "manage_multicam" || tool === "change_cam"
      ? "Premiere 26.3 typings expose multicam clip detection only; angle enumeration and range switching have no typed UXP action."
      : "Premiere 26.3 exposes MOGRT insertion, but not Palmier's editable text/caption clip model or caption cue API; importing MOGRTs cannot faithfully implement this request.";
    return failure("capability_unavailable", `${reason} No changes were made.`);
  }
  try {
    if (Object.keys(args).some(key => key !== "clipIds")) return failure("invalid_arguments", "get_multicam accepts only optional clipIds.");
    const project = await ppro.Project.getActiveProject();
    const sequence = project ? await project.getActiveSequence() : null;
    if (!project || !sequence) return failure("no_active_sequence", "Open a Premiere sequence first.");
    const requested = args.clipIds === undefined ? undefined : stringArray(args.clipIds, "clipIds");
    if (requested && new Set(requested).size !== requested.length) return failure("invalid_arguments", "clipIds must not contain duplicates.");
    const timebase = Number(await sequence.getTimebase());
    if (!Number.isSafeInteger(timebase) || timebase <= 0) throw new Error("Premiere returned an invalid sequence timebase.");
    const found: Json[] = [];
    for (let index = 0; index < await sequence.getVideoTrackCount(); index++) {
      const track = await sequence.getVideoTrack(index);
      for (const clip of track.getTrackItems(ppro.Constants.TrackItemType.CLIP, false)) {
        const item = await clip.getProjectItem();
        const start = (await clip.getStartTime()).ticksNumber;
        const id = canonicalClipId("video", track.id, index, item.getId(), start);
        if (requested && !requested.includes(id)) continue;
        if (!(await ppro.ClipProjectItem.cast(item).isMulticamClip())) continue;
        found.push({ clipId: id, projectItemId: item.getId(), name: await clip.getName(), trackIndex: index,
          startTicks: start, endTicks: (await clip.getEndTime()).ticksNumber,
          startFrame: start / timebase, endFrame: (await clip.getEndTime()).ticksNumber / timebase });
      }
    }
    if (requested) {
      const ids = new Set(found.map(item => item.clipId));
      const missing = requested.filter(id => !ids.has(id));
      if (missing.length) return failure("clip_not_multicam", `These clipIds are stale, not video clips, or not multicam clips: ${missing.join(", ")}`);
    }
    return success("Multicam clips in the active sequence.", { clips: found, angleDetailsAvailable: false }, false);
  } catch (error) {
    return failure("invalid_or_rejected_request", error instanceof Error ? error.message : String(error));
  }
}

async function addMogrt(ppro: Premiere, args: Json): Promise<Result> {
  const allowed = ["templatePath", "atFrame", "videoTrackIndex", "audioTrackIndex"];
  const unexpected = Object.keys(args).find(key => !allowed.includes(key));
  if (unexpected) return failure("unsupported_arguments", `add_texts field '${unexpected}' is unsupported by this MOGRT mode. Supply a local .mogrt templatePath, atFrame, videoTrackIndex, and audioTrackIndex.`);
  if (typeof args.templatePath !== "string" || !args.templatePath.trim()) return failure("invalid_arguments", "templatePath must be an absolute path to a user-supplied local .mogrt file.");
  if (!/\.mogrt$/i.test(args.templatePath.trim())) return failure("invalid_arguments", "templatePath must end with .mogrt.");
  if (!/^(?:[A-Za-z]:[\\/]|\\\\)/.test(args.templatePath.trim())) return failure("invalid_arguments", "templatePath must be an absolute Windows drive or UNC path.");
  const frame = integer(args.atFrame, "atFrame");
  const videoIndex = integer(args.videoTrackIndex, "videoTrackIndex");
  const audioIndex = integer(args.audioTrackIndex, "audioTrackIndex");
  const project = await ppro.Project.getActiveProject();
  const sequence = project ? await project.getActiveSequence() : null;
  if (!project || !sequence) return failure("no_active_sequence", "Open a Premiere sequence first.");
  if (videoIndex >= await sequence.getVideoTrackCount()) return failure("invalid_arguments", `videoTrackIndex ${videoIndex} does not exist.`);
  if (audioIndex >= await sequence.getAudioTrackCount()) return failure("invalid_arguments", `audioTrackIndex ${audioIndex} does not exist.`);
  const timebase = Number(await sequence.getTimebase());
  if (!Number.isSafeInteger(timebase) || timebase <= 0) throw new Error("Premiere returned an invalid sequence timebase.");
  const ticks = frame * timebase;
  if (!Number.isSafeInteger(ticks)) return failure("invalid_arguments", "atFrame exceeds Premiere's supported time range.");
  const inserted = ppro.SequenceEditor.getEditor(sequence).insertMogrtFromPath(
    args.templatePath.trim(), ppro.TickTime.createWithTicks(String(ticks)), videoIndex, audioIndex);
  if (!inserted.length) return failure("mogrt_insert_failed", "Premiere returned no clips for the MOGRT insertion.");
  const rows: Json[] = [];
  for (const clip of inserted) {
    const [item, start, name] = await Promise.all([clip.getProjectItem(), clip.getStartTime(), clip.getName()]);
    const projectItemId = item.getId();
    const startTicks = start.ticksNumber;
    // Resolve Premiere's returned inserted item to its concrete sequence track and canonical clip ID.
    const matches: string[] = [];
    for (const [kind, index] of [["video", videoIndex], ["audio", audioIndex]] as const) {
      const track = kind === "video" ? await sequence.getVideoTrack(index) : await sequence.getAudioTrack(index);
      for (const candidate of track.getTrackItems(ppro.Constants.TrackItemType.CLIP, false)) {
        const [candidateItem, candidateStart] = await Promise.all([candidate.getProjectItem(), candidate.getStartTime()]);
        if (candidateItem.getId() === projectItemId && candidateStart.ticksNumber === startTicks) {
          matches.push(canonicalClipId(kind, track.id, index, projectItemId, startTicks));
        }
      }
    }
    if (matches.length !== 1) return failure("mogrt_insert_unverified", "Premiere inserted the MOGRT, but its sequence clip identity was ambiguous. Inspect the sequence before retrying.");
    rows.push({ clipId: matches[0], projectItemId, name, startTicks, startFrame: startTicks / timebase });
  }
  return success(`Inserted MOGRT from ${args.templatePath} at frame ${frame}.`, { clipCount: rows.length, clips: rows }, true);
}

function stringArray(value: unknown, label: string): string[] {
  if (!Array.isArray(value) || value.length === 0 || value.some(item => typeof item !== "string" || !item)) throw new Error(`${label} must be a non-empty string array.`);
  return value as string[];
}
function integer(value: unknown, label: string): number {
  if (typeof value !== "number" || !Number.isSafeInteger(value) || value < 0) throw new Error(`${label} must be a non-negative safe integer.`);
  return value;
}
function failure(errorCode: string, summary: string): Result { return { success: false, summary, errorCode, data: {}, changed: false }; }
function success(summary: string, data: Json, changed: boolean): Result { return { success: true, summary, errorCode: null, data, changed }; }
