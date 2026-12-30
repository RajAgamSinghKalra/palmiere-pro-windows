type Action = import("@adobe/premierepro").Action;
type AudioTrack = import("@adobe/premierepro").AudioTrack;
type AudioClip = import("@adobe/premierepro").AudioClipTrackItem;
type VideoClip = import("@adobe/premierepro").VideoClipTrackItem;
type Project = import("@adobe/premierepro").Project;
type ProjectItem = import("@adobe/premierepro").ProjectItem;
type Sequence = import("@adobe/premierepro").Sequence;
type SequenceEditor = import("@adobe/premierepro").SequenceEditor;
type TrackItemSelection = import("@adobe/premierepro").TrackItemSelection;
type VideoTrack = import("@adobe/premierepro").VideoTrack;
type Premiere = import("@adobe/premierepro").premierepro;
type Clip = VideoClip | AudioClip;
type Track = VideoTrack | AudioTrack;
type Json = Record<string, unknown>;
type Result = { success: boolean; summary: string; errorCode: string | null; data: Json; changed: boolean };

/** Stable within a snapshot/revision and collision-safe across media groups. */
export function canonicalClipId(trackType: "video" | "audio", trackId: number, trackIndex: number, projectItemId: string, startTicks: number): string {
  return `${trackType}:${trackId}:${trackIndex}:${encodeURIComponent(projectItemId)}:${startTicks}`;
}

/** Stable track key shared with the snapshot digest. */
export function canonicalTrackId(trackType: "video" | "audio", trackId: number): string {
  return `${trackType}-${trackId}`;
}

export async function handleTimelineTool(ppro: Premiere, tool: string, args: Record<string, unknown>): Promise<Result | undefined> {
  const supported = new Set(["manage_tracks", "add_clips", "insert_clips", "move_clips", "remove_clips", "split_clips", "ripple_delete_ranges", "set_clip_properties", "set_keyframes", "manage_clip_links"]);
  if (!supported.has(tool)) return undefined;
  try {
    const project = await ppro.Project.getActiveProject();
    const sequence = project ? await project.getActiveSequence() : null;
    if (!project || !sequence) return failure("No active Premiere sequence.", "no_active_sequence");
    // Cloning and then removing selected clips is not an atomic move: Premiere
    // can reorder actions and selection identity during a compound transaction.
    if (tool === "move_clips" || tool === "set_keyframes" || tool === "manage_clip_links" || tool === "split_clips") {
      return failure(`${tool} cannot be applied with verified Premiere 26.3 semantics; no changes were made.`, "capability_unavailable");
    }
    if (tool === "manage_tracks") return await manageTracks(project, sequence, args);
    if (tool === "add_clips" || tool === "insert_clips") return await addClips(ppro, project, sequence, args, tool === "insert_clips");
    if (tool === "remove_clips") return await removeClips(ppro, project, sequence, args, false);
    if (tool === "ripple_delete_ranges") return await rippleDelete(ppro, project, sequence, args);
    if (tool === "set_clip_properties") return await setClipProperties(ppro, project, sequence, args);
    return undefined;
  } catch (error) {
    return failure(error instanceof Error ? error.message : String(error), "invalid_or_rejected_request");
  }
}

async function manageTracks(project: Project, sequence: Sequence, args: Json): Promise<Result> {
  const edits = Array.isArray(args.tracks) ? args.tracks : [args];
  if (edits.length === 0) return failure("tracks must contain at least one track edit.", "invalid_arguments");
  const actions: Action[] = [];
  for (const raw of edits) {
    const edit = object(raw, "track edit");
    const kind = trackKind(edit.trackType ?? edit.type);
    const index = integer(edit.trackIndex ?? edit.index, "trackIndex");
    const track = await getTrack(sequence, kind, index);
    if (typeof edit.name === "string" && edit.name.length > 0) actions.push(track.createSetNameAction(edit.name) as Action);
    else if (edit.name !== undefined) throw new Error("name must be a non-empty string.");
    else throw new Error("manage_tracks supports renaming existing tracks only; provide name.");
  }
  transact(project, actions, "Palmier manage tracks");
  return success(`Renamed ${actions.length} track(s).`, { changedCount: actions.length });
}

async function addClips(ppro: Premiere, project: Project, sequence: Sequence, args: Json, insert: boolean): Promise<Result> {
  const allowed = insert ? ["projectItemIds", "project_item_ids", "items", "atTicks", "timeTicks", "startTicks", "trackType", "trackIndex"] : ["projectItemIds", "project_item_ids", "items", "atTicks", "timeTicks", "startTicks", "trackType", "trackIndex"];
  rejectUnknown(args, allowed, insert ? "insert_clips" : "add_clips");
  // Upstream entries can include source trims and per-item positions. Premiere's
  // project-item insertion API cannot faithfully express those in this adapter.
  const items = stringArray(args.projectItemIds ?? args.project_item_ids ?? args.items, "projectItemIds");
  if (items.length !== 1) throw new Error("This Premiere adapter supports exactly one project item per add/insert request; batch placement is ambiguous.");
  const at = ticks(args.atTicks ?? args.timeTicks ?? args.startTicks, "atTicks");
  const kind = trackKind(args.trackType);
  const trackIndex = integer(args.trackIndex, "trackIndex");
  const videoIndex = kind === "video" ? trackIndex : 0;
  const audioIndex = kind === "audio" ? trackIndex : 0;
  await getTrack(sequence, kind, trackIndex);
  const root = await project.getRootItem();
  const all = await projectItems(root, ppro);
  const byId = new Map(all.map(item => [item.getId(), item]));
  const id = items[0]!;
  if (!byId.has(id)) throw new Error(`Project item '${id}' was not found in the active project.`);
  const item = byId.get(id)!;
  const editor = ppro.SequenceEditor.getEditor(sequence);
  const time = ppro.TickTime.createWithTicks(String(at));
  const actions = [insert
    ? editor.createInsertProjectItemAction(item, time, videoIndex, audioIndex, true)
    : editor.createOverwriteItemAction(item, time, videoIndex, audioIndex)];
  transact(project, actions, insert ? "Palmier insert clips" : "Palmier add clips");
  return success(`${insert ? "Inserted" : "Added"} one clip.`, { changedCount: 1, atTicks: at, trackType: kind, trackIndex });
}

async function removeClips(ppro: Premiere, project: Project, sequence: Sequence, args: Json, ripple: boolean): Promise<Result> {
  const ids = stringArray(args.clipIds ?? args.clip_ids, "clipIds");
  const clips = await findClips(ppro, sequence, ids);
  const selection = await makeSelection(ppro, clips.map(item => item.clip));
  const action = ppro.SequenceEditor.getEditor(sequence).createRemoveItemsAction(selection, ripple, ppro.Constants.MediaType.ANY);
  transact(project, [action], ripple ? "Palmier ripple delete" : "Palmier remove clips");
  return success(`${ripple ? "Ripple deleted" : "Removed"} ${clips.length} clip(s).`, { changedCount: clips.length });
}

async function rippleDelete(ppro: Premiere, project: Project, sequence: Sequence, args: Json): Promise<Result> {
  rejectUnknown(args, ["ranges"], "ripple_delete_ranges");
  const ranges = array(args.ranges, "ranges").map((raw, index) => {
    const item = object(raw, `ranges[${index}]`);
    const start = ticks(item.startTicks, "startTicks");
    const end = ticks(item.endTicks, "endTicks");
    if (end <= start) throw new Error("Each range must end after it starts.");
    return { start, end };
  });
  const clips = await allClips(ppro, sequence);
  for (let i = 1; i < ranges.length; i++) if (ranges[i]!.start < ranges[i - 1]!.end) throw new Error("Ripple delete ranges must be sorted and non-overlapping.");
  const selected = clips.filter(item => ranges.some(range => item.start < range.end && item.end > range.start));
  if (selected.some(item => !ranges.some(range => item.start >= range.start && item.end <= range.end))) throw new Error("A requested range partially overlaps a clip; Premiere cannot ripple-delete that exact range safely.");
  if (selected.length === 0) return success("No clips intersect the requested ranges; no changes made.", { changedCount: 0 }, false);
  for (const range of ranges) {
    const inRange = selected.filter(item => item.start >= range.start && item.end <= range.end).sort((a, b) => a.start - b.start || a.end - b.end);
    let coveredUntil = range.start;
    for (const item of inRange) {
      if (item.start > coveredUntil) throw new Error("Each ripple range must be continuously covered by complete clips; empty timeline portions cannot be removed exactly.");
      coveredUntil = Math.max(coveredUntil, item.end);
    }
    if (coveredUntil !== range.end) throw new Error("Each ripple range must match the outer boundaries of complete clips; empty timeline portions cannot be removed exactly.");
  }
  const selection = await makeSelection(ppro, selected.map(item => item.clip));
  transact(project, [ppro.SequenceEditor.getEditor(sequence).createRemoveItemsAction(selection, true, ppro.Constants.MediaType.ANY)], "Palmier ripple delete ranges");
  return success(`Ripple deleted ${selected.length} whole clip(s) contained in ${ranges.length} range(s).`, { changedCount: selected.length, ranges });
}

async function setClipProperties(ppro: Premiere, project: Project, sequence: Sequence, args: Json): Promise<Result> {
  rejectUnknown(args, args.properties === undefined
    ? ["clipIds", "clip_ids", "disabled", "name", "startTicks", "endTicks"]
    : ["clipIds", "clip_ids", "properties"], "set_clip_properties");
  const ids = stringArray(args.clipIds ?? args.clip_ids, "clipIds");
  const edits = args.properties === undefined ? Object.fromEntries(Object.entries(args).filter(([key]) => key !== "clipIds" && key !== "clip_ids")) : object(args.properties, "properties");
  rejectUnknown(edits, ["disabled", "name", "startTicks", "endTicks"], "properties");
  if (edits.disabled !== undefined && typeof edits.disabled !== "boolean") throw new Error("disabled must be a boolean.");
  if (edits.name !== undefined && (typeof edits.name !== "string" || !edits.name.trim())) throw new Error("name must be a non-empty string.");
  const clips = await findClips(ppro, sequence, ids);
  const actions: Action[] = [];
  for (const { clip } of clips) {
    if (typeof edits.disabled === "boolean" && await clip.isDisabled() !== edits.disabled) actions.push(clip.createSetDisabledAction(edits.disabled));
    if (typeof edits.name === "string") actions.push(clip.createSetNameAction(edits.name));
    if (edits.startTicks !== undefined || edits.endTicks !== undefined) {
      const start = edits.startTicks === undefined ? null : ticks(edits.startTicks, "startTicks");
      const end = edits.endTicks === undefined ? null : ticks(edits.endTicks, "endTicks");
      const curStart = await clip.getStartTime(); const curEnd = await clip.getEndTime();
      if (start !== null && start !== curStart.ticksNumber) actions.push(clip.createSetStartAction(ppro.TickTime.createWithTicks(String(start))));
      if (end !== null && end !== curEnd.ticksNumber) actions.push(clip.createSetEndAction(ppro.TickTime.createWithTicks(String(end))));
      if (start !== null && end !== null && end <= start || start !== null && start >= curEnd.ticksNumber || end !== null && end <= curStart.ticksNumber) throw new Error("Clip start and end must preserve a positive duration.");
    }
    for (const key of Object.keys(edits)) if (!["disabled", "name", "startTicks", "endTicks"].includes(key)) throw new Error(`Clip property '${key}' is unsupported by the pinned Premiere Pro typings.`);
  }
  if (actions.length === 0) return success("Clip properties already match; no changes made.", { changedCount: 0 }, false);
  transact(project, actions, "Palmier set clip properties");
  return success(`Updated properties on ${clips.length} clip(s).`, { changedCount: clips.length });
}

async function findClips(ppro: Premiere, sequence: Sequence, ids: string[]): Promise<Array<{ clip: Clip; kind: "video" | "audio"; index: number; start: number; end: number; projectItemId: string; trackId: number }>> {
  const clips = await allClips(ppro, sequence);
  const byId = new Map(clips.map(item => [canonicalClipId(item.kind, item.trackId, item.index, item.projectItemId, item.start), item]));
  const unique = new Set(ids);
  if (unique.size !== ids.length) throw new Error("clipIds must not contain duplicates.");
  return ids.map(id => {
    const found = byId.get(id);
    if (!found) throw new Error(`Clip '${id}' is stale or is not present in the active sequence.`);
    return found;
  });
}

async function allClips(ppro: Premiere, sequence: Sequence): Promise<Array<{ clip: Clip; kind: "video" | "audio"; index: number; start: number; end: number; projectItemId: string; trackId: number }>> {
  const result: Array<{ clip: Clip; kind: "video" | "audio"; index: number; start: number; end: number; projectItemId: string; trackId: number }> = [];
  const [videos, audios] = await Promise.all([sequence.getVideoTrackCount(), sequence.getAudioTrackCount()]);
  for (let i = 0; i < videos; i++) {
    const track = await sequence.getVideoTrack(i);
    for (const clip of track.getTrackItems(ppro.Constants.TrackItemType.CLIP, false)) result.push(await describe(clip, "video", i, track.id));
  }
  for (let i = 0; i < audios; i++) {
    const track = await sequence.getAudioTrack(i);
    for (const clip of track.getTrackItems(ppro.Constants.TrackItemType.CLIP, false)) result.push(await describe(clip, "audio", i, track.id));
  }
  return result;
}

async function describe(clip: Clip, kind: "video" | "audio", index: number, trackId: number) {
  const [start, end, item] = await Promise.all([clip.getStartTime(), clip.getEndTime(), clip.getProjectItem()]);
  return { clip, kind, index, start: start.ticksNumber, end: end.ticksNumber, projectItemId: item.getId(), trackId };
}

async function makeSelection(ppro: Premiere, clips: Clip[]): Promise<TrackItemSelection> {
  let selection: TrackItemSelection | undefined;
  ppro.TrackItemSelection.createEmptySelection(value => { selection = value; });
  if (!selection) throw new Error("Premiere could not create a track item selection.");
  for (const clip of clips) selection.addItem(clip);
  return selection;
}

async function projectItems(folder: import("@adobe/premierepro").FolderItem, ppro: Premiere): Promise<ProjectItem[]> {
  const result: ProjectItem[] = [];
  const seen = new Set<string>();
  const visit = async (parent: import("@adobe/premierepro").FolderItem): Promise<void> => {
    for (const item of await parent.getItems()) {
      const id = item.getId(); if (seen.has(id)) continue; seen.add(id); result.push(item);
      if (item.type === ppro.ProjectItem.TYPE_BIN) await visit(ppro.FolderItem.cast(item));
    }
  };
  await visit(folder); return result;
}

async function getTrack(sequence: Sequence, kind: "video" | "audio", index: number): Promise<Track> {
  const count = kind === "video" ? await sequence.getVideoTrackCount() : await sequence.getAudioTrackCount();
  if (index >= count) throw new Error(`${kind} track index ${index} does not exist.`);
  return kind === "video" ? sequence.getVideoTrack(index) : sequence.getAudioTrack(index);
}

function transact(project: Project, actions: Action[], label: string): void {
  if (!actions.length) throw new Error("No valid actions to apply.");
  project.lockedAccess(() => {
    const committed = project.executeTransaction(compound => { for (const action of actions) compound.addAction(action); }, label);
    if (!committed) throw new Error("Premiere rejected the transaction.");
  });
}
function trackKind(value: unknown): "video" | "audio" { if (value === "video" || value === "audio") return value; throw new Error("trackType must be 'video' or 'audio'."); }
function object(value: unknown, name: string): Json { if (typeof value !== "object" || value === null || Array.isArray(value)) throw new Error(`${name} must be an object.`); return value as Json; }
function array(value: unknown, name: string): unknown[] { if (!Array.isArray(value) || value.length === 0) throw new Error(`${name} must be a non-empty array.`); return value; }
function stringArray(value: unknown, name: string): string[] { return array(value, name).map((item, i) => { if (typeof item !== "string" || !item) throw new Error(`${name}[${i}] must be a non-empty string.`); return item; }); }
function integer(value: unknown, name: string): number { if (typeof value !== "number" || !Number.isSafeInteger(value) || value < 0) throw new Error(`${name} must be a non-negative safe integer.`); return value; }
function ticks(value: unknown, name: string): number { if (typeof value !== "number" || !Number.isSafeInteger(value) || value < 0) throw new Error(`${name} must be non-negative safe integer ticks.`); return value; }
function failure(summary: string, errorCode: string): Result { return { success: false, summary, errorCode, data: {}, changed: false }; }
function success(summary: string, data: Json, changed = true): Result { return { success: true, summary, errorCode: null, data, changed }; }
function rejectUnknown(value: Json, allowed: string[], name: string): void { const key = Object.keys(value).find(item => !allowed.includes(item)); if (key) throw new Error(`${name} field '${key}' is unsupported.`); }
