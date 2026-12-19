using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Sunder.App.Bridge;

namespace Sunder.App.Services;

[SupportedOSPlatform("linux")]
internal static class GtkWebViewInput
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Source(nint data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int CanNavigate(nint view);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Navigate(nint view);
    private static readonly Source Dispatch = Run;

    internal static Task SetSensitiveAsync(nint view, bool enabled) => Schedule(() =>
    {
        SetSensitive(view, enabled ? 1 : 0);
        return true;
    });

    // A resource callback on GLib can be waiting for Avalonia's UI thread.
    // NativeWebView.GoBack/GoForward synchronously query GLib from that same
    // UI thread. Check and apply the action in a single GLib callback instead.
    internal static Task<bool> TryNavigateHistoryAsync(nint view, AppNativeBrowserHistoryActionV1 action)
        => Schedule(() =>
        {
            var operation = action switch
            {
                AppNativeBrowserHistoryActionV1.Back => "go_back",
                AppNativeBrowserHistoryActionV1.Forward => "go_forward",
                AppNativeBrowserHistoryActionV1.Reload => "reload",
                _ => throw new ArgumentOutOfRangeException(nameof(action)),
            };
            nint library = 0;
            foreach (var name in new[] { "libwebkit2gtk-4.1.so.0", "libwebkit2gtk-4.0.so.37" })
                if ((library = OpenLibrary(name, 2 | 4 /* RTLD_NOW | RTLD_NOLOAD */)) != 0) break;
            if (library == 0) throw new InvalidOperationException("The active WebKitGTK library could not be located.");
            try
            {
                if (action != AppNativeBrowserHistoryActionV1.Reload &&
                    Marshal.GetDelegateForFunctionPointer<CanNavigate>(
                        NativeLibrary.GetExport(library, "webkit_web_view_can_" + operation))(view) == 0) return false;
                Marshal.GetDelegateForFunctionPointer<Navigate>(
                    NativeLibrary.GetExport(library, "webkit_web_view_" + operation))(view);
                return true;
            }
            finally { NativeLibrary.Free(library); }
        });

    private sealed record Operation(Func<bool> Apply, TaskCompletionSource<bool> Completion);

    private static Task<bool> Schedule(Func<bool> apply)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var root = GCHandle.Alloc(new Operation(apply, completion));
        if (IdleAdd(0, Dispatch, GCHandle.ToIntPtr(root), 0) != 0) return completion.Task;
        root.Free();
        throw new InvalidOperationException("WebKitGTK input could not be scheduled.");
    }

    private static int Run(nint data)
    {
        var root = GCHandle.FromIntPtr(data);
        var operation = (Operation)root.Target!;
        root.Free();
        try { operation.Completion.TrySetResult(operation.Apply()); }
        catch (Exception error) { operation.Completion.TrySetException(error); }
        return 0;
    }

    [DllImport("libdl.so.2", EntryPoint = "dlopen")] private static extern nint OpenLibrary([MarshalAs(UnmanagedType.LPUTF8Str)] string name, int flags);
    [DllImport("libglib-2.0.so.0", EntryPoint = "g_idle_add_full")] private static extern uint IdleAdd(int priority, Source callback, nint data, nint destroy);
    [DllImport("libgtk-3.so.0", EntryPoint = "gtk_widget_set_sensitive")] private static extern void SetSensitive(nint widget, int sensitive);
}
