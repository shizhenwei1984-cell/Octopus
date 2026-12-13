using Avalonia;
using Avalonia.Controls;
using Octopus.App.AgentGui;

namespace Octopus.App.Workspace;

/// <summary>
/// A hidden logical parent for local agent GUI tabs. Arc keeps only the front pane in its visual tree; keeping the
/// conversation view rooted here avoids re-running logical-tree attachment, resource lookup and style evaluation every
/// time a warm tab is selected again.
/// </summary>
internal sealed class WarmAgentLogicalOwner : Control
{
    public WarmAgentLogicalOwner()
    {
        IsVisible = false;
        IsHitTestVisible = false;
        Focusable = false;
        Width = 0;
        Height = 0;
    }

    internal void Attach(AgentGuiTabView view)
    {
        if (!ReferenceEquals(view.Parent, this))
        {
            LogicalChildren.Add(view);
        }
    }

    internal void Detach(AgentGuiTabView view)
    {
        if (ReferenceEquals(view.Parent, this))
        {
            LogicalChildren.Remove(view);
        }
    }
}

/// <summary>
/// The lightweight pane content Arc swaps in and out. The expensive agent view is only its visual child, so routed
/// input, layout and rendering still follow the real visual tree while the logical parent remains stable.
/// </summary>
internal sealed class WarmAgentVisualHost : Control
{
    private bool _hasVisualChild;

    private readonly WarmAgentLogicalOwner? _logicalOwner;

    internal WarmAgentVisualHost(AgentGuiTabView view, WarmAgentLogicalOwner? logicalOwner)
    {
        View = view;
        _logicalOwner = logicalOwner;
    }

    internal AgentGuiTabView View { get; }

    internal void Release()
    {
        ReleaseVisualChild();
        _logicalOwner?.Detach(View);
        InvalidateMeasure();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _logicalOwner?.Attach(View);
        if (!_hasVisualChild)
        {
            VisualChildren.Add(View);
            _hasVisualChild = true;
            InvalidateMeasure();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        ReleaseVisualChild();
    }

    private void ReleaseVisualChild()
    {
        if (!_hasVisualChild)
        {
            return;
        }
        VisualChildren.Remove(View);
        _hasVisualChild = false;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (!_hasVisualChild)
        {
            return default;
        }
        View.Measure(availableSize);
        return View.DesiredSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (_hasVisualChild)
        {
            View.Arrange(new Rect(finalSize));
        }
        return finalSize;
    }
}
