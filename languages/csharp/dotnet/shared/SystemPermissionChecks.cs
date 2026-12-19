using System.Runtime.InteropServices;

namespace Sunder;

// These calls always inspect the calling process. Compile into each owner so the
// desktop never substitutes its own status for the Supervisor's.
internal static class SystemPermissionChecks
{
    private const string Graphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

    internal static bool Supports(string permission) =>
        OperatingSystem.IsMacOS() && permission is "AppManagement" or "Accessibility" or "ScreenRecording" or "InputMonitoring"
        || OperatingSystem.IsWindows() && permission is "Camera" or "Microphone";

    internal static bool? Check(string permission)
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362))
            return permission switch
            {
                "Camera" => Windows.Check("webcam"),
                "Microphone" => Windows.Check("microphone"),
                _ => null,
            };
        if (!OperatingSystem.IsMacOSVersionAtLeast(10, 15)) return null;
        return permission switch
        {
            "Accessibility" => AXIsProcessTrusted(),
            "ScreenRecording" => CGPreflightScreenCaptureAccess(),
            "InputMonitoring" => CGPreflightListenEventAccess(),
            // No non-interactive App Management check. Never probe by writing to an app.
            _ => null,
        };
    }

    [DllImport("/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool AXIsProcessTrusted();

    [DllImport(Graphics)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CGPreflightScreenCaptureAccess();

    [DllImport(Graphics)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CGPreflightListenEventAccess();

    // Use the public WinRT ABI from the portable host. No device is opened and
    // no request method is called. Unpackaged desktop apps can lack a declared
    // capability; that case supplies no evidence about the privacy switch.
    private static class Windows
    {
        private const string Capability = "Windows.Security.Authorization.AppCapabilityAccess.AppCapability";
        private static readonly Guid Statics = new("7c353e2a-46ee-44e5-af3d-6ad3fc49bd22");

        internal static bool? Check(string name)
        {
            if (RoInitialize(1 /* RO_INIT_MULTITHREADED */) < 0) return null;
            nint type = 0, key = 0, factory = 0, instance = 0;
            try
            {
                if (WindowsCreateString(Capability, Capability.Length, out type) < 0 ||
                    WindowsCreateString(name, name.Length, out key) < 0 ||
                    RoGetActivationFactory(type, in Statics, out factory) < 0) return null;
                // IInspectable has six entries. Create is the third IAppCapabilityStatics
                // method; CheckAccess is the fourth IAppCapability method.
                if (Method<Create>(factory, 8)(factory, key, out instance) < 0 ||
                    Method<CheckAccess>(instance, 9)(instance, out var status) < 0) return null;
                return status switch
                {
                    4 => true, // Allowed
                    0 or 2 => false, // DeniedBySystem or DeniedByUser
                    _ => null, // NotDeclaredByApp, UserPromptRequired, future values
                };
            }
            finally
            {
                if (instance != 0) Marshal.Release(instance);
                if (factory != 0) Marshal.Release(factory);
                if (key != 0) WindowsDeleteString(key);
                if (type != 0) WindowsDeleteString(type);
                RoUninitialize();
            }
        }

        private static T Method<T>(nint obj, int index) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), index * IntPtr.Size));

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Create(nint self, nint name, out nint capability);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CheckAccess(nint self, out int status);
        [DllImport("combase.dll")] private static extern int RoInitialize(int type);
        [DllImport("combase.dll")] private static extern void RoUninitialize();
        [DllImport("combase.dll")] private static extern int RoGetActivationFactory(nint type, in Guid id, out nint factory);
        [DllImport("combase.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern int WindowsCreateString(string value, int length, out nint result);
        [DllImport("combase.dll")] private static extern int WindowsDeleteString(nint value);
    }
}
