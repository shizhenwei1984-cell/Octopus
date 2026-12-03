using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using TKCode.Arc;

namespace Octopus.App.AgentGui;

/// <summary>
/// Single-control host for <see cref="MarkdownBlockViewModel"/> that feeds <see cref="Markdown.Stream"/>
/// natively during live token streaming (incremental worker-thread parsing &amp; syntax highlighting with
/// VSync pacing) and switches to <see cref="Markdown.Text"/> for static / replayed blocks without ever
/// allocating a second <see cref="Markdown"/> control.
/// </summary>
public sealed class BoundMarkdown : Decorator
{
    public static readonly StyledProperty<MarkdownBlockViewModel?> BlockProperty =
        AvaloniaProperty.Register<BoundMarkdown, MarkdownBlockViewModel?>(nameof(Block));

    private readonly Markdown _markdown = new();
    private MarkdownBlockViewModel? _subscribed;
    private StreamMark.Avalonia.MarkdownStream? _activeStream;
    private bool _sealedInPlace;
    private bool _attached;

    public BoundMarkdown()
    {
        Child = _markdown;
    }

    public MarkdownBlockViewModel? Block
    {
        get => GetValue(BlockProperty);
        set => SetValue(BlockProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BlockProperty)
        {
            _activeStream = null;
            _sealedInPlace = false;
            UpdateSubscription(change.GetNewValue<MarkdownBlockViewModel?>());
            if (_attached)
            {
                SyncSource();
            }
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        UpdateSubscription(Block);
        SyncSource();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _attached = false;
        UpdateSubscription(null);
        // Release the completed stream once off-screen so GC can reclaim its parser state; re-attach hydrates from StaticText.
        if (_sealedInPlace)
        {
            _markdown.Stream = null;
            _activeStream = null;
            _sealedInPlace = false;
        }
    }

    private void UpdateSubscription(MarkdownBlockViewModel? target)
    {
        var next = _attached ? target : null;
        if (ReferenceEquals(_subscribed, next)) return;
        _subscribed?.PropertyChanged -= OnBlockPropertyChanged;
        _subscribed = next;
        _subscribed?.PropertyChanged += OnBlockPropertyChanged;
    }

    private void OnBlockPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MarkdownBlockViewModel.Stream) or nameof(MarkdownBlockViewModel.StaticText) or null)
        {
            SyncSource();
        }
    }

    private void SyncSource()
    {
        var block = Block;
        if (block is null)
        {
            _activeStream = null;
            _sealedInPlace = false;
            if (_markdown.Stream is not null) _markdown.Stream = null;
            if (!string.IsNullOrEmpty(_markdown.Text)) _markdown.Text = "";
            return;
        }

        if (block.Stream is { } stream)
        {
            _sealedInPlace = false;
            if (!ReferenceEquals(_markdown.Stream, stream))
            {
                _activeStream = stream;
                _markdown.Stream = stream;
            }
            return;
        }

        // Fast path: when Seal() completes the exact stream this attached control was already rendering,
        // stream.Complete() has already finalized the StreamMark visual tree (syntax highlighting + Mermaid).
        // Keep the live visual tree intact instead of discarding it and synchronously re-parsing on the UI thread.
        if (_activeStream is not null && ReferenceEquals(_markdown.Stream, _activeStream))
        {
            _sealedInPlace = true;
            return;
        }

        _activeStream = null;
        _sealedInPlace = false;
        var clearedStream = false;
        if (_markdown.Stream is not null)
        {
            _markdown.Stream = null;
            clearedStream = true;
        }
        var text = block.StaticText ?? "";
        if (clearedStream || !string.Equals(_markdown.Text, text, StringComparison.Ordinal))
        {
            if (clearedStream && string.Equals(_markdown.Text, text, StringComparison.Ordinal))
            {
                _markdown.Text = "";
            }
            _markdown.Text = text;
        }
    }
}
