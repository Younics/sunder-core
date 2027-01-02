const assert = require("node:assert/strict");
const { readFile } = require("node:fs/promises");
const test = require("node:test");

test("the compiled panel needs no imports and reflects the pending request", async () => {
  const { panelLabels } = await import("../src/views/labels.mjs");
  const data = await readFile("bundle/panel.wasm");
  const module = await WebAssembly.compile(data);
  assert.deepEqual(WebAssembly.Module.imports(module), []);
  const { memory } = new WebAssembly.Instance(module).exports;
  assert.equal(memory.buffer.byteLength, 65536);
  assert.throws(() => memory.grow(1), RangeError);
  const panel = await panelLabels(data.buffer.slice(data.byteOffset, data.byteOffset + data.byteLength));
  assert.equal(panel.heading, "Worker reply");
  assert.equal(panel.placeholder, "Sunder App");
  assert.equal(panel.action(false), "Say hello");
  assert.equal(panel.action(true), "Sending…");
});
