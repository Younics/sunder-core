import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import test from "node:test";
import Ajv2020 from "ajv/dist/2020";
import { uiInventoryBytes, verifyUiInventory } from "../src/ui-inventory";

const root = resolve(__dirname, "../../../../../../../specs/ui/v1");
const inputs = JSON.parse(readFileSync(resolve(root, "conformance/inputs.json"), "utf8")) as {
  entry: string; sha256: string; files: [string, string][]; invalidExtraPaths: string[];
};
const fixture = readFileSync(resolve(root, "conformance/objects.json"));
const files = inputs.files.map(([path, text]) => [path, Buffer.from(text)] as const);
const digest = (bytes: Buffer) => createHash("sha256").update(bytes).digest("hex");
const objects = new Map(files.map(([, bytes]) => [digest(bytes), bytes]));

test("the Node producer emits the exact .NET inventory and resolves shared bytes once", () => {
  const schema = JSON.parse(readFileSync(resolve(root, "inventory.schema.json"), "utf8"));
  const validate = new Ajv2020({ strict: true }).compile(schema);
  assert.ok(validate(JSON.parse(fixture.toString("utf8"))));
  assert.equal(digest(fixture), inputs.sha256);
  assert.deepEqual(uiInventoryBytes(inputs.entry, files), fixture);
  assert.deepEqual(uiInventoryBytes(inputs.entry, [...files].reverse()), fixture);
  assert.equal(objects.size, 4);
  verifyUiInventory(fixture, objects);
  assert.throws(() => verifyUiInventory(fixture, [...objects, ...objects]));
  const missing = new Map(objects);
  missing.delete(digest(Buffer.alloc(0)));
  assert.throws(() => verifyUiInventory(fixture, missing));
  const wrong = new Map(objects);
  wrong.set(digest(files[0]![1]), Buffer.alloc(files[0]![1].length));
  assert.throws(() => verifyUiInventory(fixture, wrong));
  const extra = new Map(objects);
  extra.set(digest(Buffer.from("extra")), Buffer.from("extra"));
  assert.throws(() => verifyUiInventory(fixture, extra));
  for (const [before, after] of [
    ['"schemaVersion":1', '"schemaVersion":1,"schemaVersion":1'],
    ["sunder.ui.v1", "sunder.ui.v2"], ["package", "remote"],
    ["application/octet-stream", "text/javascript"], ["\n", "\r\n"],
  ] as const) {
    let opened = false;
    function* source() {
      opened = true;
      yield* objects;
    }
    assert.throws(() => verifyUiInventory(Buffer.from(fixture.toString().replace(before, after)), source()));
    assert.equal(opened, false);
  }
});

test("unsafe names, empty entries, invalid sources and aliases fail production", () => {
  for (const path of inputs.invalidExtraPaths) {
    assert.throws(() => uiInventoryBytes(inputs.entry, [...files, [path, Buffer.alloc(0)]]), path);
  }
  for (const entry of ["ui/Z.JS", "ui/app.wasm", "ui/data/empty.dat", "missing.js"]) {
    assert.throws(() => uiInventoryBytes(entry, files));
  }
  assert.throws(() => uiInventoryBytes("x.js", [["x.js", Buffer.alloc(0)]]));
  assert.throws(() => uiInventoryBytes(inputs.entry, [...files, ["bad.js", Buffer.from([255])]]));
  assert.throws(() => uiInventoryBytes(inputs.entry, [...files, ["bad.wasm", Buffer.alloc(8)]]));
  const data = Buffer.from([255]);
  const valid = uiInventoryBytes(inputs.entry, [files[0]!, ["a.dat", data], ["b.dat", data]]);
  const alias = JSON.parse(valid.toString());
  Object.assign(alias.files[1], { path: "b.mjs", mediaType: "text/javascript" });
  assert.throws(() => verifyUiInventory(Buffer.from(JSON.stringify(alias) + "\n"),
    [[digest(data), data], [digest(files[0]![1]), files[0]![1]]]), /UTF-8/);
});

test("decoded inventory bounds count aliases independently", () => {
  const many = Array.from({ length: 511 }, (_, i) => [`file${i}`, Buffer.alloc(0)] as const);
  uiInventoryBytes(inputs.entry, [files[0]!, ...many]);
  assert.throws(() => uiInventoryBytes(inputs.entry, [files[0]!, ...many, ["more", Buffer.alloc(0)]]));
  const large = Buffer.alloc(32 * 1024 * 1024 + 1);
  const full = large.subarray(1);
  const exact = uiInventoryBytes(inputs.entry, [[inputs.entry, full], ["other.js", full]]);
  verifyUiInventory(exact, [[digest(full), full]]);
  const overflow = JSON.parse(exact.toString());
  overflow.files.push({ ...overflow.files[0], path: "third.js" });
  let opened = false;
  function* source() {
    opened = true;
    yield [digest(full), full] as const;
  }
  assert.throws(() => verifyUiInventory(Buffer.from(JSON.stringify(overflow) + "\n"), source()));
  assert.equal(opened, false);
  assert.throws(() => uiInventoryBytes(inputs.entry, [[inputs.entry, large]]));
  assert.throws(() => uiInventoryBytes(inputs.entry, [[inputs.entry, full], ["other.js", full], ["extra", Buffer.alloc(1)]]));
});
