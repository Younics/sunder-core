import { isUtf8 } from "node:buffer";
import { createHash } from "node:crypto";
import { isArchiveRelativePath } from "@younics/sunder-sdk";
import { validatePortablePathCollisions } from "./model";

const maximumFiles = 512;
const maximumFileBytes = 32 * 1024 * 1024;
const maximumPayloadBytes = 64 * 1024 * 1024;
const wasmHeader = Buffer.from([0, 97, 115, 109, 1, 0, 0, 0]);

function mediaType(path: string): string {
  switch (path.substring(path.lastIndexOf("."))) {
    case ".js": case ".mjs": return "text/javascript";
    case ".wasm": return "application/wasm";
    case ".css": return "text/css";
    case ".json": return "application/json";
    case ".png": return "image/png";
    case ".jpeg": case ".jpg": return "image/jpeg";
    case ".webp": return "image/webp";
    case ".woff": return "font/woff";
    case ".woff2": return "font/woff2";
    default: return "application/octet-stream";
  }
}

function validateContent(type: string, bytes: Uint8Array): void {
  if (type === "application/wasm" && !wasmHeader.equals(bytes.subarray(0, wasmHeader.length)))
    throw new Error("Invalid portable UI WebAssembly header.");
  if ((type === "text/javascript" || type === "text/css" || type === "application/json") && !isUtf8(bytes))
    throw new Error("Invalid portable UI UTF-8.");
}

function inventory(entry: string, inputs: Iterable<{ path: string; size: number; sha256: string }>) {
  const files = [];
  const pending = new Map<string, { size: number; types: Set<string> }>();
  let remaining = maximumPayloadBytes;
  for (const file of inputs) {
    if (files.length >= maximumFiles || !Number.isSafeInteger(file?.size) || file.size < 0
        || file.size > maximumFileBytes || file.size > remaining
        || typeof file.sha256 !== "string" || !/^[0-9a-f]{64}$/u.test(file.sha256))
      throw new Error("Invalid portable UI file count, size or digest.");
    const { path, size, sha256 } = file;
    remaining -= size;
    if (typeof path !== "string" || !isArchiveRelativePath(path, 200, 24) || /[^A-Za-z0-9._~/-]/u.test(path))
      throw new Error("Invalid portable UI asset name.");
    const type = mediaType(path);
    const object = pending.get(sha256) ?? { size, types: new Set<string>() };
    if (object.size !== size) throw new Error("Inconsistent portable UI object sizes.");
    object.types.add(type);
    pending.set(sha256, object);
    files.push({ path, size, sha256, mediaType: type, source: "package" });
  }
  validatePortablePathCollisions(files.map(file => file.path));
  if (!files.some(file => file.path === entry && file.mediaType === "text/javascript" && file.size > 0))
    throw new Error("The portable UI entry must name a nonempty JavaScript module.");
  files.sort((a, b) => a.path < b.path ? -1 : a.path > b.path ? 1 : 0);
  const canonical = Buffer.from(JSON.stringify({ schemaVersion: 1, protocol: "sunder.ui.v1", entry, files }) + "\n");
  return { canonical, pending };
}

// Operate on bounded build outputs, never paths supplied by a package inventory.
export function uiInventoryBytes(entry: string, inputs: Iterable<readonly [string, Uint8Array]>): Buffer {
  function* describe() {
    let remaining = maximumPayloadBytes;
    for (const [path, bytes] of inputs) {
      if (bytes.length > maximumFileBytes || bytes.length > remaining)
        throw new Error("Portable UI exceeds the decoded byte limits.");
      remaining -= bytes.length;
      validateContent(mediaType(path), bytes);
      yield { path, size: bytes.length, sha256: createHash("sha256").update(bytes).digest("hex") };
    }
  }
  return inventory(entry, describe()).canonical;
}

// Validate all metadata before opening any objects. Retain only the expected
// sizes and media types so the caller can stream one object at a time.
export function verifyUiInventory(bytes: Buffer, inputsByDigest: Iterable<readonly [string, Uint8Array]>): void {
  if (bytes.length === 0 || bytes.length > 256 * 1024 || !isUtf8(bytes))
    throw new Error("Invalid portable UI inventory.");
  const document = JSON.parse(bytes.toString("utf8")) as { entry?: unknown; files?: unknown } | null;
  if (typeof document?.entry !== "string" || !Array.isArray(document.files) || document.files.length > maximumFiles)
    throw new Error("Malformed portable UI inventory.");
  const { canonical, pending } = inventory(document.entry, document.files);
  if (!canonical.equals(bytes)) throw new Error("Expected a canonical portable UI inventory.");
  for (const [digest, content] of inputsByDigest) {
    const object = pending.get(digest);
    if (!object || object.size !== content.length || createHash("sha256").update(content).digest("hex") !== digest)
      throw new Error("Unexpected, duplicate or corrupted portable UI object.");
    for (const type of object.types) validateContent(type, content);
    pending.delete(digest);
  }
  if (pending.size !== 0) throw new Error("Missing portable UI object.");
}
