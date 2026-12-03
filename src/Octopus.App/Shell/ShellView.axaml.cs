using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.Appearance;
using Octopus.App.Bots;
using Octopus.App.Bots.Groups;
using Octopus.App.Composition;
using Octopus.App.Explorer.Subagent;
using Octopus.App.Launcher;
using Octopus.App.Plugins;
using Octopus.App.Plugins.Marketplace;
using Octopus.App.RunConfigs;
using Octopus.App.Settings;
using Octopus.App.Sidebar;
using Octopus.App.Workspace;
using Octopus.Plugins.Runtime;
using TKCode.Arc;
using TKCode.Arc.Motion;

namespace Octopus.App.Shell;

public partial class ShellView : UserControl
{
    private ShellViewModel? _model;
    private SettingsView? _settings;
    private PluginSidebarSurfaceHost? _pluginSidebarLayout;
    private readonly PanelSlide _left;
    private readonly PanelSlide _right;
    private readonly DispatcherTimer _peekOpenTimer;
    private readonly DispatcherTimer _peekCloseTimer;
    private MotionValue<double>? _peekProgress;
    private TranslateTransform? _peekTranslate;
    private int _peekGeneration;
    private bool _isPeeking;
    private bool _pointerInPeekTrigger;
    private bool _pointerInPeekCard;
    /// <summary>What the columns are heading for (the model's state as the view last applied it).</summary>
    private bool _leftCollapsed;
    private bool _rightOpen;

    public ShellView()
    {
        InitializeComponent();
        _left = new PanelSlide(this, 0);
        _right = new PanelSlide(this, 0);
        _left.Frame += OnLeftFrame;
        _left.Arrived += OnLeftArrived;
        _right.Frame += OnRightFrame;
        _right.Arrived += OnRightArrived;
        _peekOpenTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(120) };
        _peekOpenTimer.Tick += (_, _) =>
        {
            _peekOpenTimer.Stop();
            if (_pointerInPeekTrigger || _pointerInPeekCard) SetLeftPeekOpen(true);
        };
        _peekCloseTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(240) };
        _peekCloseTimer.Tick += (_, _) =>
        {
            _peekCloseTimer.Stop();
            if (!_pointerInPeekTrigger && !_pointerInPeekCard && !IsLeftPeekPopoverOpen)
            {
                SetLeftPeekOpen(false);
            }
        };
        AddHandler(LauncherRequest.RequestedEvent, OnLauncherRequested);
        AddHandler(RunConfigsRequest.RequestedEvent, OnRunConfigsRequested);
        AddHandler(DeviceSwitcherRequest.RequestedEvent, OnDeviceSwitcherRequested);
        // A "+" in a tab strip names its group for the next new tab; the choice ends with the menu.
        LauncherPopover.Closed += (_, _) =>
        {
            _model?.Workspace.SetNewTabGroup(null);
            SchedulePeekCloseIfNeeded();
        };
        DevicePopover.Closed += (_, _) => SchedulePeekCloseIfNeeded();
        RunConfigsPopover.Closed += (_, _) =>
        {
            if (_model?.RunConfigs is { } rc) rc.IsActive = false;
        };
        CollapsedLead.SizeChanged += (_, _) => UpdateInsets();
        Toolbar.SizeChanged += (_, _) => UpdateInsets();
        TopRight.SizeChanged += (_, _) => UpdateInsets();
        RightPanel.FileOpenRequested += (_, path) => _model?.OpenFileFromPanel(path);
        RightPanel.DiffRequested += (_, request) => _model?.OpenDiffFromPanel(request);
        QuickJumpModal.CloseRequested += (_, _) => _model?.Workspace.FocusActive();
        // Built on first use (DeferredContent): they take the current insets when they appear.
        PluginMarketplaceHostSlot.Realized += (_, _) => UpdateInsets();
        BotRightPanelSlot.Realized += (_, _) => UpdateInsets();
        BotGroupRightPanelSlot.Realized += (_, _) => UpdateInsets();
        UpdateInsets();
    }

    private bool IsLeftPeekPopoverOpen => DevicePopover.IsOpen || LauncherPopover.IsOpen;

    // The parts below are built the first time they are needed; null until then.
    private PluginMarketplaceWorkspaceView? PluginMarketplaceHost => PluginMarketplaceHostSlot.Content as PluginMarketplaceWorkspaceView;

    private BotRightPanelView? BotRightPanel => BotRightPanelSlot.Content as BotRightPanelView;

    private BotGroupRightPanelView? BotGroupRightPanel => BotGroupRightPanelSlot.Content as BotGroupRightPanelView;

    /// <summary>The launcher menu, built when it first opens.</summary>
    private LauncherMenu LauncherMenuView => (LauncherMenu)LauncherMenuSlot.Realize()!;

    internal bool IsLeftPeekOpen => _isPeeking;

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        EndPeekImmediate();
        if (_peekProgress is not null)
        {
            _peekProgress.Changed -= ApplyPeekFrame;
            _peekProgress.Dispose();
            _peekProgress = null;
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_model is not null)
        {
            _model.SettingsRequested -= OnSettingsRequested;
            _model.ProjectContextChanged -= OnProjectContextChanged;
            _model.PluginPanelOpenRequested -= OnPluginPanelOpenRequested;
            _model.SubagentOpenRequested -= OnSubagentOpenRequested;
            _model.Launcher.CloseRequested -= OnLauncherCloseRequested;
            _model.RunConfigs?.CloseRequested -= OnRunConfigsCloseRequested;
            _model.DeviceSwitcher.CloseRequested -= OnDeviceSwitcherCloseRequested;
            _model.Account.MenuRequested -= OnAccountMenuRequested;
            _model.Account.MenuCloseRequested -= OnAccountMenuCloseRequested;
            _model.Account.PropertyChanged -= OnAccountPropertyChanged;
            _model.PropertyChanged -= OnModelPropertyChanged;
            _model.Workspace.PropertyChanged -= OnWorkspacePropertyChanged;
        }
        _model = DataContext as ShellViewModel;
        if (_model is not null)
        {
            _model.SettingsRequested += OnSettingsRequested;
            _model.ProjectContextChanged += OnProjectContextChanged;
            _model.PluginPanelOpenRequested += OnPluginPanelOpenRequested;
            _model.SubagentOpenRequested += OnSubagentOpenRequested;
            _model.Launcher.CloseRequested += OnLauncherCloseRequested;
            _model.RunConfigs?.CloseRequested += OnRunConfigsCloseRequested;
            _model.DeviceSwitcher.CloseRequested += OnDeviceSwitcherCloseRequested;
            _model.Account.MenuRequested += OnAccountMenuRequested;
            _model.Account.MenuCloseRequested += OnAccountMenuCloseRequested;
            _model.Account.PropertyChanged += OnAccountPropertyChanged;
            _model.PropertyChanged += OnModelPropertyChanged;
            _model.Workspace.PropertyChanged += OnWorkspacePropertyChanged;
            // The saved state is shown as it is, without a slide.
            _leftCollapsed = _model.IsSidebarCollapsed;
            _rightOpen = _model.IsRightPanelOpen;
            _left.Jump(_model.LeftColumnWidth.Value);
            _right.Jump(_model.RightColumnWidth.Value);
            if (_model.RunConfigs is { } runConfigs)
            {
                runConfigs.IsActive = false;
            }
            SyncActiveSidebars();
            ApplyProject();
            SyncPluginSidebarLayout();
        }
        UpdateInsets();
    }

    private void SyncActiveSidebars()
    {
        if (_model is null) return;
        var leftVisible = !_leftCollapsed || _left.IsSliding || _isPeeking;
        _model.Panel.IsActive = leftVisible && _model.ShowClassicProjectSidebar;
        if (_model.CodexSidebar is { } codex)
        {
            codex.IsActive = leftVisible && _model.ShowCodexProjectSidebar;
        }
    }

    private void OnProjectContextChanged(object? sender, EventArgs e) => ApplyProject();

    private void OnPluginPanelOpenRequested(object? sender, string panelId) => RightPanel.Model.ShowPluginPanel(panelId);

    private void OnSubagentOpenRequested(object? sender, OpenSubagentPanelRequested request) => RightPanel.Model.ShowSubagent(request);

    private void OnWorkspacePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WorkspaceViewModel.ShowDockLayout)
            or nameof(WorkspaceViewModel.IsGroupRoomActive)
            or nameof(WorkspaceViewModel.IsBotMode)
            or nameof(WorkspaceViewModel.HasProject))
        {
            UpdateInsets();
        }
    }

    private void OnModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ShellViewModel.IsSidebarCollapsed) or nameof(ShellViewModel.LeftColumnWidth))
        {
            SyncLeft();
            SyncActiveSidebars();
        }
        if (e.PropertyName is nameof(ShellViewModel.IsRightPanelOpen) or nameof(ShellViewModel.RightColumnWidth))
        {
            SyncRight();
        }
        if (e.PropertyName is nameof(ShellViewModel.IsBotMode) or nameof(ShellViewModel.IsBotGroupActive) or nameof(ShellViewModel.IsPluginMarketplaceMode)
            or nameof(ShellViewModel.ShowClassicProjectSidebar) or nameof(ShellViewModel.ShowCodexProjectSidebar))
        {
            SyncActiveSidebars();
            SyncRightPanelActive();
            UpdateInsets();
        }
        if (e.PropertyName is nameof(ShellViewModel.ActivePluginSidebarLayoutId) or nameof(ShellViewModel.ShowPluginSidebarLayout))
        {
            SyncPluginSidebarLayout();
        }
        if (e.PropertyName == nameof(ShellViewModel.LeftInset))
        {
            UpdateInsets();
        }
    }

    // ---- Side panels: slide in and out -------------------------------------------------------------------------------
    //
    // The columns animate (PanelSlide). What must not animate with them is the content:
    //  - A side panel keeps the width it has when open and is clipped by its column (a drawer sliding in), so its tree or
    //    list is laid out once instead of on every frame.
    //  - The workspace keeps the width it has with the panel closed while the column beside it moves, and the clipping
    //    area cuts it off. The terminals inside get their final size once, when the slide has arrived: the terminal control
    //    resizes its PTY on every size change (there is no debounce upstream), and a shell would redraw 25 times a slide.

    /// <summary>The model's sidebar state changed (or its width): slide when the state flipped, set the width otherwise.</summary>
    private void SyncLeft()
    {
        EndPeekImmediate();
        var collapsed = _model!.IsSidebarCollapsed;
        var target = _model.LeftColumnWidth.Value;
        if (collapsed != _leftCollapsed)
        {
            _leftCollapsed = collapsed;
            BeginLeft();
            _left.Slide(target);
        }
        else if (_left.IsSliding)
        {
            _left.Slide(target);
        }
        else
        {
            // A dragged width, set directly: dragging the splitter replaced the column's width, which breaks a binding.
            _left.Jump(target);
        }
    }

    private void SyncRight()
    {
        var open = _model!.IsRightPanelOpen;
        var target = _model.RightColumnWidth.Value;
        if (open != _rightOpen)
        {
            _rightOpen = open;
            BeginRight();
            _right.Slide(target);
        }
        else if (_right.IsSliding)
        {
            _right.Slide(target);
        }
        else
        {
            _right.Jump(target);
        }
    }

    private void BeginLeft()
    {
        var wasSliding = _left.IsSliding;
        FreezeWorkspace(leftMoves: true, rightMoves: _right.IsSliding);
        if (wasSliding)
        {
            return;
        }
        // The area keeps its open width, pinned to the clip's right edge: the sidebar slides off to the left.
        LeftArea.Width = _model!.EffectiveRailWidth + _model.PanelWidth;
        LeftArea.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
        LeftClip.ClipToBounds = true;
        LeftClip.IsVisible = true;
        LeftSplitter.IsVisible = false;
        LeftEdgePeekZone.IsVisible = false;
        // Keep CollapsedLead in layout while sliding so its measured width drives UpdateLeftInset(),
        // then OnLeftArrived hides it (IsVisible = false) when expanded or reveals it when collapsed.
        CollapsedLead.IsVisible = true;
        CollapsedLead.Opacity = 0;
        CollapsedLead.IsHitTestVisible = false;
        SyncActiveSidebars();
    }

    private void OnLeftFrame(double width)
    {
        Main.ColumnDefinitions[0].Width = new GridLength(width);
        UpdateLeftInset();
    }

    private void OnLeftArrived()
    {
        LeftArea.Width = double.NaN;
        LeftArea.HorizontalAlignment = HorizontalAlignment.Stretch;
        var visible = !_leftCollapsed;
        LeftClip.ClipToBounds = false;
        LeftClip.IsVisible = visible;
        LeftSplitter.IsVisible = visible;
        LeftEdgePeekZone.IsVisible = !visible;
        CollapsedLead.IsVisible = !visible;
        CollapsedLead.Opacity = visible ? 0 : 1;
        CollapsedLead.IsHitTestVisible = !visible;
        SyncActiveSidebars();
        ThawWorkspace();
        UpdateInsets();
    }

    // ---- Left-edge floating peek overlay (zero workspace/PTY reflow while collapsed) --------------------------------

    private void OnLeftEdgePeekEntered(object? sender, PointerEventArgs e)
    {
        if (!_leftCollapsed || _left.IsSliding) return;
        _pointerInPeekTrigger = true;
        _peekCloseTimer.Stop();
        if (_isPeeking) return;
        _peekOpenTimer.Interval = TimeSpan.FromMilliseconds(110);
        _peekOpenTimer.Stop();
        _peekOpenTimer.Start();
    }

    private void OnCollapsedExpandPointerEntered(object? sender, PointerEventArgs e)
    {
        if (!_leftCollapsed || _left.IsSliding) return;
        _pointerInPeekTrigger = true;
        _peekCloseTimer.Stop();
        if (_isPeeking) return;
        _peekOpenTimer.Interval = TimeSpan.FromMilliseconds(220);
        _peekOpenTimer.Stop();
        _peekOpenTimer.Start();
    }

    private void OnLeftEdgePeekExited(object? sender, PointerEventArgs e)
    {
        _pointerInPeekTrigger = false;
        _peekOpenTimer.Stop();
        SchedulePeekCloseIfNeeded();
    }

    private void OnLeftCardPointerEntered(object? sender, PointerEventArgs e)
    {
        if (!_isPeeking) return;
        _pointerInPeekCard = true;
        _peekCloseTimer.Stop();
    }

    private void OnLeftCardPointerExited(object? sender, PointerEventArgs e)
    {
        if (!_isPeeking) return;
        _pointerInPeekCard = false;
        SchedulePeekCloseIfNeeded();
    }

    private void SchedulePeekCloseIfNeeded()
    {
        if (!_isPeeking || _pointerInPeekTrigger || _pointerInPeekCard || IsLeftPeekPopoverOpen)
        {
            return;
        }
        _peekCloseTimer.Stop();
        _peekCloseTimer.Start();
    }

    internal void SetLeftPeekOpen(bool open)
    {
        if (_model is null) return;
        if (open)
        {
            if (!_leftCollapsed || _left.IsSliding) return;
            _peekCloseTimer.Stop();
            var wasPeeking = _isPeeking;
            _isPeeking = true;

            var cardWidth = Math.Max(220.0, _model.EffectiveRailWidth + _model.PanelWidth);
            Grid.SetColumnSpan(LeftClip, 3);
            LeftClip.ZIndex = 36;
            LeftClip.HorizontalAlignment = HorizontalAlignment.Left;
            LeftClip.Width = cardWidth;
            LeftClip.Margin = new Thickness(8, ThemeService.CurrentMetrics.TopRowHeight + 6, 0, 8);
            LeftClip.IsVisible = true;
            LeftClip.IsHitTestVisible = true;
            SidebarIsland.Classes.Set("peeking", true);
            SyncActiveSidebars();

            if (!wasPeeking)
            {
                AnimatePeekTo(1.0);
            }
        }
        else
        {
            if (!_isPeeking) return;
            _peekOpenTimer.Stop();
            _peekCloseTimer.Stop();
            AnimatePeekTo(0.0);
        }
    }

    private async void AnimatePeekTo(double target)
    {
        var generation = ++_peekGeneration;
        var level = ArcMotion.GetEffectiveLevel(this);
        if (level != ArcMotionLevel.Full || !this.IsAttachedToVisualTree())
        {
            if (target <= 0.001)
            {
                EndPeekImmediate();
            }
            else
            {
                _peekTranslate = null;
                LeftClip.RenderTransform = null;
                LeftClip.Opacity = 1;
            }
            return;
        }

        if (_peekProgress is null)
        {
            _peekProgress = new MotionValue<double>(this, target > 0.5 ? 0.0 : 1.0, MotionVectors.Double);
            _peekProgress.Changed += ApplyPeekFrame;
        }

        _peekTranslate ??= new TranslateTransform();
        LeftClip.RenderTransform = _peekTranslate;
        if (target > 0.5)
        {
            _peekProgress.Jump(0.0);
            ApplyPeekFrame(0.0);
        }

        var arrived = await _peekProgress.AnimateTo(target, MotionSpec.Spring(ArcSpring.Settle));
        if (!arrived || generation != _peekGeneration)
        {
            return;
        }

        if (target <= 0.001)
        {
            EndPeekImmediate();
        }
        else
        {
            LeftClip.RenderTransform = null;
            LeftClip.Opacity = 1;
        }
    }

    private void ApplyPeekFrame(double value)
    {
        var t = Math.Clamp(value, 0.0, 1.0);
        _peekTranslate?.X = -22.0 * (1.0 - t);
        LeftClip.Opacity = t;
    }

    private void EndPeekImmediate()
    {
        _peekOpenTimer.Stop();
        _peekCloseTimer.Stop();
        _peekGeneration++;
        _peekProgress?.Stop();
        _pointerInPeekTrigger = false;
        _pointerInPeekCard = false;
        if (!_isPeeking && Grid.GetColumnSpan(LeftClip) == 1 && !SidebarIsland.Classes.Contains("peeking"))
        {
            return;
        }
        _isPeeking = false;
        Grid.SetColumnSpan(LeftClip, 1);
        LeftClip.ZIndex = 0;
        LeftClip.HorizontalAlignment = HorizontalAlignment.Stretch;
        LeftClip.Width = double.NaN;
        LeftClip.Margin = default;
        LeftClip.RenderTransform = null;
        LeftClip.Opacity = 1;
        SidebarIsland.Classes.Set("peeking", false);
        if (_leftCollapsed && !_left.IsSliding)
        {
            LeftClip.IsVisible = false;
        }
        SyncActiveSidebars();
    }

    private void BeginRight()
    {
        var wasSliding = _right.IsSliding;
        FreezeWorkspace(leftMoves: _left.IsSliding, rightMoves: true);
        if (wasSliding)
        {
            return;
        }
        // The panel keeps the open width, pinned to the clip's right edge: it slides in from the window's edge.
        RightPanelHost.Width = _model!.RightPanelWidth;
        RightPanelHost.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
        RightClip.ClipToBounds = true;
        RightClip.IsVisible = true;
        RightPanelHost.IsVisible = true;
        SyncRightPanelActive();
        RightSplitter.IsVisible = false;
        var column = Main.ColumnDefinitions[4];
        column.MinWidth = 0;
        column.MaxWidth = double.PositiveInfinity;
        // The split button follows the panel's edge only once the slide has arrived.
        Toolbar.Opacity = 0;
        Toolbar.IsHitTestVisible = false;
    }

    private void OnRightFrame(double width) => Main.ColumnDefinitions[4].Width = new GridLength(width);

    private void OnRightArrived()
    {
        RightPanelHost.Width = double.NaN;
        RightPanelHost.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        var open = _rightOpen;
        var column = Main.ColumnDefinitions[4];
        RightClip.ClipToBounds = false;
        RightClip.IsVisible = open;
        RightPanelHost.IsVisible = open;
        SyncRightPanelActive();
        RightSplitter.IsVisible = open;
        // The limits apply only while it is open: a closed panel is zero wide.
        column.MinWidth = open ? ShellViewModel.MinRightPanelWidth : 0;
        column.MaxWidth = open ? ShellViewModel.MaxRightPanelWidth : double.PositiveInfinity;
        Toolbar.Opacity = 1;
        Toolbar.IsHitTestVisible = true;
        ThawWorkspace();
        UpdateInsets();
    }

    private void SyncRightPanelActive()
    {
        var open = _rightOpen || _right.IsSliding;
        RightPanel.IsVisible = open && !(_model?.IsBotMode ?? false);
    }

    /// <summary>
    /// Pins the workspace to the width it has while the moving panels are out of the way, so it keeps that layout all
    /// slide long. Read from the columns as they are now: nothing of this change has been laid out yet.
    /// </summary>
    private void FreezeWorkspace(bool leftMoves, bool rightMoves)
    {
        var columns = Main.ColumnDefinitions;
        var left = leftMoves ? 0 : columns[0].ActualWidth + columns[1].ActualWidth;
        var right = rightMoves ? 0 : columns[3].ActualWidth + columns[4].ActualWidth;
        var width = Main.Bounds.Width - left - right;
        if (width <= 0)
        {
            return;
        }
        WorkspaceHost.Width = width;
        WorkspaceHost.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
    }

    private void ThawWorkspace()
    {
        if (_left.IsSliding || _right.IsSliding)
        {
            return;
        }
        WorkspaceHost.Width = double.NaN;
        WorkspaceHost.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
    }

    /// <summary>The first tab strip leaves room for the collapsed lead; while the sidebar slides, for what is not yet covered.</summary>
    private void UpdateLeftInset()
    {
        var lead = CollapsedLead.Bounds.Width;
        if (lead <= 0 && CollapsedLead.IsVisible)
        {
            CollapsedLead.Measure(Size.Infinity);
            lead = CollapsedLead.DesiredSize.Width;
        }
        // The strip must not start inside the lead's room (the system's window buttons are there): when the workspace's
        // left edge is nearer to the window's edge than the lead is wide, the strip gives way by the difference, so the
        // tabs stand still while the last part of the slide runs.
        var leftInset = _left.IsSliding
            ? Math.Max(0, lead - Main.ColumnDefinitions[0].Width.Value)
            : _leftCollapsed ? lead : 0;
        WorkspaceHost.LeftInset = leftInset;
        if (PluginMarketplaceHost is { } market)
        {
            market.LeftInset = leftInset;
            market.IsSidebarCollapsed = _leftCollapsed;
        }
    }

    /// <summary>The first tab strip leaves room for the collapsed lead, the last one for the toolbar.</summary>
    private void UpdateInsets()
    {
        UpdateLeftInset();
        WorkspaceHost.HasRightChromeOverlay = !_rightOpen;
        var trailing = TopRight.Bounds.Width + 6;
        if (!_right.IsSliding)
        {
            // Panel closed: the toolbar sits left of the corner switch. Panel open: the switch is over the panel's own top row.
            var open = _rightOpen;
            var top = TopRight.Margin.Top;
            Toolbar.Margin = new Thickness(0, top, open ? 6 : trailing, 0);
            WorkspaceHost.RightInset = Toolbar.IsVisible ? Toolbar.Bounds.Width + Toolbar.Margin.Right : 0;
            PluginMarketplaceHost?.RightInset = open ? 0 : trailing;
        }
        // The panel's top row stops where the corner switch (with the caption buttons, where there are any) begins.
        RightPanel.TrailingInset = trailing;
        BotRightPanel?.TrailingInset = trailing;
        BotGroupRightPanel?.TrailingInset = trailing;
    }

    /// <summary>
    /// The right panel follows the current project. Set from here rather than bound: the panel is its own data context.
    /// The name goes first, so the panel never shows the new folder under the old name.
    /// </summary>
    private void ApplyProject() =>
        RightPanel.SetProject(
            _model?.CurrentProjectPath,
            _model?.CurrentProjectName,
            _model?.CurrentProjectSshHost,
            _model?.CurrentProjectRemoteHost,
            _model?.CurrentProjectRootPath,
            _model?.CurrentWorkspaceBranch,
            _model?.LastProjectSwitchDirection ?? 0);

    private void OnRightSplitterDragCompleted(object? sender, Avalonia.Input.VectorEventArgs e)
    {
        if (_model is { IsRightPanelOpen: true })
        {
            var width = Main.ColumnDefinitions[4].ActualWidth;
            if (width > 0)
            {
                _model.CommitRightPanelWidth(width);
            }
            UpdateInsets();
        }
    }

    private void OnLauncherRequested(object? sender, LauncherRequestedEventArgs e)
    {
        if (_model is null)
        {
            return;
        }
        if (_model.IsBotMode)
        {
            _model.CreateChatForCurrentBot();
            e.Handled = true;
            return;
        }
        _model.Launcher.SetTargetWorkspace(e.WorkspaceId, _model.Panel.IsGitProject);
        _model.Launcher.Refresh();
        // From the right half of the window the menu opens leftwards, so it stays inside the window.
        var onRight = e.Anchor.TranslatePoint(default, this) is { } point && point.X > Bounds.Width / 2;
        LauncherPopover.Alignment = onRight ? PopoverAlignment.End : PopoverAlignment.Start;
        LauncherMenuView.PanelOnLeft = onRight;
        PlaceLauncherVertically(e.Anchor);
        LauncherPopover.ShowAt(e.Anchor);
        e.Handled = true;
    }

    /// <summary>Padding of the popover surface (16 on each side), its gap to the anchor and a margin to the window edge.</summary>
    private const double LauncherChrome = 48;

    /// <summary>
    /// Picks the side for the menu at its expanded height, not its current one. Otherwise the popup fits below
    /// when it opens, stops fitting once an agent's panel appears, and Arc flips it above the anchor under the pointer.
    /// </summary>
    private void PlaceLauncherVertically(Control anchor)
    {
        var top = anchor.TranslatePoint(default, this)?.Y ?? 0;
        var above = top;
        var below = Bounds.Height - top - anchor.Bounds.Height;
        var upward = below < LauncherMenu.ExpandedPanelHeight + LauncherChrome && above > below;
        LauncherPopover.Placement = upward ? PopoverPlacement.Top : PopoverPlacement.Bottom;
        LauncherMenuView.OpensUpward = upward;
        LauncherMenuView.PanelMaxHeight = Math.Max(160, (upward ? above : below) - LauncherChrome);
    }

    private void OnLauncherCloseRequested(object? sender, EventArgs e) => LauncherPopover.Close();

    private void OnRunConfigsToolbarClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        RunConfigsRequest.Raise(RunConfigsToolbarButton);
        e.Handled = true;
    }

    private void OnRunConfigsRequested(object? sender, RunConfigsRequestedEventArgs e)
    {
        if (_model?.RunConfigs is null || _model.IsBotMode)
        {
            return;
        }
        _model.RunConfigs.IsActive = true;
        _model.RunConfigs.Refresh(e.WorkspaceId);
        var onRight = e.Anchor.TranslatePoint(default, this) is { } point && point.X > Bounds.Width / 2;
        RunConfigsPopover.Alignment = onRight ? PopoverAlignment.End : PopoverAlignment.Start;
        var top = e.Anchor.TranslatePoint(default, this)?.Y ?? 0;
        var below = Bounds.Height - top - e.Anchor.Bounds.Height;
        RunConfigsPopover.Placement = below < 360 && top > below ? PopoverPlacement.Top : PopoverPlacement.Bottom;
        RunConfigsSlot.Realize();
        RunConfigsPopover.ShowAt(e.Anchor);
        e.Handled = true;
    }

    private void OnRunConfigsCloseRequested(object? sender, EventArgs e) => RunConfigsPopover.Close();

    private void OnDeviceSwitcherRequested(object? sender, DeviceSwitcherRequestedEventArgs e)
    {
        if (_model is null)
        {
            return;
        }
        _model.DeviceSwitcher.RefreshOnOpen();
        DevicePopover.Placement = e.Anchor.Name == "DeviceEchoButton" ? PopoverPlacement.Bottom : PopoverPlacement.Right;
        DevicePopover.Alignment = PopoverAlignment.Start;
        DeviceMenuSlot.Realize();
        DevicePopover.ShowAt(e.Anchor);
        e.Handled = true;
    }

    private void OnDeviceSwitcherCloseRequested(object? sender, EventArgs e) => DevicePopover.Close();

    private void OnAccountMenuRequested(object? sender, EventArgs e)
    {
        if (_model is null)
        {
            return;
        }
        _model.DeviceSwitcher.RefreshOnOpen();
        DevicePopover.Placement = PopoverPlacement.Bottom;
        DevicePopover.Alignment = PopoverAlignment.Start;
        DeviceMenuSlot.Realize();
        DevicePopover.ShowAt(AccountCapsuleButton);
    }

    // The sign-in entry now sits inside the merged menu; once it opens the sign-in dialog the menu has done its job.
    private void OnAccountPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Account.AccountViewModel.IsSignInDialogOpen) && _model?.Account.IsSignInDialogOpen == true)
        {
            DevicePopover.Close();
        }
    }

    private void OnAccountMenuCloseRequested(object? sender, EventArgs e) => DevicePopover.Close();

    private void OnSplitterDragCompleted(object? sender, Avalonia.Input.VectorEventArgs e)
    {
        if (_model is not null && _model.IsSidebarVisible)
        {
            _model.CommitPanelWidth(LeftArea.Bounds.Width - _model.EffectiveRailWidth);
        }
    }

    private void SyncPluginSidebarLayout()
    {
        var layoutId = _model?.ActivePluginSidebarLayoutId;
        var visible = _model?.ShowPluginSidebarLayout == true && !string.IsNullOrEmpty(layoutId);
        if (!visible || string.IsNullOrEmpty(layoutId))
        {
            _pluginSidebarLayout?.SetSurfaceVisible(false);
            return;
        }
        if (Design.IsDesignMode) return;
        if (_pluginSidebarLayout is not null && string.Equals(_pluginSidebarLayout.ProviderId, layoutId, StringComparison.Ordinal))
        {
            _pluginSidebarLayout.SetSurfaceVisible(true);
            return;
        }
        if (_pluginSidebarLayout is not null)
        {
            _pluginSidebarLayout.SetSurfaceVisible(false);
            _pluginSidebarLayout.Dispose();
            _pluginSidebarLayout = null;
        }
        if (AppHost.Services.GetService(typeof(PluginWorkbench)) is not PluginWorkbench workbench
            || AppHost.Services.GetService(typeof(PluginSidebarService)) is not PluginSidebarService sidebar
            || AppHost.Services.GetService(typeof(IPluginProjectContext)) is not IPluginProjectContext projects)
        {
            return;
        }
        _pluginSidebarLayout = new PluginSidebarSurfaceHost("sidebarLayout", layoutId, workbench, sidebar, projects);
        PluginSidebarLayoutHost.Content = _pluginSidebarLayout;
        _pluginSidebarLayout.SetSurfaceVisible(true);
    }

    private void OnSettingsRequested(object? sender, string? section)
    {
        if (_settings is not null)
        {
            _settings.ShowSection(section);
            return;
        }
        var view = _settings = new SettingsView { InitialSection = section };
        _model?.StarPrompt.SetSettingsOpen(true);
        _model?.CoWorkPrompt.SetSettingsOpen(true);
        view.CloseRequested += (_, _) =>
        {
            Overlay.Children.Remove(view);
            _settings = null;
            _model?.StarPrompt.SetSettingsOpen(false);
            _model?.CoWorkPrompt.SetSettingsOpen(false);
            _model?.Workspace.FocusActive();
        };
        Overlay.Children.Add(view);
    }
}
