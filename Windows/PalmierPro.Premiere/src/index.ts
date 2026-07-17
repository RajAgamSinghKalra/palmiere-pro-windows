type Action = import("@adobe/premierepro").Action;
type AudioTrack = import("@adobe/premierepro").AudioTrack;
type premierepro = import("@adobe/premierepro").premierepro;
type Sequence = import("@adobe/premierepro").Sequence;
type TrackItemSelection = import("@adobe/premierepro").TrackItemSelection;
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
  "timeline.move_selected_clips",
  "premiere.undo_transactions"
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

type ClipDigest = {
  id: string;
  name: string;
  startTicks: number;
  endTicks: number;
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
let connectionId: string | null = null;
let logQueue: Promise<void> = Promise.resolve();
const observedTracks: Array<VideoTrack | AudioTrack> = [];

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
    await sendSnapshot("hello");
    await registerEvents();
    schedulePoll(125);
  });
  attempt.addEventListener("message", event => void receiveCommand(String(event.data)));
  attempt.addEventListener("close", event => {
    if (socket !== attempt) return;
    socket = null;
    setConnected(false);
    stopPolling();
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
  setConnected(false);
}

async function captureSnapshot(): Promise<Snapshot> {
  const project = await ppro.Project.getActiveProject();
  if (!project) {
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

  const [position, selection, tracks] = await Promise.all([
    sequence.getPlayerPosition(),
    sequence.getSelection(),
    readTracks(sequence)
  ]);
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
      selection: await readSelection(selection),
      timelineDigest: { tracks }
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

  for (let index = 0; index < videoCount; index += 1) {
    const track = await sequence.getVideoTrack(index);
    tracks.push({
      id: `video-${track.id}`,
      index,
      type: "video",
      name: track.name,
      clips: await Promise.all(track.getTrackItems(ppro.Constants.TrackItemType.CLIP, false).map(async clip => {
        const [name, start, end, selected, speed, item] = await Promise.all([
          clip.getName(), clip.getStartTime(), clip.getEndTime(), clip.getIsSelected(), clip.getSpeed(), clip.getProjectItem()
        ]);
        return {
          id: `${item.getId()}-${index}-${start.ticksNumber}`,
          name,
          startTicks: start.ticksNumber,
          endTicks: end.ticksNumber,
          selected,
          speed
        };
      }))
    });
  }

  for (let index = 0; index < audioCount; index += 1) {
    const track = await sequence.getAudioTrack(index);
    tracks.push({
      id: `audio-${track.id}`,
      index,
      type: "audio",
      name: track.name,
      clips: await Promise.all(track.getTrackItems(ppro.Constants.TrackItemType.CLIP, false).map(async clip => {
        const [name, start, end, selected, speed, item] = await Promise.all([
          clip.getName(), clip.getStartTime(), clip.getEndTime(), clip.getIsSelected(), clip.getSpeed(), clip.getProjectItem()
        ]);
        return {
          id: `${item.getId()}-${index}-${start.ticksNumber}`,
          name,
          startTicks: start.ticksNumber,
          endTicks: end.ticksNumber,
          selected,
          speed
        };
      }))
    });
  }
  return tracks;
}

async function readSelection(selection: TrackItemSelection): Promise<JsonObject[]> {
  const items = await selection.getTrackItems();
  return Promise.all(items.map(async item => {
    const [name, start, end, trackIndex] = await Promise.all([
      item.getName(), item.getStartTime(), item.getEndTime(), item.getTrackIndex()
    ]);
    return { name, startTicks: start.ticksNumber, endTicks: end.ticksNumber, trackIndex };
  }));
}

async function sendSnapshot(type = "context.snapshot"): Promise<void> {
  if (!isOpen()) return;
  try {
    const payload = await captureSnapshot();
    send({ type, id: null, baseRevision: revision, payload });
    logEvent("info", "snapshot.sent", { correlationId: connectionId, type, revision });
    setMessage("Live Premiere context is available to localhost MCP clients.");
  } catch (error) {
    logEvent("error", "snapshot.failed", { correlationId: connectionId, type, error: errorMessage(error) });
    setMessage(`Context read failed: ${errorMessage(error)}`);
  }
}

async function pollPlayhead(): Promise<void> {
  if (!isOpen()) return;
  let delay = 1000;
  try {
    const project = await ppro.Project.getActiveProject();
    const sequence = project ? await project.getActiveSequence() : null;
    if (sequence) {
      const position = await sequence.getPlayerPosition();
      const moved = position.ticksNumber !== lastPlayhead;
      movementSamples = moved ? 4 : Math.max(0, movementSamples - 1);
      delay = movementSamples > 0 ? 125 : 1000;
      if (moved) {
        lastPlayhead = position.ticksNumber;
        playheadLabel.textContent = formatTicks(lastPlayhead);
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
    schedulePoll(delay);
  }
}

function schedulePoll(delay: number): void {
  if (pollTimer !== undefined) window.clearTimeout(pollTimer);
  pollTimer = window.setTimeout(() => void pollPlayhead(), delay);
}

function stopPolling(): void {
  if (pollTimer !== undefined) window.clearTimeout(pollTimer);
  if (scanTimer !== undefined) window.clearTimeout(scanTimer);
  pollTimer = undefined;
  scanTimer = undefined;
}

function scheduleFullScan(): void {
  if (scanTimer !== undefined) window.clearTimeout(scanTimer);
  scanTimer = window.setTimeout(() => void sendSnapshot(), 75);
}

async function registerEvents(): Promise<void> {
  unregisterEvents();
  try {
    const project = await ppro.Project.getActiveProject();
    const sequence = project ? await project.getActiveSequence() : null;
    if (!project || !sequence) return;
    observedSequence = sequence;
    ppro.EventManager.addEventListener(project, ppro.Constants.ProjectEvent.DIRTY, scheduleFullScan);
    ppro.EventManager.addEventListener(project, ppro.Constants.ProjectEvent.PROJECT_ITEM_SELECTION_CHANGED, scheduleFullScan);
    ppro.EventManager.addEventListener(sequence, ppro.Constants.SequenceEvent.SELECTION_CHANGED, scheduleFullScan);
    const [videoCount, audioCount] = await Promise.all([sequence.getVideoTrackCount(), sequence.getAudioTrackCount()]);
    for (let index = 0; index < videoCount; index += 1) {
      const track = await sequence.getVideoTrack(index); observedTracks.push(track);
      ppro.EventManager.addEventListener(track, ppro.VideoTrack.EVENT_TRACK_CHANGED, scheduleFullScan);
    }
    for (let index = 0; index < audioCount; index += 1) {
      const track = await sequence.getAudioTrack(index); observedTracks.push(track);
      ppro.EventManager.addEventListener(track, ppro.AudioTrack.EVENT_TRACK_CHANGED, scheduleFullScan);
    }
  } catch (error) {
    setMessage(`Event registration failed: ${errorMessage(error)}`);
  }
}

function unregisterEvents(): void {
  if (observedSequence) {
    ppro.EventManager.removeEventListener(observedSequence, ppro.Constants.SequenceEvent.SELECTION_CHANGED, scheduleFullScan);
  }
  for (const track of observedTracks.splice(0)) {
    ppro.EventManager.removeEventListener(track, ppro.VideoTrack.EVENT_TRACK_CHANGED, scheduleFullScan);
    ppro.EventManager.removeEventListener(track, ppro.AudioTrack.EVENT_TRACK_CHANGED, scheduleFullScan);
  }
  observedSequence = null;
}

async function receiveCommand(raw: string): Promise<void> {
  let command: BridgeCommand;
  try { command = JSON.parse(raw) as BridgeCommand; }
  catch {
    logEvent("warning", "command.invalid_json", { correlationId: connectionId, bytes: raw.length });
    return;
  }
  if (!command.id) return;
  logEvent("info", "command.received", { correlationId: command.id, type: command.type, baseRevision: command.baseRevision });

  try {
    if (command.type === "timeline.apply") {
      const result = await applyTimelineOperations(command.payload);
      respond(command.id, true, result, null, {});
      await sendSnapshot();
      return;
    }
    if (command.type === "compatibility.call") {
      const result = await compatibilityCall(command.payload);
      respond(command.id, result.success, result.summary, result.errorCode, result.data);
      if (result.success && result.changed) await sendSnapshot();
      return;
    }
    respond(command.id, false, "Unknown bridge command.", "unknown_command", {});
  } catch (error) {
    logEvent("error", "command.failed", { correlationId: command.id, type: command.type, error: errorMessage(error) });
    respond(command.id, false, errorMessage(error), "premiere_error", {});
  }
}

async function applyTimelineOperations(payload: JsonObject): Promise<string> {
  const operations = Array.isArray(payload.operations) ? payload.operations as TimelineOperation[] : [];
  const undoLabel = typeof payload.undoLabel === "string" ? payload.undoLabel : "Palmier edit";
  const project = await ppro.Project.getActiveProject();
  const sequence = project ? await project.getActiveSequence() : null;
  if (!project || !sequence) throw new Error("No active Premiere sequence.");

  for (const operation of operations.filter(item => item.type === "set_playhead")) {
    const ticks = requireNumber(operation.arguments.ticks, "ticks");
    await sequence.setPlayerPosition(ppro.TickTime.createWithTicks(String(ticks)));
  }

  const actionOperations = operations.filter(item => item.type !== "set_playhead");
  if (actionOperations.length > 0) {
    const prepared = await Promise.all(actionOperations.map(operation => prepareAction(sequence, operation)));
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
    return { operation, track: await sequence.getVideoTrack(track) };
  }
  if (operation.type === "rename_audio_track") {
    const track = requireInteger(operation.arguments.trackIndex, "trackIndex");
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
  if (["get_timeline", "get_media", "get_multicam", "get_transcript", "list_models"].includes(tool)) {
    return { success: true, summary: "Current Premiere context.", errorCode: null, data: await captureSnapshot(), changed: false };
  }
  if (tool === "undo") {
    return { success: false, summary: "Use Premiere Undo until the dedicated Undo API adapter is available.", errorCode: "capability_unavailable", data: {}, changed: false };
  }
  if (tool === "import_media") {
    const paths = Array.isArray(args.paths) ? args.paths.filter(item => typeof item === "string") as string[] : [];
    const project = await ppro.Project.getActiveProject();
    if (!project || paths.length === 0) throw new Error("import_media requires paths and an active project.");
    const success = await project.importFiles(paths, true);
    return { success, summary: success ? `Imported ${paths.length} file(s).` : "Premiere rejected the import.", errorCode: success ? null : "import_failed", data: {}, changed: success };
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
  revision += 1;
  revisionLabel.textContent = String(revision);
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
function requireInteger(value: unknown, name: string): number { const number = requireNumber(value, name); if (!Number.isInteger(number) || number < 0) throw new Error(`${name} must be a non-negative integer.`); return number; }
