using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Sunder.App.Services;

[SupportedOSPlatform("macos")]
internal static class MacOsWebViewNavigation
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const string Policy = "webView:decidePolicyForNavigationAction:decisionHandler:";
    private static readonly PolicyCallback Decide = DecidePolicy;
    private static readonly ForwardCallback Forward = static (self, _, _) => Original(self);
    private static readonly RespondsCallback Responds = static (self, cmd, selector) => Query(Original(self), cmd, selector);
    private static readonly Lazy<nint> ProxyClass = new(RegisterProxy);
    [ThreadStatic] private static nint _subframeProxy;

    // NativeWebView raises NavigationStarted synchronously from the policy
    // callback, but its event args omit WKNavigationAction.targetFrame. Keep
    // the frame identity scoped to that callback and that particular tab.
    internal static bool IsSubframe(nint proxy) => proxy != 0 && proxy == _subframeProxy;

    internal static nint TrackFrames(nint webView)
    {
        var original = Send(webView, Selector("navigationDelegate"));
        if (original == 0 || !Query(original, Selector("respondsToSelector:"), Selector(Policy))) return 0;
        var key = ProxyClass.Value;
        if (original == objc_getAssociatedObject(webView, key)) return original;
        var proxy = Send(Send(key, Selector("alloc")), Selector("init"));
        if (proxy == 0) throw new InvalidOperationException("Could not create the WebKit navigation delegate.");
        // WKWebView.navigationDelegate is weak. Tie both objects to this
        // native view so late callbacks never depend on a managed handle.
        const nuint retainNonatomic = 1;
        objc_setAssociatedObject(proxy, key, original, retainNonatomic);
        objc_setAssociatedObject(webView, key, proxy, retainNonatomic);
        SetDelegate(webView, Selector("setNavigationDelegate:"), proxy);
        Release(proxy, Selector("release"));
        return proxy;
    }

    private static nint Original(nint proxy) => objc_getAssociatedObject(proxy, ProxyClass.Value);

    private static void DecidePolicy(nint self, nint cmd, nint webView, nint action, nint handler)
    {
        var target = Send(action, Selector("targetFrame"));
        var previous = _subframeProxy;
        // A missing target (e.g. a new window) is never proof of a child load.
        _subframeProxy = target != 0 && !IsMainFrame(target, Selector("isMainFrame")) ? self : 0;
        try { ForwardPolicy(Original(self), cmd, webView, action, handler); }
        finally { _subframeProxy = previous; }
    }

    private static nint RegisterProxy()
    {
        var type = objc_allocateClassPair(Class("NSObject"), "SunderTabNavigationDelegate", 0);
        var respondsSignature = RuntimeInformation.ProcessArchitecture == Architecture.X64 ? "c@::" : "B@::";
        if (type == 0
            || !class_addMethod(type, Selector(Policy), Marshal.GetFunctionPointerForDelegate(Decide), "v@:@@@?")
            || !class_addMethod(type, Selector("respondsToSelector:"), Marshal.GetFunctionPointerForDelegate(Responds), respondsSignature)
            || !class_addMethod(type, Selector("forwardingTargetForSelector:"), Marshal.GetFunctionPointerForDelegate(Forward), "@@::"))
            throw new InvalidOperationException("Could not register the WebKit navigation delegate.");
        objc_registerClassPair(type);
        return type;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void PolicyCallback(nint self, nint cmd, nint view, nint action, nint handler);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint ForwardCallback(nint self, nint cmd, nint selector);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool RespondsCallback(nint self, nint cmd, nint selector);
    [DllImport(ObjC)] private static extern nint objc_allocateClassPair(nint superclass, string name, nuint extraBytes);
    [DllImport(ObjC)] private static extern void objc_registerClassPair(nint type);
    [DllImport(ObjC)] [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool class_addMethod(nint type, nint selector, nint implementation, string types);
    [DllImport(ObjC)] private static extern nint objc_getAssociatedObject(nint target, nint key);
    [DllImport(ObjC)] private static extern void objc_setAssociatedObject(nint target, nint key, nint value, nuint policy);
    [DllImport(ObjC, EntryPoint = "objc_getClass")] private static extern nint Class(string name);
    [DllImport(ObjC, EntryPoint = "sel_registerName")] private static extern nint Selector(string name);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint Send(nint target, nint selector);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern void Release(nint target, nint selector);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern void SetDelegate(nint target, nint selector, nint value);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool Query(nint target, nint selector, nint argument);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool IsMainFrame(nint target, nint selector);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void ForwardPolicy(nint target, nint selector, nint view, nint action, nint handler);
}
