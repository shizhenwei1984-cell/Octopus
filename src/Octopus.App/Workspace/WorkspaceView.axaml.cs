using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Octopus.App.Appearance;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Preview;
using TKCode.Arc;
using TKCode.Arc.Motion;

namespace Octopus.App.Workspace;

public partial class WorkspaceView : UserControl
{
    public static readonly StyledProperty<double> LeftInsetProperty =
        AvaloniaProperty.Register<WorkspaceView, double>(nameof(LeftInset));

    public static readonly StyledProperty<double> RightInsetProperty =
        AvaloniaProperty.Register<WorkspaceView, double>(nameof(RightInset));

    public static readonly StyledProperty<bool> HasRightChromeOverlayProperty =
        AvaloniaProperty.Register<WorkspaceView, bool>(nameof(HasRightChromeOverlay));

    private const double StripSide = 4;
    /// <summary>Space between the last tab and the "+", and between the "+" and whatever follows it.</summary>
    private const double AddGap = 2;
    /// <summary>Maximum number of project/bot dock layouts kept attached in <c>LayoutHost</c> to avoid visual-tree rebuilds on switch.</summary>
    private const int MaxResidentLayouts = 12;

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)]
    private static readonly Type? DockTabType = Type.GetType("TKCode.Arc.DockTab, TKCode.Arc.Dock");
    private static readonly Type? DockGroupViewType = Type.GetType("TKCode.Arc.DockGroupView, TKCode.Arc.Dock");
    private static readonly PropertyInfo? DockTabPaneProperty = DockTabType?.GetProperty("Pane");

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Grid, StripAddButton> _addButtons = [];
    private readonly List<Control> _residentLayouts = [];
    private Control? _currentHostedLayout;
    private MotionValue<double>? _switchProgress;
    private TranslateTransform? _incomingTranslate;
    private int _switchGeneration;
    private bool _isSwitchingLayout;
    private bool _switchAnimateSpatial;
    private double _incomingStartY;
    private WorkspaceViewModel? _model;
    private MenuSurface? _tabContextMenu;
    private string? _renamingPaneId;
    private bool _dockDragSuppressed;
    private string? _pressedDetachedTabPaneId;
    private Point _pressedDetachedTabPoint;

    internal bool IsRenamingTab => _renamingPaneId is not null;

    /// <summary>
    /// The group views and their strip rows/strips as the last walk of the tree found them, with where each group was then
    /// (<see cref="ApplyStrips"/>). Row, strip and origin are null when the group had none yet.
    /// </summary>
    private readonly List<(Control Group, Grid? Row, Control? Strip, Rect Bounds, Point? Origin)> _found = [];

    /// <summary>The view's own bounds at that walk.</summary>
    private Rect _foundIn;

    static WorkspaceView()
    {
        // Class handlers belong here: in the instance constructor every new view would add another pair.
        LeftInsetProperty.Changed.AddClassHandler<WorkspaceView>((view, _) =>
        {
            view.UpdateNonDockChrome();
            view.ApplyStrips();
        });
        RightInsetProperty.Changed.AddClassHandler<WorkspaceView>((view, _) => view.ApplyStrips());
        HasRightChromeOverlayProperty.Changed.AddClassHandler<WorkspaceView>((view, _) => view.UpdateNonDockChrome());
    }

    public WorkspaceView()
    {
        InitializeComponent();
        // Arc's internal DockTab already trims its title when the tab has a finite width.
        if (DockTabType is { } tabType)
        {
            Styles.Add(new Style(selector => selector.OfType(tabType))
            {
                Setters = { new Setter(MaxWidthProperty, new DynamicResourceExtension("OctopusTabMaxWidth")) },
            });
        }
        LayoutUpdated += (_, _) => ApplyStrips();
        AddHandler(PointerPressedEvent, OnStripPressedTunnel, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnWorkspacePointerReleasedTunnel, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerCaptureLostEvent, OnWorkspacePointerCaptureLostTunnel, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(ContextRequestedEvent, OnTabContextRequestedTunnel, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    /// <summary>
    /// The dock library drags the whole group when a press lands on the empty part of a tab strip, which is
    /// surprising next to a window title bar. Its drag gesture refuses to start while the layout is locked, and
    /// the press is dispatched in one go, so the layout is locked just for this press (tunnel runs before the
    /// gesture's bubble handler) and unlocked right after. Pressing a tab, its close button or the "+" is untouched.
    /// Double-clicking a renameable session/chat tab opens the inline tab rename editor.
    /// </summary>
    private void OnStripPressedTunnel(object? sender, Avalonia.Input.PointerPressedEventArgs e)
    {
        if (e.Source is not Visual source)
        {
            return;
        }
        if (IsRenamingTab && !ReferenceEquals(source, TabRenameHost) && !TabRenameHost.IsVisualAncestorOf(source))
        {
            CommitTabRename(TabRenameInput.Text);
        }
        if (e.ClickCount == 2
            && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed
            && FindDockTab(source) is { } doubleClickedTab
            && PaneOf(doubleClickedTab) is { } doubleClickedPane
            && _model?.CanRenamePane(doubleClickedPane.Id) == true)
        {
            _pressedDetachedTabPaneId = null;
            e.Handled = true;
            BeginTabRename(doubleClickedTab, doubleClickedPane);
            return;
        }
        _pressedDetachedTabPaneId = null;
        if (e.ClickCount == 1
            && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed
            && FindDockTab(source) is { } pressedTab)
        {
            SetDockDragAirspaceSuppressed(true);
            if (PaneOf(pressedTab) is { } pressedPane && _model?.IsPaneDetached(pressedPane.Id) == true)
            {
                _pressedDetachedTabPaneId = pressedPane.Id;
                _pressedDetachedTabPoint = e.GetPosition(this);
            }
        }
        if (CurrentLayoutOrNull() is not { IsLocked: false } layout)
        {
            return;
        }
        var onStrip = false;
        for (var v = source; v is not null && !ReferenceEquals(v, this); v = v.GetVisualParent())
        {
            var name = v.GetType().Name;
            if (v is Avalonia.Controls.Button || name == "DockTab" || v is StripAddButton)
            {
                return;
            }
            onStrip |= name == "DockTabStrip";
        }
        if (!onStrip)
        {
            return;
        }
        layout.IsLocked = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => layout.IsLocked = false, Avalonia.Threading.DispatcherPriority.Input);
    }

    private void OnTabContextRequestedTunnel(object? sender, ContextRequestedEventArgs e)
    {
        if (e.Handled
            || e.Source is not Visual source
            || FindDockTab(source) is not { } tab
            || PaneOf(tab) is not { } pane
            || _model is null
            || CurrentLayoutOrNull() is not { } layout)
        {
            return;
        }
        e.Handled = true;
        var menu = BuildTabContextMenu(layout, tab, pane);
        if (e.TryGetPosition(tab, out var point))
        {
            menu.OpenAt(tab, point, MenuOpenFocus.Surface);
        }
        else
        {
            menu.Open(tab, MenuOpenFocus.First);
        }
    }

    internal MenuSurface BuildTabContextMenu(DockLayout layout, Control tab, DockPane pane)
    {
        if (_tabContextMenu is null)
        {
            _tabContextMenu = new MenuSurface { Variant = MenuSurfaceVariant.Context, ClosesOnViewportChange = true };
            _tabContextMenu.Opened += (_, _) => SetWorkspaceAirspaceOverlay("tab-context-menu", true);
            _tabContextMenu.Closed += (_, _) => SetWorkspaceAirspaceOverlay("tab-context-menu", false);
        }
        _tabContextMenu.Close(returnFocus: false);
        _tabContextMenu.Items.Clear();

        var locked = layout.IsLocked;
        var group = pane.Group;

        if (_model?.CanRenamePane(pane.Id) == true)
        {
            _tabContextMenu.Items.Add(TabMenuRow(
                AppLangResources.Get(AppLangResourceKind.Rename),
                enabled: true,
                () => BeginTabRename(tab, pane),
                ArcIcons.Pencil));
        }

        // A file tab names its own folder here: reveal it in the file manager, or copy the path to hand to someone else.
        if (_model?.GetPaneFile(pane.Id) is { } file)
        {
            var revealRow = TabMenuRow(
                AppLangResources.Get(AppLangResourceKind.RevealInFileManager),
                enabled: !file.IsRemoteCopy,
                () => AppHost.Get<Octopus.Platform.IFileOpener>().Reveal(file.LocalPath),
                ArcIcons.FolderOpen);
            revealRow.HasSeparatorBefore = _tabContextMenu.Items.Count > 0;
            _tabContextMenu.Items.Add(revealRow);
            _tabContextMenu.Items.Add(TabMenuRow(
                AppLangResources.Get(AppLangResourceKind.ExplorerCopyPath),
                enabled: true,
                () => CopyToClipboard(file.Address),
                ArcIcons.Copy));
        }

        var closeRow = TabMenuRow(
            AppLangResources.Get(AppLangResourceKind.CloseItem),
            enabled: !locked && pane.CanClose,
            () => layout.Close(pane),
            ArcIcons.X);
        closeRow.HasSeparatorBefore = true;
        _tabContextMenu.Items.Add(closeRow);

        if (group is { IsDocumentGroup: true })
        {
            _tabContextMenu.Items.Add(TabMenuRow(
                AppLangResources.Get(AppLangResourceKind.TabMenuCloseOthers),
                enabled: !locked && group.Panes.Any(p => !ReferenceEquals(p, pane) && p.CanClose),
                () =>
                {
                    foreach (var other in group.Panes.Where(p => !ReferenceEquals(p, pane)).ToList())
                    {
                        layout.Close(other);
                    }
                }));
            _tabContextMenu.Items.Add(TabMenuRow(
                AppLangResources.Get(AppLangResourceKind.TabMenuCloseAll),
                enabled: !locked && group.Panes.Any(p => p.CanClose),
                () =>
                {
                    foreach (var p in group.Panes.ToList())
                    {
                        layout.Close(p);
                    }
                }));
        }

        if (group is not null)
        {
            var canMove = !locked && pane.CanMove;
            MenuEntry[] moveRows =
            [
                TabMenuRow(AppLangResources.Get(AppLangResourceKind.TabMenuNewGroupLeft), canMove, () => layout.Move(pane, DockTarget.Split(group, DockPosition.Left))),
                TabMenuRow(AppLangResources.Get(AppLangResourceKind.TabMenuNewGroupRight), canMove, () => layout.Move(pane, DockTarget.Split(group, DockPosition.Right))),
                TabMenuRow(AppLangResources.Get(AppLangResourceKind.TabMenuNewGroupAbove), canMove, () => layout.Move(pane, DockTarget.Split(group, DockPosition.Top))),
                TabMenuRow(AppLangResources.Get(AppLangResourceKind.TabMenuNewGroupBelow), canMove, () => layout.Move(pane, DockTarget.Split(group, DockPosition.Bottom))),
            ];
            var moveTo = new MenuEntry
            {
                Header = AppLangResources.Get(AppLangResourceKind.TabMenuMoveTo),
                ItemsSource = moveRows,
                IsEnabled = canMove,
                HasSeparatorBefore = true,
            };
            _tabContextMenu.Items.Add(moveTo);
        }

        if (_model?.CanOpenPaneInNewWindow(pane.Id) == true)
        {
            var isDetached = _model.IsPaneDetached(pane.Id);
            var openWindowRow = TabMenuRow(
                AppLangResources.Get(isDetached ? AppLangResourceKind.FocusDetachedWindow : AppLangResourceKind.OpenInNewWindow),
                enabled: true,
                () => _model.OpenPaneInNewWindow(pane.Id),
                TKCode.Arc.Icons.Lucide.Lucide.Geometry(TKCode.Arc.Icons.Lucide.LucideIconKind.ExternalLink));
            openWindowRow.HasSeparatorBefore = group is null;
            _tabContextMenu.Items.Add(openWindowRow);
        }

        return _tabContextMenu;
    }

    private static MenuEntry TabMenuRow(string header, bool enabled, Action action, Geometry? icon = null)
    {
        var row = new MenuEntry { Header = header, IsEnabled = enabled, Icon = icon };
        row.Click += (_, _) => action();
        return row;
    }

    private void CopyToClipboard(string text)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) _ = clipboard.SetTextAsync(text);
    }

    internal void BeginTabRename(Control tab, DockPane pane)
    {
        if (_model is null || !_model.CanRenamePane(pane.Id))
        {
            return;
        }
        // Close the context menu without returning focus to the previously focused pane/terminal;
        // otherwise MenuSurface's focus restoration steals focus from TabRenameInput and immediately
        // triggers LostFocus -> CommitTabRename.
        _tabContextMenu?.Close(returnFocus: false);
        _renamingPaneId = pane.Id;
        var initial = _model.GetPaneRenameInitialTitle(pane.Id) ?? pane.Title ?? "";
        var origin = tab.TranslatePoint(default, this) ?? new Point(StripSide + LeftInset, 4);
        var width = Math.Max(tab.Bounds.Width, 168);
        var x = Math.Max(4, origin.X);
        var y = Math.Max(2, origin.Y);
        if (Bounds.Width > 24)
        {
            var maxWidth = Math.Max(120, Bounds.Width - 12);
            width = Math.Min(width, maxWidth);
            if (x + width > Bounds.Width - 6)
            {
                x = Math.Max(4, Bounds.Width - width - 6);
            }
        }
        TabRenameHost.Margin = new Thickness(Math.Round(x), Math.Round(y), 0, 0);
        TabRenameHost.Width = Math.Round(width);
        TabRenameHost.MinHeight = Math.Max(26, Math.Round(tab.Bounds.Height));
        TabRenameHost.IsVisible = true;
        SetWorkspaceAirspaceOverlay("tab-rename", true);
        InlineRenameHelper.BeginEdit(TabRenameInput, initial);
    }

    private void CommitTabRename(string? newTitle)
    {
        var paneId = _renamingPaneId;
        if (paneId is null)
        {
            return;
        }
        _renamingPaneId = null;
        TabRenameHost.IsVisible = false;
        SetWorkspaceAirspaceOverlay("tab-rename", false);
        _model?.CommitPaneRename(paneId, newTitle);
    }

    internal void CancelTabRename()
    {
        if (_renamingPaneId is null && !TabRenameHost.IsVisible)
        {
            return;
        }
        _renamingPaneId = null;
        TabRenameHost.IsVisible = false;
        SetWorkspaceAirspaceOverlay("tab-rename", false);
    }

    private void OnWorkspacePointerReleasedTunnel(object? sender, PointerReleasedEventArgs e)
    {
        if (_dockDragSuppressed)
        {
            SetDockDragAirspaceSuppressed(false);
        }
        if (_pressedDetachedTabPaneId is { } paneId)
        {
            _pressedDetachedTabPaneId = null;
            var delta = e.GetPosition(this) - _pressedDetachedTabPoint;
            if (e.InitialPressMouseButton == MouseButton.Left
                && Math.Abs(delta.X) < 6
                && Math.Abs(delta.Y) < 6)
            {
                _model?.TryFocusDetachedPane(paneId);
            }
        }
    }

    private void OnWorkspacePointerCaptureLostTunnel(object? sender, PointerCaptureLostEventArgs e)
    {
        _pressedDetachedTabPaneId = null;
        if (_dockDragSuppressed)
        {
            SetDockDragAirspaceSuppressed(false);
        }
    }

    private void SetDockDragAirspaceSuppressed(bool suppressed)
    {
        if (_dockDragSuppressed == suppressed) return;
        _dockDragSuppressed = suppressed;
        SetWorkspaceAirspaceOverlay("dock-drag", suppressed);
    }

    private static void SetWorkspaceAirspaceOverlay(string key, bool active)
    {
        if (AppHost.Services.GetService(typeof(WebViewAirspaceCoordinator)) is WebViewAirspaceCoordinator airspace)
        {
            airspace.SetActive(key, active);
        }
    }

    private void OnTabRenameHostPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!TabRenameInput.IsFocused)
        {
            TabRenameInput.Focus(NavigationMethod.Pointer);
        }
        e.Handled = true;
    }

    private void OnTabRenameKeyDown(object? sender, KeyEventArgs e) =>
        InlineRenameHelper.HandleKeyDown(TabRenameInput, e, () => _renamingPaneId is not null, CommitTabRename, CancelTabRename);

    private void OnTabRenameLostFocus(object? sender, RoutedEventArgs e) =>
        InlineRenameHelper.HandleLostFocus(TabRenameInput, () => _renamingPaneId is not null, CommitTabRename);

    private Control? FindDockTab(Visual source)
    {
        for (var v = source; v is not null && !ReferenceEquals(v, this); v = v.GetVisualParent())
        {
            if (v is Avalonia.Controls.Button)
            {
                return null;
            }
            if (v is Control control && IsDockTab(control))
            {
                return control;
            }
        }
        return null;
    }

    private static DockPane? PaneOf(Control tab) => DockTabPaneProperty?.GetValue(tab) as DockPane;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        var previous = _model;
        if (previous is not null)
        {
            previous.PropertyChanged -= OnModelPropertyChanged;
            previous.LayoutDisposed -= OnLayoutDisposed;
        }
        _model = DataContext as WorkspaceViewModel;
        if (_model is not null)
        {
            _model.PropertyChanged += OnModelPropertyChanged;
            _model.LayoutDisposed += OnLayoutDisposed;
        }
        SyncWarmAgentLogicalOwner(previous);
        if (!ReferenceEquals(previous, _model))
        {
            ClearResidentLayouts();
        }
        SyncCurrentLayout(allowAnimation: false);
        UpdateNonDockChrome();
        ApplyStrips();
    }

    private void SyncWarmAgentLogicalOwner(WorkspaceViewModel? previous)
    {
        if (previous?.WarmAgentLogicalOwner is { } oldOwner
            && !ReferenceEquals(oldOwner, _model?.WarmAgentLogicalOwner))
        {
            RootGrid.Children.Remove(oldOwner);
        }
        if (_model?.WarmAgentLogicalOwner is not { } owner)
        {
            return;
        }
        if (owner.Parent is Panel oldPanel && !ReferenceEquals(oldPanel, RootGrid))
        {
            oldPanel.Children.Remove(owner);
        }
        if (!RootGrid.Children.Contains(owner))
        {
            RootGrid.Children.Insert(0, owner);
        }
    }

    private void OnModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName))
        {
            SyncCurrentLayout(allowAnimation: false);
            UpdateNonDockChrome();
            ApplyStrips();
            return;
        }
        if (e.PropertyName == nameof(WorkspaceViewModel.CurrentLayout))
        {
            SyncCurrentLayout(allowAnimation: true);
            ApplyStrips();
        }
        else if (e.PropertyName is nameof(WorkspaceViewModel.ShowDockLayout)
            or nameof(WorkspaceViewModel.IsGroupRoomActive)
            or nameof(WorkspaceViewModel.IsCalendarActive)
            or nameof(WorkspaceViewModel.IsBotMode)
            or nameof(WorkspaceViewModel.HasProject))
        {
            if (_model is { ShowDockLayout: false })
            {
                FinishLayoutTransition();
            }
            UpdateNonDockChrome();
            ApplyStrips();
        }
    }

    private void OnLayoutDisposed(object? sender, object layout)
    {
        if (layout is not Control control)
        {
            return;
        }
        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() => RemoveDisposedLayout(control));
            return;
        }
        RemoveDisposedLayout(control);
    }

    private void RemoveDisposedLayout(Control control)
    {
        if (ReferenceEquals(_currentHostedLayout, control))
        {
            FinishLayoutTransition();
        }
        _residentLayouts.Remove(control);
        LayoutHost?.Children.Remove(control);
        ResetLayoutVisual(control, visible: true, hitTestVisible: true);
        if (ReferenceEquals(_currentHostedLayout, control))
        {
            _currentHostedLayout = null;
            _found.Clear();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_model is not null)
        {
            // Re-subscribe in case this view was detached and re-attached with the same DataContext.
            _model.PropertyChanged -= OnModelPropertyChanged;
            _model.LayoutDisposed -= OnLayoutDisposed;
            _model.PropertyChanged += OnModelPropertyChanged;
            _model.LayoutDisposed += OnLayoutDisposed;
        }
        SyncCurrentLayout(allowAnimation: false);
        UpdateNonDockChrome();
        ApplyStrips();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_model is not null)
        {
            _model.PropertyChanged -= OnModelPropertyChanged;
            _model.LayoutDisposed -= OnLayoutDisposed;
        }
        DisposeSwitchMotion();
        CancelTabRename();
        _tabContextMenu?.Close(returnFocus: false);
        ClearResidentLayouts();
        // Not kept alive by this view; found again on the next layout pass.
        _found.Clear();
    }

    private void ClearResidentLayouts()
    {
        FinishLayoutTransition();
        _currentHostedLayout = null;
        if (LayoutHost is not null)
        {
            foreach (var child in LayoutHost.Children)
            {
                ResetLayoutVisual(child, visible: true, hitTestVisible: true);
            }
            LayoutHost.Children.Clear();
        }
        _residentLayouts.Clear();
    }

    /// <summary>
    /// Evicts cached off-screen project/bot <see cref="DockLayout"/> controls from <c>LayoutHost</c> when the window
    /// is hidden in the background. When <paramref name="keepCurrent"/> is true, the active layout stays attached so
    /// restoring the window renders immediately; when false, all layouts are detached and re-hosted on wake.
    /// </summary>
    internal int TrimResidentLayouts(bool keepCurrent = true)
    {
        if (LayoutHost is null || _residentLayouts.Count == 0)
        {
            return 0;
        }
        FinishLayoutTransition();
        var removed = 0;
        for (var i = _residentLayouts.Count - 1; i >= 0; i--)
        {
            var layout = _residentLayouts[i];
            if (keepCurrent && ReferenceEquals(layout, _currentHostedLayout))
            {
                continue;
            }
            _residentLayouts.RemoveAt(i);
            LayoutHost.Children.Remove(layout);
            ResetLayoutVisual(layout, visible: true, hitTestVisible: true);
            if (ReferenceEquals(layout, _currentHostedLayout))
            {
                _currentHostedLayout = null;
            }
            removed++;
        }
        if (removed > 0)
        {
            _found.Clear();
        }
        return removed;
    }

    /// <summary>Re-hosts the current layout if it was detached during a deep background trim.</summary>
    internal void RestoreHostedLayoutIfNeeded()
    {
        if (_currentHostedLayout is null && _model?.CurrentLayout is not null)
        {
            SyncCurrentLayout(allowAnimation: false);
        }
    }

    private void SyncCurrentLayout(bool allowAnimation)
    {
        if (LayoutHost is null)
        {
            return;
        }
        var previous = _currentHostedLayout;
        var next = _model?.CurrentLayout as Control;
        var changed = !ReferenceEquals(previous, next);

        if (next is not null)
        {
            if (!LayoutHost.Children.Contains(next))
            {
                if (_residentLayouts.Count >= MaxResidentLayouts)
                {
                    for (var i = 0; i < _residentLayouts.Count; i++)
                    {
                        var candidate = _residentLayouts[i];
                        if (!ReferenceEquals(candidate, next)
                            && !ReferenceEquals(candidate, previous))
                        {
                            _residentLayouts.RemoveAt(i);
                            LayoutHost.Children.Remove(candidate);
                            ResetLayoutVisual(candidate, visible: true, hitTestVisible: true);
                            break;
                        }
                    }
                }
                // Defensive: detach from any previous parent if a layout was re-hosted.
                if (next.Parent is Panel oldParent && !ReferenceEquals(oldParent, LayoutHost))
                {
                    oldParent.Children.Remove(next);
                }
                else if (next.Parent is ContentControl oldContent && ReferenceEquals(oldContent.Content, next))
                {
                    oldContent.Content = null;
                }
                ResetLayoutVisual(next, visible: true, hitTestVisible: true);
                LayoutHost.Children.Add(next);
                _residentLayouts.Add(next);
                changed = true;
            }
            else
            {
                var idx = _residentLayouts.IndexOf(next);
                if (idx >= 0 && idx != _residentLayouts.Count - 1)
                {
                    _residentLayouts.RemoveAt(idx);
                    _residentLayouts.Add(next);
                }
                else if (idx < 0)
                {
                    _residentLayouts.Add(next);
                }
            }
        }

        if (!changed)
        {
            return;
        }
        CancelTabRename();

        var level = ArcMotion.GetEffectiveLevel(this);
        var canAnimate = allowAnimation
            && previous is not null
            && next is not null
            && !ReferenceEquals(previous, next)
            && this.IsAttachedToVisualTree()
            && LayoutHost.IsVisible
            && LayoutHost.Children.Contains(previous)
            && level != ArcMotionLevel.Off;

        if (canAnimate)
        {
            StartLayoutTransition(previous!, next!, _model?.LastLayoutSwitchDirection ?? 0, level);
        }
        else
        {
            FinishLayoutTransition();
            var children = LayoutHost.Children;
            for (var i = 0; i < children.Count; i++)
            {
                var child = children[i];
                var isCurrent = ReferenceEquals(child, next);
                ResetLayoutVisual(child, visible: isCurrent, hitTestVisible: isCurrent);
            }
            _currentHostedLayout = next;
        }

        _found.Clear();
    }

    private void StartLayoutTransition(Control previous, Control next, int direction, ArcMotionLevel level)
    {
        // Hide the outgoing layout (and all non-active resident layouts) immediately so Skia never composites
        // two full-screen DockLayout visual trees simultaneously through offscreen SaveLayer buffers.
        var children = LayoutHost.Children;
        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            if (!ReferenceEquals(child, next))
            {
                ResetLayoutVisual(child, visible: false, hitTestVisible: false);
            }
        }
        _ = previous;

        _currentHostedLayout = next;

        if (_switchProgress is null)
        {
            _switchProgress = new MotionValue<double>(this, 1.0, MotionVectors.Double);
            _switchProgress.Changed += ApplySwitchFrame;
        }

        var full = level == ArcMotionLevel.Full;
        var signedDirection = direction == 0 ? 1 : Math.Sign(direction);
        _switchAnimateSpatial = full;
        _incomingStartY = full ? signedDirection * ProjectSwitchMotion.WorkspaceEnterOffset : 0.0;

        next.IsVisible = true;
        next.IsHitTestVisible = true;
        next.ZIndex = 0;

        if (full)
        {
            _incomingTranslate ??= new TranslateTransform();
            next.RenderTransform = _incomingTranslate;
        }
        else
        {
            next.RenderTransform = null;
        }

        var generation = ++_switchGeneration;
        _isSwitchingLayout = true;
        _switchProgress.Jump(0.0);
        ApplySwitchFrame(0.0);

        // Defer starting the spring/tween clock until Render priority so synchronous project-switch layout
        // (sidebar rebuild + dock first-measure) never eats the opening frames of the transition.
        var spec = full
            ? MotionSpec.Spring(ProjectSwitchMotion.SwitchSpring)
            : MotionSpec.Tween(ProjectSwitchMotion.ReducedDuration, ArcEasings.Enter);
        Avalonia.Threading.Dispatcher.UIThread.Post(() => RunLayoutTransitionAsync(generation, spec), Avalonia.Threading.DispatcherPriority.Render);
    }

    private async void RunLayoutTransitionAsync(int generation, MotionSpec spec)
    {
        if (generation != _switchGeneration || !_isSwitchingLayout || _switchProgress is not { } progress)
        {
            return;
        }
        var arrived = await progress.AnimateTo(1.0, spec);
        if (arrived && generation == _switchGeneration)
        {
            FinishLayoutTransition();
        }
    }

    private void ApplySwitchFrame(double value)
    {
        if (!_isSwitchingLayout)
        {
            return;
        }
        var t = Math.Clamp(value, 0.0, 1.0);
        if (_currentHostedLayout is { } incoming)
        {
            incoming.Opacity = t;
            if (_switchAnimateSpatial && _incomingTranslate is not null)
            {
                _incomingTranslate.Y = _incomingStartY * (1.0 - t);
            }
        }
    }

    private void FinishLayoutTransition()
    {
        _switchGeneration++;
        _isSwitchingLayout = false;
        _switchProgress?.Stop();

        if (_currentHostedLayout is { } incoming)
        {
            ResetLayoutVisual(incoming, visible: true, hitTestVisible: true);
        }
        _incomingTranslate?.Y = 0;
    }

    private void DisposeSwitchMotion()
    {
        FinishLayoutTransition();
        if (_switchProgress is not null)
        {
            _switchProgress.Changed -= ApplySwitchFrame;
            _switchProgress.Dispose();
            _switchProgress = null;
        }
    }

    private static void ResetLayoutVisual(Control control, bool visible, bool hitTestVisible)
    {
        if (control.IsVisible != visible)
        {
            control.IsVisible = visible;
        }
        if (control.IsHitTestVisible != hitTestVisible)
        {
            control.IsHitTestVisible = hitTestVisible;
        }
        if (Math.Abs(control.Opacity - 1.0) > 0.0001)
        {
            control.Opacity = 1.0;
        }
        if (control.RenderTransform is not null)
        {
            control.RenderTransform = null;
        }
        if (control.ZIndex != 0)
        {
            control.ZIndex = 0;
        }
    }

    private DockLayout? CurrentLayoutOrNull() => (DataContext as WorkspaceViewModel)?.CurrentLayout as DockLayout;

    /// <summary>Room the tab strip of the group at the top left keeps free (the collapsed sidebar's lead).</summary>
    public double LeftInset { get => GetValue(LeftInsetProperty); set => SetValue(LeftInsetProperty, value); }

    /// <summary>Room the tab strip of the group at the top right keeps free (the split button).</summary>
    public double RightInset { get => GetValue(RightInsetProperty); set => SetValue(RightInsetProperty, value); }

    /// <summary>True while the shell's TopRight controls float over the workspace's top-right corner (right panel closed).</summary>
    public bool HasRightChromeOverlay { get => GetValue(HasRightChromeOverlayProperty); set => SetValue(HasRightChromeOverlayProperty, value); }

    /// <summary>
    /// Reserves top chrome clearance above non-dock workspace views (such as <c>BotGroupRoomView</c> and empty states)
    /// so the shell's floating <c>CollapsedLead</c> and <c>TopRight</c> controls never overlap their headers.
    /// </summary>
    private void UpdateNonDockChrome()
    {
        if (NonDockTopChrome is null)
        {
            return;
        }
        var isFullCanvas = _model?.IsGroupRoomActive == true || _model?.IsCalendarActive == true;
        NonDockTopChrome.IsVisible = isFullCanvas || LeftInset > 0.5 || HasRightChromeOverlay;
        NonDockTopChrome.Classes.Set("tinted", isFullCanvas);
    }

    /// <summary>
    /// The dock layout has no slot for content in its tab strips (TKCode.Arc.Dock 1.1.0-preview.4: no trailing-content
    /// property, no replaceable tab strip template, the group view is internal), so this view reaches into the template
    /// of every group's strip row by its part names:
    /// <list type="bullet">
    /// <item>The strips that touch the top-left and top-right corners of the workspace get a margin for the overlays of the shell.</item>
    /// <item>Every strip gets a "+" in its row, right after the last tab (or at the end of the visible tab area when the tabs
    /// overflow), and the tab strip's own right margin keeps that room free so the "+" never covers a tab, the overflow
    /// chevron or the "..." button.</item>
    /// </list>
    /// Every value is only written when it changed, so the layout pass this triggers settles after one round.
    /// This runs after every layout pass of the window (a working agent's tab icon alone causes about ten a second), so
    /// the tree is only walked again when the groups found last time may no longer be all of them.
    /// </summary>
    private void ApplyStrips()
    {
        if (_model is { ShowDockLayout: false })
        {
            if (_found.Count > 0) _found.Clear();
            return;
        }
        if (!FoundGroupsHold())
        {
            FindGroups();
        }
        for (var i = 0; i < _found.Count; i++)
        {
            var (group, foundRow, foundStrip, _, foundOrigin) = _found[i];
            if (foundRow is not { } row || foundOrigin is not { } origin)
            {
                continue;
            }
            var atTop = origin.Y < 1.5;
            var hostWidth = _currentHostedLayout is { Bounds.Width: > 0 } hosted ? hosted.Bounds.Width : Bounds.Width;
            var left = atTop && origin.X < 1.5 ? LeftInset : 0;
            var right = atTop && origin.X + group.Bounds.Width > hostWidth - 1.5 ? RightInset : 0;
            var margin = new Thickness(StripSide + left, 0, StripSide + right, 0);
            if (row.Margin != margin)
            {
                row.Margin = margin;
            }
            if (foundStrip is { } strip)
            {
                PlaceAddButton(group, row, strip);
            }
        }
    }

    /// <summary>
    /// True while the walk's result still stands: every group found then is still visible and in the tree with its strip row
    /// and tab strip, in the same place and size, and the view kept its own bounds. The groups tile the dock, so a group that
    /// is added takes room from one of these (or the view resized), a closed group leaves the tree and a new layout replaces
    /// them all; any of that makes this false. With no group found yet it is false, so an empty workspace keeps looking.
    /// </summary>
    private bool FoundGroupsHold()
    {
        if (_found.Count == 0 || Bounds != _foundIn)
        {
            return false;
        }
        if (_currentHostedLayout is not { IsVisible: true } || !_currentHostedLayout.IsAttachedToVisualTree())
        {
            return false;
        }
        for (var i = 0; i < _found.Count; i++)
        {
            var (group, row, strip, bounds, origin) = _found[i];
            if (row is null
                || strip is null
                || !group.IsVisible
                || !row.IsAttachedToVisualTree()
                || !group.IsAttachedToVisualTree()
                || !strip.IsAttachedToVisualTree()
                || group.Bounds != bounds
                || group.TranslatePoint(default, _currentHostedLayout) != origin)
            {
                return false;
            }
        }
        return true;
    }

    private void FindGroups()
    {
        _found.Clear();
        if (_currentHostedLayout is { IsVisible: true } activeLayout)
        {
            foreach (var group in GroupViews(activeLayout))
            {
                var row = FindStripRow(group);
                // Measure relative to activeLayout so a RenderTransform on activeLayout during a project-switch glide
                // never shifts the strip's detected top/left/right inset or forces per-frame visual-tree walks.
                _found.Add((group, row, FindStrip(row), group.Bounds, group.TranslatePoint(default, activeLayout)));
            }
        }
        _foundIn = Bounds;
    }

    private void PlaceAddButton(Control group, Grid row, Control strip)
    {
        if (!_addButtons.TryGetValue(row, out var button))
        {
            button = new StripAddButton
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                ActivateGroup = () => (DataContext as WorkspaceViewModel)?.SetNewTabGroup(GroupOf(group)),
            };
            Grid.SetColumn(button, 0);
            row.Children.Add(button);
            _addButtons.Add(row, button);
        }
        // The button's own width for the active layout style, read once while it still has no margin (or refreshed when the
        // layout style changes its button size).
        var expectedButtonSize = ThemeService.CurrentMetrics.IconButtonSize;
        if (button.Tag is not (double width, double cachedSize) || cachedSize != expectedButtonSize)
        {
            if (button.DesiredSize.Width <= 0)
            {
                // Not measured yet: the next layout pass comes right after this child was added.
                return;
            }
            width = expectedButtonSize;
            button.Tag = (width, expectedButtonSize);
        }
        var reserve = width + AddGap;
        if (strip.Margin.Right != reserve)
        {
            strip.Margin = new Thickness(0, 0, reserve, 0);
        }
        var lastRight = 0.0;
        if (strip is Panel stripPanel)
        {
            var stripChildren = stripPanel.Children;
            for (var i = 0; i < stripChildren.Count; i++)
            {
                var tab = stripChildren[i];
                if (IsDockTab(tab))
                {
                    lastRight = Math.Max(lastRight, tab.Bounds.Right);
                }
            }
        }
        else
        {
            foreach (var child in strip.GetVisualChildren())
            {
                if (child is Control tab && IsDockTab(tab))
                {
                    lastRight = Math.Max(lastRight, tab.Bounds.Right);
                }
            }
        }
        // Follows the last tab; at the end of the visible tab area when the tabs do not fit (the strip clips them there).
        var x = strip.Bounds.X + Math.Min(lastRight, strip.Bounds.Width) + AddGap;
        var placed = new Thickness(Math.Round(x), 0, 0, 0);
        if (button.Margin != placed)
        {
            button.Margin = placed;
        }
    }

    private static bool IsDockTab(Control control) =>
        DockTabType is not null ? control.GetType() == DockTabType : control.GetType().Name == "DockTab";

    private static bool IsDockGroupView(Control control) =>
        DockGroupViewType is not null ? control.GetType() == DockGroupViewType : control.GetType().Name == "DockGroupView";

    private static Control? FindStrip(Grid? row)
    {
        if (row is null)
        {
            return null;
        }
        var children = row.Children;
        for (var i = 0; i < children.Count; i++)
        {
            if (children[i] is { Name: "PART_Strip" } strip)
            {
                return strip;
            }
        }
        return null;
    }

    /// <summary>The group a group view shows: the group of the pane in its content.</summary>
    private static DockGroup? GroupOf(Control groupView)
    {
        var content = groupView.GetVisualDescendants().OfType<Decorator>().FirstOrDefault(d => d.Name == "PART_Content");
        var pane = content?.Child as DockPane ?? content?.GetVisualDescendants().OfType<DockPane>().FirstOrDefault();
        return pane?.Group;
    }

    /// <summary>The visible group views in the tree; hidden subtrees and group content (the terminals) are not searched.</summary>
    private static IEnumerable<Control> GroupViews(Visual root)
    {
        foreach (var child in root.GetVisualChildren())
        {
            if (!child.IsVisible)
            {
                continue;
            }
            if (child is Control { } control && IsDockGroupView(control))
            {
                yield return control;
            }
            else
            {
                foreach (var found in GroupViews(child))
                {
                    yield return found;
                }
            }
        }
    }

    private static Grid? FindStripRow(Visual groupView)
    {
        foreach (var child in groupView.GetVisualChildren())
        {
            if (child is Grid { Name: "PART_StripRow" } row)
            {
                return row;
            }
            if (child is Decorator { Name: "PART_Content" })
            {
                continue;
            }
            if (FindStripRow(child) is { } found)
            {
                return found;
            }
        }
        return null;
    }
}
