const assert = require('node:assert/strict');
const { canonicalClipId, canonicalTrackId, handleTimelineTool } = require(process.env.TIMELINE_ADAPTER_MODULE || '../dist/timelineAdapter.js');

// Fixture for the public IDs used by clip snapshots and edit requests.
assert.equal(canonicalTrackId('video', 12), 'video-12');
assert.equal(canonicalTrackId('audio', 12), 'audio-12');
assert.equal(canonicalClipId('video', 12, 2, 'item/one', 123456), 'video:12:2:item%2Fone:123456');
assert.equal(canonicalClipId('audio', 12, 2, 'item/one', 123456), 'audio:12:2:item%2Fone:123456');
assert.notEqual(canonicalClipId('video', 12, 2, 'item/one', 123456), canonicalClipId('audio', 12, 2, 'item/one', 123456));
assert.notEqual(canonicalClipId('video', 12, 2, 'item/one', 123456), canonicalClipId('video', 12, 2, 'item/one', 123457));

function clip(start, end, itemId, disabled = false) {
  return {
    getStartTime: async () => ({ ticksNumber: start }), getEndTime: async () => ({ ticksNumber: end }),
    getProjectItem: async () => ({ getId: () => itemId }), isDisabled: async () => disabled,
    createSetDisabledAction: value => ({ op: 'disabled', value }),
    createSetNameAction: value => ({ op: 'name', value }),
    createSetStartAction: value => ({ op: 'start', value }), createSetEndAction: value => ({ op: 'end', value }),
    name: 'clip'
  };
}

function harness(videoClips = []) {
  const actions = [];
  const track = { id: 12, getTrackItems: () => videoClips, createSetNameAction: name => ({ op: 'track-name', name }) };
  const sequence = { getVideoTrackCount: async () => 1, getAudioTrackCount: async () => 0, getVideoTrack: async () => track };
  const project = {
    getActiveSequence: async () => sequence, getRootItem: async () => ({ getItems: async () => [{ getId: () => 'media-1', type: 0 }] }),
    lockedAccess: callback => callback(), executeTransaction: callback => { const compound = { addAction: action => actions.push(action) }; callback(compound); return true; }
  };
  const ppro = {
    Project: { getActiveProject: async () => project }, ProjectItem: { TYPE_BIN: 1 },
    Constants: { TrackItemType: { CLIP: 1 }, MediaType: { ANY: 0 } },
    TickTime: { createWithTicks: value => ({ ticksNumber: Number(value) }) },
    SequenceEditor: { getEditor: () => ({
      createOverwriteItemAction: (item, time, videoIndex, audioIndex) => ({ op: 'overwrite', id: item.getId(), at: time.ticksNumber, videoIndex, audioIndex }),
      createInsertProjectItemAction: (item, time, videoIndex, audioIndex) => ({ op: 'insert', id: item.getId(), at: time.ticksNumber, videoIndex, audioIndex }),
      createRemoveItemsAction: (selection, ripple) => ({ op: 'remove', ids: selection.items, ripple })
    }) },
    TrackItemSelection: { createEmptySelection: callback => callback({ items: [], addItem(item) { this.items.push(item); } }) }
  };
  return { ppro, actions };
}

(async () => {
  {
    const h = harness();
    const result = await handleTimelineTool(h.ppro, 'add_clips', { projectItemIds: ['media-1'], trackType: 'video', trackIndex: 0, atTicks: 900 });
    assert.equal(result.success, true);
    assert.deepEqual(h.actions, [{ op: 'overwrite', id: 'media-1', at: 900, videoIndex: 0, audioIndex: 0 }]);
  }
  {
    const h = harness();
    const result = await handleTimelineTool(h.ppro, 'insert_clips', { projectItemIds: ['media-1', 'media-1'], trackType: 'video', trackIndex: 0, atTicks: 900 });
    assert.equal(result.success, false);
    assert.equal(h.actions.length, 0);
    const upstreamShape = await handleTimelineTool(h.ppro, 'add_clips', { entries: [{ mediaRef: 'media-1', trackIndex: 0, startFrame: 0 }] });
    assert.equal(upstreamShape.success, false);
    assert.equal(h.actions.length, 0);
  }
  {
    const target = clip(0, 100, 'media-1');
    const h = harness([target]);
    const clipId = canonicalClipId('video', 12, 0, 'media-1', 0);
    const changed = await handleTimelineTool(h.ppro, 'set_clip_properties', { clipIds: [clipId], disabled: true });
    assert.equal(changed.changed, true);
    assert.deepEqual(h.actions, [{ op: 'disabled', value: true }]);
    const noop = await handleTimelineTool(h.ppro, 'set_clip_properties', { clipIds: [clipId], startTicks: 0 });
    assert.equal(noop.changed, false);
    const unsupported = await handleTimelineTool(h.ppro, 'set_clip_properties', { clipIds: [clipId], durationFrames: 20 });
    assert.equal(unsupported.success, false);
  }
  {
    const h = harness([clip(0, 100, 'media-1')]);
    const partial = await handleTimelineTool(h.ppro, 'ripple_delete_ranges', { ranges: [{ startTicks: 10, endTicks: 50 }] });
    assert.equal(partial.success, false);
    assert.equal(h.actions.length, 0);
    const empty = await handleTimelineTool(h.ppro, 'ripple_delete_ranges', { ranges: [{ startTicks: 200, endTicks: 300 }] });
    assert.equal(empty.changed, false);
    assert.equal(h.actions.length, 0);
  }
  {
    const h = harness([clip(0, 40, 'a'), clip(60, 100, 'b')]);
    const gap = await handleTimelineTool(h.ppro, 'ripple_delete_ranges', { ranges: [{ startTicks: 0, endTicks: 100 }] });
    assert.equal(gap.success, false);
    assert.equal(h.actions.length, 0);
  }
  {
    const h = harness([clip(0, 50, 'a'), clip(50, 100, 'b')]);
    const exact = await handleTimelineTool(h.ppro, 'ripple_delete_ranges', { ranges: [{ startTicks: 0, endTicks: 100 }] });
    assert.equal(exact.changed, true);
    assert.equal(h.actions.length, 1);
    assert.equal(h.actions[0].op, 'remove');
    assert.equal(h.actions[0].ripple, true);
    assert.equal(h.actions[0].ids.length, 2);
  }
})();
