using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Sunder.Companions;

// Pass the seed directly to Security.framework. Never invoke a shell or
// place the credential in the argument list of a child process.
[SupportedOSPlatform("macos")]
internal sealed class MacCompanionKeychain : ICompanionKeyVault
{
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const string Foundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string Service = "dev.sunder.companion.v1";
    private const uint Utf8 = 0x08000100;

    public byte[] Store(string account, byte[] seed)
    {
        using var query = new Query(account);
        query.SetData(seed);
        Check(SecItemAdd(query.Dictionary, 0));
        return [];
    }

    public byte[] Load(string account, byte[] envelope)
    {
        if (envelope.Length != 0) throw CompanionKeyVault.Invalid();
        using var query = new Query(account);
        query.RequestData();
        Check(SecItemCopyMatching(query.Dictionary, out var data));
        if (data == 0) throw CompanionKeyVault.Invalid();
        try
        {
            if (CFGetTypeID(data) != CFDataGetTypeID()) throw CompanionKeyVault.Invalid();
            var length = CFDataGetLength(data);
            if (length is not (32 or 64)) throw CompanionKeyVault.Invalid();
            var seed = new byte[(int)length];
            Marshal.Copy(CFDataGetBytePtr(data), seed, 0, seed.Length);
            return seed;
        }
        finally { CFRelease(data); }
    }

    public void Delete(string account)
    {
        using var query = new Query(account);
        var status = SecItemDelete(query.Dictionary);
        if (status != -25300) Check(status); // errSecItemNotFound
    }

    private static void Check(int status)
    {
        if (status != 0) throw new IOException($"Keychain could not access a companion key (status {status}).");
    }

    private sealed class Query : IDisposable
    {
        private readonly nint _security;
        private readonly nint _foundation;
        internal nint Dictionary { get; }

        internal Query(string account)
        {
            try
            {
                _security = NativeLibrary.Load(Security);
                _foundation = NativeLibrary.Load(Foundation);
                Dictionary = CFDictionaryCreateMutable(0, 0,
                    NativeLibrary.GetExport(_foundation, "kCFTypeDictionaryKeyCallBacks"),
                    NativeLibrary.GetExport(_foundation, "kCFTypeDictionaryValueCallBacks"));
                if (Dictionary == 0) throw CompanionKeyVault.Invalid();
                CFDictionarySetValue(Dictionary, Key("kSecClass"), Key("kSecClassGenericPassword"));
                SetOwned("kSecAttrService", CFStringCreateWithCString(0, Service, Utf8));
                SetOwned("kSecAttrAccount", CFStringCreateWithCString(0, account, Utf8));
            }
            catch { Dispose(); throw; }
        }

        private nint Key(string name) => Marshal.ReadIntPtr(NativeLibrary.GetExport(_security, name));

        internal void RequestData() => CFDictionarySetValue(Dictionary, Key("kSecReturnData"),
            Marshal.ReadIntPtr(NativeLibrary.GetExport(_foundation, "kCFBooleanTrue")));

        internal void SetData(byte[] bytes) => SetOwned("kSecValueData", CFDataCreate(0, bytes, bytes.Length));

        private void SetOwned(string name, nint value)
        {
            if (value == 0) throw CompanionKeyVault.Invalid();
            try { CFDictionarySetValue(Dictionary, Key(name), value); }
            finally { CFRelease(value); }
        }

        public void Dispose()
        {
            if (Dictionary != 0) CFRelease(Dictionary);
            if (_foundation != 0) NativeLibrary.Free(_foundation);
            if (_security != 0) NativeLibrary.Free(_security);
        }
    }

    [DllImport(Security)] private static extern int SecItemAdd(nint attributes, nint result);
    [DllImport(Security)] private static extern int SecItemCopyMatching(nint query, out nint data);
    [DllImport(Security)] private static extern int SecItemDelete(nint query);
    [DllImport(Foundation)] private static extern nint CFDictionaryCreateMutable(nint allocator, nint capacity, nint keys, nint values);
    [DllImport(Foundation)] private static extern void CFDictionarySetValue(nint dictionary, nint key, nint value);
    [DllImport(Foundation)] private static extern nint CFStringCreateWithCString(nint allocator, [MarshalAs(UnmanagedType.LPUTF8Str)] string text, uint encoding);
    [DllImport(Foundation)] private static extern nint CFDataCreate(nint allocator, byte[] bytes, nint length);
    [DllImport(Foundation)] private static extern nint CFDataGetBytePtr(nint data);
    [DllImport(Foundation)] private static extern nint CFDataGetLength(nint data);
    [DllImport(Foundation)] private static extern nuint CFGetTypeID(nint data);
    [DllImport(Foundation)] private static extern nuint CFDataGetTypeID();
    [DllImport(Foundation)] private static extern void CFRelease(nint value);
}
