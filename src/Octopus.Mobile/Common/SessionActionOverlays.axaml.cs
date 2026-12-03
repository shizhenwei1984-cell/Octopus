using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using TKCode.Arc.Mobile;

namespace Octopus.Mobile.Common;

/// <summary>The overlays of <see cref="SessionActionsViewModel"/>: put one in a page's Overlay with the page's actions as its DataContext.</summary>
public partial class SessionActionOverlays : UserControl
{
    private readonly Control[] _overlayOrder;
    private SessionActionsViewModel? _actions;

    public SessionActionOverlays()
    {
        InitializeComponent();
        _overlayOrder = [Menu, RenameSheet, CloseDialog];
        // Detach hidden overlays until first open (preserving XAML NameScope for FindControl/tests).
        OverlayStagingHost.Children.Clear();
    }

    /// <summary>The rows of the menu as shown last, for tests.</summary>
    public IReadOnlyList<string> MenuLabels => [.. Menu.Actions.Select(action => action.Content?.ToString() ?? "")];

    public bool IsMenuOpen => Menu.IsOpen;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        BindActions(DataContext as SessionActionsViewModel);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        BindActions(DataContext as SessionActionsViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        BindActions(null);
    }

    private void BindActions(SessionActionsViewModel? next)
    {
        if (ReferenceEquals(_actions, next)) return;
        if (_actions is not null)
        {
            _actions.MenuRequested -= OnMenuRequested;
            _actions.Notice -= OnNotice;
            _actions.PropertyChanged -= OnActionsPropertyChanged;
        }
        _actions = next;
        if (_actions is not null)
        {
            _actions.MenuRequested += OnMenuRequested;
            _actions.Notice += OnNotice;
            _actions.PropertyChanged += OnActionsPropertyChanged;
            SyncLazyMounts();
        }
    }

    private void OnActionsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(SessionActionsViewModel.IsRenameOpen):
            case nameof(SessionActionsViewModel.IsCloseOpen):
                SyncLazyMounts();
                break;
        }
    }

    private void SyncLazyMounts()
    {
        if (_actions is null) return;
        if (_actions.IsRenameOpen) LazyOverlay.EnsureMounted(ActiveOverlayHost, RenameSheet, _overlayOrder);
        if (_actions.IsCloseOpen) LazyOverlay.EnsureMounted(ActiveOverlayHost, CloseDialog, _overlayOrder);
    }

    // ActionSheets take their rows as controls, not from an ItemsSource.
    private void OnMenuRequested(string title, string? message, IReadOnlyList<SessionMenuEntry> entries)
    {
        LazyOverlay.EnsureMounted(ActiveOverlayHost, Menu, _overlayOrder);
        Menu.Title = title;
        Menu.Message = message;
        Menu.Actions.Clear();
        foreach (var entry in entries)
        {
            Menu.Actions.Add(new ActionSheetItem { Content = entry.Label, Command = entry.Command, IsDestructive = entry.IsDestructive });
        }
        Menu.IsOpen = true;
    }

    private void OnNotice(string text) => Notices.Show(text);
}
