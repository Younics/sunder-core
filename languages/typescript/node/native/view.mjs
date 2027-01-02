import { createApiToken } from "../packages/sdk/src/api.ts";
import { createUiContext } from "../packages/sdk/src/ui.ts";
import { greetingPanel } from "../packages/create-sunder-package/template-ui-node/dom/src/views/screen.mjs";
import { createPanel } from "./wasm.mjs";

export async function mount(view) {
  async function read(name, binary = false) {
    try {
      const asset = view.asset(name);
      return binary ? await asset.arrayBuffer() : await asset.text();
    } finally {
      view.release(name);
    }
  }
  const [styles, bytes, source] = await Promise.all([read("view.css"), read("panel.wasm", true), read("bindings.json")]);
  const bindings = JSON.parse(source);
  if (view.viewId !== `${bindings.id}.main`) throw new Error("Unexpected native panel.");
  // Use the ordinary generation-bound SDK owner. It discovers the provider,
  // checks its activation immediately before dispatch and owns the call scope.
  const self = createApiToken(bindings.id, context => (method, request) =>
    context.unary(method.identity, (transport, target, options) =>
      transport.invoke(target, method.service, method.name, request, options), { signal: view.signal }),
    bindings.generation);
  const owner = createUiContext(self, view);
  let bridge;
  try {
    bridge = await createPanel(bytes, bindings.methods, owner.api(self), owner.signal);
    owner.signal.throwIfAborted();
    const panel = greetingPanel(view, bindings, styles, bridge.send, bridge.labels);
    return {
      theme: panel.theme,
      async dispose() {
        panel.remove();
        bridge.dispose();
        await owner.disposeAsync();
      },
    };
  } catch (error) {
    bridge?.dispose();
    await owner.disposeAsync();
    throw error;
  }
}
