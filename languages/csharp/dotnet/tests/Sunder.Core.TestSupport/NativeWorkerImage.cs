using System.Buffers.Binary;
using System.Text;

namespace Sunder.Core.TestSupport;

// Inert loader tables for inspection, installation and negative launch tests.
// Never execute these bytes. Actual compiler outputs run in the SDK consumer lane.
public static class NativeWorkerImage
{
    public static byte[] Inert(string rid)
    {
        var bytes = new byte[1024];
        void U16(int position, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(position), value);
        void U32(int position, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(position), value);
        void Name(int position, string value) => Encoding.ASCII.GetBytes(value, bytes.AsSpan(position));
        var arm = rid.EndsWith("-arm64", StringComparison.Ordinal);
        if (rid.StartsWith("win-", StringComparison.Ordinal))
        {
            Name(0, "MZ"); U32(60, 64); Name(64, "PE");
            U16(68, arm ? (ushort)0xaa64 : (ushort)0x8664); U16(70, 1); U16(84, 240); U16(86, 2);
            U16(88, 0x20b); U32(104, 0x1000); U16(156, 3); U32(196, 16);
            U32(208, 0x1040); U32(212, 40);
            U32(144, 0x2000); U32(148, 512);
            U32(336, 512); U32(340, 0x1000); U32(344, 512); U32(348, 512); U32(364, 0x20000000);
            U32(588, 0x1080); U32(592, 0x10a0); Name(640, "kernel32.dll");
        }
        else if (rid.StartsWith("linux-", StringComparison.Ordinal))
        {
            Name(0, "\u007fELF\u0002\u0001\u0001"); U16(16, 3); U16(18, arm ? (ushort)183 : (ushort)62);
            U32(20, 1); U32(24, 768); U32(32, 64); U16(52, 64); U16(54, 56); U16(56, 3);
            U32(64, 1); U32(68, 5); U32(96, 1024); U32(104, 1024);
            U32(120, 2); U32(128, 256); U32(136, 256); U32(152, 64);
            var loader = arm ? "/lib/ld-linux-aarch64.so.1" : "/lib64/ld-linux-x86-64.so.2";
            U32(176, 3); U32(184, 384); U32(208, (uint)loader.Length + 1); Name(384, loader);
            U32(256, 1); U32(272, 5); U32(280, 512); U32(288, 10); U32(296, 10); Name(512, "libc.so.6");
        }
        else
        {
            U32(0, 0xfeedfacf); U32(4, arm ? 0x100000cu : 0x1000007u);
            U32(12, 2); U32(16, 5); U32(20, 208);
            U32(32, 0x19); U32(36, 72); U32(64, 1024); U32(80, 1024); U32(92, 5);
            U32(104, 0x80000028); U32(108, 24); U32(112, 512);
            U32(128, 0xe); U32(132, 32); U32(136, 12); Name(140, "/usr/lib/dyld");
            U32(160, 0xc); U32(164, 56); U32(168, 24); Name(184, "/usr/lib/libSystem.B.dylib");
            U32(216, 0x32); U32(220, 24); U32(224, 1);
        }
        return bytes;
    }
}
