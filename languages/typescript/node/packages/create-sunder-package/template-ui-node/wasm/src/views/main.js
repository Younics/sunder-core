// @ts-check
import { Self } from "#sunder/api";
import { createUiContext } from "@younics/sunder-sdk/ui";
import { id, name as displayName } from "../../sunder.package.json";
import { panelLabels } from "./labels.mjs";
import { greetingPanel } from "./screen.mjs";

/** @type {import("@younics/sunder-sdk/ui").UiMount} */
export const mount = async view => {
  const [styles, labels] = await Promise.all([
    view.asset("view.css").text(),
    view.asset("panel.wasm").arrayBuffer().then(panelLabels),
  ]);
  view.release("view.css");
  view.release("panel.wasm");
  const owner = createUiContext(Self, view);
  const api = owner.api(Self);
  const panel = greetingPanel(view, { id, name: displayName }, styles,
    name => api.greetings.greet({ name }, { signal: view.signal }), labels);
  return {
    theme: panel.theme,
    async dispose() {
      panel.remove();
      await owner.disposeAsync();
    },
  };
};
