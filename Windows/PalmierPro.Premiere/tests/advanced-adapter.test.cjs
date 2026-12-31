const assert = require("node:assert/strict");
const { handleAdvancedTool } = require("../dist/advancedAdapter.js");

async function run() {
  const item = (id, multicam) => ({ getId: () => id, isMulticamClip: async () => multicam });
  const clip = (projectItem, name, start, end) => ({ getProjectItem: async () => projectItem,
    getName: async () => name, getStartTime: async () => ({ ticksNumber: start }), getEndTime: async () => ({ ticksNumber: end }) });
  const multi = item("nested/multi", true);
  const regular = item("regular", false);
  const tracks = [[clip(multi, "Angle sequence", 1000, 5000), clip(regular, "B-roll", 5000, 9000)]];
  const sequence = { getTimebase: async () => "100", getVideoTrackCount: async () => 1,
    getAudioTrackCount: async () => 1,
    getVideoTrack: async index => ({ id: 12, getTrackItems: () => tracks[index] }),
    getAudioTrack: async () => ({ id: 23, getTrackItems: () => [] }) };
  const project = { getActiveSequence: async () => sequence };
  const ppro = { Project: { getActiveProject: async () => project }, ClipProjectItem: { cast: value => value },
    SequenceEditor: { getEditor: () => ({ insertMogrtFromPath(path, at, video, audio) {
      assert.equal(path, "C:\\titles\\lower-third.mogrt");
      assert.equal(at.ticksNumber, 1200);
      assert.equal(video, 0); assert.equal(audio, 0);
      const insertedClip = clip(item("new-mogrt-project-item", false), "Lower Third", 1200, 3200);
      tracks[0].push(insertedClip);
      return [insertedClip];
    } }) },
    TickTime: { createWithTicks: value => ({ ticksNumber: Number(value) }) },
    Constants: { TrackItemType: { CLIP: "clip" } } };
  const result = await handleAdvancedTool(ppro, "get_multicam", {});
  assert.equal(result.success, true);
  assert.deepEqual(result.data.clips.map(row => row.clipId), ["video:12:0:nested%2Fmulti:1000"]);
  assert.equal(result.data.clips[0].startFrame, 10);
  assert.equal(result.changed, false);
  assert.equal((await handleAdvancedTool(ppro, "get_multicam", { clipIds: ["video:12:0:regular:5000"] })).errorCode, "clip_not_multicam");
  assert.equal((await handleAdvancedTool(ppro, "change_cam", { clipId: "x", angle: 1 })).errorCode, "capability_unavailable");
  assert.equal((await handleAdvancedTool(ppro, "add_captions", { subtitleMediaRef: "x" })).errorCode, "capability_unavailable");
  const placed = await handleAdvancedTool(ppro, "add_texts", { templatePath: "C:\\titles\\lower-third.mogrt", atFrame: 12, videoTrackIndex: 0, audioTrackIndex: 0 });
  assert.equal(placed.success, true);
  assert.deepEqual(placed.data.clips.map(row => row.clipId), ["video:12:0:new-mogrt-project-item:1200"]);
  assert.equal(placed.data.clipCount, 1);
  assert.equal((await handleAdvancedTool(ppro, "add_texts", { templatePath: "C:\\titles\\lower-third.mogrt", atFrame: 12, videoTrackIndex: 0, audioTrackIndex: 0, content: "hi" })).errorCode, "unsupported_arguments");
  assert.equal((await handleAdvancedTool(ppro, "add_texts", { templatePath: "lower-third.mogrt", atFrame: 12, videoTrackIndex: 0, audioTrackIndex: 0 })).errorCode, "invalid_arguments");
  console.log("advanced adapter fixtures passed");
}
run().catch(error => { console.error(error); process.exitCode = 1; });
