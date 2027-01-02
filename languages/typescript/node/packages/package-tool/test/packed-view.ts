import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { readFile } from "node:fs/promises";
import { resolve } from "node:path";
import { transform } from "esbuild";
import { JSDOM } from "jsdom";
import type { JsonValue } from "@younics/sunder-sdk";
import type { UiMount, UiReply, UiServices, UiView } from "@younics/sunder-sdk/ui";

const digest = (data: Buffer) => createHash("sha256").update(data).digest("hex");
const value = (body: unknown): UiReply => ({ kind: "value", body: JSON.stringify(body) });

/** Mount the delivered UI objects with a synthetic presentation broker. Calls
 * cross the real generated client, Worker pipe, adapter and service. */
export async function exercisePackedView(root: string, invoke: (method: string, request: JsonValue) => Promise<JsonValue>) {
  const packed = resolve(root, "dist/package");
  const manifest = JSON.parse(await readFile(resolve(packed, "manifest/sunder-package.json"), "utf8"));
  const inventory = await readFile(resolve(packed, "ui/objects.json"));
  assert.equal(digest(inventory), manifest.ui.inventorySha256);
  const { entry, files } = JSON.parse(inventory.toString());
  const assets = new Map<string, Buffer>();
  for (const file of files) {
    const bytes = await readFile(resolve(packed, "ui/objects", file.sha256));
    assert.equal(digest(bytes), file.sha256);
    assert.deepEqual(bytes, await readFile(resolve(root, "bundle", file.path)));
    assets.set(file.path, bytes);
  }
  assert.deepEqual([...assets.keys()], ["view.css", "view.mjs"]);
  const use = manifest.usesContracts[0];
  const view = manifest.ui.views[0];
  assert.equal(view.route, `/${manifest.id}.main`);
  assert.deepEqual(view.access.rpcMethods, [`${manifest.id}.greetings:greetings:greet`]);
  assert.deepEqual(manifest.usesContracts, [{ role: "ui", required: true, contractId: manifest.id + ".greetings",
    contractVersion: "1.0.0", abiSha256: manifest.provides[0].abiSha256, actions: ["discover", "invoke"] }]);
  const provider = { ...manifest.provides[0], packageId: manifest.id, packageVersion: manifest.version, state: 0,
    endpoint: { value: "packed-owner-endpoint" }, activationId: "11223344556677889900aabbccddeeff",
    activationEpoch: 1, sessionGeneration: 1, catalogRevision: 1, faultCode: null };
  const calls: string[] = [];
  let deny = false;
  const services: UiServices = {
    open(body, signal) {
      assert.ok(signal && !signal.aborted);
      const { operation, arguments: args } = JSON.parse(body);
      async function answer(): Promise<UiReply> {
        switch (operation) {
          case "rpc.scope": return value({ id: "host-scope", deadlineUtc: new Date(Date.now() + 30_000).toISOString() });
          case "rpc.close": return value(true);
          case "rpc.discover":
            assert.equal(args.contractId, use.contractId);
            return value({ revision: 1, sequence: 1, resetRequired: false, providers: [provider] });
          case "rpc.watch": return new Promise(done =>
            signal!.addEventListener("abort", () => done({ kind: "end", body: "" }), { once: true }));
          case "rpc.provider":
            assert.deepEqual(args.endpoint, provider.endpoint);
            return value(provider);
          case "rpc.invoke":
            assert.deepEqual(args.endpoint, provider.endpoint);
            assert.equal(`${use.contractId}:${args.serviceId}:${args.methodId}`, view.access.rpcMethods[0]);
            calls.push(args.request.name);
            if (deny) return { kind: "error", body: JSON.stringify({ error: {
              kind: 1, code: "rpc.permission-denied", message: "Denied", dispatchState: 0, retrySafety: 1,
            } }) };
            return value(await invoke(args.methodId, args.request));
          default: assert.fail(operation);
        }
      }
      return { first: answer(), advance: () => assert.fail(operation), supply: () => assert.fail(operation), cancel() {} };
    },
  };
  // jsdom's script evaluator accepts scripts. Wrap the shipped module without
  // resolving imports or compiling the component from the source checkout.
  const script = await transform(assets.get(entry)!, { format: "iife", globalName: "starter", target: "es2023" });
  const dom = new JSDOM('<!doctype html><div id="root"></div>', { runScripts: "outside-only", url: "https://package.invalid/" });
  const window = dom.window;
  const host = window.document.getElementById("root")!;
  const stop = new window.AbortController();
  const rendered = (expected: string) => new Promise<void>((done, reject) => {
    const check = () => {
      if (host.querySelector("output")?.textContent === expected) {
        observer.disconnect(); clearTimeout(timer); done();
      }
    };
    const observer = new window.MutationObserver(check);
    const timer = setTimeout(() => {
      observer.disconnect();
      reject(new Error(`Waiting for '${expected}', got '${host.querySelector("output")?.textContent}'. Calls: ${JSON.stringify(calls)}`));
    }, 10_000);
    observer.observe(host, { childList: true, subtree: true, characterData: true });
    check();
  });
  let mounted: UiView | undefined;
  try {
    const mount = window.eval(script.code + "\nstarter.mount") as UiMount;
    mounted = await mount({ root: host, viewId: view.viewId, theme: "dark", services, signal: stop.signal,
      localDesktop: false, layout: { width: 800, height: 600, scale: 1 }, navigation: { open: () => assert.fail() },
      asset: (name: string) => new Blob([new Uint8Array(assets.get(name)!)]), release: (name: string) => assets.delete(name) });
    const greet = (name: string) => rendered(`Hello from ${manifest.name}: ${name}`);
    await greet("Sunder App");
    const input = host.querySelector("input")!;
    const button = host.querySelector("button")!;
    function type(name: string) {
      Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype, "value")!.set!.call(input, name);
      input.dispatchEvent(new window.Event("input", { bubbles: true }));
    }
    const enter = (options = {}) => input.dispatchEvent(new window.KeyboardEvent("keydown", { key: "Enter", bubbles: true, ...options }));
    type("Ignored");
    enter({ repeat: true }); enter({ isComposing: true });
    type("🌻".repeat(257)); enter();
    await rendered("Enter a name of up to 256 characters.");
    assert.equal(input.value, "🌻".repeat(257));
    assert.deepEqual(calls, ["Sunder App"]);
    type("\u0085🌻  Noor \t"); enter(); enter();
    await greet("🌻  Noor");
    deny = true;
    type("Ada"); button.click();
    await rendered("Couldn’t reach the Worker. Check package permissions and try again.");
    assert.equal(input.value, "Ada");
    deny = false;
    button.click(); await greet("Ada");
    type("🌻".repeat(256)); enter(); await greet(input.value);
    type("\u0085"); enter(); await greet("Sunder App");
    assert.deepEqual(calls, ["Sunder App", "🌻  Noor", "Ada", "Ada", "🌻".repeat(256), "Sunder App"]);
    mounted.theme!("light");
    assert.equal(host.querySelector("main")!.style.colorScheme || host.style.colorScheme, "light");
  } finally {
    stop.abort();
    await mounted?.dispose();
    window.close();
  }
  assert.equal(host.childElementCount, 0);
}
