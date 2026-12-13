namespace Octopus.Platform;

/// <summary>Optional platform hook for requesting a coalesced redraw of the native view behind a text input.</summary>
public interface INativeViewRedraw
{
    /// <summary>The exact platform handle descriptor this service accepts, or null when the platform opts out.</summary>
    string? ExpectedHandleDescriptor { get; }

    /// <summary>
    /// Marks a native view as needing display. The handle is borrowed by the caller and is used only for the duration
    /// of this synchronous request.
    /// </summary>
    void RequestRedraw(IntPtr nativeViewHandle);
}

/// <summary>No-op fallback for platforms whose ordinary rendering path needs no native assist.</summary>
public sealed class NoNativeViewRedraw : INativeViewRedraw
{
    public string? ExpectedHandleDescriptor => null;

    public void RequestRedraw(IntPtr nativeViewHandle)
    {
    }
}
