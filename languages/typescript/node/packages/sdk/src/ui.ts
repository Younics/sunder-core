import { apiTokenOwner, bindApiContext, createApiContext, type ApiContext, type ApiToken } from "./api";
import { createUiTransport, request } from "./ui-transport";
export { runUiCallback, type UiCallbackResult } from "./ui-callback";
export type { ApiContext, ApiToken, ServiceStream } from "./api";
export type { RpcCallOptions } from "./core";
export { SunderContent } from "./content";
export { RpcError } from "./types";
export type { ServiceCatalog, ServiceProvider, ServiceReference } from "./service-reference";

export type UiTheme = "light" | "dark";
export interface UiLayout {
  readonly width: number;
  readonly height: number;
  readonly scale: number;
}
export type UiParameters = Readonly<Record<string, string | null>>;
export type UiDestination =
  | { readonly viewId: string; readonly parameters: UiParameters }
  | { readonly packageId: string; readonly parameters: null };
export interface UiReply {
  readonly kind: "value" | "item" | "end" | "error" | "failed";
  readonly body: string;
}
/** The next item is sent only after the previous one has been consumed. */
export interface UiCall {
  readonly first: Promise<UiReply>;
  advance(): Promise<UiReply>;
  supply(base64: string): Promise<UiReply>;
  cancel(): void;
}
export interface UiServices {
  open(body: string, signal?: AbortSignal): UiCall;
}
/** Supplied to the verified ES module's mount export by the sunder.ui.v1 frame. */
export interface UiContext {
  readonly root: HTMLElement;
  readonly viewId: string;
  readonly theme: UiTheme;
  /** Display hint only. The Host checks local Desktop access on its own connection. */
  readonly localDesktop: boolean;
  readonly layout: UiLayout;
  readonly signal: AbortSignal;
  readonly services: UiServices;
  readonly navigation: { open(request: UiDestination, signal?: AbortSignal): Promise<boolean> };
  asset(name: string): Blob;
  release(name: string): boolean;
  /** Optional, one-use restoration of a public text editor on local reconnect. */
  readonly draft?: (capture: () => string | undefined, restore: (text: string) => void) => void;
}
export interface UiView {
  dispose(): void | Promise<void>;
  theme?(value: UiTheme): void;
  present?(): void | Promise<void>;
  resume?(layout: UiLayout): void | Promise<void>;
  suspend?(): void | Promise<void>;
  prepareLink?(parameters: UiParameters, signal: AbortSignal):
    UiCommit | undefined | Promise<UiCommit | undefined>;
}
export type UiCommit = () => boolean | Promise<boolean>;
export type UiMount = (context: UiContext) => UiView | Promise<UiView>;

/** One lazy generated API owner per mounted view. No global document bridge. */
export function createUiContext(token: ApiToken<unknown>, view: Pick<UiContext, "services" | "signal">): ApiContext {
  view.signal.throwIfAborted();
  const owner = createApiContext(apiTokenOwner(token), createUiTransport(view), view.signal);
  bindApiContext(owner, token);
  return owner;
}

/** The Host selects the package, checks the view's keys and excludes secrets. */
export function uiSettings(view: Pick<UiContext, "services" | "signal">) {
  const call = (operation: string, args: object, signal?: AbortSignal) =>
    request(view, null, operation, args, signal ? AbortSignal.any([signal, view.signal]) : view.signal);
  async function read(operation: string, key: string, signal?: AbortSignal): Promise<string | null> {
    const result = await call(operation, { key }, signal);
    if (result !== null && typeof result !== "string") throw new Error("Invalid setting value.");
    return result;
  }
  async function write(operation: string, args: object, signal?: AbortSignal): Promise<void> {
    if (await call(operation, args, signal) !== true) throw new Error("Setting change was not confirmed.");
  }
  return Object.freeze({
    get: (key: string, signal?: AbortSignal) => read("settings.get", key, signal),
    stored: (key: string, signal?: AbortSignal) => read("settings.stored", key, signal),
    set: (key: string, value: string, signal?: AbortSignal) => write("settings.set", { key, value }, signal),
    delete: (key: string, signal?: AbortSignal) => write("settings.delete", { key }, signal),
  });
}
