const assert = require('node:assert/strict');
const { handleExportTool } = require('../dist/exportAdapter.js');

function fixture() {
  const sequence = { name: 'Cut', guid: { toString: () => 'seq-a' } };
  const calls = [];
  let installed = true;
  const manager = {
    get isAMEInstalled() { return installed; },
    async launchEncoder() { calls.push(['launch']); return true; },
    async exportSequence(...args) { calls.push(['exportSequence', ...args]); return true; },
  };
  const project = {
    guid: { toString: () => 'proj-a' },
    async getActiveSequence() { return sequence; },
    async getSequences() { return [sequence]; },
  };
  const ppro = {
    Project: { async getActiveProject() { return project; } },
    EncoderManager: {
      getManager: () => manager,
      async getExportFileExtension(_seq, preset) { calls.push(['extension', preset]); return 'mp4'; },
    },
    ProjectConverter: { async exportAsFinalCutProXML(...args) { calls.push(['fcpxml', ...args]); return true; } },
    Constants: { ExportType: { QUEUE_TO_AME: 7 } },
  };
  return { ppro, project, calls, disableAME() { installed = false; } };
}

(async () => {
  const f = fixture();
  let r = await handleExportTool(f.ppro, 'export_project', { mode: 'video', outputPath: 'C:\\exports\\final.mp4', presetPath: 'C:\\presets\\high.epr' });
  assert.equal(r.success, true);
  assert.equal(r.data.status, 'queued');
  assert.equal(r.data.path, 'C:\\exports\\final.mp4');
  const call = f.calls.at(-1);
  assert.equal(call[0], 'exportSequence');
  assert.equal(call[2], 7);
  assert.equal(call[3], 'C:\\exports\\final.mp4');
  assert.equal(call[4], 'C:\\presets\\high.epr');
  assert.equal(call[5], true);

  assert.equal(await handleExportTool(f.ppro, 'manage_exports', { action: 'list' }), undefined);

  r = await handleExportTool(f.ppro, 'export_project', { mode: 'video', outputPath: 'C:\\exports\\final.mp4', presetPath: 'C:\\presets\\high.epr', codec: 'H.264' });
  assert.equal(r.errorCode, 'capability_unavailable');
  r = await handleExportTool(f.ppro, 'export_project', { mode: 'video', outputPath: 'relative.mp4', presetPath: 'C:\\presets\\high.epr' });
  assert.equal(r.success, false);
  r = await handleExportTool(f.ppro, 'export_project', { mode: 'video', outputPath: 'C:\\exports\\final.mov', presetPath: 'C:\\presets\\high.epr' });
  assert.equal(r.errorCode, 'invalid_arguments');
  r = await handleExportTool(f.ppro, 'export_project', { mode: 'xml', outputPath: 'C:\\exports\\final.xml' });
  assert.equal(r.errorCode, 'capability_unavailable');

  r = await handleExportTool(f.ppro, 'export_project', { mode: 'fcpxml', outputPath: 'C:\\exports\\final.fcpxml' });
  assert.equal(r.data.status, 'completed');

  f.disableAME();
  r = await handleExportTool(f.ppro, 'export_project', { mode: 'video', outputPath: 'C:\\exports\\again.mp4', presetPath: 'C:\\presets\\high.epr' });
  assert.equal(r.errorCode, 'ame_unavailable');
  console.log('export adapter fixtures passed');
})().catch(error => { console.error(error); process.exitCode = 1; });
