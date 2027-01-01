import { recordResourceIntegerToken } from "./resource-integers";
import { RpcError } from "./types";
import type { UiReply } from "./ui";

const kinds = ["domain", "permission-denied", "not-found", "stale-endpoint", "validation", "deadline-exceeded",
  "cancelled", "resource-exhausted", "unavailable", "provider-faulted", "protocol"] as const;

export function member<T>(values: readonly T[], index: number): T {
  if (!Number.isInteger(index) || index < 0 || index >= values.length) throw invalid();
  return values[index]!;
}
export function invalid(): RpcError {
  return new RpcError({ kind: "protocol", code: "rpc.ui.invalid-response", message: "Invalid UI service response.",
    dispatchState: "possibly-dispatched", retrySafety: "unsafe" });
}
function parse(body: string): unknown {
  try {
    return JSON.parse(body, function (this: object, name: string, value: unknown, context?: { source?: string }) {
      if (typeof value === "number") {
        if (!Number.isFinite(value)) throw invalid();
        if (context?.source && (name === "length" || name === "activationEpoch" || name === "sessionGeneration"
            || name === "catalogRevision" || name === "revision" || name === "sequence" || name === "maximumContentReferenceBytes"))
          recordResourceIntegerToken(this, name, context.source);
      }
      return value;
    });
  } catch { throw invalid(); }
}
export function read<T>(reply: UiReply, expected: "value" | "item", signal: AbortSignal): T {
  signal.throwIfAborted();
  if (!reply || typeof reply.body !== "string" || reply.body.length > 1024 * 1024) throw invalid();
  if (reply.kind === "error") {
    const value = (parse(reply.body) as { error?: {
      kind: number; code: string; message: string; dispatchState: number; retrySafety: number;
    } } | null)?.error;
    if (!value || typeof value.code !== "string" || !value.code || typeof value.message !== "string") throw invalid();
    throw new RpcError({ kind: member(kinds, value.kind), code: value.code, message: value.message,
      dispatchState: member(["not-dispatched", "possibly-dispatched"] as const, value.dispatchState),
      retrySafety: member(["safe", "unsafe"] as const, value.retrySafety) });
  }
  if (reply.kind !== expected) throw invalid();
  return parse(reply.body) as T;
}
