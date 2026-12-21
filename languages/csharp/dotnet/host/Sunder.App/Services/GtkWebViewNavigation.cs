using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Sunder.App.Services;

[SupportedOSPlatform("linux")]
internal static class GtkWebViewNavigation
{
    // WebKitGTK requests policy for every frame, including unnamed iframes.
    // Only the WebView's main load emits load-changed with WEBKIT_LOAD_STARTED.
    private const int LoadStarted = 0;
    private static readonly LoadChanged Changed = (view, loadEvent, data) =>
    {
        if (loadEvent == LoadStarted) ((Action<nint>)GCHandle.FromIntPtr(data).Target!)(view);
    };
    private static readonly ClosureNotify Release = (data, _) => GCHandle.FromIntPtr(data).Free();

    internal static void TrackDocument(nint view, Action<nint> started)
    {
        var root = GCHandle.Alloc(started);
        try
        {
            // Connect before the first navigation. GObject releases the callback
            // when the handler is gone, including on native view destruction.
            if (Connect(view, "load-changed", Changed, GCHandle.ToIntPtr(root), Release, 0) == 0)
                throw new InvalidOperationException("Could not track WebKitGTK document loads.");
        }
        catch
        {
            root.Free();
            throw;
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void LoadChanged(nint view, int loadEvent, nint data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ClosureNotify(nint data, nint closure);
    [DllImport("libgobject-2.0.so.0", EntryPoint = "g_signal_connect_data")]
    private static extern nuint Connect(nint view, [MarshalAs(UnmanagedType.LPUTF8Str)] string signal,
        LoadChanged callback, nint data, ClosureNotify destroy, int flags);
}
