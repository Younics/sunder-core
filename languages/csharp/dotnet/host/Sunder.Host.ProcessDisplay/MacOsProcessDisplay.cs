using System.Runtime.InteropServices;

namespace Sunder;

internal static class MacOsProcessDisplay
{
    private const string Foundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string Services = "/System/Library/Frameworks/CoreServices.framework/CoreServices";
    internal const string StartupHooks = "DOTNET_STARTUP_HOOKS";

    internal static string WorkerName(string packageId) => $"Sunder Worker ({packageId})";

    internal static void Register(string name)
    {
        if (!OperatingSystem.IsMacOS()) return;

        // Activity Monitor reads the Launch Services record. Like libuv on
        // Darwin, use the optional check-in entry point without starting AppKit.
        try
        {
            var main = CFBundleGetMainBundle();
            var original = main == 0 ? 0 : CFBundleGetInfoDictionary(main);
            if (original == 0) return;
            var info = CFDictionaryCreateMutableCopy(0, 0, original);
            if (info == 0) return;
            try
            {
                SetBackgroundOnly(info);
                // CFBundleDisplayName alone leaves the launcher name in the table.
                SetString(info, "CFBundleName", name);

                // The Runtime and the managed Worker hook live in the signed
                // Supervisor's Resources. Use its icon, retaining each process's
                // own executable and identifier. Never consult the package cwd.
                var bundle = MacOsSupervisorBundle.RuntimeBundlePath(typeof(MacOsProcessDisplay).Assembly.Location);
                if (bundle is not null) SetString(info, "LSBundlePath", bundle);
                _ = CheckIn(-2 /* current session */, info);
            }
            finally
            {
                CFRelease(info);
            }
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            // A missing system entry point must never prevent activation.
        }
    }

    private static void SetBackgroundOnly(nint info)
    {
        var library = NativeLibrary.Load(Foundation);
        try
        {
            var background = Marshal.ReadIntPtr(NativeLibrary.GetExport(library, "kCFBooleanTrue"));
            Set(info, "LSBackgroundOnly", background);
        }
        finally { NativeLibrary.Free(library); }
    }

    private static void SetString(nint info, string key, string text)
    {
        var value = CFStringCreateWithCString(0, text, Utf8);
        if (value == 0) return;
        try { Set(info, key, value); }
        finally { CFRelease(value); }
    }

    private static void Set(nint info, string key, nint value)
    {
        var field = CFStringCreateWithCString(0, key, Utf8);
        if (field == 0) return;
        try { CFDictionarySetValue(info, field, value); }
        finally { CFRelease(field); }
    }

    private const uint Utf8 = 0x08000100;
    [DllImport(Services, EntryPoint = "_LSApplicationCheckIn")] private static extern nint CheckIn(int session, nint info);
    [DllImport(Foundation)] private static extern nint CFBundleGetMainBundle();
    [DllImport(Foundation)] private static extern nint CFBundleGetInfoDictionary(nint bundle);
    [DllImport(Foundation)] private static extern nint CFDictionaryCreateMutableCopy(nint allocator, nint capacity, nint dictionary);
    [DllImport(Foundation)] private static extern void CFDictionarySetValue(nint dictionary, nint key, nint value);
    [DllImport(Foundation)] private static extern nint CFStringCreateWithCString(nint allocator, [MarshalAs(UnmanagedType.LPUTF8Str)] string text, uint encoding);
    [DllImport(Foundation)] private static extern void CFRelease(nint value);
}
