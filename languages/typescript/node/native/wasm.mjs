// Private adapter for the generated form, independent of the shell protocol.
// One view owns one instance and at most one outstanding form submission.
const bytesLimit = 32 * 1024;
const encoder = new TextEncoder();
// A leading U+FEFF is data, including at the beginning of a request or result.
const decoder = new TextDecoder("utf-8", { fatal: true, ignoreBOM: true });
const success = 0, unavailable = 1, cancelled = 2, invalid = 3;

function valid(schema, value) {
  switch (schema.type) {
    case "string": {
      if (typeof value !== "string" || value.length > schema.maxLength * 2 || /\p{Surrogate}/u.test(value)) return false;
      const length = [...value].length;
      return schema.minLength <= length && length <= schema.maxLength;
    }
    case "boolean": return typeof value === "boolean";
    case "integer": return Number.isSafeInteger(value) && value >= schema.minimum && value <= schema.maximum;
    case "number": return Number.isFinite(value);
    default: return false;
  }
}

export async function createPanel(bytes, methods, invoke, signal) {
  signal.throwIfAborted();
  let next = 1, disposed = false, capturing, pending, output;
  // Imports run only during a synchronous Wasm export. No pointer or JS view
  // of mutable linear memory escapes an export.
  function text(address, size) {
    if (size < 0 || size > bytesLimit || address < 0 || address + size > memory.buffer.byteLength)
      throw new Error("Invalid panel span.");
    return decoder.decode(new Uint8Array(memory.buffer, address, size));
  }
  function input(value) {
    if (typeof value !== "string" || value.length > bytesLimit || /\p{Surrogate}/u.test(value))
      throw new Error("Invalid panel input.");
    const target = new Uint8Array(memory.buffer, buffer, bytesLimit);
    const { read, written } = encoder.encodeInto(value, target);
    if (read !== value.length) throw new Error("Panel input too long.");
    return written;
  }
  function display(address, size) {
    if (output !== undefined) throw new Error("Duplicate panel output.");
    output = text(address, size);
  }
  function field(kind, address, size, number) {
    if (!capturing || capturing.used || capturing.fields.length >= 32 || kind < 0 || kind > 3) return 0;
    const value = kind === 0 ? text(address, size) : kind === 1 && (number === 0 || number === 1) ? !!number : number;
    capturing.fields.push({ kind, value });
    return 1;
  }
  function submit(id, index) {
    const call = capturing;
    if (!call || call.used || (id >>> 0) !== call.id) return 0;
    call.used = true;
    const method = methods[index];
    if (!method) return 0;
    const fields = Object.entries(method.request);
    if (fields.length !== call.fields.length) return 0;
    const request = Object.create(null);
    for (const [i, [key, schema]] of fields.entries()) {
      const { kind, value } = call.fields[i];
      if (["string", "boolean", "integer", "number"][kind] !== schema.type || !valid(schema, value)) return 0;
      request[key] = value;
    }
    Object.assign(call, { method, index, request });
    return 1;
  }
  const { instance } = await WebAssembly.instantiate(bytes, { sunder: { display, field, submit } });
  signal.throwIfAborted();
  const { memory, sunder_buffer, sunder_label, sunder_send, sunder_complete } = instance.exports;
  if (!(memory instanceof WebAssembly.Memory) || memory.buffer.byteLength !== 131072 ||
      ![sunder_buffer, sunder_label, sunder_send, sunder_complete].every(f => typeof f === "function"))
    throw new Error("Invalid native panel exports.");
  const buffer = sunder_buffer();
  if (buffer < 0 || buffer + bytesLimit > memory.buffer.byteLength) throw new Error("Invalid panel buffer.");
  const labels = [0, 1, 2, 3].map(index => {
    output = undefined;
    sunder_label(index);
    if (!output || output.length > 256) throw new Error("Invalid panel label.");
    return output;
  });

  function complete(call, status, value) {
    if (call !== pending) return; // A late service reply cannot complete a different call.
    pending = undefined;
    try {
      if (status === success && !valid(call.method.result, value)) status = invalid;
      const data = status === success ? value : "";
      output = undefined;
      sunder_complete(call.id, call.index, status, typeof data === "string" ? input(data) : 0,
        typeof data === "string" ? 0 : Number(data));
      if (status === success && output !== undefined) call.resolve(output);
      else call.reject(new Error("Panel request failed."));
    } catch (error) {
      call.reject(error);
    }
  }
  function send(name) {
    return new Promise((resolve, reject) => {
      if (disposed || pending || capturing || next > 0xffffffff) throw new Error("Panel unavailable.");
      const call = { id: next++, fields: [], resolve, reject };
      capturing = call;
      let accepted;
      try {
        accepted = sunder_send(call.id, input(name)) === 1;
      } finally {
        capturing = undefined;
        if (call.method) {
          pending = call;
          if (!accepted) complete(call, invalid);
        }
      }
      if (!call.method) throw new Error("Request rejected.");
      if (pending !== call) return;
      Promise.resolve().then(() => pending === call ? invoke(call.method, call.request) : undefined)
        .then(value => complete(call, success, value), () => complete(call, unavailable));
    });
  }
  function dispose() {
    disposed = true;
    signal.removeEventListener("abort", dispose);
    if (pending) complete(pending, cancelled);
  }
  signal.addEventListener("abort", dispose, { once: true });
  return { send, dispose, labels: { heading: labels[0], placeholder: labels[1], action: busy => labels[busy ? 3 : 2] } };
}
