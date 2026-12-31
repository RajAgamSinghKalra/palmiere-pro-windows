const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");
const { webcrypto } = require("node:crypto");

const script = fs.readFileSync(require.resolve("../dist/index.js"), "utf8");

function loadPanel(premiereVersion, uxpVersion) {
  const events = [];
  const logs = [];
  const element = {
    value: "",
    textContent: "",
    classList: { toggle() {} },
    addEventListener: event => events.push(event)
  };
  const context = vm.createContext({
    exports: {},
    require(name) {
      if (name === "premierepro") return { Application: { version: premiereVersion } };
      if (name === "uxp") return { host: { version: uxpVersion } };
      if (name === "fs") return { writeFile: async () => 0, readdir: async () => [], unlink: async () => {} };
      if (name === "./markerAdapter") return require("../dist/markerAdapter.js");
      if (name === "./projectAdapter") return require("../dist/projectAdapter.js");
      if (name === "./timelineAdapter") return require("../dist/timelineAdapter.js");
      if (name === "./captureAdapter") return require("../dist/captureAdapter.js");
      if (name === "./transcriptAdapter") return require("../dist/transcriptAdapter.js");
      if (name === "./exportAdapter") return require("../dist/exportAdapter.js");
      if (name === "./effectAdapter") return require("../dist/effectAdapter.js");
      if (name === "./advancedAdapter") return require("../dist/advancedAdapter.js");
      throw new Error(`Unexpected module: ${name}`);
    },
    document: { getElementById: () => element },
    localStorage: { getItem: () => null, setItem() {} },
    window: { setTimeout, clearTimeout },
    console: { log: value => logs.push(value), warn: value => logs.push(value), error: value => logs.push(value) },
    crypto: webcrypto,
    WebSocket: { OPEN: 1, CLOSING: 2 },
    setTimeout,
    clearTimeout
  });
  vm.runInContext(script, context);
  return {
    events,
    logs,
    host: vm.runInContext("hostCapabilities()", context)
  };
}

const fallback = loadPanel(undefined, "26.3.0");
assert.equal(fallback.host.version, "26.3.0");
assert.equal(fallback.host.adapter, "uxp-26.3");
assert.equal(fallback.events.filter(event => event === "click").length, 2);
assert.ok(fallback.logs.some(line => line.includes('"event":"host.version_fallback"')));

const unavailable = loadPanel(undefined, undefined);
assert.equal(unavailable.host.version, "Unknown");
assert.equal(unavailable.host.adapter, "uxp-compatible");
assert.ok(unavailable.logs.some(line => line.includes('"event":"host.version_unavailable"')));

const declared = loadPanel("25.6.1", "26.3.0");
assert.equal(declared.host.version, "25.6.1");
assert.equal(declared.host.adapter, "uxp-25.6-compat");

console.log("panel bootstrap and host version regression tests passed");
