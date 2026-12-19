using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Sunder.App.Services;

[SupportedOSPlatform("macos")]
internal sealed class MacOsWebViewInputShield : IDisposable
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private static readonly EventHandlerCallback Consume = static (_, _, _) => { };
    private static readonly Lazy<nint> ShieldClass = new(RegisterShield);
    private nint _shield;

    // A plain NSView wins the hit test but forwards events to its superview.
    // Consume the event before it can reach WebKit's native responder.
    private static nint RegisterShield()
    {
        var shield = objc_allocateClassPair(Class("NSView"), "SunderNativeTabInputShield", 0);
        if (shield == 0) throw new InvalidOperationException("Could not register the native input shield.");
        var callback = Marshal.GetFunctionPointerForDelegate(Consume);
        foreach (var name in new[]
        {
            "mouseDown:", "mouseUp:", "mouseDragged:", "mouseMoved:", "rightMouseDown:", "rightMouseUp:",
            "rightMouseDragged:", "otherMouseDown:", "otherMouseUp:", "otherMouseDragged:", "scrollWheel:",
            "pressureChangeWithEvent:", "magnifyWithEvent:", "rotateWithEvent:", "swipeWithEvent:", "smartMagnifyWithEvent:",
        })
            if (!class_addMethod(shield, Selector(name), callback, "v@:@"))
                throw new InvalidOperationException($"Could not install the native input handler for {name}.");
        objc_registerClassPair(shield);
        return shield;
    }

    internal MacOsWebViewInputShield(nint webView)
    {
        if (Send(webView, Selector("superview")) == 0)
            throw new InvalidOperationException("The WKWebView is not attached.");
        var viewClass = Class("NSView");
        _shield = Send(Send(ShieldClass.Value, Selector("alloc")), Selector("init"));
        if (_shield == 0) throw new InvalidOperationException("Could not create the native input shield.");
        try
        {
            SendBoolean(_shield, Selector("setTranslatesAutoresizingMaskIntoConstraints:"), false);
            // Avalonia overlays cannot intercept events sent to a native child.
            // The shield sits above WebKit's content and follows the tab when it is reparented.
            AddSubview(webView, Selector("addSubview:positioned:relativeTo:"), _shield, 1, 0);
            foreach (var edge in new[] { "leadingAnchor", "trailingAnchor", "topAnchor", "bottomAnchor" })
            {
                var selector = Selector(edge);
                var shieldAnchor = Send(_shield, selector);
                var browserAnchor = Send(webView, selector);
                var constraint = SendObject(shieldAnchor, Selector("constraintEqualToAnchor:"), browserAnchor);
                SendBoolean(constraint, Selector("setActive:"), true);
            }
            var window = Send(webView, Selector("window"));
            var responder = Send(window, Selector("firstResponder"));
            if (responder != 0 && Query(responder, Selector("isKindOfClass:"), viewClass)
                && (responder == webView || Query(responder, Selector("isDescendantOf:"), webView))
                && !Query(window, Selector("makeFirstResponder:"), 0))
                throw new InvalidOperationException("The native tab could not release keyboard focus.");
            Send(_shield, Selector("layoutSubtreeIfNeeded"));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (_shield == 0) return;
        _ = Send(_shield, Selector("removeFromSuperview"));
        _ = Send(_shield, Selector("release"));
        _shield = 0;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void EventHandlerCallback(nint target, nint selector, nint input);
    [DllImport(ObjC)] private static extern nint objc_allocateClassPair(nint superclass, string name, nuint extraBytes);
    [DllImport(ObjC)] private static extern void objc_registerClassPair(nint target);
    [DllImport(ObjC)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool class_addMethod(nint target, nint selector, nint implementation, string types);
    [DllImport(ObjC, EntryPoint = "objc_getClass")] private static extern nint Class(string name);
    [DllImport(ObjC, EntryPoint = "sel_registerName")] private static extern nint Selector(string name);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint Send(nint target, nint selector);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint SendObject(nint target, nint selector, nint argument);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool Query(nint target, nint selector, nint argument);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendBoolean(nint target, nint selector, [MarshalAs(UnmanagedType.I1)] bool argument);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void AddSubview(nint target, nint selector, nint child, nint placement, nint relativeTo);
}
