import { Self } from "#sunder/api";
import { createUiContext, type UiMount } from "@younics/sunder-sdk/ui";
import { greetingPanel } from "./screen.mjs";

export const mount: UiMount = view => {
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
