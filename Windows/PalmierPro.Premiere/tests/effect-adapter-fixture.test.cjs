const assert = require('node:assert/strict');
const { handleEffectTool } = require(process.env.EFFECT_ADAPTER_MODULE || '../dist/effectAdapter.js');
const { canonicalClipId } = require(process.env.TIMELINE_ADAPTER_MODULE || '../dist/timelineAdapter.js');

function makeParam({ timeVarying = false, keyframesSupported = true, value = 0.5 } = {}) {
  return {
    displayName: 'Amount',
    isTimeVarying: () => timeVarying,
    areKeyframesSupported: async () => keyframesSupported,
    getStartValue: async () => ({ value: { value } }),
    createKeyframe: value => ({ value }),
    createSetValueAction: keyframe => ({ op: 'set-param', value: keyframe.value }),
    createSetTimeVaryingAction: enabled => ({ op: 'varying', enabled }),
    createAddKeyframeAction: keyframe => ({ op: 'add-keyframe', value: keyframe.value, ticks: keyframe.position.ticks })
  };
}

function harness(existing = [], additional = []) {
  const actions = [];
  const makeChain = components => ({
    components: [...components], getComponentCount() { return this.components.length; }, getComponentAtIndex(index) { return this.components[index]; },
    createAppendComponentAction(component) { return { op: 'append', component }; }, createRemoveComponentAction(component) { return { op: 'remove', component }; }
  });
  const specs = [{ itemId: 'item-v', start: 500, components: existing }, ...additional];
  const clips = specs.map(spec => ({
    getStartTime: async () => ({ ticksNumber: spec.start }), getProjectItem: async () => ({ getId: () => spec.itemId }),
    getComponentChain: async () => makeChain(spec.components)
  }));
  const track = { id: 5, getTrackItems: () => clips };
  const sequence = { getVideoTrackCount: async () => 1, getAudioTrackCount: async () => 0, getVideoTrack: async () => track };
  const project = {
    getActiveSequence: async () => sequence,
    lockedAccess: callback => callback(),
    executeTransaction: callback => { callback({ addAction: action => actions.push(action) }); return true; }
  };
  const ppro = {
    Project: { getActiveProject: async () => project },
    Constants: { TrackItemType: { CLIP: 1 } },
    TickTime: { createWithTicks: ticks => ({ ticks }) },
    VideoFilterFactory: {
      getMatchNames: async () => ['ADBE Test Effect', 'AE.ADBE Lumetri'],
      getDisplayNames: async () => ['Test Effect', 'Lumetri Color'],
      createComponent: async matchName => ({ matchName })
    }
  };
  const clipIds = specs.map(spec => canonicalClipId('video', 5, 0, spec.itemId, spec.start));
  return { ppro, actions, clipId: clipIds[0], clipIds };
}

(async () => {
  {
    const h = harness();
    const result = await handleEffectTool(h.ppro, 'apply_effect', { clipIds: [h.clipId], effects: [{ type: 'ADBE Test Effect' }] });
    assert.equal(result.success, true);
    assert.equal(h.actions.length, 1);
    assert.equal(h.actions[0].op, 'append');
  }
  {
    const existing = {
      getMatchName: async () => 'ADBE Test Effect', getParamCount: () => 1, getParam: () => makeParam()
    };
    const h = harness([existing]);
    const result = await handleEffectTool(h.ppro, 'apply_effect', { clipIds: [h.clipId], effects: [{ type: 'ADBE Test Effect', params: { Amount: 0.7 } }] });
    assert.equal(result.success, true);
    assert.deepEqual(h.actions, [{ op: 'set-param', value: 0.7 }]);
  }
  {
    const h = harness();
    const result = await handleEffectTool(h.ppro, 'discover_effects', {});
    assert.equal(result.success, true);
    assert.deepEqual(result.data, { matchNames: ['ADBE Test Effect', 'AE.ADBE Lumetri'], displayNames: ['Test Effect', 'Lumetri Color'] });
    assert.equal(h.actions.length, 0);
  }
  {
    const existing = {
      getMatchName: async () => 'ADBE Test Effect', getParamCount: () => 1,
      getParam: () => makeParam({ timeVarying: true })
    };
    const h = harness([existing]);
    const result = await handleEffectTool(h.ppro, 'apply_effect', { clipIds: [h.clipId], effects: [{ type: 'ADBE Test Effect', params: { Amount: 0.7 } }] });
    assert.equal(result.success, false);
    assert.equal(h.actions.length, 0);
  }
  {
    const existing = {
      getMatchName: async () => 'ADBE Test Effect', getParamCount: () => 1,
      getParam: () => makeParam()
    };
    const h = harness([existing]);
    const result = await handleEffectTool(h.ppro, 'set_keyframes', { clipIds: [h.clipId], effectType: 'ADBE Test Effect', paramName: 'Amount', keyframes: [{ timeTicks: '100', value: 0.2 }, { timeTicks: '200', value: 0.8 }] });
    assert.equal(result.success, true);
    assert.deepEqual(h.actions, [
      { op: 'varying', enabled: true },
      { op: 'add-keyframe', value: 0.2, ticks: '100' },
      { op: 'add-keyframe', value: 0.8, ticks: '200' }
    ]);
  }
  {
    const existing = {
      getMatchName: async () => 'ADBE Test Effect', getParamCount: () => 1,
      getParam: () => makeParam({ timeVarying: true })
    };
    const h = harness([existing]);
    const result = await handleEffectTool(h.ppro, 'set_keyframes', { clipIds: [h.clipId], effectType: 'ADBE Test Effect', paramName: 'Amount', keyframes: [{ timeTicks: '100', value: 0.2 }] });
    assert.equal(result.success, false);
    assert.equal(h.actions.length, 0);
  }
  {
    const intrinsic = { getMatchName: async () => 'ADBE Motion', getParamCount: () => 0 };
    const h = harness([intrinsic]);
    const result = await handleEffectTool(h.ppro, 'apply_effect', { clipIds: [h.clipId], remove: ['ADBE Motion'] });
    assert.equal(result.success, false);
    assert.equal(h.actions.length, 0);
  }
  {
    const existing = [0, 1].map(() => ({ getMatchName: async () => 'ADBE Test Effect', getParamCount: () => 0 }));
    const h = harness(existing);
    const result = await handleEffectTool(h.ppro, 'apply_effect', { clipIds: [h.clipId], effects: [{ type: 'ADBE Test Effect' }] });
    assert.equal(result.success, false);
    assert.equal(h.actions.length, 0);
  }
  {
    const h = harness();
    const result = await handleEffectTool(h.ppro, 'apply_effect', { clipIds: [h.clipId], effects: [{ type: 'ADBE Test Effect', params: { Amount: 1 } }] });
    assert.equal(result.success, false);
    assert.equal(h.actions.length, 0);
  }
  {
    const h = harness();
    const result = await handleEffectTool(h.ppro, 'apply_color', { clipIds: [h.clipId], effectType: 'ADBE Test Effect', params: { Amount: 1 } });
    assert.equal(result.success, false);
    assert.equal(result.errorCode, 'invalid_or_rejected_request');
    assert.equal(h.actions.length, 0);
  }
  {
    const lumetri = { getMatchName: async () => 'AE.ADBE Lumetri', getDisplayName: async () => 'Lumetri Color', getParamCount: () => 1, getParam: () => makeParam({ value: 0.25 }) };
    const h = harness([lumetri]);
    const result = await handleEffectTool(h.ppro, 'apply_color', { clipIds: [h.clipId], effectType: 'AE.ADBE Lumetri', params: { Amount: 0.75 } });
    assert.equal(result.success, true);
    assert.deepEqual(h.actions, [{ op: 'set-param', value: 0.75 }]);
  }
  {
    const lumetri = { getMatchName: async () => 'AE.ADBE Lumetri', getDisplayName: async () => 'Lumetri Color', getParamCount: () => 1, getParam: () => makeParam({ value: 0.25 }) };
    const h = harness([lumetri]);
    const result = await handleEffectTool(h.ppro, 'inspect_color', { clipIds: [h.clipId] });
    assert.equal(result.success, true);
    assert.deepEqual(result.data.clips[0].components[0], { matchName: 'AE.ADBE Lumetri', displayName: 'Lumetri Color', params: [{ name: 'Amount', animated: false, keyframesSupported: true, valueType: 'number', value: 0.25 }] });
    assert.equal(h.actions.length, 0);
  }
  {
    const source = { getMatchName: async () => 'ADBE Test Effect', getDisplayName: async () => 'Test Effect', getParamCount: () => 1, getParam: () => makeParam({ value: 0.35 }) };
    const target = { getMatchName: async () => 'ADBE Test Effect', getDisplayName: async () => 'Test Effect', getParamCount: () => 1, getParam: () => makeParam({ value: 0.1 }) };
    const h = harness([source], [{ itemId: 'item-target', start: 900, components: [target] }]);
    const result = await handleEffectTool(h.ppro, 'copy_clip_settings', { sourceClipId: h.clipIds[0], targetClipIds: [h.clipIds[1]], components: [{ type: 'ADBE Test Effect', params: ['Amount'] }] });
    assert.equal(result.success, true);
    assert.deepEqual(h.actions, [{ op: 'set-param', value: 0.35 }]);
  }
  {
    const source = { getMatchName: async () => 'ADBE Test Effect', getDisplayName: async () => 'Test Effect', getParamCount: () => 1, getParam: () => makeParam({ value: 0.35 }) };
    const target = { getMatchName: async () => 'ADBE Test Effect', getDisplayName: async () => 'Test Effect', getParamCount: () => 1, getParam: () => makeParam({ timeVarying: true }) };
    const h = harness([source], [{ itemId: 'item-target', start: 900, components: [target] }]);
    const result = await handleEffectTool(h.ppro, 'copy_clip_settings', { sourceClipId: h.clipIds[0], targetClipIds: [h.clipIds[1]], components: [{ type: 'ADBE Test Effect', params: ['Amount'] }] });
    assert.equal(result.success, false);
    assert.equal(h.actions.length, 0);
  }
  {
    const source = { getMatchName: async () => 'ADBE Test Effect', getDisplayName: async () => 'Test Effect', getParamCount: () => 1, getParam: () => makeParam({ value: 0.35 }) };
    const target = { getMatchName: async () => 'ADBE Test Effect', getDisplayName: async () => 'Test Effect', getParamCount: () => 1, getParam: () => makeParam({ value: 0.35 }) };
    const h = harness([source], [{ itemId: 'item-target', start: 900, components: [target] }]);
    const result = await handleEffectTool(h.ppro, 'copy_clip_settings', { sourceClipId: h.clipIds[0], targetClipIds: [h.clipIds[1]], components: [{ type: 'ADBE Test Effect', params: ['Amount'] }] });
    assert.equal(result.success, true);
    assert.equal(result.changed, false);
    assert.equal(h.actions.length, 0);
  }
})();
