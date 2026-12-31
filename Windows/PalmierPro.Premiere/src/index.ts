import { handleMarkerTool, readSequenceMarkers } from "./markerAdapter";
import { canonicalClipId, canonicalTrackId, handleTimelineTool } from "./timelineAdapter";
import { handleProjectTool } from "./projectAdapter";
import { handleCaptureTool } from "./captureAdapter";
import { handleTranscriptTool } from "./transcriptAdapter";
import { handleExportTool } from "./exportAdapter";
import { handleEffectTool } from "./effectAdapter";
import { handleAdvancedTool } from "./advancedAdapter";

type Action = import("@adobe/premierepro").Action;
type AudioTrack = import("@adobe/premierepro").AudioTrack;
type premierepro = import("@adobe/premierepro").premierepro;
type Project = import("@adobe/premierepro").Project;
type Sequence = import("@adobe/premierepro").Sequence;
type VideoTrack = import("@adobe/premierepro").VideoTrack;

declare const require: (name: string) => unknown;

const ppro = require("premierepro") as premierepro;
const uxp = require("uxp") as { host?: { version?: unknown } };
const bridgeUrl = "ws://localhost:19790/bridge";
const uxpFs = require("fs") as {
  writeFile(path: string, data: string, options: { flag: string; encoding: string }): Promise<number>;
  readdir(path: string): Promise<string[]>;
  unlink(path: string): Promise<void>;
};
const panelLogPrefix = "palmier-panel-";
const panelLogRetention = 7;
const capabilities = [
  "context.live",
  "timeline.read",
  "timeline.set_playhead",
  "timeline.rename_track",
  "timeline.validate",
  "premiere.undo_transactions",
  "manage_markers", "capture_frame", "manage_project", "get_media", "inspect_media", "search_media", "import_media", "organize_media",
  "create_timeline", "set_active_timeline", "set_project_settings", "manage_tracks", "add_clips",
  "insert_clips", "remove_clips", "set_clip_properties", "ripple_delete_ranges", "get_transcript",
  "export_project", "apply_effect", "discover_effects", "set_keyframes", "get_multicam", "add_texts", "inspect_timeline",
  "copy_clip_settings", "apply_color", "inspect_color"
];

type JsonObject = Record<string, unknown>;

type BridgeCommand = {
  type: string;
  id: string;
  baseRevision: number;
  payload: JsonObject;
};

type TimelineOperation = {
  type: string;
  arguments: JsonObject;
};

type PreparedActionOperation = {
  operation: TimelineOperation;
  track: VideoTrack | AudioTrack;
};

const readOnlyCompatibilityTools = new Set([
  "get_timeline", "inspect_timeline", "get_media", "inspect_media", "search_media",
  "get_multicam", "get_transcript", "detect_beats", "inspect_color", "list_models", "discover_effects"
]);

type ClipDigest = {
  id: string;
  mediaRef: string;
  name: string;
  startTicks: number;
  endTicks: number;
  inTicks: number;
  outTicks: number;
  selected: boolean;
  speed: number;
};

type TrackDigest = {
  id: string;
  index: number;
  type: "video" | "audio";
  name: string;
  clips: ClipDigest[];
};

type Snapshot = {
  host: JsonObject;
  timeline: JsonObject | null;
  capabilities: string[];
};

let socket: WebSocket | null = null;
let revision = 0;
let lastPlayhead = 0;
let movementSamples = 0;
let pollTimer: number | undefined;
let scanTimer: number | undefined;
let observedSequence: Sequence | null = null;
let observedProject: Project | null = null;
let connectionId: string | null = null;
let logQueue: Promise<void> = Promise.resolve();
let hostQueue: Promise<void> = Promise.resolve();
let lastSnapshot: Snapshot | null = null;
let lastFullScan = 0;
let pendingContextAcks = 0;
let hasRevisionAck = false;
const observedTracks: Array<{ track: VideoTrack | AudioTrack; event: string }> = [];

const connection = element<HTMLSpanElement>("connection");
const tokenInput = element<HTMLInputElement>("token");
const projectLabel = element<HTMLElement>("project");
const sequenceLabel = element<HTMLElement>("sequence");
const playheadLabel = element<HTMLElement>("playhead");
const revisionLabel = element<HTMLElement>("revision");
const messageLabel = element<HTMLElement>("message");

tokenInput.value = localStorage.getItem("palmierPairingToken") ?? "";
element<HTMLButtonElement>("connect").addEventListener("click", () => void connect());
element<HTMLButtonElement>("disconnect").addEventListener("click", disconnect);
logEvent("info", "panel.initialized", { hasSavedToken: tokenInput.value.length > 0 });
void prunePanelLogs();

function element<T extends HTMLElement>(id: string): T {
  const value = document.getElementById(id);
  if (!value) throw new Error(`Missing UI element: ${id}`);
  return value as T;
}

async function connect(): Promise<void> {
  disconnect();
  const token = tokenInput.value.trim();
  const correlationId = createCorrelationId();
  connectionId = correlationId;
  if (!/^[0-9a-f]{64}$/i.test(token)) {
    logEvent("warning", "connection.token_invalid_format", { correlationId, tokenLength: token.length });
    setMessageWithReference("Enter the 64-character pairing token from the Windows service.", correlationId);
    return;
  }

  localStorage.setItem("palmierPairingToken", token);
  setConnectionState("Connecting");
  setMessageWithReference("Opening the localhost bridge…", correlationId);
  logEvent("info", "connection.requested", { correlationId, bridgeUrl, tokenLength: token.length });

  let attempt: WebSocket;
  try {
    attempt = new WebSocket(`${bridgeUrl}?correlationId=${correlationId}`, ["palmier.v1", token]);
    socket = attempt;
  } catch (error) {
    setConnectionState("Offline");
    logEvent("error", "connection.constructor_failed", { correlationId, error: errorMessage(error) });
    setMessageWithReference(`Could not open the localhost bridge: ${errorMessage(error)}`, correlationId);
    return;
  }

  attempt.addEventListener("open", async () => {
    if (socket !== attempt) return;
    setConnected(true);
    logEvent("info", "connection.opened", { correlationId });
    enqueueHostWork(attempt, async () => {
      await sendSnapshot("hello");
      await registerEvents();
      if (socket === attempt) schedulePoll(125);
    });
  });
  attempt.addEventListener("message", event => {
    if (socket !== attempt) return;
    const raw = String(event.data);
    try {
      const message = JSON.parse(raw) as BridgeCommand;
      if (message.type === "context.ack" && Number.isSafeInteger(message.payload?.revision)) {
        revision = message.payload.revision as number;
        hasRevisionAck = true;
        pendingContextAcks = Math.max(0, pendingContextAcks - 1);
        revisionLabel.textContent = String(revision);
        return;
      }
    } catch { /* Command parsing reports malformed messages. */ }
    enqueueHostWork(attempt, () => receiveCommand(raw));
  });
  attempt.addEventListener("close", event => {
    if (socket !== attempt) return;
    socket = null;
    setConnected(false);
    stopPolling();
    unregisterEvents();
    logEvent(event.wasClean ? "info" : "warning", "connection.closed", {
      correlationId, code: event.code, reason: event.reason, wasClean: event.wasClean
    });
    if (event.code === 1008) {
      setMessageWithReference("Pairing token rejected. Copy a new token from the running service.", correlationId);
    } else if (!event.wasClean) {
      setMessageWithReference("The bridge connection closed unexpectedly. Restart the service and connect again.", correlationId);
    }
  });
  attempt.addEventListener("error", () => {
    logEvent("error", "connection.socket_error", { correlationId });
    setMessageWithReference("Could not connect to the localhost bridge.", correlationId);
  });
}

function disconnect(): void {
  stopPolling();
  unregisterEvents();
  if (socket && socket.readyState < WebSocket.CLOSING) socket.close(1000, "Panel disconnected");
  socket = null;
  connectionId = null;
  revision = 0;
  revisionLabel.textContent = "0";
  lastSnapshot = null;
  pendingContextAcks = 0;
  hasRevisionAck = false;
  lastFullScan = 0;
  lastPlayhead = 0;
  movementSamples = 0;
  setConnected(false);
}

function enqueueHostWork(connection: WebSocket, work: () => Promise<void>): void {
  hostQueue = hostQueue.then(async () => {
    if (socket === connection && isOpen()) await work();
  }).catch(error => {
    logEvent("error", "host.work_failed", { correlationId: connectionId, error: errorMessage(error) });
    setMessage(`Premiere operation failed: ${errorMessage(error)}`);
  });
}

async function captureSnapshot(): Promise<Snapshot> {
  const project = await ppro.Project.getActiveProject();
  if (!project) {
    projectLabel.textContent = "None";
    sequenceLabel.textContent = "None";
    playheadLabel.textContent = "0";
    lastPlayhead = 0;
    return {
      host: hostCapabilities(),
      timeline: null,
      capabilities
    };
  }

  const sequence = await project.getActiveSequence();
  if (!sequence) {
    projectLabel.textContent = project.name;
    sequenceLabel.textContent = "None";
    playheadLabel.textContent = "0";
    lastPlayhead = 0;
    return {
      host: hostCapabilities(),
      timeline: {
        projectId: project.guid.toString(),
        projectName: project.name,
        sequenceId: null,
        sequenceName: null,
        playheadTicks: 0,
        isPlaying: false,
        selection: [],
        timelineDigest: { tracks: [] }
      },
      capabilities
    };
  }

  const [position, tracks, timebase, frameSize, endTime] = await Promise.all([
    sequence.getPlayerPosition(),
    readTracks(sequence),
    sequence.getTimebase(),
    sequence.getFrameSize(),
    sequence.getEndTime()
  ]);
  let markers: JsonObject[] = [];
  let markerReadError: string | undefined;
  try { markers = await readSequenceMarkers(ppro, sequence); }
  catch (error) { markerReadError = errorMessage(error); }
  lastPlayhead = position.ticksNumber;
  projectLabel.textContent = project.name;
  sequenceLabel.textContent = sequence.name;
  playheadLabel.textContent = formatTicks(position.ticksNumber);

  return {
    host: hostCapabilities(),
    timeline: {
      projectId: project.guid.toString(),
      projectName: project.name,
      sequenceId: sequence.guid.toString(),
      sequenceName: sequence.name,
      playheadTicks: position.ticksNumber,
      isPlaying: false,
      selection: tracks.flatMap(track => track.clips.filter(clip => clip.selected).map(clip => ({
        id: clip.id, name: clip.name, mediaRef: clip.mediaRef, trackId: track.id,
        trackIndex: track.index, trackType: track.type, startTicks: clip.startTicks, endTicks: clip.endTicks
      }))),
      timelineDigest: {
        tracks, markers, ticksPerFrame: Number(timebase), width: frameSize.width, height: frameSize.height,
        endTicks: endTime.ticksNumber, ...(markerReadError ? { markerReadError } : {})
      }
    },
    capabilities
  };
}

function hostCapabilities(): JsonObject {
  const premiereVersion = (ppro as unknown as { Application?: { version?: unknown } }).Application?.version;
  const uxpHostVersion = uxp.host?.version;
  const version = firstNonemptyString(premiereVersion, uxpHostVersion) ?? "Unknown";
  if (!firstNonemptyString(premiereVersion) && version !== "Unknown") {
    logEvent("warning", "host.version_fallback", {
      correlationId: connectionId,
      source: "uxp.host.version",
      version
    });
  } else if (version === "Unknown") {
    logEvent("warning", "host.version_unavailable", {
      correlationId: connectionId,
      premiereVersionType: typeof premiereVersion,
      uxpHostVersionType: typeof uxpHostVersion
    });
  }
  return {
    host: "Adobe Premiere Pro",
    version,
    os: "Windows",
    adapter: version.startsWith("25.") ? "uxp-25.6-compat" : version.startsWith("26.") ? "uxp-26.3" : "uxp-compatible",
    features: capabilities
  };
}

async function readTracks(sequence: Sequence): Promise<TrackDigest[]> {
  const tracks: TrackDigest[] = [];
  const [videoCount, audioCount] = await Promise.all([
    sequence.getVideoTrackCount(),
    sequence.getAudioTrackCount()
  ]);

  for (const type of ["video", "audio"] as const) {
    const count = type === "video" ? videoCount : audioCount;
    for (let index = 0; index < count; index += 1) {
      const track = type === "video" ? await sequence.getVideoTrack(index) : await sequence.getAudioTrack(index);
      const clips: ClipDigest[] = [];
      for (const clip of track.getTrackItems(ppro.Constants.TrackItemType.CLIP, false)) {
        const [name, start, end, inPoint, outPoint, selected, speed, item] = await Promise.all([
          clip.getName(), clip.getStartTime(), clip.getEndTime(), clip.getInPoint(), clip.getOutPoint(),
          clip.getIsSelected(), clip.getSpeed(), clip.getProjectItem()
        ]);
        clips.push({
          id: canonicalClipId(type, track.id, index, item.getId(), start.ticksNumber), mediaRef: item.getId(), name,
          startTicks: start.ticksNumber, endTicks: end.ticksNumber, inTicks: inPoint.ticksNumber,
          outTicks: outPoint.ticksNumber, selected, speed
        });
      }
      tracks.push({ id: canonicalTrackId(type, track.id), index, type, name: track.name, clips });
    }
  }
  return tracks;
}

async function sendSnapshot(type = "context.snapshot"): Promise<void> {
  const connection = socket;
  if (!connection || !isOpen()) return;
  try {
    const payload = await captureSnapshot();
    if (socket !== connection || !isOpen()) return;
    lastFullScan = Date.now();
    if (type !== "hello" && JSON.stringify(payload) === JSON.stringify(lastSnapshot)) {
      send({ type: "context.heartbeat", id: null, baseRevision: revision, payload: {} });
      return;
    }
    lastSnapshot = payload;
    pendingContextAcks += 1;
    send({ type, id: null, baseRevision: revision, payload });
    logEvent("info", "snapshot.sent", { correlationId: connectionId, type, revision });
    setMessage("Live Premiere context is available to localhost MCP clients.");
  } catch (error) {
    logEvent("error", "snapshot.failed", { correlationId: connectionId, type, error: errorMessage(error) });
    setMessage(`Context read failed: ${errorMessage(error)}`);
  }
}

async function pollPlayhead(): Promise<void> {
  const connection = socket;
  if (!connection || !isOpen()) return;
  let delay = 1000;
  try {
    const project = await ppro.Project.getActiveProject();
    const sequence = project ? await project.getActiveSequence() : null;
    if (socket !== connection) return;
    const timeline = lastSnapshot?.timeline;
    const projectId = project?.guid.toString() ?? null;
    const sequenceId = sequence?.guid.toString() ?? null;
    const changedContext = (timeline?.projectId ?? null) !== projectId || (timeline?.sequenceId ?? null) !== sequenceId;
    const changedObservers = (observedProject?.guid.toString() ?? null) !== projectId ||
      (observedSequence?.guid.toString() ?? null) !== sequenceId;
    if (changedContext || !lastSnapshot || Date.now() - lastFullScan >= 5000) {
      await sendSnapshot();
      if (changedObservers) await registerEvents();
      return;
    }
    if (changedObservers) await registerEvents();
    if (sequence) {
      const position = await sequence.getPlayerPosition();
      if (socket !== connection) return;
      const moved = position.ticksNumber !== lastPlayhead;
      movementSamples = moved ? 4 : Math.max(0, movementSamples - 1);
      delay = movementSamples > 0 ? 125 : 1000;
      if (moved) {
        lastPlayhead = position.ticksNumber;
        playheadLabel.textContent = formatTicks(lastPlayhead);
        if (lastSnapshot?.timeline) lastSnapshot.timeline.playheadTicks = lastPlayhead;
        pendingContextAcks += 1;
        send({
          type: "context.delta",
          id: null,
          baseRevision: revision,
          payload: {
            changes: [{ path: "/timeline/playheadTicks", operation: "replace", value: lastPlayhead }],
            invalidatedRanges: [],
            timeline: null
          }
        });
      }
    }
  } catch (error) {
    setMessage(`Playhead read failed: ${errorMessage(error)}`);
  } finally {
    if (socket === connection && isOpen()) schedulePoll(delay);
  }
}

function schedulePoll(delay: number): void {
  if (pollTimer !== undefined) window.clearTimeout(pollTimer);
  const connection = socket;
  if (!connection || !isOpen()) return;
  pollTimer = window.setTimeout(() => enqueueHostWork(connection, pollPlayhead), delay);
}

function stopPolling(): void {
  if (pollTimer !== undefined) window.clearTimeout(pollTimer);
  if (scanTimer !== undefined) window.clearTimeout(scanTimer);
  pollTimer = undefined;
  scanTimer = undefined;
}

function scheduleFullScan(): void {
  if (scanTimer !== undefined) window.clearTimeout(scanTimer);
  const connection = socket;
  if (!connection || !isOpen()) return;
  scanTimer = window.setTimeout(() => enqueueHostWork(connection, () => sendSnapshot()), 75);
}

async function registerEvents(): Promise<void> {
  unregisterEvents();
  const connection = socket;
  try {
    const project = await ppro.Project.getActiveProject();
    const sequence = project ? await project.getActiveSequence() : null;
    if (socket !== connection || !project) return;
    observedProject = project;
    ppro.EventManager.addEventListener(project, ppro.Constants.ProjectEvent.DIRTY, scheduleFullScan);
    ppro.EventManager.addEventListener(project, ppro.Constants.ProjectEvent.PROJECT_ITEM_SELECTION_CHANGED, scheduleFullScan);
    if (!sequence) return;
    observedSequence = sequence;
    ppro.EventManager.addEventListener(sequence, ppro.Constants.SequenceEvent.SELECTION_CHANGED, scheduleFullScan);
    const [videoCount, audioCount] = await Promise.all([sequence.getVideoTrackCount(), sequence.getAudioTrackCount()]);
    for (let index = 0; index < videoCount; index += 1) {
      const track = await sequence.getVideoTrack(index);
      if (socket !== connection) return;
      ppro.EventManager.addEventListener(track, ppro.VideoTrack.EVENT_TRACK_CHANGED, scheduleFullScan);
      observedTracks.push({ track, event: ppro.VideoTrack.EVENT_TRACK_CHANGED });
    }
    for (let index = 0; index < audioCount; index += 1) {
      const track = await sequence.getAudioTrack(index);
      if (socket !== connection) return;
      ppro.EventManager.addEventListener(track, ppro.AudioTrack.EVENT_TRACK_CHANGED, scheduleFullScan);
      observedTracks.push({ track, event: ppro.AudioTrack.EVENT_TRACK_CHANGED });
    }
  } catch (error) {
    setMessage(`Event registration failed: ${errorMessage(error)}`);
  }
}

function unregisterEvents(): void {
  if (observedProject) {
    try { ppro.EventManager.removeEventListener(observedProject, ppro.Constants.ProjectEvent.DIRTY, scheduleFullScan); } catch { }
    try { ppro.EventManager.removeEventListener(observedProject, ppro.Constants.ProjectEvent.PROJECT_ITEM_SELECTION_CHANGED, scheduleFullScan); } catch { }
  }
  if (observedSequence) {
    try { ppro.EventManager.removeEventListener(observedSequence, ppro.Constants.SequenceEvent.SELECTION_CHANGED, scheduleFullScan); } catch { }
  }
  for (const { track, event } of observedTracks.splice(0)) {
    try { ppro.EventManager.removeEventListener(track, event, scheduleFullScan); } catch { }
  }
  observedProject = null;
  observedSequence = null;
}

async function receiveCommand(raw: string): Promise<void> {
  const connection = socket;
  let command: BridgeCommand;
  try { command = JSON.parse(raw) as BridgeCommand; }
  catch {
    logEvent("warning", "command.invalid_json", { correlationId: connectionId, bytes: raw.length });
    return;
  }
  if (!command.id) return;
  const reply = (success: boolean, summary: string, errorCode: string | null, data: JsonObject) => {
    if (socket === connection) respond(command.id, success, summary, errorCode, data);
  };
  logEvent("info", "command.received", { correlationId: command.id, type: command.type, baseRevision: command.baseRevision });

  try {
    const toolArguments = isObject(command.payload?.arguments) ? command.payload.arguments : {};
    const mutating = command.type === "timeline.apply" || command.type === "compatibility.call" &&
      (!readOnlyCompatibilityTools.has(String(command.payload?.tool)) || command.payload?.tool === "get_transcript" && toolArguments.transcribe === true);
    if (mutating) {
      await sendSnapshot();
      if (socket !== connection) return;
      if (hasRevisionAck && (pendingContextAcks > 0 || command.baseRevision !== revision)) {
        reply(false, "Timeline changed since it was read. Read the new context and retry.", "stale_revision", {});
        return;
      }
    }
    if (command.type === "timeline.apply") {
      const result = await applyTimelineOperations(command.payload);
      if (command.payload.dryRun !== true && socket === connection) await sendSnapshot();
      reply(true, result, null, {});
      return;
    }
    if (command.type === "compatibility.call") {
      const result = await compatibilityCall(command.payload);
      if (result.changed && socket === connection) await sendSnapshot();
      reply(result.success, result.summary, result.errorCode, result.data);
      return;
    }
    reply(false, "Unknown bridge command.", "unknown_command", {});
  } catch (error) {
    logEvent("error", "command.failed", { correlationId: command.id, type: command.type, error: errorMessage(error) });
    reply(false, errorMessage(error), "premiere_error", {});
  }
}

async function applyTimelineOperations(payload: JsonObject): Promise<string> {
  const operations = Array.isArray(payload.operations) ? payload.operations as TimelineOperation[] : [];
  if (operations.length === 0 || operations.some(operation => !isObject(operation) || !isObject(operation.arguments))) {
    throw new Error("Supply at least one well-formed timeline operation.");
  }
  const undoLabel = typeof payload.undoLabel === "string" ? payload.undoLabel : "Palmier edit";
  const project = await ppro.Project.getActiveProject();
  const sequence = project ? await project.getActiveSequence() : null;
  if (!project || !sequence) throw new Error("No active Premiere sequence.");

  const playheadOperations = operations.filter(item => item.type === "set_playhead");
  const actionOperations = operations.filter(item => item.type !== "set_playhead");
  if (playheadOperations.length > 1 || playheadOperations.length > 0 && actionOperations.length > 0) {
    throw new Error("Playhead changes must be submitted separately from transactional edits.");
  }
  const ticks = playheadOperations.length === 1 ? requireInteger(playheadOperations[0]?.arguments.ticks, "ticks") : undefined;
  const prepared = await Promise.all(actionOperations.map(operation => prepareAction(sequence, operation)));
  if (payload.dryRun === true) return `Validated ${operations.length} operation(s).`;

  if (ticks !== undefined) {
    const applied = await sequence.setPlayerPosition(ppro.TickTime.createWithTicks(String(ticks)));
    if (!applied) throw new Error("Premiere rejected the playhead position.");
  }
  if (prepared.length > 0) {
    project.lockedAccess(() => {
      const actions: Action[] = prepared.map(createAction);
      const committed = project.executeTransaction(compound => {
        for (const action of actions) compound.addAction(action);
      }, undoLabel);
      if (!committed) throw new Error("Premiere rejected the transaction.");
    });
  }
  return `Applied ${operations.length} operation(s) as ${undoLabel}.`;
}

async function prepareAction(sequence: Sequence, operation: TimelineOperation): Promise<PreparedActionOperation> {
  if (operation.type === "rename_video_track") {
    const track = requireInteger(operation.arguments.trackIndex, "trackIndex");
    requireString(operation.arguments.name, "name");
    if (track >= await sequence.getVideoTrackCount()) throw new Error("Video track index is out of range.");
    return { operation, track: await sequence.getVideoTrack(track) };
  }
  if (operation.type === "rename_audio_track") {
    const track = requireInteger(operation.arguments.trackIndex, "trackIndex");
    requireString(operation.arguments.name, "name");
    if (track >= await sequence.getAudioTrackCount()) throw new Error("Audio track index is out of range.");
    return { operation, track: await sequence.getAudioTrack(track) };
  }
  throw new Error(`Unsupported timeline operation: ${operation.type}`);
}

function createAction(prepared: PreparedActionOperation): Action {
  const name = requireString(prepared.operation.arguments.name, "name");
  return prepared.track.createSetNameAction(name) as Action;
}

async function compatibilityCall(payload: JsonObject): Promise<{ success: boolean; summary: string; errorCode: string | null; data: JsonObject; changed: boolean }> {
  const tool = requireString(payload.tool, "tool");
  const args = isObject(payload.arguments) ? payload.arguments : {};
  const captureResult = await handleCaptureTool(ppro, tool, args);
  if (captureResult) return captureResult;
  const transcriptResult = await handleTranscriptTool(ppro, tool, args);
  if (transcriptResult) return transcriptResult;
  const exportResult = await handleExportTool(ppro, tool, args);
  if (exportResult) return exportResult;
  const effectResult = await handleEffectTool(ppro, tool, args);
  if (effectResult) return effectResult;
  const advancedResult = await handleAdvancedTool(ppro, tool, args);
  if (advancedResult) return advancedResult;
  const markerResult = await handleMarkerTool(ppro, tool, args);
  if (markerResult) return markerResult;
  const projectResult = await handleProjectTool(ppro, tool, args);
  if (projectResult) return projectResult;
  const timelineResult = await handleTimelineTool(ppro, tool, args);
  if (timelineResult) return timelineResult;
  if (tool === "get_timeline") {
    return { success: true, summary: "Current Premiere context.", errorCode: null, data: await captureSnapshot(), changed: false };
  }
  if (tool === "undo") {
    return { success: false, summary: "Use Premiere Undo until the dedicated Undo API adapter is available.", errorCode: "capability_unavailable", data: {}, changed: false };
  }
  return {
    success: false,
    summary: `${tool} is registered but its Premiere capability adapter is not implemented yet.`,
    errorCode: "capability_not_implemented",
    data: {},
    changed: false
  };
}

function respond(id: string, success: boolean, summary: string, errorCode: string | null, data: JsonObject): void {
  send({ type: "command.result", id, baseRevision: revision, payload: { success, summary, errorCode, data } });
}

function send(message: JsonObject): void {
  if (!isOpen()) return;
  socket?.send(JSON.stringify(message));
}

function isOpen(): boolean { return socket?.readyState === WebSocket.OPEN; }

function setConnected(value: boolean): void {
  setConnectionState(value ? "Online" : "Offline");
}

function setConnectionState(value: "Connecting" | "Online" | "Offline"): void {
  connection.textContent = value;
  connection.classList.toggle("online", value === "Online");
}

function setMessage(value: string): void { messageLabel.textContent = value; }
function setMessageWithReference(value: string, correlationId: string): void {
  setMessage(`${value} Reference: ${correlationId.slice(0, 12)}.`);
}
function createCorrelationId(): string {
  const values = new Uint32Array(4);
  crypto.getRandomValues(values);
  return Array.from(values, value => value.toString(16).padStart(8, "0")).join("");
}
function logEvent(level: "info" | "warning" | "error", event: string, fields: JsonObject): void {
  const entry = redact({ timestamp: new Date().toISOString(), level, component: "premiere-panel", event, ...fields });
  const line = JSON.stringify(entry);
  if (level === "error") console.error(line);
  else if (level === "warning") console.warn(line);
  else console.log(line);
  logQueue = logQueue.then(async () => {
    const date = new Date().toISOString().slice(0, 10).replace(/-/g, "");
    await uxpFs.writeFile(`plugin-data:/${panelLogPrefix}${date}.jsonl`, `${line}\n`, { flag: "a", encoding: "utf-8" });
  }).catch(error => console.error(`Panel log write failed: ${errorMessage(error)}`));
}
async function prunePanelLogs(): Promise<void> {
  try {
    const entries = (await uxpFs.readdir("plugin-data:/"))
      .filter(name => name.startsWith(panelLogPrefix) && name.endsWith(".jsonl"))
      .sort()
      .reverse();
    await Promise.all(entries.slice(panelLogRetention).map(name => uxpFs.unlink(`plugin-data:/${name}`)));
  } catch (error) {
    console.warn(`Panel log retention failed: ${errorMessage(error)}`);
  }
}
function redact(value: unknown, key = ""): unknown {
  if (!/^(tokenLength|hasSavedToken)$/i.test(key) && /token|secret|password|authorization|cookie/i.test(key)) return "[REDACTED]";
  if (typeof value === "string") return value.replace(/\b[0-9a-f]{64}\b/gi, "[REDACTED_TOKEN]");
  if (Array.isArray(value)) return value.map(item => redact(item));
  if (isObject(value)) return Object.fromEntries(Object.entries(value).map(([name, item]) => [name, redact(item, name)]));
  return value;
}
function formatTicks(value: number): string { return value.toLocaleString("en-US"); }
function errorMessage(error: unknown): string { return error instanceof Error ? error.message : String(error); }
function firstNonemptyString(...values: unknown[]): string | undefined {
  return values.find(value => typeof value === "string" && value.trim().length > 0)?.toString().trim();
}
function isObject(value: unknown): value is JsonObject { return typeof value === "object" && value !== null && !Array.isArray(value); }
function requireString(value: unknown, name: string): string { if (typeof value !== "string" || !value) throw new Error(`${name} must be a non-empty string.`); return value; }
function requireNumber(value: unknown, name: string): number { if (typeof value !== "number" || !Number.isFinite(value)) throw new Error(`${name} must be a number.`); return value; }
function requireInteger(value: unknown, name: string): number { const number = requireNumber(value, name); if (!Number.isSafeInteger(number) || number < 0) throw new Error(`${name} must be a non-negative safe integer.`); return number; }
