import { waitForResource } from "./content";
import { contentReferenceError } from "./descriptor-v1";
import { exactResourceInteger } from "./resource-integers";
import type { ResourceContentAccess } from "./resources";
import { formatUtcTimestamp } from "./timestamp";
import type { RpcContentReference } from "./types";
import type { UiCall, UiReply } from "./ui";
import { invalid, member, read } from "./ui-wire";

const uploadBytes = 20 * 1024;
const downloadBytes = 12 * 1024;
const policies = ["single-use", "repeatable"] as const;
type Registration = Omit<RpcContentReference, "repeatability"> & { repeatability: number; expiresAtUtc: string };
function reference(value: Registration, length: number): RpcContentReference {
  if (!value || value.length !== length || !exactResourceInteger(value, "length", value.length)
      || typeof value.expiresAtUtc !== "string") throw invalid();
  // The broker uses Web JSON for its record, RPC V1 uses a canonical UTC
  // value. Preserve all fractional digits across the conversion.
  const result = { ...value, repeatability: member(policies, value.repeatability),
    expiresAtUtc: value.expiresAtUtc.replace(/\+00:00$/u, "Z") } as RpcContentReference;
  if (contentReferenceError(result, "content")) throw invalid();
  return result;
}
function chunk(reply: UiReply, remaining: number, signal: AbortSignal): Uint8Array | undefined {
  signal.throwIfAborted();
  if (reply.kind === "end" && reply.body === "" && remaining === 0) return undefined;
  const encoded = read<string>(reply, "item", signal);
  if (typeof encoded !== "string" || !encoded || encoded.length > 4 * Math.ceil(downloadBytes / 3)) throw invalid();
  let bytes: string;
  try { bytes = atob(encoded); } catch { throw invalid(); }
  if (!bytes.length || bytes.length > Math.min(remaining, downloadBytes) || btoa(bytes) !== encoded) throw invalid();
  return Uint8Array.from(bytes, c => c.charCodeAt(0));
}

/** @internal The view owns no paths. The Host controls upload credit and read admission. */
export function uiContent(lifetime: AbortSignal, capacity: () => Promise<number>,
  open: (operation: string, args: object, signal: AbortSignal) => UiCall): ResourceContentAccess {
  const linked = (signal?: AbortSignal) => signal ? AbortSignal.any([signal, lifetime]) : lifetime;
  async function check(length: number | undefined, signal: AbortSignal): Promise<number> {
    signal.throwIfAborted();
    const limit = await waitForResource(capacity(), signal);
    if (!limit || length !== undefined && (!Number.isSafeInteger(length) || length < 0 || length > limit))
      throw new RangeError("Content exceeds the view's transfer limit.");
    return length ?? limit;
  }
  return {
    async register(target, source, options, call) {
      const signal = linked(call?.signal);
      const limit = await check(options.length, signal);
      const repeatability = policies.indexOf(options.repeatability ?? "single-use");
      if (repeatability < 0) throw new RangeError("Invalid content repeatability.");
      const transfer = open("rpc.content.write", { endpoint: { value: target }, options: {
        mediaType: options.mediaType, fileName: options.fileName, length: options.length ?? null,
        expiresAtUtc: options.expiresAt ? formatUtcTimestamp(options.expiresAt) : null,
        repeatability, maximumUses: options.maximumUses ?? 1,
      } }, signal);
      let iterator: AsyncIterator<Uint8Array> | undefined;
      let buffer: Uint8Array = new Uint8Array(), sent = 0, ended = false;
      try {
        let reply = await transfer.first;
        while (reply.kind === "item") {
          const credit = read<number>(reply, "item", signal);
          if (!Number.isInteger(credit) || credit < 1 || credit > uploadBytes || reply.body !== String(credit)) throw invalid();
          while (!buffer.length) {
            iterator ??= source[Symbol.asyncIterator]();
            const next = await waitForResource(iterator.next(), signal);
            signal.throwIfAborted();
            if (next.done) { ended = true; break; }
            if (!(next.value instanceof Uint8Array) || next.value.length > limit - sent)
              throw new RangeError("Content exceeds its declared length or transfer limit.");
            buffer = next.value;
          }
          const part = buffer.subarray(0, credit);
          buffer = buffer.subarray(part.length);
          sent += part.length;
          reply = await transfer.supply(btoa(String.fromCharCode(...part)));
          if (!part.length) break;
        }
        const result = read<Registration>(reply, "value", signal);
        if (!ended || options.length !== undefined && sent !== options.length || result?.repeatability !== repeatability)
          throw invalid();
        return reference(result, sent);
      } finally {
        transfer.cancel();
        const closing = iterator?.return?.();
        if (signal.aborted) void closing?.catch(() => {});
        else await closing;
      }
    },
    async open(reference, call) {
      const signal = linked(call?.signal);
      if (contentReferenceError(reference, "content") || !exactResourceInteger(reference, "length", reference.length))
        throw invalid();
      const length = await check(reference.length, signal);
      const transfer = open("rpc.content.read", { reference: { ...reference,
        repeatability: policies.indexOf(reference.repeatability) } }, signal);
      try {
        // Acquire while the caller owns the scope, even for an empty stream.
        const first = chunk(await transfer.first, length, signal);
        let closed = false;
        const discard = async () => {
          if (!closed) { closed = true; transfer.cancel(); }
        };
        async function* bytes() {
          try {
            let remaining = length;
            for (let part = first; part; part = chunk(await transfer.advance(), remaining, signal)) {
              signal.throwIfAborted();
              if (closed) throw new Error("Content read was closed.");
              remaining -= part.length;
              yield part;
              signal.throwIfAborted();
              if (closed) return;
            }
          } finally { await discard(); }
        }
        return { stream: bytes(), discard };
      } catch (error) { transfer.cancel(); throw error; }
    },
  };
}
