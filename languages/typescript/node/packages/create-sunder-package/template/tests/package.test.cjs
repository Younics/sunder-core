const assert = require("node:assert/strict");
const test = require("node:test");
const { pathToFileURL } = require("node:url");
const { resolve } = require("node:path");
const config = require("../sunder.package.json");

test("the Worker greets the supplied name and respects cancellation", async () => {
  const { greetings } = await import(pathToFileURL(resolve(__dirname, "..", config.services.module)).href);
  const controller = new AbortController();
  const context = { signal: controller.signal };
  for (const name of ["Ada", "🌻  Noor", "🌻".repeat(256)]) {
    assert.equal(await greetings.methods.greet({ name }, context), `Hello from ${config.name}: ${name}`);
  }
  controller.abort();
  await assert.rejects(greetings.methods.greet({ name: "Ada" }, context), { name: "AbortError" });
});
