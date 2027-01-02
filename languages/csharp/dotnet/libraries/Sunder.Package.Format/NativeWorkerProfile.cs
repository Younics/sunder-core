using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using static Sunder.Package.Format.SunderPackageFormat;

namespace Sunder.Package.Format;

// Inspect the platform loader's inputs without loading any package code. This
// checks the distribution contract; native code still requires explicit trust.
internal static class NativeWorkerProfile
{
    internal const int MaximumImageBytes = 64 * 1024 * 1024;

    internal static string EntryPoint(string rid) => rid.StartsWith("win-", StringComparison.Ordinal)
        ? "bin/worker.exe" : "bin/worker";

    internal static string PayloadPath(string rid) => RuntimePayloadRoot + rid + "/" + EntryPoint(rid);

    internal static void ValidatePaths(IEnumerable<ArchiveRelativePath> paths, ICollection<string> errors)
    {
        // A shared entry could substitute the same binary on two architectures.
        // Only assets and contracts can accompany the single executable.
        foreach (var path in paths)
        {
            var name = path.ToString();
            if (!TryClassifyPayloadPath(name, out var layer, out _, out var rid, out var logical)) continue;
            if (layer == SunderPackagePayloadLayer.Shared
                ? logical.StartsWith("assets/", StringComparison.Ordinal) || logical.StartsWith("contracts/", StringComparison.Ordinal)
                : rid is not null && name == PayloadPath(rid)) continue;
            errors.Add($"Unexpected native Worker payload '{name}'. Use one executable per exact RID.");
        }
    }

    internal static void ValidateExecutable(string path, string rid)
    {
        using var stream = File.OpenRead(path);
        ValidateExecutable(stream, rid);
    }

    internal static void ValidateExecutable(Stream input, string rid)
    {
        try
        {
            Require(IsRuntimeIdentifier(rid) && input.CanRead && input.CanSeek && input.Length is >= 64 and <= MaximumImageBytes);
            var image = new Image(input);
            var arm = rid.EndsWith("-arm64", StringComparison.Ordinal);
            if (rid.StartsWith("win-", StringComparison.Ordinal)) image.CheckPe(arm);
            else if (rid.StartsWith("linux-", StringComparison.Ordinal)) image.CheckElf(arm);
            else image.CheckMachO(arm);
        }
        catch (Exception e) when (e is EndOfStreamException or OverflowException or InvalidDataException)
        {
            throw new InvalidDataException($"Invalid native Worker executable or unsupported system dependency for '{rid}'.", e);
        }
    }

    private static void Require([DoesNotReturnIf(false)] bool valid)
    {
        if (!valid) throw new InvalidDataException("Invalid executable structure.");
    }

    private static ushort U16(ReadOnlySpan<byte> data, int index) => BinaryPrimitives.ReadUInt16LittleEndian(data[index..]);
    private static uint U32(ReadOnlySpan<byte> data, int index) => BinaryPrimitives.ReadUInt32LittleEndian(data[index..]);
    private static ulong U64(ReadOnlySpan<byte> data, int index) => BinaryPrimitives.ReadUInt64LittleEndian(data[index..]);

    // Bound all reads by the file, the relevant table/segment, and a format
    // limit. Section sizes and virtual addresses never drive large allocations.
    private sealed class Image(Stream input)
    {
        private readonly ulong _length = checked((ulong)input.Length);
        private readonly List<(ulong Address, ulong Offset, ulong Size, bool Executable)> _segments = [];

        private byte[] Read(ulong offset, int size)
        {
            Require(offset <= _length && size is >= 0 and <= 65536 && (ulong)size <= _length - offset);
            var bytes = new byte[size];
            input.Position = (long)offset;
            input.ReadExactly(bytes);
            return bytes;
        }

        private void Map(ulong address, ulong offset, ulong size, bool executable)
        {
            if (size == 0) return;
            Require(offset < _length && size <= _length - offset && size <= ulong.MaxValue - address);
            foreach (var segment in _segments)
                Require(address >= segment.Address + segment.Size || segment.Address >= address + size);
            _segments.Add((address, offset, size, executable));
        }

        private ulong Resolve(ulong address, ulong size, bool executable = false)
        {
            foreach (var segment in _segments)
            {
                if (address < segment.Address || address - segment.Address >= segment.Size) continue;
                var delta = address - segment.Address;
                Require(size <= segment.Size - delta && (!executable || segment.Executable));
                return segment.Offset + delta;
            }
            throw new InvalidDataException("Unmapped executable address.");
        }

        private static string Name(ReadOnlySpan<byte> bytes)
        {
            var end = bytes.IndexOf((byte)0);
            Require(end is > 0 and <= 255 && !bytes[..end].ContainsAnyExceptInRange((byte)'!', (byte)'~'));
            return Encoding.ASCII.GetString(bytes[..end]);
        }

        internal void CheckPe(bool arm)
        {
            var dos = Read(0, 64);
            Require(U16(dos, 0) == 0x5a4d);
            ulong start = U32(dos, 60);
            var coff = Read(start, 24);
            var count = U16(coff, 6);
            Require(start >= 64 && U32(coff, 0) == 0x4550 && U16(coff, 4) == (arm ? 0xaa64 : 0x8664)
                && count is > 0 and <= 96 && U16(coff, 20) == 240 && (U16(coff, 22) & 0x2002) == 2);
            var pe = Read(start + 24, 240);
            // PE32+, console subsystem, no bound/delay imports or managed image.
            var headers = U32(pe, 60);
            var imageSize = U32(pe, 56);
            Require(U16(pe, 0) == 0x20b && U16(pe, 68) == 3 && U32(pe, 108) == 16
                && headers >= start + 264 + count * 40u && headers <= _length && imageSize > headers
                && U64(pe, 200) == 0 && U64(pe, 216) == 0 && U64(pe, 224) == 0);
            for (var i = 0u; i < count; i++)
            {
                var section = Read(start + 264 + i * 40, 40);
                var address = U32(section, 12);
                var size = U32(section, 8);
                var file = U32(section, 20);
                var lengthOnDisk = U32(section, 16);
                Require(address >= headers && address < imageSize && size <= imageSize - address
                    && (lengthOnDisk == 0 || file >= headers && file <= _length && lengthOnDisk <= _length - file));
                Map(address, file, Math.Min(size, lengthOnDisk), (U32(section, 36) & 0x20000000) != 0);
            }
            Resolve(U32(pe, 16), 1, executable: true);
            var imports = U32(pe, 120);
            var length = U32(pe, 124);
            Require(imports != 0 && length >= 40);
            var table = Resolve(imports, length);
            for (var i = 0u; i < 128 && (i + 1) * 20 <= length; i++)
            {
                var descriptor = Read(table + i * 20, 20);
                if (descriptor.AsSpan().IndexOfAnyExcept((byte)0) < 0 && i > 0) return;
                Resolve(U32(descriptor, 16), 8);
                var address = U32(descriptor, 12);
                var offset = Resolve(address, 1);
                var name = Name(Read(offset, (int)Math.Min(256, _length - offset))).ToLowerInvariant();
                Resolve(address, (ulong)name.Length + 1);
                Require(WindowsLibrary(name));
            }
            throw new InvalidDataException("Unterminated import table.");
        }

        private static bool WindowsLibrary(string name) => name is
            "kernel32.dll" or "kernelbase.dll" or "ntdll.dll" or "advapi32.dll" or "userenv.dll" or "ws2_32.dll"
            or "dbghelp.dll" or "bcrypt.dll" or "bcryptprimitives.dll" or "msvcrt.dll" or "ucrtbase.dll"
            or "api-ms-win-core-synch-l1-2-0.dll"
            or "api-ms-win-crt-conio-l1-1-0.dll" or "api-ms-win-crt-convert-l1-1-0.dll"
            or "api-ms-win-crt-environment-l1-1-0.dll" or "api-ms-win-crt-filesystem-l1-1-0.dll"
            or "api-ms-win-crt-heap-l1-1-0.dll" or "api-ms-win-crt-locale-l1-1-0.dll"
            or "api-ms-win-crt-math-l1-1-0.dll" or "api-ms-win-crt-multibyte-l1-1-0.dll"
            or "api-ms-win-crt-private-l1-1-0.dll" or "api-ms-win-crt-runtime-l1-1-0.dll"
            or "api-ms-win-crt-stdio-l1-1-0.dll" or "api-ms-win-crt-string-l1-1-0.dll"
            or "api-ms-win-crt-time-l1-1-0.dll" or "api-ms-win-crt-utility-l1-1-0.dll";

        internal void CheckElf(bool arm)
        {
            var header = Read(0, 64);
            var count = U16(header, 56);
            Require(header.AsSpan(0, 7).SequenceEqual("\u007fELF\u0002\u0001\u0001"u8)
                && header[7] is 0 or 3 && U64(header, 32) >= 64
                && U16(header, 16) is 2 or 3 && U16(header, 18) == (arm ? 183 : 62) && U32(header, 20) == 1
                && U16(header, 52) == 64 && U16(header, 54) == 56 && count is > 0 and <= 128);
            var loader = arm ? "/lib/ld-linux-aarch64.so.1" : "/lib64/ld-linux-x86-64.so.2";
            var interpreter = false;
            (ulong Address, ulong Offset, ulong Size)? dynamicTable = null;
            for (var i = 0u; i < count; i++)
            {
                var entry = Read(checked(U64(header, 32) + i * 56), 56);
                var address = U64(entry, 16);
                var offset = U64(entry, 8);
                var size = U64(entry, 32);
                switch (U32(entry, 0))
                {
                    case 1: // PT_LOAD
                        Require(size <= U64(entry, 40));
                        Map(address, offset, size, (U32(entry, 4) & 1) != 0);
                        break;
                    case 2: // PT_DYNAMIC
                        Require(dynamicTable is null && size is > 0 and <= 16384 && size % 16 == 0);
                        dynamicTable = (address, offset, size);
                        break;
                    case 3: // PT_INTERP
                        Require(!interpreter && size == (ulong)loader.Length + 1 && Name(Read(offset, (int)size)) == loader);
                        interpreter = true;
                        break;
                }
            }
            Require(U64(header, 24) != 0);
            Resolve(U64(header, 24), 1, executable: true);
            if (dynamicTable is not { } table)
            {
                Require(!interpreter && U16(header, 16) == 2);
                return;
            }
            Require(Resolve(table.Address, table.Size) == table.Offset);
            var needed = new List<ulong>();
            ulong? strings = null, length = null;
            for (var i = 0u; i < table.Size; i += 16)
            {
                var entry = Read(table.Offset + i, 16);
                var value = U64(entry, 8);
                switch (U64(entry, 0))
                {
                    case 0:
                        if (needed.Count == 0) { Require(!interpreter); return; }
                        Require(interpreter && strings.HasValue && length.HasValue);
                        var start = Resolve(strings.Value, length.Value);
                        foreach (var index in needed)
                        {
                            Require(index < length.Value);
                            var name = Name(Read(start + index, (int)Math.Min(256, length.Value - index)));
                            Require(name == Path.GetFileName(loader) || name is "libc.so.6" or "libm.so.6" or "libpthread.so.0"
                                or "libdl.so.2" or "librt.so.1" or "libgcc_s.so.1" or "libstdc++.so.6");
                        }
                        return;
                    case 1: Require(needed.Count < 128); needed.Add(value); break;
                    case 5: Require(strings is null); strings = value; break;
                    case 10: Require(length is null); length = value; break;
                    // RPATH/RUNPATH, audit, auxiliary and filter libraries.
                    case 15 or 29 or 0x6ffffefb or 0x6ffffefc or 0x7ffffffd or 0x7fffffff:
                        throw new InvalidDataException("Unsupported dynamic loader directive.");
                }
            }
            throw new InvalidDataException("Unterminated dynamic table.");
        }

        internal void CheckMachO(bool arm)
        {
            var header = Read(0, 32);
            var count = U32(header, 16);
            var end = 32UL + U32(header, 20);
            Require(U32(header, 0) == 0xfeedfacf && U32(header, 4) == (arm ? 0x100000c : 0x1000007)
                && U32(header, 12) == 2 && count is > 0 and <= 512 && end <= _length);
            var offset = 32UL;
            ulong? main = null;
            var dyld = false;
            var system = false;
            var macOs = false;
            for (var i = 0; i < count; i++)
            {
                var command = Read(offset, 8);
                var size = U32(command, 4);
                Require(size is >= 8 and <= 65536 && size % 8 == 0 && offset + size <= end);
                var data = Read(offset, (int)size);
                switch (U32(command, 0))
                {
                    case 0x19: // LC_SEGMENT_64
                        Require(size >= 72 && size == 72 + 80UL * U32(data, 64) && U64(data, 48) <= U64(data, 32));
                        Map(U64(data, 40), U64(data, 40), U64(data, 48), (U32(data, 60) & 4) != 0);
                        break;
                    case 0x80000028: // LC_MAIN
                        Require(main is null && size == 24);
                        main = U64(data, 8);
                        break;
                    case 0xe: // LC_LOAD_DYLINKER
                        Require(!dyld && size >= 16 && U32(data, 8) == 12 && Name(data.AsSpan(12)) == "/usr/lib/dyld");
                        dyld = true;
                        break;
                    case 0xc: // LC_LOAD_DYLIB
                        Require(size >= 24 && U32(data, 8) == 24);
                        var name = Name(data.AsSpan(24));
                        system |= name == "/usr/lib/libSystem.B.dylib";
                        Require(name is "/usr/lib/libSystem.B.dylib" or "/usr/lib/libc++.1.dylib" or "/usr/lib/libobjc.A.dylib"
                            or "/usr/lib/libiconv.2.dylib" or "/usr/lib/libresolv.9.dylib" or "/usr/lib/libunwind.dylib");
                        break;
                    case 0x24: // LC_VERSION_MIN_MACOSX
                        Require(!macOs && size == 16);
                        macOs = true;
                        break;
                    case 0x32: // LC_BUILD_VERSION: reject other Apple platforms.
                        Require(!macOs && size >= 24 && U32(data, 8) == 1 && size == 24 + 8UL * U32(data, 20));
                        macOs = true;
                        break;
                    case 0x2 or 0xb or 0x1b or 0x1d or 0x1e or 0x80000022 or 0x26 or 0x29
                        or 0x2a or 0x2b or 0x80000033 or 0x80000034 or 0x36 or 0x37 or 0x38:
                        break; // Linker metadata and code signatures.
                    default: throw new InvalidDataException("Unsupported Mach-O load command.");
                }
                offset += size;
            }
            Require(offset == end && macOs && dyld && system && main >= end);
            Resolve(main.Value, 1, executable: true);
        }
    }
}
