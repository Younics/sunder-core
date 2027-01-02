import { Self } from "#sunder/api";
import { createUiContext, type UiMount } from "@younics/sunder-sdk/ui";
import { id, name as displayName } from "../../sunder.package.json";
import { greetingPanel } from "./screen.mjs";

export const mount: UiMount = async view => {
  const styles = await view.asset("view.css").text();
  view.release("view.css");
  const owner = createUiContext(Self, view);
  const api = owner.api(Self);
  const panel = greetingPanel(view, { id, name: displayName }, styles,
    name => api.greetings.greet({ name }, { signal: view.signal }));
  return {
    theme: panel.theme,
    async dispose() {
      panel.remove();
      await owner.disposeAsync();
    },
  };
};
