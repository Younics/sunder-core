// @ts-check
import { Self } from "#sunder/api";
import { createUiContext } from "@younics/sunder-sdk/ui";
import { greetingPanel } from "./screen.mjs";

/** @type {import("@younics/sunder-sdk/ui").UiMount} */
export const mount = view => {
  const owner = createUiContext(Self, view);
  const api = owner.api(Self);
  const panel = greetingPanel(view, message => api.messages.send(message));
  return {
    theme: panel.theme,
    async dispose() {
      panel.remove();
      await owner.disposeAsync();
    },
  };
};
