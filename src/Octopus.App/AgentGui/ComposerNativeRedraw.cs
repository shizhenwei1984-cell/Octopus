using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Octopus.App.Composition;
using Octopus.Platform;

namespace Octopus.App.AgentGui;

/// <summary>
/// Links the focused composer's text echo to the platform's coalesced native redraw without changing input routing.
/// </summary>
internal static class ComposerNativeRedraw
{
    public static void Attach(TextBox input)
    {
        if (AppHost.TryGetExisting<INativeViewRedraw>() is not { } redraw) return;
        if (redraw.ExpectedHandleDescriptor is not { Length: > 0 } expectedHandleDescriptor) return;

        input.AddHandler(InputElement.TextInputEvent, (_, e) =>
        {
            if (!input.IsFocused || string.IsNullOrEmpty(e.Text)) return;
            var platformHandle = TopLevel.GetTopLevel(input)?.TryGetPlatformHandle();
            if (ResolveNativeViewHandle(platformHandle, expectedHandleDescriptor) is not IntPtr nativeViewHandle) return;
            redraw.RequestRedraw(nativeViewHandle);
        }, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private static IntPtr? ResolveNativeViewHandle(IPlatformHandle? platformHandle, string expectedHandleDescriptor)
    {
        if (platformHandle is null) return null;
        if (string.Equals(expectedHandleDescriptor, "NSView", StringComparison.Ordinal) &&
            platformHandle is IMacOSTopLevelPlatformHandle macHandle)
        {
            var nsView = macHandle.NSView;
            return nsView == IntPtr.Zero ? null : nsView;
        }
        if (!string.Equals(platformHandle.HandleDescriptor, expectedHandleDescriptor, StringComparison.Ordinal)) return null;
        var handle = platformHandle.Handle;
        return handle == IntPtr.Zero ? null : handle;
    }
}
