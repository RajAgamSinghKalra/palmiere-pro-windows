const assert = require("node:assert/strict");
const { handleTranscriptTool } = require("../dist/transcriptAdapter.js");

async function run() {
  let ready = false;
  let transcriptionCalls = 0;
  const media = { type: 1, name: "Dialogue", getId: () => "dialogue" };
  const project = { getRootItem: async () => ({ getItems: async () => [media] }) };
  const host = {
    Project: { getActiveProject: async () => project }, ProjectItem: { TYPE_BIN: 2 }, ClipProjectItem: { cast: value => value },
    Transcript: {
      hasTranscript: () => ready, querySupportedLanguages: () => [{ displayString: "English", languageCode: "en-US", locale: "en-US" }],
      exportToJSON: async () => JSON.stringify({ segments: [{ text: "A test line" }] }),
      transcribeClipProjectItem: async (source, options) => { assert.equal(source, media); assert.equal(options.language, "en-US"); transcriptionCalls++; ready = true; return true; }
    }
  };
  assert.equal((await handleTranscriptTool(host, "get_transcript", { mediaRef: "dialogue" })).errorCode, "transcript_unavailable");
  assert.equal((await handleTranscriptTool(host, "get_transcript", { mediaRef: "dialogue", transcribe: true, language: "invalid" })).errorCode, "invalid_arguments");
  assert.equal(transcriptionCalls, 0);
  const result = await handleTranscriptTool(host, "get_transcript", { mediaRef: "dialogue", transcribe: true, language: "en-US" });
  assert.equal(result.success, true);
  assert.equal(result.changed, true);
  assert.equal(result.data.transcript.segments[0].text, "A test line");
  assert.equal(result.data.timeDomain, "source");
  assert.equal((await handleTranscriptTool(host, "get_transcript", { mediaRef: "dialogue" })).changed, false);
  assert.equal((await handleTranscriptTool(host, "get_transcript", { mediaRef: "dialogue", startFrame: 10 })).errorCode, "capability_unavailable");
  assert.equal(transcriptionCalls, 1);
  console.log("transcript adapter source retrieval and explicit transcription fixtures passed");
}

run().catch(error => { console.error(error); process.exitCode = 1; });
