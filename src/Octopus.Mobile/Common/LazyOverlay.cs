using Avalonia.Controls;

namespace Octopus.Mobile.Common;

/// <summary>
/// Mounts detached XAML overlay controls into an active host panel on first open while preserving their
/// canonical XAML stacking order (so nested sheets and dialogs always sit above their parent sheets).
/// </summary>
internal static class LazyOverlay
{
    public static bool EnsureMounted(Panel activeHost, Control overlay, Control[] zOrder)
    {
        if (overlay.Parent is not null) return false;
        var targetOrder = Array.IndexOf(zOrder, overlay);
        if (targetOrder >= 0)
        {
            for (var i = 0; i < activeHost.Children.Count; i++)
            {
                var existingOrder = Array.IndexOf(zOrder, activeHost.Children[i]);
                if (existingOrder > targetOrder)
                {
                    activeHost.Children.Insert(i, overlay);
                    return true;
                }
            }
        }
        activeHost.Children.Add(overlay);
        return true;
    }
}
