using System.Runtime.InteropServices;

namespace Octopus.Platform.MacOS;

/// <summary>
/// Requests a coalesced layer redraw for a borrowed <c>NSView</c> on the UI thread.
/// </summary>
public sealed class MacNativeViewRedraw : INativeViewRedraw
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";

    public string? ExpectedHandleDescriptor => "NSView";

    public void RequestRedraw(IntPtr nativeViewHandle)
    {
        if (nativeViewHandle == IntPtr.Zero) return;
        try
        {
            var layer = Send(nativeViewHandle, Sel("layer"));
            if (layer == IntPtr.Zero) return;
            SendVoid(layer, Sel("setNeedsDisplay"));
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            // Without Objective-C interop there is no native layer to invalidate; Avalonia's own path still applies.
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Globalization", "CA2101", Justification = "Unix C API taking UTF-8; marshalled explicitly as LPUTF8Str.")]
    [DllImport(ObjC, EntryPoint = "sel_registerName")]
    private static extern IntPtr Sel([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr Send(IntPtr receiver, IntPtr selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendVoid(IntPtr receiver, IntPtr selector);
}
