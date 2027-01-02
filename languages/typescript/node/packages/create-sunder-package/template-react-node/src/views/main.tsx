import { createRoot } from "react-dom/client";
import { createUiContext, type UiMount } from "@younics/sunder-sdk/ui";
import { ApiProvider } from "@younics/sunder-sdk/react";
import { Self } from "#sunder/api";
import { App } from "./App";
import "./styles.css";

export const mount: UiMount = async view => {
  const styles = await view.asset("view.css").text();
  view.release("view.css");
  const owner = createUiContext(Self, view);
  const root = createRoot(view.root);
  view.root.style.colorScheme = view.theme;
  root.render(<ApiProvider context={owner}><style>{styles}</style><App /></ApiProvider>);
  return {
    theme(value) { view.root.style.colorScheme = value; },
    async dispose() {
      root.unmount();
      await owner.disposeAsync();
    },
  };
};
