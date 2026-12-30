const assert = require("node:assert/strict");
const { handleMarkerTool, readSequenceMarkers } = require("../dist/markerAdapter.js");

async function run() {
  const markers = [];
  let transactions = 0;
  const tick = value => ({ ticksNumber: Number(value) });
  const makeMarker = (name, type, start, duration, comments) => ({
    guid: { toString: () => "marker-1" }, name, type, start, duration, comments, color: 0,
    getName() { return this.name; }, getType() { return this.type; },
    getStart() { return this.start; }, getDuration() { return this.duration; },
    getComments() { return this.comments; }, getColorIndex() { return this.color; },
    createSetNameAction(value) { return () => { this.name = value; }; },
    createSetDurationAction(value) { return () => { this.duration = value; }; },
    createSetCommentsAction(value) { return () => { this.comments = value; }; },
    createSetColorByIndexAction(value) { return () => { this.color = value; }; }
  });
  const collection = {
    getMarkers: () => markers,
    createAddMarkerAction: (...args) => () => markers.push(makeMarker(...args)),
    createMoveMarkerAction: (item, value) => () => { item.start = value; },
    createRemoveMarkerAction: item => () => markers.splice(markers.indexOf(item), 1)
  };
  const sequence = { getTimebase: async () => "100" };
  const project = {
    getActiveSequence: async () => sequence,
    lockedAccess: work => work(),
    executeTransaction(work) {
      const actions = [];
      work({ addAction: action => actions.push(action) });
      transactions++;
      actions.forEach(action => action());
      return true;
    }
  };
  const ppro = {
    Project: { getActiveProject: async () => project }, Markers: { getMarkers: async () => collection },
    Marker: { MARKER_TYPE_COMMENT: "comment" }, TickTime: { createWithTicks: tick }
  };

  assert.equal(await handleMarkerTool(ppro, "get_media", {}), undefined);
  const created = await handleMarkerTool(ppro, "manage_markers", { action: "create", name: "Cut", startFrame: 12, durationFrames: 4, comment: "Check" });
  assert.equal(created.success, true);
  assert.equal(created.data.markers[0].startTicks, 1200);
  assert.equal(created.data.markers[0].durationTicks, 400);
  const id = created.data.markers[0].id;
  const updated = await handleMarkerTool(ppro, "manage_markers", { action: "update", markerId: id, name: "Review", startFrame: 24, colorIndex: 3 });
  assert.equal(updated.success, true);
  assert.equal(updated.data.markers[0].startFrame, 24);
  assert.equal(updated.data.markers[0].colorIndex, 3);
  assert.equal((await readSequenceMarkers(ppro, sequence))[0].name, "Review");
  assert.equal((await handleMarkerTool(ppro, "manage_markers", { action: "update", markerId: id, status: "resolved" })).errorCode, "capability_unavailable");
  await assert.rejects(() => handleMarkerTool(ppro, "manage_markers", { action: "update", markerId: id, name: "Unsafe", colorIndex: 99 }));
  assert.equal(markers[0].name, "Review");
  assert.equal(transactions, 2);
  assert.equal((await handleMarkerTool(ppro, "manage_markers", { action: "delete", markerId: id })).success, true);
  assert.equal(markers.length, 0);
  assert.equal(transactions, 3);
  console.log("marker adapter transaction fixtures passed");
}

run().catch(error => { console.error(error); process.exitCode = 1; });
