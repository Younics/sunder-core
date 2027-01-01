import { extname } from "node:path";

// Match Package.Format's signature and dimension checks without decoding pixels.
export function validateUiIcon(path: string, bytes: Buffer): void {
  const size = dimensions(extname(path).toLowerCase(), bytes);
  if (!size || !size.every(value => value > 0 && value <= 8192))
    throw new Error(`Portable UI icon '${path}' needs a matching image signature and dimensions from 1 to 8192.`);
}

function dimensions(extension: string, b: Buffer): [number, number] | undefined {
  const tag = (offset: number, value: string) => b.toString("latin1", offset, offset + value.length) === value;
  switch (extension) {
    case ".png":
      if (b.length >= 24 && tag(0, "\x89PNG\r\n\x1a\n") && tag(12, "IHDR"))
        return [b.readUInt32BE(16), b.readUInt32BE(20)];
      break;
    case ".gif":
      if (b.length >= 10 && (tag(0, "GIF87a") || tag(0, "GIF89a")))
        return [b.readUInt16LE(6), b.readUInt16LE(8)];
      break;
    case ".bmp":
      if (b.length >= 26 && tag(0, "BM")) return [b.readInt32LE(18), Math.abs(b.readInt32LE(22))];
      break;
    case ".ico":
      if (b.length >= 8 && tag(0, "\0\0\x01\0")) return [b[6] || 256, b[7] || 256];
      break;
    case ".webp":
      if (b.length < 30 || !tag(0, "RIFF") || !tag(8, "WEBP")) break;
      if (tag(12, "VP8X")) return [1 + b.readUIntLE(24, 3), 1 + b.readUIntLE(27, 3)];
      if (tag(12, "VP8L") && b[20] === 0x2f) {
        const bits = b.readUInt32LE(21);
        return [1 + (bits & 0x3fff), 1 + ((bits >>> 14) & 0x3fff)];
      }
      if (tag(12, "VP8 ") && tag(23, "\x9d\x01\x2a"))
        return [b.readUInt16LE(26) & 0x3fff, b.readUInt16LE(28) & 0x3fff];
      break;
    case ".jpeg":
    case ".jpg":
      if (!tag(0, "\xff\xd8")) break;
      for (let offset = 2; offset + 4 < b.length;) {
        if (b[offset++] !== 0xff) continue;
        while (b[offset] === 0xff) offset++;
        if (offset >= b.length) break;
        const marker = b[offset++]!;
        if (marker >= 0xd0 && marker <= 0xd9) continue;
        if (offset + 2 > b.length) break;
        const length = b.readUInt16BE(offset);
        if (length < 2 || offset + length > b.length) break;
        if (marker >= 0xc0 && marker <= 0xcf && ![0xc4, 0xc8, 0xcc].includes(marker)) {
          if (length < 7) break;
          return [b.readUInt16BE(offset + 5), b.readUInt16BE(offset + 3)];
        }
        offset += length;
      }
  }
}
