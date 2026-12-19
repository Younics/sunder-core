using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Sunder.App.Services;

namespace Sunder.App.Views;

internal static class MacOsSettingsPlacement
{
    internal static async Task<(PixelPoint Origin, int ArrowAngle)> LocateAsync(Window helper, CancellationToken token)
    {
        PixelRect? settings = null;
        try
        {
            // A cold launch takes several frames. Only observe window bounds
            // during opening, never capture the screen or control Settings.
            for (var i = 0; i < 12; ++i)
            {
                await Task.Delay(150, token);
                var next = await Task.Run(Native.GetSettingsBounds, token);
                if (next is not null && next == settings) break;
                settings = next;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException && AppPackageUiFaultPolicy.IsRecoverable(ex))
        {
            AppSessionLog.WriteError("Could not locate System Settings.", ex);
        }
        token.ThrowIfCancellationRequested();
        var screen = (settings is { } frame ? helper.Screens.ScreenFromPoint(frame.Center) : null)
            ?? helper.Screens.ScreenFromWindow(helper) ?? helper.Screens.Primary;
        return screen is null ? (helper.Position, 0)
            : Place(screen.WorkingArea, settings, PixelSize.FromSize(helper.ClientSize, screen.Scaling));
    }

    internal static (PixelPoint Origin, int ArrowAngle) Place(PixelRect area, PixelRect? settings, PixelSize size)
    {
        const int gap = 10;
        var right = Math.Max(area.X, area.Right - size.Width);
        var bottom = Math.Max(area.Y, area.Bottom - size.Height);
        var x = Math.Clamp((settings ?? area).Center.X - size.Width / 2, area.X, right);
        if (settings is not { } frame)
            return (new PixelPoint(x, Math.Max(area.Y, bottom - gap)), 0);
        if (frame.Bottom + gap <= bottom && frame.Bottom >= area.Y)
            return (new PixelPoint(x, frame.Bottom + gap), 0);
        var y = Math.Clamp(frame.Bottom - size.Height, area.Y, bottom);
        if (frame.Right + gap <= right)
            return (new PixelPoint(frame.Right + gap, y), -90);
        if (frame.X - size.Width - gap >= area.X)
            return (new PixelPoint(frame.X - size.Width - gap, y), 90);
        if (frame.Y - size.Height - gap >= area.Y)
            return (new PixelPoint(x, frame.Y - size.Height - gap), 180);
        // On small displays keep the app list visible to the right.
        return (new PixelPoint(Math.Min(right, area.X + gap), Math.Max(area.Y, bottom - gap)), 0);
    }

    private static class Native
    {
        private const string Graphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
        private const string Foundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
        private static readonly nint Library = NativeLibrary.Load(Graphics);
        private static readonly nint OwnerPid = Key("kCGWindowOwnerPID");
        private static readonly nint Layer = Key("kCGWindowLayer");
        private static readonly nint Bounds = Key("kCGWindowBounds");

        private static nint Key(string name) => Marshal.ReadIntPtr(NativeLibrary.GetExport(Library, name));

        internal static PixelRect? GetSettingsBounds()
        {
            var processes = Process.GetProcessesByName("System Settings");
            if (processes.Length == 0) return null;
            var windows = CGWindowListCopyWindowInfo(1 /* on screen only */, 0);
            try
            {
                if (windows == 0) return null;
                var count = CFArrayGetCount(windows);
                for (var i = 0; i < count; ++i)
                {
                    var info = CFArrayGetValueAtIndex(windows, i);
                    var pid = Number(info, OwnerPid);
                    if (pid is null || !processes.Any(process => process.Id == pid) || Number(info, Layer) != 0) continue;
                    var bounds = CFDictionaryGetValue(info, Bounds);
                    if (bounds != 0 && CGRectMakeWithDictionaryRepresentation(bounds, out var rect)
                        && rect.Width >= 400 && rect.Height >= 300)
                        return new PixelRect((int)rect.X, (int)rect.Y, (int)rect.Width, (int)rect.Height);
                }
                return null;
            }
            finally
            {
                if (windows != 0) CFRelease(windows);
                foreach (var process in processes) process.Dispose();
            }
        }

        private static int? Number(nint info, nint key)
        {
            var number = CFDictionaryGetValue(info, key);
            return number != 0 && CFNumberGetValue(number, 3 /* SInt32 */, out var value) ? value : null;
        }

        [StructLayout(LayoutKind.Sequential)]
        private readonly record struct CGRect(double X, double Y, double Width, double Height);
        [DllImport(Graphics)] private static extern nint CGWindowListCopyWindowInfo(uint options, uint relativeTo);
        [DllImport(Graphics)] [return: MarshalAs(UnmanagedType.I1)]
        private static extern bool CGRectMakeWithDictionaryRepresentation(nint dictionary, out CGRect rect);
        [DllImport(Foundation)] private static extern nint CFArrayGetCount(nint array);
        [DllImport(Foundation)] private static extern nint CFArrayGetValueAtIndex(nint array, nint index);
        [DllImport(Foundation)] private static extern nint CFDictionaryGetValue(nint dictionary, nint key);
        [DllImport(Foundation)] [return: MarshalAs(UnmanagedType.I1)]
        private static extern bool CFNumberGetValue(nint number, nint type, out int value);
        [DllImport(Foundation)] private static extern void CFRelease(nint value);
    }
}
