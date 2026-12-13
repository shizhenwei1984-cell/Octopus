using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Octopus.App.Files;
using Octopus.App.Services;
using Octopus.Core.Projects;
using TKCode.Arc;

namespace Octopus.App.Workspace;

/// <summary>
/// The dock layout of one project. Every item is a document pane whose content is the item's cached control; the project
/// keeps the layout as JSON. The controller keeps the project's items and the layout's panes in step in both directions.
/// </summary>
public sealed class ProjectDockController : IDisposable
{
    private readonly Project _project;
    private readonly IProjectService _projects;
    private readonly ITabContentRegistry _registry;
    private readonly CloseConfirmation _confirmation;
    private readonly Func<ProjectItem?> _newTerminal;
    private readonly Dictionary<string, DockPane> _panes = [];
    private readonly Dictionary<string, Action> _paneCleanups = [];
    private readonly HashSet<string> _approvedClose = [];
    private readonly HashSet<string> _pendingRelease = [];
    /// <summary>The panes of diff tabs: they have no project item, so syncing with the items must leave them alone.</summary>
    private readonly HashSet<string> _diffKeys = [];
    /// <summary>The items whose tab was closed while they keep running (<see cref="ProjectItem.TabClosed"/>): no pane.</summary>
    private readonly HashSet<string> _hidden = [];
    /// <summary>Background tabs whose heavy control/ViewModel creation is deferred until the tab becomes visible.</summary>
    private readonly HashSet<string> _deferredPaneIds = new(StringComparer.Ordinal);
    /// <summary>Hidden <see cref="AgentGui.AgentGuiTabView"/> tabs kept warm for instant switching (oldest first).</summary>
    private readonly List<string> _warmHiddenAgentIds = [];
    /// <summary>Items currently hosted in standalone detached windows, mapped to their main-dock placeholder controls.</summary>
    private readonly Dictionary<string, Control> _detachedPlaceholders = new(StringComparer.Ordinal);
    private const int MaxWarmHiddenAgentViews = 2;
    private static readonly TimeSpan InactiveProjectDetachDelay = TimeSpan.FromSeconds(60);
    private DispatcherTimer? _inactiveDetachTimer;
    private bool _syncing;
    private bool _disposed;
    private bool _windowVisible = true;
    private int _activateVersion;
    private readonly Activity.IItemActivityService? _activity;
    private readonly WarmAgentLogicalOwner? _warmAgentLogicalOwner;
    private readonly bool _loading;

    private bool IsEffectivelyActive => _active && _windowVisible;

    /// <summary>Raised when an agent GUI view is detached while the main window is visible.</summary>
    internal event Action? ForegroundAgentViewDetached;

    /// <summary>True while this dock currently hosts at least one live detachable agent GUI view.</summary>
    internal bool HasLiveAgentViews
    {
        get
        {
            foreach (var (id, pane) in _panes)
            {
                if (!_detachedPlaceholders.ContainsKey(id) && IsDetachableAgentView(pane.Content))
                {
                    return true;
                }
            }
            return false;
        }
    }

    private static bool IsDetachableAgentView(object? content) =>
        content is AgentGui.AgentGuiTabView or AgentGui.RemoteAgentGuiTabView or WarmAgentVisualHost;

    private Control PreparePaneContent(Control content)
    {
        if (content is not AgentGui.AgentGuiTabView agentView || _warmAgentLogicalOwner is null)
        {
            return content;
        }
        return new WarmAgentVisualHost(agentView, _warmAgentLogicalOwner);
    }

    private void ReleaseWarmPaneContent(object? content)
    {
        if (content is not WarmAgentVisualHost host)
        {
            return;
        }
        host.Release();
    }

    private static Control? UnwrappedPaneControl(object? content) => content switch
    {
        WarmAgentVisualHost host => host.View,
        Control control => control,
        _ => null,
    };

    private void SetPaneContent(DockPane pane, Control? content)
    {
        if (content is not null && pane.Content is WarmAgentVisualHost host && ReferenceEquals(host.View, content))
        {
            return;
        }
        if (ReferenceEquals(pane.Content, content))
        {
            return;
        }
        ReleaseWarmPaneContent(pane.Content);
        pane.Content = content is null ? null : PreparePaneContent(content);
    }

    internal static void SetWindowSpinState(bool visible, bool active)
    {
        _ = active;
        TabSpinnerMotion.SetWindowState(visible);
    }

    public ProjectDockController(
        Project project,
        IProjectService projects,
        ITabContentRegistry registry,
        CloseConfirmation confirmation,
        Func<ProjectItem?> newTerminal,
        Control emptyContent,
        Activity.IItemActivityService? activity = null)
        : this(project, projects, registry, confirmation, newTerminal, emptyContent, activity, warmAgentLogicalOwner: null)
    {
    }

    internal ProjectDockController(
        Project project,
        IProjectService projects,
        ITabContentRegistry registry,
        CloseConfirmation confirmation,
        Func<ProjectItem?> newTerminal,
        Control emptyContent,
        Activity.IItemActivityService? activity,
        WarmAgentLogicalOwner? warmAgentLogicalOwner)
    {
        _activity = activity;
        _warmAgentLogicalOwner = warmAgentLogicalOwner;
        _activity?.Changed += OnActivityChanged;
        _project = project;
        _projects = projects;
        _registry = registry;
        _confirmation = confirmation;
        _newTerminal = newTerminal;

        Layout = new DockLayout
        {
            // A terminal in a floating window has not been verified: panes stay docked.
            FloatingMode = DockFloatingMode.Disabled,
            EmptyDocumentContent = emptyContent,
            Workspace = new DockWorkspace { Root = new DockDocumentArea() },
            PaneResolver = id => _project.Items.FirstOrDefault(i => i.Id == id) is { TabClosed: false } item ? PaneOf(item, deferContent: _loading) : null,
        };

        _loading = true;
        foreach (var item in project.Items)
        {
            if (item.TabClosed)
            {
                _hidden.Add(item.Id);
                continue;
            }
            PaneOf(item, deferContent: true);
        }
        if (project.DockLayout is { Length: > 0 } json)
        {
            Layout.LoadLayout(json);
        }
        foreach (var pane in _panes.Values.Where(p => p.Group is null && p.State == DockPaneState.Docked).ToList())
        {
            Layout.Open(pane);
        }
        if (project.ActiveItemId is { } active && _panes.TryGetValue(active, out var activePane))
        {
            Layout.ActivePane = activePane;
        }
        HydrateVisiblePanes();
        _loading = false;

        Layout.LayoutChanged += OnLayoutChanged;
        Layout.ActivePaneChanged += OnActivePaneChanged;
        Layout.PaneClosing += OnPaneClosing;
        Layout.PaneClosed += OnPaneClosed;
        _projects.Changed += OnProjectsChanged;
    }

    private void OnLayoutChanged(object? sender, EventArgs e)
    {
        if (!_loading)
        {
            _projects.SetDockLayout(_project, Layout.SaveLayout());
        }
    }

    public DockLayout Layout { get; }

    public DockPane? ActivePane => Layout.ActivePane;

    /// <summary>
    /// The group a "+" in a tab strip was clicked in: the next tab opens there instead of in the active group. Set while
    /// the new-tab menu is open and cleared when it closes. The active pane is left alone: moving it would move the
    /// keyboard focus into that group's terminal and take it from the menu.
    /// </summary>
    public DockGroup? NewTabGroup { get; set; }

    /// <summary>Selects the project's active tab and puts the keyboard focus into it.</summary>
    public void ActivateCurrent()
    {
        var version = ++_activateVersion;
        if (!_active || _disposed || _project.ActiveItemId is not { } id || !_panes.TryGetValue(id, out var pane))
        {
            return;
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (!_active || _disposed || version != _activateVersion
                || !ReferenceEquals(_projects.Current, _project)
                || _project.ActiveItemId != id
                || !_panes.TryGetValue(id, out var current)
                || !ReferenceEquals(current, pane))
            {
                return;
            }
            FocusInLayout(pane, focusContent: true);
        }, DispatcherPriority.Background);
    }

    public void SplitRight()
    {
        if (Layout.ActivePane is { } active)
        {
            SplitRight(active);
        }
    }

    public void MoveToNewGroup(string itemId)
    {
        if (_panes.TryGetValue(itemId, out var pane))
        {
            SplitRight(pane);
        }
    }

    public void MoveToNewGroupIfShared(string itemId)
    {
        if (_panes.TryGetValue(itemId, out var pane) && pane.Group is { Panes.Count: > 1 } group)
        {
            Layout.Move(pane, DockTarget.Split(group, DockPosition.Right));
        }
    }

    /// <summary>
    /// Puts the tab in a new group on the right of its own. A tab that is alone in its group has nowhere to go: a new
    /// terminal is started in the new group instead, so the result is the same split (design 03 section 3.2).
    /// </summary>
    private void SplitRight(DockPane pane)
    {
        var group = pane.Group;
        if (group is null)
        {
            return;
        }
        if (group.Panes.Count > 1)
        {
            Layout.Move(pane, DockTarget.Split(group, DockPosition.Right));
            return;
        }
        var item = _newTerminal();
        if (item is not null && _panes.TryGetValue(item.Id, out var created) && created.Group is not null)
        {
            Layout.Move(created, DockTarget.Split(group, DockPosition.Right));
        }
    }

    /// <summary>
    /// A diff tab has a pane but no project item: it stays out of <c>Project.Items</c>, so it is never saved as an item
    /// and is not restored. The saved layout may still name its pane; the resolver knows no such item and drops it.
    /// </summary>
    public void OpenDiff(DiffTabRequest request)
    {
        var key = request.Key;
        if (_panes.TryGetValue(key, out var existing))
        {
            if (existing.Content is Control { DataContext: DiffTabViewModel diffVm })
            {
                diffVm.UpdateRequest(request);
                diffVm.Refresh();
            }
            FocusInLayout(existing, focusContent: _active);
            return;
        }
        var control = _registry.GetOrCreateDiff(request);
        var pane = new DockPane
        {
            Id = key,
            Title = (control.DataContext as DiffTabViewModel)?.Title ?? System.IO.Path.GetFileName(request.Path),
            CanFloat = false,
            Content = control,
        };
        _panes[key] = pane;
        _diffKeys.Add(key);
        Layout.Open(pane);
        FocusInLayout(pane, focusContent: _active);
    }

    public void CloseActive()
    {
        if (Layout.ActivePane is { } pane)
        {
            Layout.Close(pane);
        }
    }

    public void SelectTab(int number)
    {
        var panes = Layout.ActivePane?.Group?.Panes;
        if (panes is not null && number >= 1 && number <= panes.Count)
        {
            Focus(panes[number - 1]);
        }
    }

    public void CycleTab(int delta)
    {
        var group = Layout.ActivePane?.Group;
        if (group is null || group.Panes.Count < 2)
        {
            return;
        }
        var index = group.Panes.IndexOf(Layout.ActivePane!);
        Focus(group.Panes[(index + delta + group.Panes.Count) % group.Panes.Count]);
    }

    public void Dispose()
    {
        _disposed = true;
        _active = false;
        ++_activateVersion;
        StopInactiveDetachTimer();
        Layout.LayoutChanged -= OnLayoutChanged;
        Layout.ActivePaneChanged -= OnActivePaneChanged;
        Layout.PaneClosing -= OnPaneClosing;
        Layout.PaneClosed -= OnPaneClosed;
        _activity?.Changed -= OnActivityChanged;
        _projects.Changed -= OnProjectsChanged;
        foreach (var (id, pane) in _panes.ToList())
        {
            CleanupPane(id, pane);
            _ = _registry.ReleaseAsync(id);
        }
        foreach (var id in _hidden)
        {
            _ = _registry.ReleaseAsync(id);
        }
        foreach (var id in _pendingRelease)
        {
            _ = _registry.ReleaseAsync(id);
        }
        _panes.Clear();
        _hidden.Clear();
        _deferredPaneIds.Clear();
        _warmHiddenAgentIds.Clear();
        _detachedPlaceholders.Clear();
        _pendingRelease.Clear();
        _paneCleanups.Clear();
    }

    /// <summary>
    /// Runs tab teardown after Avalonia paints the close frame so disposing editors and file watchers
    /// never delays the visual tab removal and switch back to the previous tab.
    /// </summary>
    private void ScheduleRelease(string itemId)
    {
        if (!_pendingRelease.Add(itemId))
        {
            return;
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (_pendingRelease.Remove(itemId))
            {
                _ = _registry.ReleaseAsync(itemId);
            }
        }, DispatcherPriority.Background);
    }

    private void Focus(DockPane pane)
    {
        FocusInLayout(pane, focusContent: _active);
        if (_active && !_disposed)
        {
            _projects.ActivateItem(pane.Id);
        }
    }

    /// <summary>
    /// Hands <paramref name="itemId"/>'s live control to a standalone detached window and installs
    /// <paramref name="placeholder"/> inside its main-dock pane so the visual tree stays valid with zero restart.
    /// </summary>
    internal Control? DetachToWindow(string itemId, Control placeholder)
    {
        if (_disposed) return null;
        var item = _project.Items.FirstOrDefault(i => string.Equals(i.Id, itemId, StringComparison.Ordinal));
        if (item is null) return null;

        _detachedPlaceholders[itemId] = placeholder;
        _deferredPaneIds.Remove(itemId);
        _warmHiddenAgentIds.Remove(itemId);
        if (_paneCleanups.Remove(itemId, out var unsubscribe))
        {
            unsubscribe();
        }

        Control? existing = null;
        if (_panes.TryGetValue(itemId, out var pane))
        {
            if (UnwrappedPaneControl(pane.Content) is { } ctrl && !ReferenceEquals(ctrl, placeholder) && ctrl is not Windows.DetachedSessionPlaceholderView)
            {
                existing = ctrl;
            }
            SetPaneContent(pane, placeholder);
        }

        var control = existing ?? _registry.GetOrCreate(_project, item);
        if (control is ITabContent tabContent)
        {
            tabContent.SetHostVisible(true);
        }
        return control;
    }

    /// <summary>Re-attaches a live control back into its main-dock pane when its standalone window closes.</summary>
    internal void ReattachFromWindow(string itemId, Control? content)
    {
        _detachedPlaceholders.Remove(itemId);
        if (_disposed) return;

        var item = _project.Items.FirstOrDefault(i => string.Equals(i.Id, itemId, StringComparison.Ordinal));
        if (item is null || !_panes.TryGetValue(itemId, out var pane))
        {
            if (content is ITabContent hiddenContent)
            {
                hiddenContent.SetHostVisible(false);
            }
            return;
        }

        var restored = content ?? _registry.GetOrCreate(_project, item);
        SetPaneContent(pane, restored);
        ShowUnsavedMark(pane, item);
        var visible = IsEffectivelyActive && (IsPaneVisibleInGroup(pane) || ReferenceEquals(pane, Layout.ActivePane));
        if (restored is ITabContent tabContent)
        {
            tabContent.SetHostVisible(visible);
        }
    }

    private void FocusInLayout(DockPane pane, bool focusContent)
    {
        if (_detachedPlaceholders.ContainsKey(pane.Id))
        {
            _syncing = true;
            try
            {
                if (pane.Group is { } detachedGroup)
                {
                    detachedGroup.ActivePane = pane;
                }
                Layout.ActivePane = pane;
            }
            finally { _syncing = false; }
            return;
        }
        EnsurePaneContent(pane);
        var targetContent = focusContent && !_disposed ? _registry.Find(pane.Id) : null;
        _syncing = true;
        try
        {
            if (targetContent is not null)
            {
                // Select without DockLayout.Activate's Tab-focus sweep over header controls; FocusContent() owns focus.
                if (pane.Group is { } group)
                {
                    group.ActivePane = pane;
                }
                Layout.ActivePane = pane;
            }
            else
            {
                Layout.Activate(pane);
            }
        }
        finally { _syncing = false; }
        SyncGroupVisibility(pane.Group);
        if (targetContent is not null && !_disposed)
        {
            targetContent.FocusContent();
        }
    }

    private static bool IsPaneVisibleInGroup(DockPane pane) =>
        pane.Group is null || ReferenceEquals(pane.Group.ActivePane, pane);

    private void HydrateVisiblePanes()
    {
        foreach (var pane in _panes.Values)
        {
            if (IsPaneVisibleInGroup(pane) || ReferenceEquals(pane, Layout.ActivePane))
            {
                EnsurePaneContent(pane);
            }
        }
    }

    private void EnsurePaneContent(DockPane pane)
    {
        if (_detachedPlaceholders.TryGetValue(pane.Id, out var placeholder))
        {
            _deferredPaneIds.Remove(pane.Id);
            if (!ReferenceEquals(pane.Content, placeholder))
            {
                SetPaneContent(pane, placeholder);
            }
            return;
        }
        _warmHiddenAgentIds.Remove(pane.Id);
        if (!_deferredPaneIds.Remove(pane.Id))
        {
            return;
        }
        var item = _project.Items.FirstOrDefault(i => i.Id == pane.Id);
        if (item is null)
        {
            return;
        }
        var content = _registry.GetOrCreate(_project, item);
        if (content is ITabContent tabContent)
        {
            tabContent.SetHostVisible(IsEffectivelyActive && IsPaneVisibleInGroup(pane));
        }
        SetPaneContent(pane, content);
        ShowUnsavedMark(pane, item);
    }

    private void SyncGroupVisibility(DockGroup? group)
    {
        if (group is null || _disposed)
        {
            return;
        }
        var front = group.ActivePane;
        for (var i = 0; i < group.Panes.Count; i++)
        {
            var member = group.Panes[i];
            if (_detachedPlaceholders.ContainsKey(member.Id))
            {
                continue;
            }
            if (ReferenceEquals(member, front))
            {
                if (_windowVisible)
                {
                    EnsurePaneContent(member);
                }
                if (IsEffectivelyActive)
                {
                    _registry.Find(member.Id)?.SetHostVisible(true);
                }
            }
            else if (!_deferredPaneIds.Contains(member.Id))
            {
                _registry.Find(member.Id)?.SetHostVisible(false);
                if (IsDetachableAgentView(member.Content))
                {
                    TrackHiddenAgentView(member.Id);
                }
            }
        }
        EvictOverflowHiddenAgentViews();
    }

    private void TrackHiddenAgentView(string id)
    {
        _warmHiddenAgentIds.Remove(id);
        _warmHiddenAgentIds.Add(id);
    }

    private void EvictOverflowHiddenAgentViews()
    {
        while (_warmHiddenAgentIds.Count > MaxWarmHiddenAgentViews)
        {
            var oldestId = _warmHiddenAgentIds[0];
            _warmHiddenAgentIds.RemoveAt(0);
            DetachAgentView(oldestId);
        }
    }

    private void DetachAgentView(string id, bool allowActive = false)
    {
        if (_detachedPlaceholders.ContainsKey(id))
        {
            return;
        }
        if (!_panes.TryGetValue(id, out var pane) || !IsDetachableAgentView(pane.Content))
        {
            return;
        }
        if (!allowActive && IsEffectivelyActive && (IsPaneVisibleInGroup(pane) || ReferenceEquals(pane, Layout.ActivePane)))
        {
            return;
        }
        if (_paneCleanups.Remove(id, out var unsubscribe))
        {
            unsubscribe();
        }
        SetPaneContent(pane, null);
        _deferredPaneIds.Add(id);
        _registry.Detach(id);
        if (_windowVisible)
        {
            ForegroundAgentViewDetached?.Invoke();
        }
    }

    /// <summary>Immediately detaches all detachable agent GUI views in this inactive project dock (e.g. cross-project LRU eviction).</summary>
    internal int DetachInactiveAgentViewsNow()
    {
        if (_disposed || _active) return 0;
        StopInactiveDetachTimer();
        _warmHiddenAgentIds.Clear();
        var detached = 0;
        foreach (var id in _panes.Keys.ToList())
        {
            if (_detachedPlaceholders.ContainsKey(id)) continue;
            if (!_panes.TryGetValue(id, out var pane) || !IsDetachableAgentView(pane.Content)) continue;
            DetachAgentView(id, allowActive: true);
            detached++;
        }
        return detached;
    }

    /// <summary>
    /// Updates host visibility when the desktop window hides to tray, minimizes, or returns to screen.
    /// Hidden windows pause terminal redraws and agent live timers immediately; showing the window re-hydrates
    /// any active panes that were detached while in the background.
    /// </summary>
    public void SetWindowVisible(bool visible)
    {
        if (_windowVisible == visible || _disposed) return;
        _windowVisible = visible;
        if (visible)
        {
            if (_active)
            {
                foreach (var (id, pane) in _panes)
                {
                    if (_detachedPlaceholders.ContainsKey(id)) continue;
                    if (IsPaneVisibleInGroup(pane) || ReferenceEquals(pane, Layout.ActivePane))
                    {
                        EnsurePaneContent(pane);
                        _registry.Find(id)?.SetHostVisible(true);
                    }
                    else if (!_deferredPaneIds.Contains(id))
                    {
                        _registry.Find(id)?.SetHostVisible(false);
                    }
                }
            }
        }
        else
        {
            foreach (var id in _panes.Keys)
            {
                if (_detachedPlaceholders.ContainsKey(id)) continue;
                if (!_deferredPaneIds.Contains(id))
                {
                    _registry.Find(id)?.SetHostVisible(false);
                }
            }
        }
    }

    /// <summary>
    /// Detaches heavy off-screen views while the main window is hidden. Inactive projects and hidden tabs are always
    /// detached (their view models and sessions keep running); when <paramref name="includeActiveAgentViews"/> is true
    /// (deep trim), the active visible agent view is also detached; when <paramref name="includeCleanFiles"/> is true,
    /// unmodified file tabs are also released back to deferred placeholders to free editor/LSP memory.
    /// </summary>
    public int TrimForBackground(bool includeCleanFiles, bool includeActiveAgentViews = true)
    {
        if (_disposed || _windowVisible) return 0;
        StopInactiveDetachTimer();
        _warmHiddenAgentIds.Clear();
        var trimmed = 0;
        foreach (var id in _panes.Keys.ToList())
        {
            if (_detachedPlaceholders.ContainsKey(id)) continue;
            if (!_panes.TryGetValue(id, out var pane) || pane.Content is null) continue;
            if (IsDetachableAgentView(pane.Content))
            {
                if (!includeActiveAgentViews && _active && (IsPaneVisibleInGroup(pane) || ReferenceEquals(pane, Layout.ActivePane)))
                {
                    continue;
                }
                DetachAgentView(id, allowActive: true);
                trimmed++;
            }
            else if (includeCleanFiles
                && !_diffKeys.Contains(id)
                && pane.Content is FileTabView { Model: { HasUnsavedChanges: false } })
            {
                if (_paneCleanups.Remove(id, out var unsubscribe))
                {
                    unsubscribe();
                }
                SetPaneContent(pane, null);
                _deferredPaneIds.Add(id);
                _ = _registry.ReleaseAsync(id);
                trimmed++;
            }
        }
        return trimmed;
    }

    /// <summary>Detaches every hidden/inactive agent view while preserving the visible front pane of the active project.</summary>
    public int TrimInactiveForIdle()
    {
        if (_disposed) return 0;
        StopInactiveDetachTimer();
        _warmHiddenAgentIds.Clear();
        var trimmed = 0;
        foreach (var id in _panes.Keys.ToList())
        {
            if (_detachedPlaceholders.ContainsKey(id)) continue;
            if (!_panes.TryGetValue(id, out var pane) || !IsDetachableAgentView(pane.Content)) continue;
            if (_active && (IsPaneVisibleInGroup(pane) || ReferenceEquals(pane, Layout.ActivePane)))
            {
                continue;
            }
            DetachAgentView(id, allowActive: true);
            trimmed++;
        }
        return trimmed;
    }

    private void ScheduleInactiveProjectDetach()
    {
        if (_disposed) return;
        if (_inactiveDetachTimer is null)
        {
            _inactiveDetachTimer = new DispatcherTimer { Interval = InactiveProjectDetachDelay };
            _inactiveDetachTimer.Tick += OnInactiveDetachTick;
        }
        _inactiveDetachTimer.Stop();
        _inactiveDetachTimer.Start();
    }

    private void StopInactiveDetachTimer()
    {
        if (_inactiveDetachTimer is null) return;
        _inactiveDetachTimer.Stop();
        _inactiveDetachTimer.Tick -= OnInactiveDetachTick;
        _inactiveDetachTimer = null;
    }

    private void OnInactiveDetachTick(object? sender, EventArgs e)
    {
        StopInactiveDetachTimer();
        if (_active || _disposed) return;
        _warmHiddenAgentIds.Clear();
        foreach (var id in _panes.Keys.ToList())
        {
            DetachAgentView(id);
        }
    }

    private DockPane PaneOf(ProjectItem item, bool deferContent = false)
    {
        if (_panes.TryGetValue(item.Id, out var existing))
        {
            if (!deferContent)
            {
                EnsurePaneContent(existing);
            }
            return existing;
        }
        Control? content = null;
        if (_detachedPlaceholders.TryGetValue(item.Id, out var detachedPlaceholder))
        {
            content = detachedPlaceholder;
        }
        else if (deferContent)
        {
            _deferredPaneIds.Add(item.Id);
        }
        else
        {
            content = _registry.GetOrCreate(_project, item);
            if (content is ITabContent tabContent)
            {
                tabContent.SetHostVisible(IsEffectivelyActive);
            }
        }
        if (content is not null)
        {
            content = PreparePaneContent(content);
        }
        var pane = new DockPane
        {
            Id = item.Id,
            Title = TitleOf(item, null),
            Icon = CurrentIconOf(item),
            CanFloat = false,
            Content = content,
        };
        _panes[item.Id] = pane;
        if (!deferContent)
        {
            ShowUnsavedMark(pane, item);
        }
        return pane;
    }

    private Geometry? CurrentIconOf(ProjectItem item)
    {
        if (IsWorking(item.Id)) return TabSpinnerMotion.Icon;
        if (IsDone(item.Id)) return ArcIcons.Check;
        if (item.Kind == ProjectItemKind.WebPreview)
        {
            return TKCode.Arc.Icons.Lucide.Lucide.Geometry(TKCode.Arc.Icons.Lucide.LucideIconKind.Globe);
        }
        if (!string.IsNullOrEmpty(item.WorkspaceId)
            && _project.Workspaces.FirstOrDefault(w => w.Id == item.WorkspaceId)?.Device is { } device)
        {
            return device.IsCloud ? ArcIcons.Cloud : ArcIcons.Monitor;
        }
        return null;
    }

    private bool IsDone(string itemId) => _activity?.Of(itemId) == Activity.ItemActivity.Done;

    private bool IsWorking(string itemId) => _activity?.Of(itemId) == Activity.ItemActivity.Working;

    private void OnActivityChanged(object? sender, string itemId)
    {
        if (!_panes.TryGetValue(itemId, out var pane) || _project.Items.FirstOrDefault(i => i.Id == itemId) is not { } item)
        {
            return;
        }
        pane.Icon = CurrentIconOf(item);
    }

    private bool _active = true;

    /// <summary>Updates tab content host visibility when switching projects (tab spinners pause automatically when hidden).</summary>
    public void SetActive(bool active)
    {
        if (_active == active) return;
        _active = active;
        if (!active)
        {
            ++_activateVersion;
        }
        if (active)
        {
            StopInactiveDetachTimer();
            if (_windowVisible)
            {
                foreach (var (id, pane) in _panes)
                {
                    if (_detachedPlaceholders.ContainsKey(id)) continue;
                    if (IsPaneVisibleInGroup(pane) || ReferenceEquals(pane, Layout.ActivePane))
                    {
                        EnsurePaneContent(pane);
                        _registry.Find(id)?.SetHostVisible(true);
                    }
                    else if (!_deferredPaneIds.Contains(id))
                    {
                        _registry.Find(id)?.SetHostVisible(false);
                    }
                }
            }
        }
        else
        {
            var hasAgentViews = false;
            foreach (var (id, pane) in _panes)
            {
                if (_detachedPlaceholders.ContainsKey(id)) continue;
                if (!_deferredPaneIds.Contains(id))
                {
                    _registry.Find(id)?.SetHostVisible(false);
                    if (IsDetachableAgentView(pane.Content))
                    {
                        hasAgentViews = true;
                    }
                }
            }
            if (hasAgentViews)
            {
                ScheduleInactiveProjectDetach();
            }
        }
    }

    /// <summary>A file tab with edits that are not saved shows a dot before its title.</summary>
    private void ShowUnsavedMark(DockPane pane, ProjectItem item)
    {
        if (pane.Content is Plugins.PluginViewTab view)
        {
            void OnChromeChanged(object? sender, EventArgs e) =>
                pane.Title = view.IsDirty ? "● " + TitleOf(item, null) : TitleOf(item, null);
            view.ChromeChanged += OnChromeChanged;
            _paneCleanups[item.Id] = () => view.ChromeChanged -= OnChromeChanged;
            return;
        }
        if (pane.Content is not Control { DataContext: FileTabViewModel file }) return;
        void OnFilePropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(FileTabViewModel.HasUnsavedChanges)) pane.Title = TitleOf(item, file);
        }
        file.PropertyChanged += OnFilePropertyChanged;
        _paneCleanups[item.Id] = () => file.PropertyChanged -= OnFilePropertyChanged;
    }

    private void CleanupPane(string id, DockPane? pane)
    {
        if (_paneCleanups.Remove(id, out var unsubscribe))
        {
            unsubscribe();
        }
        if (pane is not null)
        {
            SetPaneContent(pane, null);
            pane.Icon = null;
        }
    }

    private string TitleOf(ProjectItem item, FileTabViewModel? file)
    {
        var baseTitle = item.DisplayTitle;
        var ws = !string.IsNullOrEmpty(item.WorkspaceId)
            ? _project.Workspaces.FirstOrDefault(w => w.Id == item.WorkspaceId)
            : null;
        if (ws is not null && ws.Device is null && !string.IsNullOrWhiteSpace(ws.DisplayName) && !ws.IsDelegated)
        {
            baseTitle = $"{baseTitle} [{ws.ShortBranchName}]";
        }
        return file?.HasUnsavedChanges == true ? "● " + baseTitle : baseTitle;
    }

    private void OnActivePaneChanged(object? sender, DockPaneEventArgs e)
    {
        if (!_disposed && e.Pane is { } changedPane)
        {
            EnsurePaneContent(changedPane);
            SyncGroupVisibility(changedPane.Group);
        }
        if (_syncing || _loading || _disposed || !_active || e.Pane is not { } pane)
        {
            return;
        }
        _syncing = true;
        try { _projects.ActivateItem(pane.Id); }
        finally { _syncing = false; }
        Dispatcher.UIThread.Post(() =>
        {
            if (_active && !_disposed && ReferenceEquals(Layout.ActivePane, pane) && !_detachedPlaceholders.ContainsKey(pane.Id))
            {
                _registry.Find(pane.Id)?.FocusContent();
            }
        }, DispatcherPriority.Input);
    }

    /// <summary>
    /// A terminal or agent tab only hides: its item keeps running and keeps its sidebar row, where a click opens the tab
    /// again. Ending it is the sidebar row's Close.
    /// </summary>
    private bool HidesOnClose(string paneId) =>
        !_diffKeys.Contains(paneId)
        && _project.Items.FirstOrDefault(i => i.Id == paneId) is { Kind: ProjectItemKind.Agent or ProjectItemKind.Terminal };

    /// <summary>
    /// Fast synchronous check so clean file and diff tabs close in a single pass instead of cancelling,
    /// scheduling an async confirmation, and re-entering <see cref="DockLayout.Close"/>.
    /// </summary>
    private bool NeedsCloseConfirmation(string paneId)
    {
        if (_diffKeys.Contains(paneId))
        {
            return false;
        }
        return _registry.Find(paneId) switch
        {
            FileTabView fileView => fileView.Model?.HasUnsavedChanges == true,
            DiffTabView => false,
            Preview.WebPreviewTabView => false,
            null => false,
            _ => true,
        };
    }

    /// <summary>
    /// A tab with a running program or unsaved edits asks first: the close is cancelled, confirmed, then done again. A
    /// tab that only hides or has no unsaved edits closes in one pass.
    /// </summary>
    private void OnPaneClosing(object? sender, DockPaneClosingEventArgs e)
    {
        var pane = e.Pane!;
        if (_syncing || _approvedClose.Remove(pane.Id) || HidesOnClose(pane.Id) || !NeedsCloseConfirmation(pane.Id))
        {
            return;
        }
        e.Cancel = true;
        _ = ConfirmAndCloseAsync(pane);
    }

    private async Task ConfirmAndCloseAsync(DockPane pane)
    {
        if (!await _confirmation.ConfirmCloseTabAsync(pane.Id))
        {
            return;
        }
        _approvedClose.Add(pane.Id);
        if (!Layout.Close(pane))
        {
            _approvedClose.Remove(pane.Id);
        }
    }

    private void OnPaneClosed(object? sender, DockPaneEventArgs e)
    {
        if (e.Pane is not { } pane)
        {
            return;
        }
        if (_syncing)
        {
            // A close this controller made itself (SyncItems), which also deals with the content.
            return;
        }
        _panes.Remove(pane.Id);
        _deferredPaneIds.Remove(pane.Id);
        _warmHiddenAgentIds.Remove(pane.Id);
        CleanupPane(pane.Id, pane);
        if (HidesOnClose(pane.Id))
        {
            _registry.Detach(pane.Id);
            _hidden.Add(pane.Id);
            _syncing = true;
            try
            {
                _projects.CloseItemTab(pane.Id);
                // The dock put another tab in front; the project follows it.
                if (_active && Layout.ActivePane is { } front && front.Id != _project.ActiveItemId)
                {
                    _projects.ActivateItem(front.Id);
                }
            }
            finally { _syncing = false; }
            HydrateVisiblePanes();
            return;
        }
        ScheduleRelease(pane.Id);
        if (_diffKeys.Remove(pane.Id))
        {
            HydrateVisiblePanes();
            return;
        }
        _syncing = true;
        try { _projects.RemoveItem(pane.Id); }
        finally { _syncing = false; }
        HydrateVisiblePanes();
    }

    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Project, _project))
        {
            return;
        }
        switch (e.Kind)
        {
            case ProjectChangeKind.Projects when e.PreviousPath is not null:
                RefreshRelocatedFilePanes();
                break;
            case ProjectChangeKind.Items when !_syncing:
                SyncItems(e.Item);
                break;
            case ProjectChangeKind.ItemTitle when e.Item is { } item && _panes.TryGetValue(item.Id, out var titled):
                titled.Title = TitleOf(item, (titled.Content as Control)?.DataContext as FileTabViewModel);
                if (titled.Content is Windows.DetachedSessionPlaceholderView placeholderView)
                {
                    placeholderView.UpdateTitle(item.DisplayTitle);
                }
                break;
            case ProjectChangeKind.Workspaces:
                foreach (var item in _project.Items)
                {
                    if (_panes.TryGetValue(item.Id, out var wsPane))
                    {
                        wsPane.Title = TitleOf(item, (wsPane.Content as Control)?.DataContext as FileTabViewModel);
                    }
                }
                break;
            case ProjectChangeKind.Active when !_syncing && e.Item is { } active
                                              && _panes.TryGetValue(active.Id, out var pane) && pane.Group is not null:
                if (!ReferenceEquals(Layout.ActivePane, pane))
                {
                    FocusInLayout(pane, focusContent: _active);
                }
                else if (_active)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_active && !_disposed && ReferenceEquals(Layout.ActivePane, pane))
                        {
                            _registry.Find(pane.Id)?.FocusContent();
                        }
                    }, DispatcherPriority.Input);
                }
                break;
        }
    }

    /// <summary>Rebinds open file tabs whose backing <see cref="ProjectItem.FilePath"/> was remapped by project relocation.</summary>
    private void RefreshRelocatedFilePanes()
    {
        foreach (var item in _project.Items)
        {
            if (item.Kind != ProjectItemKind.File || string.IsNullOrEmpty(item.FilePath))
            {
                continue;
            }
            if (!_panes.TryGetValue(item.Id, out var pane)
                || pane.Content is not Control { DataContext: FileTabViewModel file }
                || string.Equals(file.Path, item.FilePath, StringComparison.Ordinal))
            {
                continue;
            }
            if (file.HasUnsavedChanges)
            {
                // Keep unsaved edits in place, but retarget the viewer and file watcher so Save writes to the new location.
                file.Relocate(item.FilePath, _project.Path);
                pane.Title = TitleOf(item, file);
                ShowUnsavedMark(pane, item);
                continue;
            }
            CleanupPane(item.Id, pane);
            _ = _registry.ReleaseAsync(item.Id);
            var refreshed = _registry.GetOrCreate(_project, item);
            SetPaneContent(pane, refreshed);
            pane.Title = TitleOf(item, refreshed.DataContext as FileTabViewModel);
            ShowUnsavedMark(pane, item);
        }
    }

    /// <param name="changed">The item the change was about, when it was one item.</param>
    private void SyncItems(ProjectItem? changed = null)
    {
        foreach (var gone in _panes.Keys.Where(id => !_diffKeys.Contains(id) && _project.Items.All(i => i.Id != id || i.TabClosed)).ToList())
        {
            var pane = _panes[gone];
            _syncing = true;
            try { Layout.Close(pane); }
            finally { _syncing = false; }
            if (_panes.Remove(gone))
            {
                _deferredPaneIds.Remove(gone);
                _warmHiddenAgentIds.Remove(gone);
                CleanupPane(gone, pane);
                if (_project.Items.Any(i => i.Id == gone))
                {
                    // Only its tab was closed: it keeps running without one.
                    _registry.Detach(gone);
                    _hidden.Add(gone);
                }
                else
                {
                    _ = _registry.ReleaseAsync(gone);
                }
            }
        }
        // An item removed while its tab was closed: nothing in the dock showed it, but it still ran.
        foreach (var gone in _hidden.Where(id => _project.Items.All(i => i.Id != id)).ToList())
        {
            _hidden.Remove(gone);
            _ = _registry.ReleaseAsync(gone);
        }
        foreach (var item in _project.Items.Where(i => !i.TabClosed && !_panes.ContainsKey(i.Id)).ToList())
        {
            _hidden.Remove(item.Id);
            // An item added without being made the active one (IProjectService.AddItem, activate: false): its tab opens,
            // and the tab that was in front stays there. The dock has no way to open a tab behind, so the front one is
            // activated again in the same step, without telling the project service about either change.
            var behind = changed is not null && item.Id == changed.Id && item.Id != _project.ActiveItemId ? Layout.ActivePane : null;
            if (behind is null)
            {
                _syncing = true;
                try
                {
                    Layout.Open(PaneOf(item, deferContent: false), NewTabGroup is { Panes.Count: > 0 } target ? DockTarget.Into(target) : null);
                }
                finally { _syncing = false; }
                continue;
            }
            _syncing = true;
            try
            {
                Layout.Open(PaneOf(item, deferContent: true), NewTabGroup is { Panes.Count: > 0 } group ? DockTarget.Into(group) : null);
                if (behind.Group is { } behindGroup)
                {
                    behindGroup.ActivePane = behind;
                }
                Layout.ActivePane = behind;
            }
            finally { _syncing = false; }
            if (_active && !_disposed)
            {
                _registry.Find(behind.Id)?.FocusContent();
            }
        }
        if (changed is not null && _panes.TryGetValue(changed.Id, out var updatedPane))
        {
            updatedPane.Title = TitleOf(changed, (updatedPane.Content as Control)?.DataContext as FileTabViewModel);
            updatedPane.Icon = CurrentIconOf(changed);
        }
        HydrateVisiblePanes();
    }
}
