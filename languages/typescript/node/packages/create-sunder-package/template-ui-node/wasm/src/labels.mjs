// @ts-check
// Only this adapter knows the panel's private Wasm interface.
/** @param {ArrayBuffer} bytes */
export async function panelLabels(bytes) {
  const { instance } = await WebAssembly.instantiate(bytes);
  const { memory, heading, placeholder, action } = instance.exports;
  if (!(memory instanceof WebAssembly.Memory) || typeof heading !== "function" ||
      typeof placeholder !== "function" || typeof action !== "function") {
    throw new Error("Missing panel exports.");
  }
  const decoder = new TextDecoder("utf-8", { fatal: true });
  /** @param {number} address */
  const text = address => {
    const data = new Uint8Array(memory.buffer, address, Math.min(256, memory.buffer.byteLength - address));
    const end = data.indexOf(0);
    if (end < 1) throw new Error("Invalid panel text.");
    return decoder.decode(data.subarray(0, end));
  };
  return {
    heading: text(heading()),
    placeholder: text(placeholder()),
    /** @param {boolean} busy */
    action: busy => text(action(busy ? 1 : 0)),
  };
}
