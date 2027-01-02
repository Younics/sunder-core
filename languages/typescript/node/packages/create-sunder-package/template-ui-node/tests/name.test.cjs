const assert = require("node:assert/strict");
const test = require("node:test");

test("the view trims whitespace and checks names before calling the Worker", async () => {
  const { greetingName } = await import("../src/views/name.mjs");
  assert.equal(greetingName(" \u0085\u3000"), "Sunder App");
  assert.equal(greetingName("\u0085🌻  Noor \t"), "🌻  Noor");
  assert.equal(greetingName("\ufeff"), "\ufeff");
  assert.equal(greetingName(` ${"🌻".repeat(256)} `), "🌻".repeat(256));
  assert.equal(greetingName("🌻".repeat(257)), null);
  assert.equal(greetingName("x".repeat(257)), null);
  assert.equal(greetingName("\ud800"), null);
});
