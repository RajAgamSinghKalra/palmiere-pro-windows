const assert = require('node:assert/strict');
const { handleProjectTool } = require('../dist/projectAdapter.js');

const action = apply => ({ apply });
function fixture() {
  const items = [];
  const root = {
    type: 3, name: 'Root', getId: () => 'root',
    getItems: async () => items,
    createBinAction(name) { return action(() => items.push(makeItem(`folder-${name}`, name, 2))); },
  };
  const frameRate = { value: 30 };
  const settings = {
    getVideoFrameRate: () => frameRate,
    setVideoFrameRate(rate) { frameRate.value = rate.value; return true; },
    async setVideoFrameRect(rect) { sequenceSize.width = rect.width; sequenceSize.height = rect.height; return true; },
  };
  const sequenceSize = { width: 1920, height: 1080 };
  let active = null;
  let cloneCount = 0;
  const sequences = [];
  const sequence = (name = 'Main', id = 'sequence-1') => ({
    name, guid: { toString: () => id },
    async getSettings() { return settings; },
    async getFrameSize() { return { ...sequenceSize }; },
    createSetSettingsAction: () => action(() => {}),
    async getProjectItem() { return { createSetNameAction: next => action(() => { this.name = next; }) }; },
    createCloneAction() { return action(() => sequences.push(sequence(`${this.name} Copy`, `clone-${++cloneCount}`))); },
  });
  active = sequence();
  sequences.push(active);
  let importCounter = 0;
  const project = {
    name: 'Mock', path: 'C:\\Mock.prproj', guid: { toString: () => 'project-1' },
    async getRootItem() { return root; }, async getSequences() { return [...sequences]; }, async getActiveSequence() { return active; },
    async setActiveSequence(value) { active = value; return false; },
    async createSequence(name) { const created = sequence(name, `new-${name}`); sequences.push(created); return created; },
    async save() { return true; },
    async close(options) { assert.equal(options.prompt, true); assert.equal(options.cancel, true); return true; },
    async importFiles(paths) { for (const path of paths) items.push(makeItem(`added-${++importCounter}`, path.split(/[\\/]/).pop(), 1)); return true; },
    lockedAccess(callback) { callback(); },
    executeTransaction(callback) { const c = { addAction(a) { actions.push(a); } }; const actions = []; callback(c); for (const a of actions) a.apply?.(); return true; },
  };
  const ppro = {
    Project: { async getActiveProject() { return project; }, async open(path) { return { ...project, path }; }, async isProject(path) { return path.endsWith('Existing.prproj'); }, async createProject(path) { return { ...project, path, name: path.split(/[\\/]/).pop() }; } },
    ProjectItem: { TYPE_BIN: 2, TYPE_ROOT: 3 },
    ClipProjectItem: { cast(item) { return { async getMediaFilePath() { return `C:\\media\\${item.name}`; }, async isOffline() { return false; }, async isSequence() { return false; }, async getContentType() { return 'video'; } }; } },
    FolderItem: { cast(item) { return item; } },
    FrameRate: { createWithValue(value) { return { value }; } },
    RectF: function RectF() { return { width: 0, height: 0 }; },
    CloseProjectOptions: function CloseProjectOptions() { return { setPromptIfDirty(value) { this.prompt = value; return this; }, setShowCancelButton(value) { this.cancel = value; return this; } }; },
  };
  function makeItem(id, name, type = 1) {
    return { type, name, getId: () => id, createSetNameAction(next) { return action(() => { this.name = next; }); }, getParentBin: () => root };
  }
  return { ppro, project, items, makeItem, sequence };
}

(async () => {
  const f = fixture();
  f.items.push(f.makeItem('m1', 'Harbor.mp4'));
  let r = await handleProjectTool(f.ppro, 'get_media', {});
  assert.equal(r.data.assets[0].mediaRef, 'm1');
  r = await handleProjectTool(f.ppro, 'search_media', { query: 'harbor' });
  assert.equal(r.data.hits[0].mediaRef, 'm1');
  r = await handleProjectTool(f.ppro, 'inspect_media', { mediaRef: 'm1' });
  assert.equal(r.data.path, 'C:\\media\\Harbor.mp4');
  r = await handleProjectTool(f.ppro, 'inspect_media', { mediaRef: 'm1', maxFrames: 4 });
  assert.equal(r.errorCode, 'capability_unavailable');

  r = await handleProjectTool(f.ppro, 'import_media', { paths: ['C:\\media\\one.mp4', 'D:\\in\\two.wav'] });
  assert.deepEqual(r.data.mediaRefs, ['added-1', 'added-2']);
  r = await handleProjectTool(f.ppro, 'import_media', { paths: 'C:\\bad.mp4' });
  assert.equal(r.success, false);
  r = await handleProjectTool(f.ppro, 'import_media', { source: { path: 'relative.mp4' } });
  assert.equal(r.success, false);

  r = await handleProjectTool(f.ppro, 'manage_project', { action: 'open', path: 'C:\\Edit.prproj' });
  assert.equal(r.changed, true);
  r = await handleProjectTool(f.ppro, 'manage_project', { action: 'create', path: 'C:\\Edit.prproj' });
  assert.equal(r.data.path, 'C:\\Edit.prproj');
  r = await handleProjectTool(f.ppro, 'manage_project', { action: 'create', path: 'C:\\Existing.prproj' });
  assert.equal(r.errorCode, 'destination_exists');

  r = await handleProjectTool(f.ppro, 'create_timeline', { name: 'Version 2' });
  assert.equal(r.changed, true);
  assert.equal(r.data.created, true);
  r = await handleProjectTool(f.ppro, 'create_timeline', { from: 'sequence-1', name: 'Duplicated' });
  assert.equal(r.changed, true);
  assert.equal(r.data.timelineId, 'clone-1');
  assert.equal(r.data.name, 'Duplicated');
  assert.equal((await handleProjectTool(f.ppro, 'manage_project', { action: 'save' })).success, true);
  assert.equal((await handleProjectTool(f.ppro, 'manage_project', { action: 'close', projectId: 'other-project' })).errorCode, 'project_not_found');
  assert.equal((await handleProjectTool(f.ppro, 'manage_project', { action: 'close', projectId: 'project-1' })).success, true);
  r = await handleProjectTool(f.ppro, 'set_project_settings', { fps: 24, width: 1280 });
  assert.equal(r.errorCode, 'invalid_arguments');
  r = await handleProjectTool(f.ppro, 'set_project_settings', { fps: 24, width: 1280, height: 720, aspectRatio: '16:9' });
  assert.equal(r.errorCode, 'invalid_arguments');
  r = await handleProjectTool(f.ppro, 'set_project_settings', { fps: 25, aspectRatio: '16:9' });
  assert.equal(r.success, true);
  assert.equal(r.data.fps, 25);
  assert.deepEqual(r.data.frameSize, { width: 1920, height: 1080 });

  r = await handleProjectTool(f.ppro, 'organize_media', { renames: [{ item: 'm1', name: 'Harbor renamed' }] });
  assert.equal(r.success, true);
  assert.equal(f.items[0].name, 'Harbor renamed');
  r = await handleProjectTool(f.ppro, 'organize_media', { deletes: ['m1'] });
  assert.equal(r.errorCode, 'capability_unavailable');
  console.log('project adapter fixtures passed');
})().catch(error => { console.error(error); process.exitCode = 1; });
