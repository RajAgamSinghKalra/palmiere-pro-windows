const assert = require("node:assert/strict");
const { handleCaptureTool } = require("../dist/captureAdapter.js");

async function run() {
  const items = [];
  const exports = [];
  const sequence = {
    guid: { toString: () => "timeline" }, getTimebase: async () => "100",
    getFrameSize: async () => ({ width: 1920, height: 1080 }), getEndTime: async () => ({ ticksNumber: 10000 })
  };
  const project = {
    getActiveSequence: async () => sequence,
    getRootItem: async () => ({ getItems: async () => items }),
    importFiles: async paths => { items.push({ name: "Capture", type: 1, getId: () => "image-1" }); return paths.length === 1; }
  };
  const host = {
    Project: { getActiveProject: async () => project }, ProjectItem: { TYPE_BIN: 2, TYPE_ROOT: 3 },
    TickTime: { createWithTicks: ticks => ({ ticksNumber: Number(ticks) }) },
    Exporter: { exportSequenceFrame: async (...args) => { exports.push(args); return true; } }
  };
  assert.equal((await handleCaptureTool(host, "capture_frame", { sourceSeconds: 1, mediaRef: "clip" })).errorCode, "capability_unavailable");
  assert.equal((await handleCaptureTool(host, "capture_frame", { timelineFrame: 100, capturePath: "C:\\test\\frame.png" })).errorCode, "frame_out_of_range");
  assert.equal(exports.length, 0);
  const result = await handleCaptureTool(host, "capture_frame", { timelineFrame: 10, capturePath: "C:\\test\\frame.png" });
  assert.equal(result.success, true);
  assert.equal(result.data.mediaRef, "image-1");
  assert.equal(result.data.capturedFrom.timelineFrame, 10);
  assert.equal(exports[0][1].ticksNumber, 1000);
  assert.equal(exports[0][2], "C:/test/frame.png");
  assert.equal(exports[0][3], "C:/test/");
  assert.equal(exports[0][4], 1920);
  assert.equal(exports[0][5], 1080);
  console.log("capture adapter frame range, export and import fixtures passed");
}

run().catch(error => { console.error(error); process.exitCode = 1; });
