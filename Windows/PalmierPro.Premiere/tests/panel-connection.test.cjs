const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");
const { webcrypto } = require("node:crypto");
const path = require("node:path");

async function run() {
  let activeProject = null;
  let playhead = 0;
  let transactions = 0;
  const messages = [];
  const elements = new Map();
  const track = { id: 101, name: "Video 1", getTrackItems: () => [], createSetNameAction: () => ({}) };
  const sequence = {
    guid: { toString: () => "sequence-1" }, name: "Smoke Sequence",
    getPlayerPosition: async () => ({ ticksNumber: playhead }),
    getVideoTrackCount: async () => 1, getVideoTrack: async () => track, getAudioTrackCount: async () => 0,
    getTimebase: async () => "100", getFrameSize: async () => ({ width: 1920, height: 1080 }),
    getEndTime: async () => ({ ticksNumber: 10000 })
  };
  const project = {
    guid: { toString: () => "project-1" }, name: "Smoke Project", getActiveSequence: async () => sequence,
    lockedAccess: operation => operation(), executeTransaction: () => { transactions++; return true; }
  };
  let connection;
  class FakeSocket {
    static OPEN = 1;
    static CLOSING = 2;
    constructor() { this.readyState = 1; this.listeners = new Map(); connection = this; }
    addEventListener(event, callback) { this.listeners.set(event, callback); }
    emit(event, data = {}) { this.listeners.get(event)?.(data); }
    send(raw) { messages.push(JSON.parse(raw)); }
    close() { this.readyState = 3; }
  }
  const ppro = {
    Application: { version: "26.3.0" }, Project: { getActiveProject: async () => activeProject },
    Markers: { getMarkers: async () => ({ getMarkers: () => [] }) },
    EventManager: { addEventListener() {}, removeEventListener() {} },
    Constants: { TrackItemType: { CLIP: 1 }, ProjectEvent: { DIRTY: "dirty", PROJECT_ITEM_SELECTION_CHANGED: "selection" }, SequenceEvent: { SELECTION_CHANGED: "selection" } },
    VideoTrack: { EVENT_TRACK_CHANGED: "changed" }, AudioTrack: { EVENT_TRACK_CHANGED: "changed" }
  };
  const createContext = () => vm.createContext({
    exports: {}, require(name) {
      if (name === "premierepro") return ppro;
      if (name === "uxp") return { host: { version: "26.3.0" } };
      if (name === "fs") return { writeFile: async () => 0, readdir: async () => [], unlink: async () => {} };
      if (name.startsWith("./")) return require(path.join(__dirname, "../dist", name));
      throw new Error(`Unexpected dependency ${name}`);
    },
    document: { getElementById(id) {
      if (!elements.has(id)) elements.set(id, { value: "", textContent: "", classList: { toggle() {} }, addEventListener() {} });
      return elements.get(id);
    } },
    localStorage: { getItem: () => null, setItem() {} },
    console: { log() {}, warn() {}, error() {} },
    window: { setTimeout: () => 1, clearTimeout() {} }, crypto: webcrypto, WebSocket: FakeSocket
  });
  const context = createContext();
  vm.runInContext(fs.readFileSync(require.resolve("../dist/index.js"), "utf8"), context);
  elements.get("token").value = "a".repeat(64);
  await vm.runInContext("connect()", context);
  connection.emit("open");
  await vm.runInContext("hostQueue", context);
  assert.equal(messages[0].type, "hello");
  assert.equal(messages[0].payload.timeline, null);
  function ack(revision) { connection.emit("message", { data: JSON.stringify({ type: "context.ack", payload: { revision } }) }); }
  ack(10);
  assert.equal(elements.get("revision").textContent, "10");
  activeProject = project;
  await vm.runInContext("pollPlayhead()", context);
  assert.equal(messages.at(-1).type, "context.snapshot");
  assert.equal(messages.at(-1).payload.timeline.sequenceName, "Smoke Sequence");
  ack(11);
  playhead = 800;
  await vm.runInContext("pollPlayhead()", context);
  assert.equal(messages.at(-1).type, "context.delta");
  assert.equal(messages.at(-1).payload.changes[0].value, 800);
  ack(12);
  await vm.runInContext("sendSnapshot()", context);
  assert.equal(messages.at(-1).type, "context.heartbeat");
  assert.equal(messages.at(-1).baseRevision, 12);
  connection.emit("message", { data: JSON.stringify({ type: "timeline.apply", id: "dry-run", baseRevision: 12,
    payload: { dryRun: true, operations: [{ type: "rename_video_track", arguments: { trackIndex: 0, name: "Proof" } }] } }) });
  await vm.runInContext("hostQueue", context);
  assert.equal(messages.at(-1).payload.success, true);
  assert.match(messages.at(-1).payload.summary, /Validated/);
  assert.equal(transactions, 0);
  connection.emit("message", { data: JSON.stringify({ type: "timeline.apply", id: "stale", baseRevision: 11,
    payload: { operations: [{ type: "rename_video_track", arguments: { trackIndex: 0, name: "Proof" } }] } }) });
  await vm.runInContext("hostQueue", context);
  assert.equal(messages.at(-1).payload.errorCode, "stale_revision");
  assert.equal(transactions, 0);

  const bundleContext = createContext();
  vm.runInContext(fs.readFileSync(require.resolve("../dist/panel.js"), "utf8"), bundleContext);
  console.log("panel connection, snapshot, dry-run and bundled bootstrap fixtures passed");
}

run().catch(error => { console.error(error); process.exitCode = 1; });
