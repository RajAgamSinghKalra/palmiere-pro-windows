type Premiere = import("@adobe/premierepro").premierepro;
type Project = import("@adobe/premierepro").Project;
type ProjectItem = import("@adobe/premierepro").ProjectItem;
type FolderItem = import("@adobe/premierepro").FolderItem;
type Sequence = import("@adobe/premierepro").Sequence;
type Json = Record<string, unknown>;
type Result = { success: boolean; summary: string; errorCode: string | null; data: Json; changed: boolean };

/** Premiere project, sequence, and basic media operations supported by the pinned SDK. */
export async function handleProjectTool(ppro: Premiere, tool: string, args: Record<string, unknown>): Promise<Result | undefined> {
  const supported = new Set(["get_media", "inspect_media", "search_media", "import_media", "create_timeline", "set_active_timeline", "manage_project", "set_project_settings", "organize_media"]);
  if (!supported.has(tool)) return undefined;
  try {
    if (tool === "manage_project") return await manageProject(ppro, args);
    const project = await ppro.Project.getActiveProject();
    if (!project) return failure("No active Premiere project.", "no_active_project");
    switch (tool) {
      case "get_media": return await getMedia(ppro, project, args);
      case "inspect_media": return await inspectMedia(ppro, project, args);
      case "search_media": return await searchMedia(ppro, project, args);
      case "import_media": return await importMedia(ppro, project, args);
      case "create_timeline": return await createTimeline(project, args);
      case "set_active_timeline": return await setActiveTimeline(project, args);
      case "set_project_settings": return await setProjectSettings(ppro, project, args);
      case "organize_media": return await organizeMedia(ppro, project, args);
      default: return undefined;
    }
  } catch (error) {
    return failure(error instanceof Error ? error.message : String(error), "invalid_or_rejected_request");
  }
}

async function manageProject(ppro: Premiere, args: Json): Promise<Result> {
  const action = text(args.action, "action");
  if (action === "list") {
    const project = await ppro.Project.getActiveProject();
    return success("Listed the active Premiere project; the UXP SDK does not expose the host's project registry.", { openCount: project ? 1 : 0, projects: project ? [{ name: project.name, path: project.path, id: project.guid.toString(), isOpen: true, isActive: true }] : [], registryAvailable: false });
  }
  if (action === "open") {
    const path = absoluteWindowsPath(args.path, "path");
    const project = await ppro.Project.open(path);
    return { success: true, summary: "Opened the Premiere project.", errorCode: null, data: { name: project.name, path: project.path, id: project.guid.toString() }, changed: true };
  }
  if (action === "create") {
    const path = absoluteWindowsPath(args.path, "path");
    if (!/\.prproj$/i.test(path)) return failure("Project destination must end in .prproj; no project was created.", "invalid_arguments");
    if (await ppro.Project.isProject(path)) return failure("A Premiere project already exists at the destination; refusing to overwrite it.", "destination_exists");
    const project = await ppro.Project.createProject(path);
    return { success: true, summary: "Created the Premiere project.", errorCode: null, data: { name: project.name, path: project.path, id: project.guid.toString() }, changed: true };
  }
  if (action === "save" || action === "close") {
    const project = await ppro.Project.getActiveProject();
    if (!project) return failure("No active Premiere project.", "no_active_project");
    const id = project.guid.toString();
    if (args.projectId !== undefined && args.projectId !== id) return failure("The requested project is not active.", "project_not_found");
    const saved = action === "save" ? await project.save() : await project.close(new ppro.CloseProjectOptions().setPromptIfDirty(true).setShowCancelButton(true));
    return saved ? { success: true, summary: action === "save" ? "Saved the active Premiere project." : "Closed the active Premiere project.", errorCode: null, data: { projectId: id }, changed: action === "close" }
      : failure(action === "save" ? "Premiere rejected the save." : "Premiere cancelled or rejected closing the project.", "project_action_rejected");
  }
  return failure("Unknown manage_project action. Supported actions are list, open, create, save, and close.", "invalid_arguments");
}

async function getMedia(ppro: Premiere, project: Project, args: Json): Promise<Result> {
  if (args.folder !== undefined || args.pending !== undefined) return failure("Folder-path and pending-generation filters are unavailable in the Premiere project item API; use ids to filter the inventory.", "capability_unavailable");
  const items = await projectItems(await project.getRootItem(), ppro);
  const idFilter = args.ids === undefined ? undefined : new Set(stringArray(args.ids, "ids"));
  const assets = items.filter(item => !idFilter || idFilter.has(item.getId()))
    .map(item => ({ mediaRef: item.getId(), name: item.name, type: item.type === ppro.ProjectItem.TYPE_BIN ? "folder" : "media" }));
  const data: Json = { assets };
  if (!args.ids) data.timelines = (await project.getSequences()).map(sequenceEntry);
  return { success: true, summary: `Listed ${assets.length} project item(s).`, errorCode: null, data, changed: false };
}

async function inspectMedia(ppro: Premiere, project: Project, args: Json): Promise<Result> {
  if (["clipId", "maxFrames", "startSeconds", "endSeconds", "wordTimestamps", "overview", "language"].some(key => args[key] !== undefined)) return failure("Frame sampling and transcription inspection are unavailable in Premiere UXP; no inspection was run.", "capability_unavailable");
  const id = text(args.mediaRef, "mediaRef");
  const item = (await projectItems(await project.getRootItem(), ppro)).find(candidate => candidate.getId() === id);
  if (!item) return failure(`Media item '${id}' was not found in the active project.`, "not_found");
  if (item.type === ppro.ProjectItem.TYPE_BIN) return failure("Folder items cannot be inspected as media.", "invalid_media_type");
  const clip = ppro.ClipProjectItem.cast(item);
  const [path, offline, isSequence, contentType] = await Promise.all([clip.getMediaFilePath(), clip.isOffline(), clip.isSequence(), clip.getContentType()]);
  return { success: true, summary: "Returned media metadata exposed by Premiere's project item API.", errorCode: null, data: { mediaRef: id, name: item.name, itemType: item.type, path, offline, isSequence, contentType, inspectionLimit: "Duration, dimensions, frame rate, thumbnails, EXIF, and transcription are unavailable in the pinned SDK." }, changed: false };
}

async function searchMedia(ppro: Premiere, project: Project, args: Json): Promise<Result> {
  const query = text(args.query, "query").toLocaleLowerCase();
  const all = await projectItems(await project.getRootItem(), ppro);
  const limit = args.limit === undefined ? 10 : integer(args.limit, "limit");
  const hits = all.filter(item => item.type !== ppro.ProjectItem.TYPE_BIN && item.name.toLocaleLowerCase().includes(query)).slice(0, Math.min(limit, 50))
    .map(item => ({ mediaRef: item.getId(), name: item.name, match: "filename" }));
  return { success: true, summary: `Found ${hits.length} filename match(es).`, errorCode: null, data: { hits, note: "Content search and transcription are unavailable; results match filenames only." }, changed: false };
}

async function importMedia(ppro: Premiere, project: Project, args: Json): Promise<Result> {
  let paths: string[];
  if (args.paths !== undefined) {
    if (!Array.isArray(args.paths) || args.paths.length === 0) throw new Error("paths must be a non-empty array of absolute Windows paths.");
    paths = args.paths.map((path, index) => absoluteWindowsPath(path, `paths[${index}]`));
    if (args.source !== undefined) throw new Error("Provide paths or source.path, not both.");
  } else {
    const source = object(args.source, "source");
    if (typeof source.path !== "string") return failure("Only source.path imports are supported by Premiere UXP. URL, inline bytes, and matte generation are unavailable; no import was made.", "capability_unavailable");
    if (Object.keys(source).some(key => key !== "path")) throw new Error("Use exactly source.path for this Premiere import adapter.");
    paths = [absoluteWindowsPath(source.path, "source.path")];
  }
  const before = new Set((await projectItems(await project.getRootItem(), ppro)).map(item => item.getId()));
  const ok = await project.importFiles(paths, true);
  if (!ok) return failure("Premiere rejected the media import.", "import_failed");
  const items = await projectItems(await project.getRootItem(), ppro);
  const added = items.filter(candidate => !before.has(candidate.getId()));
  const item = added.length === 1 ? added[0] : undefined;
  return { success: true, summary: `Imported ${added.length} media item(s) into the active Premiere project.`, errorCode: null, data: { mediaRefs: added.map(candidate => candidate.getId()), assets: added.map(candidate => ({ mediaRef: candidate.getId(), name: candidate.name })), status: "ready", paths }, changed: true };
}

async function createTimeline(project: Project, args: Json): Promise<Result> {
  const active = await project.getActiveSequence();
  if (args.name !== undefined && typeof args.name !== "string") throw new Error("name must be a string.");
  const before = await project.getSequences();
  let sequence: Sequence;
  if (args.from !== undefined) {
    const sourceId = text(args.from, "from");
    const source = before.find(item => item.guid.toString() === sourceId);
    if (!source) return failure("The source timeline does not exist in the active project.", "not_found");
    let cloned = false;
    project.lockedAccess(() => { cloned = project.executeTransaction(compound => compound.addAction(source.createCloneAction()), "Palmier duplicate timeline"); });
    if (!cloned) return failure("Premiere rejected the timeline clone.", "transaction_rejected");
    const known = new Set(before.map(item => item.guid.toString()));
    const created = (await project.getSequences()).filter(item => !known.has(item.guid.toString()));
    if (created.length !== 1 || !created[0]) return { ...failure("Premiere cloned the timeline but its unique identity could not be resolved. Inspect the project before retrying.", "clone_identity_unverified"), changed: true };
    sequence = created[0];
    const name = typeof args.name === "string" && args.name.trim() ? args.name.trim() : `${source.name} copy`;
    const item = await sequence.getProjectItem();
    let renamed = false;
    project.lockedAccess(() => { renamed = project.executeTransaction(compound => compound.addAction(item.createSetNameAction(name)), "Palmier name duplicated timeline"); });
    if (!renamed) return { ...failure("Premiere cloned the timeline but did not rename it.", "rename_failed"), data: { timelineId: sequence.guid.toString(), name: sequence.name, created: true }, changed: true };
  } else {
    const name = typeof args.name === "string" && args.name.trim() ? args.name.trim() : `Timeline ${before.length + 1}`;
    sequence = await project.createSequence(name);
  }
  const activated = await project.setActiveSequence(sequence);
  if (!activated) return { success: false, summary: "Premiere created the timeline but did not activate it.", errorCode: "activation_failed", data: { timelineId: sequence.guid.toString(), name: sequence.name, created: true }, changed: true };
  return { success: true, summary: `Created and activated timeline '${sequence.name}'.`, errorCode: null, data: { timelineId: sequence.guid.toString(), name: sequence.name, previousTimelineId: active?.guid.toString() ?? null }, changed: true };
}

async function setActiveTimeline(project: Project, args: Json): Promise<Result> {
  const id = text(args.timelineId, "timelineId");
  const sequence = (await project.getSequences()).find(candidate => candidate.guid.toString() === id);
  if (!sequence) return failure(`Timeline '${id}' was not found in the active project.`, "not_found");
  const active = await project.getActiveSequence();
  if (active?.guid.toString() === id) return { success: true, summary: "Timeline is already active.", errorCode: null, data: { timelineId: id, name: sequence.name }, changed: false };
  if (!await project.setActiveSequence(sequence)) return failure("Premiere rejected the timeline switch.", "activation_failed");
  return { success: true, summary: `Activated timeline '${sequence.name}'.`, errorCode: null, data: { timelineId: id, name: sequence.name }, changed: true };
}

async function setProjectSettings(ppro: Premiere, project: Project, args: Json): Promise<Result> {
  const sequence = await project.getActiveSequence();
  if (!sequence) return failure("No active sequence to configure.", "no_active_sequence");
  const settings = await sequence.getSettings();
  if (args.aspectRatio !== undefined || args.quality !== undefined) {
    if (args.width !== undefined || args.height !== undefined) return failure("Explicit width/height cannot be combined with aspectRatio or quality.", "invalid_arguments");
    if (args.aspectRatio !== undefined && args.quality !== undefined) return failure("aspectRatio and quality cannot be combined in this Premiere adapter.", "capability_unavailable");
  }
  const frameRate = args.fps === undefined ? undefined : integer(args.fps, "fps");
  const current = await sequence.getFrameSize();
  if ((args.width === undefined) !== (args.height === undefined)) return failure("width and height must be supplied together for an exact resolution.", "invalid_arguments");
  let width = args.width === undefined ? current.width : integer(args.width, "width");
  let height = args.height === undefined ? current.height : integer(args.height, "height");
  if (args.aspectRatio !== undefined) {
    const ratio = parseRatio(args.aspectRatio);
    const short = Math.min(width, height);
    if (width >= height) { width = Math.round(short * ratio); height = short; }
    else { width = short; height = Math.round(short / ratio); }
  } else if (args.quality !== undefined) {
    const short = ({ "720p": 720, "1080p": 1080, "2K": 1440, "4K": 2160 } as Record<string, number>)[String(args.quality)];
    if (!short) return failure("quality must be 720p, 1080p, 2K, or 4K.", "invalid_arguments");
    const ratio = width / height;
    if (width >= height) { height = short; width = Math.round(short * ratio); }
    else { width = short; height = Math.round(short / ratio); }
  }
  if (!width || !height) return failure("width and height must be positive integers.", "invalid_arguments");
  if (frameRate !== undefined) {
    if (![24, 25, 30, 48, 50, 60].includes(frameRate)) return failure("Only integer frame rates 24, 25, 30, 48, and 60 are supported by this adapter.", "unsupported_setting");
    if (!settings.setVideoFrameRate(ppro.FrameRate.createWithValue(frameRate))) return failure("Premiere rejected the frame rate setting.", "settings_rejected");
  }
  if (width !== current.width || height !== current.height) {
    const rect = new ppro.RectF(); rect.width = width; rect.height = height;
    if (!await settings.setVideoFrameRect(rect)) return failure("Premiere rejected the sequence dimensions.", "settings_rejected");
  }
  if (frameRate === undefined && width === current.width && height === current.height) return failure("Provide fps, width/height, aspectRatio, or quality.", "invalid_arguments");
  let committed = false;
  project.lockedAccess(() => { committed = project.executeTransaction(compound => compound.addAction(sequence.createSetSettingsAction(settings)), "Palmier set project settings"); });
  if (!committed) return failure("Premiere rejected the sequence settings transaction.", "settings_rejected");
  const readbackSettings = await sequence.getSettings();
  const actualFrameSize = await sequence.getFrameSize();
  const actualFps = readbackSettings.getVideoFrameRate().value;
  if (Math.abs(actualFrameSize.width - width) > 0.01 || Math.abs(actualFrameSize.height - height) > 0.01 || frameRate !== undefined && Math.abs(actualFps - frameRate) > 0.001) return failure("Premiere accepted the transaction but readback did not match the requested settings.", "settings_readback_mismatch");
  return { success: true, summary: "Updated and verified sequence settings.", errorCode: null, data: { timelineId: sequence.guid.toString(), fps: actualFps, frameSize: actualFrameSize }, changed: true };
}

async function organizeMedia(ppro: Premiere, project: Project, args: Json): Promise<Result> {
  const allowed = ["createFolders", "moves", "renames"];
  for (const key of Object.keys(args)) if (!allowed.includes(key) && key !== "deletes") throw new Error(`Unknown organize_media field '${key}'.`);
  if (args.deletes !== undefined) return failure("Deletion is intentionally unavailable in this adapter because deleting project media can remove timeline clips.", "capability_unavailable");
  const createFolders = args.createFolders === undefined ? [] : stringArray(args.createFolders, "createFolders");
  const moves = args.moves === undefined ? [] : arrayOfObjects(args.moves, "moves");
  const renames = args.renames === undefined ? [] : arrayOfObjects(args.renames, "renames");
  if (!createFolders.length && !moves.length && !renames.length) throw new Error("Provide createFolders, moves, or renames.");
  const root = await project.getRootItem();
  const items = await projectItems(root, ppro);
  const sequences = await project.getSequences();
  const byId = new Map(items.map(item => [item.getId(), item]));
  const folderByPath = await folderPathIndex(ppro, root);
  const actions: import("@adobe/premierepro").Action[] = [];
  const created: string[] = [];
  for (const rawPath of createFolders) {
    const path = cleanFolderPath(rawPath);
    if (folderByPath.has(path.toLocaleLowerCase())) continue;
    if (path.includes("/")) return failure("Folder creation currently supports top-level bins only; create parent bins first, then retry.", "capability_unavailable");
    actions.push(root.createBinAction(path, true));
    created.push(path);
  }
  for (let i = 0; i < moves.length; i++) {
    const move = moves[i]!;
    if (Object.keys(move).some(k => k !== "items" && k !== "into")) throw new Error(`moves[${i}] contains an unsupported field.`);
    const refs = stringArray(move.items, `moves[${i}].items`);
    const destinationPath = move.into === undefined ? "" : cleanFolderPath(text(move.into, `moves[${i}].into`)).toLocaleLowerCase();
    let destination: FolderItem | undefined = destinationPath ? folderByPath.get(destinationPath) : root;
    if (!destination && destinationPath && created.some(p => p.toLocaleLowerCase() === destinationPath)) return failure("Moving into a bin created in the same call is unsupported because Premiere exposes no pending-bin handle.", "capability_unavailable");
    if (!destination) return failure(`Destination folder '${String(move.into)}' was not found.`, "not_found");
    for (const ref of refs) {
      const item = byId.get(ref);
      const folder = folderByPath.get(cleanFolderPath(ref).toLocaleLowerCase());
      const sequence = sequences.find(s => s.guid.toString() === ref);
      const sourceItem = item ?? folder ?? (sequence ? await sequence.getProjectItem() : undefined);
      if (!sourceItem) return failure(`Library item '${ref}' was not found.`, "not_found");
      const projectItem = "getId" in sourceItem ? sourceItem : ppro.ProjectItem.cast(sourceItem);
      actions.push(projectItem.getParentBin().createMoveItemAction(projectItem, destination));
    }
  }
  for (let i = 0; i < renames.length; i++) {
    const entry = renames[i]!;
    if (Object.keys(entry).some(k => k !== "item" && k !== "name")) throw new Error(`renames[${i}] contains an unsupported field.`);
    const ref = text(entry.item, `renames[${i}].item`); const name = text(entry.name, `renames[${i}].name`);
    const item = byId.get(ref);
    const folder = folderByPath.get(cleanFolderPath(ref).toLocaleLowerCase());
    if (item) actions.push(item.type === ppro.ProjectItem.TYPE_BIN ? ppro.FolderItem.cast(item).createRenameBinAction(name) : item.createSetNameAction(name));
    else if (folder) actions.push(folder.createRenameBinAction(name));
    else {
      const sequence = sequences.find(s => s.guid.toString() === ref);
      if (!sequence) return failure(`Library item '${ref}' was not found.`, "not_found");
      actions.push((await sequence.getProjectItem()).createSetNameAction(name));
    }
  }
  if (actions.length) {
    let committed = false;
    project.lockedAccess(() => { committed = project.executeTransaction(compound => actions.forEach(action => compound.addAction(action)), "Palmier organize media"); });
    if (!committed) return failure("Premiere rejected the media organization transaction.", "transaction_rejected");
  }
  return { success: true, summary: `Organized project media (${created.length} folder(s) created, ${moves.reduce((sum, m) => sum + (Array.isArray(m.items) ? m.items.length : 0), 0)} item(s) moved, ${renames.length} renamed).`, errorCode: null, data: { createdFolders: created, moved: moves.reduce((sum, m) => sum + (Array.isArray(m.items) ? m.items.length : 0), 0), renamed: renames.length }, changed: actions.length > 0 };
}

async function folderPathIndex(ppro: Premiere, root: FolderItem): Promise<Map<string, FolderItem>> {
  const index = new Map<string, FolderItem>();
  const walk = async (folder: FolderItem, parent: string): Promise<void> => {
    for (const item of await folder.getItems()) if (item.type === ppro.ProjectItem.TYPE_BIN) {
      const path = parent ? `${parent}/${item.name}` : item.name;
      const bin = ppro.FolderItem.cast(item);
      index.set(path.toLocaleLowerCase(), bin);
      await walk(bin, path);
    }
  };
  await walk(root, ""); return index;
}

async function projectItems(root: FolderItem, ppro: Premiere): Promise<ProjectItem[]> {
  const found: ProjectItem[] = []; const seen = new Set<string>();
  const walk = async (folder: FolderItem): Promise<void> => {
    for (const item of await folder.getItems()) {
      if (seen.has(item.getId())) continue;
      seen.add(item.getId()); found.push(item);
      if (item.type === ppro.ProjectItem.TYPE_BIN || item.type === ppro.ProjectItem.TYPE_ROOT) await walk(ppro.FolderItem.cast(item));
    }
  };
  await walk(root); return found;
}
function sequenceEntry(sequence: Sequence): Json { return { timelineId: sequence.guid.toString(), name: sequence.name }; }
function object(value: unknown, name: string): Json { if (typeof value !== "object" || value === null || Array.isArray(value)) throw new Error(`${name} must be an object.`); return value as Json; }
function text(value: unknown, name: string): string { if (typeof value !== "string" || !value.trim()) throw new Error(`${name} must be a non-empty string.`); return value.trim(); }
function integer(value: unknown, name: string): number { if (typeof value !== "number" || !Number.isSafeInteger(value) || value < 0) throw new Error(`${name} must be a non-negative integer.`); return value; }
function stringArray(value: unknown, name: string): string[] { if (!Array.isArray(value) || value.length === 0) throw new Error(`${name} must be a non-empty array of strings.`); return value.map((item, i) => text(item, `${name}[${i}]`)); }
function arrayOfObjects(value: unknown, name: string): Json[] { if (!Array.isArray(value) || value.length === 0) throw new Error(`${name} must be a non-empty array of objects.`); return value.map((item, i) => object(item, `${name}[${i}]`)); }
function absoluteWindowsPath(value: unknown, name: string): string { const path = text(value, name); if (!/^(?:[A-Za-z]:\\|\\\\)/.test(path) || /[\u0000-\u001f]/.test(path)) throw new Error(`${name} must be an absolute Windows drive or UNC path.`); return path; }
function cleanFolderPath(value: string): string { const path = value.trim().replace(/\\/g, "/").replace(/^\/+|\/+$/g, ""); if (!path || path.split("/").some(segment => !segment || segment === "." || segment === "..")) throw new Error("Folder path must contain non-empty relative folder names."); return path; }
function parseRatio(value: unknown): number { if (typeof value !== "string") throw new Error("aspectRatio must be a string such as '16:9'."); const match = /^\s*(\d+(?:\.\d+)?)\s*:\s*(\d+(?:\.\d+)?)\s*$/.exec(value); if (!match) throw new Error("aspectRatio must use width:height notation such as '16:9'."); const ratio = Number(match[1]) / Number(match[2]); if (!Number.isFinite(ratio) || ratio <= 0) throw new Error("aspectRatio must be positive."); return ratio; }
function failure(summary: string, errorCode: string): Result { return { success: false, summary, errorCode, data: {}, changed: false }; }
function success(summary: string, data: Json): Result { return { success: true, summary, errorCode: null, data, changed: false }; }
