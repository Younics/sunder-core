// @ts-check
import { Self } from "#sunder/api";
import { createUiContext } from "@younics/sunder-sdk/ui";
import { greetingPanel } from "./screen.mjs";

/** @type {import("@younics/sunder-sdk/ui").UiMount} */
export const mount = async view => {
  const styles = await view.asset("view.css").text();
  view.release("view.css");
  const owner = createUiContext(Self, view);
  const api = owner.api(Self);
  const panel = greetingPanel(view, styles, name => api.greetings.greet({ name }, { signal: view.signal }));
  return {
    theme: panel.theme,
    async dispose() {
      panel.remove();
      await owner.disposeAsync();
    },
  };
};
