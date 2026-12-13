using System.Runtime.ExceptionServices;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.Bots;
using Octopus.App.Bots.Groups;
using Octopus.App.Bots.Remote;
using Octopus.App.Common;
using Octopus.App.Files;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.Core.Bots;
using Octopus.Core.Projects;
using TKCode.Arc;

namespace Octopus.App.Workspace;

/// <summary>
/// The workspace: one dock layout per project (and per Bot in Bot mode), created when first shown and kept alive after
/// that, so switching projects or Bots only changes which layout is on screen and no terminal or agent session is touched.
/// </summary>
public sealed partial class WorkspaceViewModel : ObservableObject, IWorkspaceCommands
{
    internal const int MaxWarmInactiveAgentDocks = 2;

    private readonly IProjectService _projects;
    private readonly ITabContentRegistry _registry;
    private readonly IItemOpener _opener;
    private readonly CloseConfirmation _confirmation;
    private readonly Dictionary<string, ProjectDockController> _controllers = [];
    private readonly Dictionary<string, BotDockController> _botControllers = [];
    /// <summary>Inactive project/bot dock controllers currently holding warm agent GUI views (oldest first).</summary>
    private readonly List<object> _warmInactiveAgentDocks = [];
    private readonly Activity.IItemActivityService? _activity;
    private readonly IBotService? _bots;
    private readonly IBotGroupService? _botGroups;
    private readonly Windows.IDetachedWindowService? _detachedWindows;
    internal WarmAgentLogicalOwner WarmAgentLogicalOwner { get; } = new();
    private string? _lastLayoutSubjectId;
    private bool _isWindowVisible = true;

    /// <summary>Raised when an agent GUI view is detached while the main window is visible.</summary>
    internal event Action? ForegroundAgentViewDetached;

    public WorkspaceViewModel(
        IProjectService projects,
        ITabContentRegistry registry,
        IItemOpener opener,
        CloseConfirmation confirmation,
        EmptyStateViewModel emptyState,
        Activity.IItemActivityService? activity = null,
        IBotService? bots = null,
        IBotGroupService? botGroups = null,
        BotGroupRoomViewModel? groupRoom = null,
        SharedBotsViewModel? sharedBots = null,
        Windows.IDetachedWindowService? detachedWindows = null,
        Bots.Calendar.BotCalendarViewModel? botCalendar = null)
    {
        _activity = activity;
        _bots = bots;
        _botGroups = botGroups;
        _detachedWindows = detachedWindows;
        GroupRoom = groupRoom;
        SharedBots = sharedBots;
        BotCalendar = botCalendar;
        _projects = projects;
        _registry = registry;
        _opener = opener;
        _confirmation = confirmation;
        EmptyState = emptyState;
        _projects.Changed += OnProjectsChanged;
        _bots?.Changed += OnBotsChanged;
        _botGroups?.Changed += OnBotGroupsChanged;
        SharedBots?.PropertyChanged += OnSharedBotsChanged;
        Refresh();
    }

    public EmptyStateViewModel EmptyState { get; }
    internal string? CurrentProjectPath => IsBotMode ? null : _projects.Current?.Path;
    public BotGroupRoomViewModel? GroupRoom { get; }
    public SharedBotsViewModel? SharedBots { get; }
    public Bots.Calendar.BotCalendarViewModel? BotCalendar { get; }
    public BotGroupRoomViewModel? ActiveGroupRoom => IsSharedBotMode ? SharedBots?.NativeGroupRoom : GroupRoom;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDockLayout), nameof(ShowNoBotEmpty))]
    public partial bool IsSharedBotMode { get; private set; }

    /// <summary>Raised when a project or bot dock controller is disposed so views hosting its layout can detach it immediately.</summary>
    public event EventHandler<object>? LayoutDisposed;

    /// <summary>The dock layout of the current project or bot; null while there is none.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDockLayout), nameof(ShowNoProjectEmpty), nameof(ShowNoBotEmpty))]
    public partial object? CurrentLayout { get; private set; }

    /// <summary>
    /// Direction of the most recent project/bot layout switch: <c>+1</c> moving down the rail, <c>-1</c> moving up,
    /// or <c>0</c> when order cannot be determined (e.g. switching between Bot mode and Projects).
    /// </summary>
    public int LastLayoutSwitchDirection { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDockLayout), nameof(ShowNoProjectEmpty), nameof(ShowNoBotEmpty))]
    public partial bool HasProject { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDockLayout), nameof(ShowNoProjectEmpty), nameof(ShowNoBotEmpty))]
    public partial bool IsBotMode { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDockLayout), nameof(ShowNoProjectEmpty), nameof(ShowNoBotEmpty))]
    public partial bool IsGroupRoomActive { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDockLayout), nameof(ShowNoProjectEmpty), nameof(ShowNoBotEmpty))]
    public partial bool IsCalendarActive { get; private set; }

    partial void OnIsGroupRoomActiveChanged(bool value)
    {
        if (value) ActiveGroupRoom?.ShowLatestPage();
    }

    public bool ShowDockLayout => HasProject && !IsGroupRoomActive && !IsCalendarActive && !IsSharedBotMode;
    public bool ShowNoProjectEmpty => !HasProject && !IsBotMode;
    public bool ShowNoBotEmpty => !HasProject && IsBotMode && !IsCalendarActive && !IsSharedBotMode;

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private async Task NewBotAsync()
    {
        if (_bots is null) return;
        await Composition.AppHost.Get<BotPanelViewModel>().NewBotAsync();
    }

    private ProjectDockController? CurrentController =>
        !IsBotMode && _projects.Current is { } project && _controllers.TryGetValue(project.Id, out var controller) ? controller : null;

    private BotDockController? CurrentBotController =>
        IsBotMode && !IsSharedBotMode && _bots?.CurrentBot is { } bot && _botControllers.TryGetValue(bot.Id, out var controller) ? controller : null;

    private void OnSharedBotsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SharedBotsViewModel.HasRemoteSelection) or nameof(SharedBotsViewModel.NativeGroupRoom))
        {
            UiContext.Run(Refresh);
        }
    }

    private void OnBotsChanged(object? sender, BotChangedEventArgs e)
    {
        if (e.Kind == BotChangeKind.Chats && e.Chat is { } chat
            && _bots?.Bots.FirstOrDefault(b => b.Id == e.Bot?.Id)?.Chats.FirstOrDefault(c => c.Id == chat.Id)?.IsOpen != true
            && _bots?.FindItem(chat.Id) is null
            && (e.Bot is null || !_botControllers.ContainsKey(e.Bot.Id)))
        {
            // A session started in a bot never shown in a dock has no controller: retire any uncaptured owner directly.
            if (_registry.CaptureForRelease(chat.Id) is { } release)
            {
                _ = release();
            }
            return;
        }
        if (e.Kind == BotChangeKind.Files && e.Item is { } removedFile
            && _bots?.FindItem(removedFile.Id) is null
            && (e.Bot is null || !_botControllers.ContainsKey(e.Bot.Id)))
        {
            if (_registry.CaptureForRelease(removedFile.Id) is { } release)
            {
                _ = release();
            }
            return;
        }
        if (e.Kind == BotChangeKind.Bots && e.Bot is { } goneBot
            && _bots is not null && _bots.Bots.All(b => b.Id != goneBot.Id)
            && !_botControllers.ContainsKey(goneBot.Id))
        {
            foreach (var goneChat in goneBot.Chats)
            {
                if (_registry.CaptureForRelease(goneChat.Id) is { } release)
                {
                    _ = release();
                }
            }
        }
        if (e.Kind is BotChangeKind.Mode or BotChangeKind.Bots or BotChangeKind.CurrentBot or BotChangeKind.Calendar)
        {
            UiContext.Run(Refresh);
        }
    }

    private void OnBotGroupsChanged(object? sender, BotGroupChangedEventArgs e)
    {
        if (e.Kind is BotGroupChangeKind.Groups or BotGroupChangeKind.Selection)
        {
            UiContext.Run(Refresh);
        }
    }

    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e)
    {
        if (e.Kind == ProjectChangeKind.Items && e.Item is { } removed && _projects.FindItem(removed.Id) is null
            && (e.Project is null || !_controllers.ContainsKey(e.Project.Id)))
        {
            // A session started remotely in a project never shown here has no controller: release it directly.
            _ = _registry.ReleaseAsync(removed.Id);
            return;
        }
        if (e.Kind == ProjectChangeKind.Projects && e.Project is { } goneProject
            && _projects.Projects.All(p => p.Id != goneProject.Id) && !_controllers.ContainsKey(goneProject.Id))
        {
            foreach (var item in goneProject.Items) _ = _registry.ReleaseAsync(item.Id);
        }
        if (e.Kind is ProjectChangeKind.Projects or ProjectChangeKind.CurrentProject or ProjectChangeKind.Device)
        {
            Refresh();
        }
    }

    private void Refresh()
    {
        foreach (var gone in _controllers.Keys.Where(id => _projects.Projects.All(p => p.Id != id)).ToList())
        {
            _controllers.Remove(gone, out var controller);
            _warmInactiveAgentDocks.Remove(controller!);
            controller!.ForegroundAgentViewDetached -= OnControllerForegroundAgentViewDetached;
            var layout = controller.Layout;
            controller.Dispose();
            LayoutDisposed?.Invoke(this, layout);
        }
        if (_bots is not null)
        {
            foreach (var goneBot in _botControllers.Keys.Where(id => _bots.Bots.All(b => b.Id != id)).ToList())
            {
                _botControllers.Remove(goneBot, out var botController);
                _warmInactiveAgentDocks.Remove(botController!);
                botController!.ForegroundAgentViewDetached -= OnControllerForegroundAgentViewDetached;
                var layout = botController.Layout;
                botController.Dispose();
                LayoutDisposed?.Invoke(this, layout);
            }
        }

        IsBotMode = _bots?.IsBotMode == true;
        IsSharedBotMode = IsBotMode && SharedBots?.HasRemoteSelection == true;

        OnPropertyChanged(nameof(ActiveGroupRoom));
        if (IsSharedBotMode)
        {
            foreach (var controller in _controllers.Values) controller.SetActive(false);
            foreach (var controller in _botControllers.Values) controller.SetActive(false);
            SyncWarmInactiveAgentDocks(activeController: null);
            HasProject = false;
            IsGroupRoomActive = SharedBots?.HasSelectedGroup == true;
            IsCalendarActive = false;
            CurrentLayout = null;
            return;
        }

        if (IsBotMode && _bots is not null)
        {
            foreach (var controller in _controllers.Values)
            {
                controller.SetActive(false);
            }
            if (_bots.IsCalendarActive && BotCalendar is not null)
            {
                foreach (var botController in _botControllers.Values) botController.SetActive(false);
                SyncWarmInactiveAgentDocks(activeController: null);
                HasProject = true;
                IsGroupRoomActive = false;
                IsCalendarActive = true;
                LastLayoutSwitchDirection = 0;
                _lastLayoutSubjectId = null;
                CurrentLayout = null;
                return;
            }
            IsCalendarActive = false;
            if (_botGroups?.CurrentGroup is not null && GroupRoom is not null)
            {
                foreach (var botController in _botControllers.Values) botController.SetActive(false);
                SyncWarmInactiveAgentDocks(activeController: null);
                HasProject = true;
                IsGroupRoomActive = true;
                LastLayoutSwitchDirection = 0;
                _lastLayoutSubjectId = null;
                CurrentLayout = null;
                return;
            }
            IsGroupRoomActive = false;
            var currentBot = _bots.CurrentBot;
            HasProject = currentBot is not null;
            if (currentBot is null)
            {
                foreach (var botController in _botControllers.Values) botController.SetActive(false);
                SyncWarmInactiveAgentDocks(activeController: null);
                LastLayoutSwitchDirection = 0;
                _lastLayoutSubjectId = null;
                CurrentLayout = null;
                return;
            }
            if (!_botControllers.TryGetValue(currentBot.Id, out var existingBot))
            {
                existingBot = CreateBot(currentBot);
                _botControllers[currentBot.Id] = existingBot;
            }
            foreach (var botController in _botControllers.Values)
            {
                if (!ReferenceEquals(botController, existingBot)) botController.SetActive(false);
            }
            var botChanged = !ReferenceEquals(CurrentLayout, existingBot.Layout);
            var botSubjectId = "bot:" + currentBot.Id;
            if (botChanged)
            {
                var prevBotId = _lastLayoutSubjectId is { } prev && prev.StartsWith("bot:", StringComparison.Ordinal) ? prev[4..] : null;
                LastLayoutSwitchDirection = prevBotId is not null
                    ? ProjectSwitchMotion.ResolveDirection(_bots.Bots.Select(b => b.Id).ToList(), prevBotId, currentBot.Id)
                    : 0;
            }
            _lastLayoutSubjectId = botSubjectId;
            CurrentLayout = existingBot.Layout;
            existingBot.SetActive(true);
            SyncWarmInactiveAgentDocks(activeController: existingBot);
            if (botChanged)
            {
                existingBot.ActivateCurrent();
            }
            return;
        }

        foreach (var botController in _botControllers.Values) botController.SetActive(false);
        IsGroupRoomActive = false;
        IsCalendarActive = false;

        var current = _projects.Current;
        HasProject = current is not null;
        if (current is null)
        {
            foreach (var controller in _controllers.Values) controller.SetActive(false);
            SyncWarmInactiveAgentDocks(activeController: null);
            LastLayoutSwitchDirection = 0;
            _lastLayoutSubjectId = null;
            CurrentLayout = null;
            return;
        }
        if (!_controllers.TryGetValue(current.Id, out var existing))
        {
            existing = Create(current);
            _controllers[current.Id] = existing;
        }
        foreach (var controller in _controllers.Values)
        {
            if (!ReferenceEquals(controller, existing)) controller.SetActive(false);
        }
        var changed = !ReferenceEquals(CurrentLayout, existing.Layout);
        var projectSubjectId = "project:" + current.Id;
        if (changed)
        {
            var prevProjectId = _lastLayoutSubjectId is { } prev && prev.StartsWith("project:", StringComparison.Ordinal) ? prev[8..] : null;
            LastLayoutSwitchDirection = ProjectSwitchMotion.ResolveDirection(_projects, prevProjectId, current.Id);
        }
        _lastLayoutSubjectId = projectSubjectId;
        CurrentLayout = existing.Layout;
        existing.SetActive(true);
        SyncWarmInactiveAgentDocks(activeController: existing);
        if (changed)
        {
            existing.ActivateCurrent();
        }
    }

    private void SyncWarmInactiveAgentDocks(object? activeController)
    {
        if (activeController is not null)
        {
            _warmInactiveAgentDocks.Remove(activeController);
        }

        foreach (var controller in _controllers.Values)
        {
            if (ReferenceEquals(controller, activeController)) continue;
            if (controller.HasLiveAgentViews)
            {
                if (!_warmInactiveAgentDocks.Contains(controller))
                {
                    _warmInactiveAgentDocks.Add(controller);
                }
            }
            else
            {
                _warmInactiveAgentDocks.Remove(controller);
            }
        }

        foreach (var botController in _botControllers.Values)
        {
            if (ReferenceEquals(botController, activeController)) continue;
            if (botController.HasLiveAgentViews)
            {
                if (!_warmInactiveAgentDocks.Contains(botController))
                {
                    _warmInactiveAgentDocks.Add(botController);
                }
            }
            else
            {
                _warmInactiveAgentDocks.Remove(botController);
            }
        }

        while (_warmInactiveAgentDocks.Count > MaxWarmInactiveAgentDocks)
        {
            var evicted = _warmInactiveAgentDocks[0];
            _warmInactiveAgentDocks.RemoveAt(0);
            switch (evicted)
            {
                case ProjectDockController projectDock:
                    projectDock.DetachInactiveAgentViewsNow();
                    break;
                case BotDockController botDock:
                    botDock.DetachInactiveAgentViewsNow();
                    break;
            }
        }
    }

    private void OnControllerForegroundAgentViewDetached()
    {
        if (_isWindowVisible)
        {
            ForegroundAgentViewDetached?.Invoke();
        }
    }

    private ProjectDockController Create(Project project)
    {
        var controller = new ProjectDockController(
            project,
            _projects,
            _registry,
            _confirmation,
            () => _opener.OpenTerminal(),
            new EmptyProjectView { DataContext = EmptyState },
            _activity,
            WarmAgentLogicalOwner);
        controller.ForegroundAgentViewDetached += OnControllerForegroundAgentViewDetached;
        if (!_isWindowVisible)
        {
            controller.SetWindowVisible(false);
        }
        return controller;
    }

    private BotDockController CreateBot(BotDefinition bot)
    {
        var controller = new BotDockController(bot, _bots!, _registry, _confirmation, new EmptyState
        {
            Title = bot.Name,
            Description = AppLangResources.Get(AppLangResourceKind.BotWorkspaceEmptyHint),
            Icon = ArcIcons.Sparkles,
        });
        controller.ForegroundAgentViewDetached += OnControllerForegroundAgentViewDetached;
        if (!_isWindowVisible)
        {
            controller.SetWindowVisible(false);
        }
        return controller;
    }

    /// <summary>
    /// Detaches a project item's live control from its <see cref="ProjectDockController"/> into a standalone window,
    /// leaving <paramref name="placeholder"/> inside the main dock pane.
    /// </summary>
    internal Avalonia.Controls.Control? DetachProjectItemToWindow(Project project, ProjectItem item, Avalonia.Controls.Control placeholder)
    {
        if (!_controllers.TryGetValue(project.Id, out var controller))
        {
            controller = Create(project);
            controller.SetActive(!IsBotMode && ReferenceEquals(_projects.Current, project));
            _controllers[project.Id] = controller;
        }
        return controller.DetachToWindow(item.Id, placeholder);
    }

    /// <summary>Re-attaches a project item's live control back into its main-dock pane.</summary>
    internal void ReattachProjectItemFromWindow(string projectId, string itemId, Avalonia.Controls.Control? content)
    {
        if (_controllers.TryGetValue(projectId, out var controller))
        {
            controller.ReattachFromWindow(itemId, content);
        }
        else if (content is ITabContent tabContent)
        {
            tabContent.SetHostVisible(false);
        }
    }

    /// <summary>
    /// Detaches a Bot chat or home file's live control from its <see cref="BotDockController"/> into a standalone window,
    /// leaving <paramref name="placeholder"/> inside the main dock pane.
    /// </summary>
    internal Avalonia.Controls.Control? DetachBotItemToWindow(BotDefinition bot, string itemId, Avalonia.Controls.Control placeholder)
    {
        if (_bots is null) return null;
        if (!_botControllers.TryGetValue(bot.Id, out var controller))
        {
            controller = CreateBot(bot);
            controller.SetActive(IsBotMode && !IsSharedBotMode && _bots.CurrentBot?.Id == bot.Id);
            _botControllers[bot.Id] = controller;
        }
        return controller.DetachToWindow(itemId, placeholder);
    }

    /// <summary>Re-attaches a Bot item's live control back into its main-dock pane.</summary>
    internal void ReattachBotItemFromWindow(string botId, string itemId, Avalonia.Controls.Control? content)
    {
        if (_botControllers.TryGetValue(botId, out var controller))
        {
            controller.ReattachFromWindow(itemId, content);
        }
        else if (content is ITabContent tabContent)
        {
            tabContent.SetHostVisible(false);
        }
    }

    /// <summary>Updates all project and bot dock controllers when the main window hides, minimizes, or returns.</summary>
    public void SetWindowVisible(bool visible)
    {
        if (_isWindowVisible == visible) return;
        _isWindowVisible = visible;
        foreach (var controller in _controllers.Values)
        {
            controller.SetWindowVisible(visible);
        }
        foreach (var controller in _botControllers.Values)
        {
            controller.SetWindowVisible(visible);
        }
    }

    /// <summary>Detaches heavy tab views across all project and bot docks while the main window is hidden.</summary>
    public int TrimForBackground(bool includeCleanFiles, bool includeActiveAgentViews = true)
    {
        if (_isWindowVisible) return 0;
        _warmInactiveAgentDocks.Clear();
        var trimmed = 0;
        foreach (var controller in _controllers.Values)
        {
            trimmed += controller.TrimForBackground(includeCleanFiles, includeActiveAgentViews);
        }
        foreach (var controller in _botControllers.Values)
        {
            trimmed += controller.TrimForBackground(includeCleanFiles, includeActiveAgentViews);
        }
        return trimmed;
    }

    /// <summary>Detaches background and hidden agent views while the window remains visible but inactive.</summary>
    public int TrimInactiveForIdle()
    {
        _warmInactiveAgentDocks.Clear();
        var trimmed = 0;
        foreach (var controller in _controllers.Values)
        {
            trimmed += controller.TrimInactiveForIdle();
        }
        foreach (var controller in _botControllers.Values)
        {
            trimmed += controller.TrimInactiveForIdle();
        }
        return trimmed;
    }

    /// <summary>Asks once when programs still run in some tab; true when the app may quit.</summary>
    public Task<bool> ConfirmQuitAsync() => _confirmation.ConfirmQuitAsync(SharedBots?.OpenFiles.Any(f => f.HasUnsavedChanges) == true);

    /// <summary>Ends every process and waits until they are gone (the window is closing).</summary>
    public async Task CloseAllAsync()
    {
        _projects.Changed -= OnProjectsChanged;
        _bots?.Changed -= OnBotsChanged;
        _botGroups?.Changed -= OnBotGroupsChanged;
        SharedBots?.PropertyChanged -= OnSharedBotsChanged;
        SharedBots?.Dispose();
        _warmInactiveAgentDocks.Clear();
        foreach (var controller in _controllers.Values)
        {
            controller.ForegroundAgentViewDetached -= OnControllerForegroundAgentViewDetached;
            var layout = controller.Layout;
            controller.Dispose();
            LayoutDisposed?.Invoke(this, layout);
        }
        _controllers.Clear();
        foreach (var controller in _botControllers.Values)
        {
            controller.ForegroundAgentViewDetached -= OnControllerForegroundAgentViewDetached;
            var layout = controller.Layout;
            controller.Dispose();
            LayoutDisposed?.Invoke(this, layout);
        }
        _botControllers.Clear();
        await _registry.ReleaseAllAsync();
    }

    // ---- IWorkspaceCommands ----

    /// <summary>The group the next new tab opens in (a "+" of a tab strip was clicked); null for the active group.</summary>
    public void SetNewTabGroup(DockGroup? group)
    {
        if (CurrentBotController is { } botController)
        {
            botController.NewTabGroup = group;
        }
        else if (CurrentController is { } controller)
        {
            controller.NewTabGroup = group;
        }
    }

    public void SplitRight()
    {
        if (CurrentBotController is { } botController) botController.SplitRight();
        else CurrentController?.SplitRight();
    }

    public void MoveToNewGroup(string itemId) => CurrentController?.MoveToNewGroup(itemId);

    public void SplitItemRightIfShared(string itemId) => CurrentController?.MoveToNewGroupIfShared(itemId);

    public void CloseActiveTab()
    {
        if (IsSharedBotMode) SharedBots?.CloseActiveDocument();
        else if (CurrentBotController is { } botController) botController.CloseActive();
        else CurrentController?.CloseActive();
    }

    public void SelectTab(int number)
    {
        if (IsSharedBotMode) SharedBots?.SelectDocument(number);
        else if (CurrentBotController is { } botController) botController.SelectTab(number);
        else CurrentController?.SelectTab(number);
    }

    public void CycleTab(int delta)
    {
        if (IsSharedBotMode) SharedBots?.CycleDocument(delta);
        else if (CurrentBotController is { } botController) botController.CycleTab(delta);
        else CurrentController?.CycleTab(delta);
    }

    public void OpenDiff(DiffTabRequest request)
    {
        if (CurrentBotController is { } botController) botController.OpenDiff(request);
        else CurrentController?.OpenDiff(request);
    }

    public void FocusActive()
    {
        if (IsSharedBotMode) SharedBots?.FocusDocument();
        else if (CurrentBotController is { } botController) botController.ActivateCurrent();
        else CurrentController?.ActivateCurrent();
    }

    public async Task CloseItemAsync(string itemId)
    {
        var originalBot = _bots?.FindItemOwner(itemId);
        var originalBotItem = originalBot is not null ? _bots!.FindItem(itemId) : null;
        var originalProjectItem = originalBot is null ? _projects.FindItem(itemId) : null;
        var concreteRegistry = _registry as TabContentRegistry;
        using var confirmation = concreteRegistry?.BeginConfirmation(itemId);
        var originalTabContent = concreteRegistry is null ? _registry.Find(itemId) : null;

        if (!await _confirmation.ConfirmCloseTabAsync(itemId))
        {
            return;
        }

        if (originalBot is not null)
        {
            if (_bots?.FindItemOwner(itemId)?.Id != originalBot.Id)
            {
                return;
            }
            if (originalBotItem is not null && !ReferenceEquals(_bots.FindItem(itemId), originalBotItem))
            {
                return;
            }
            if (confirmation is not null && !confirmation.IsStillCurrent())
            {
                return;
            }
            if (concreteRegistry is null && originalTabContent is not null && !ReferenceEquals(_registry.Find(itemId), originalTabContent))
            {
                return;
            }

            confirmation?.Dispose();
            await RetireAndCloseBotItemAsync(originalBot.Id, itemId);
            return;
        }

        if (originalProjectItem is not null && ReferenceEquals(_projects.FindItem(itemId), originalProjectItem))
        {
            if (confirmation is not null && !confirmation.IsStillCurrent())
            {
                return;
            }
            confirmation?.Dispose();
            _projects.RemoveItem(itemId);
        }
    }

    private async Task RetireAndCloseBotItemAsync(string botId, string itemId)
    {
        Func<Task>? captured = null;
        ExceptionDispatchInfo? primaryError = null;
        try
        {
            captured = _registry.CaptureForRelease(itemId);
            _bots!.CloseBackingItem(botId, itemId);
        }
        catch (Exception ex)
        {
            primaryError = ExceptionDispatchInfo.Capture(ex);
        }

        List<Task> cleanupTasks = [with(capacity: 2)];
        if (captured is not null)
        {
            try { cleanupTasks.Add(captured()); }
            catch when (primaryError is not null) { }
        }
        try { cleanupTasks.Add(_registry.WaitForReleaseAsync(itemId)); }
        catch when (primaryError is not null) { }

        var cleanup = cleanupTasks.Count switch
        {
            0 => Task.CompletedTask,
            1 => cleanupTasks[0],
            _ => Task.WhenAll(cleanupTasks),
        };

        if (primaryError is not null)
        {
            try { await cleanup.ConfigureAwait(false); }
            catch { }
            primaryError.Throw();
        }
        await cleanup.ConfigureAwait(false);
    }

    public async Task RestartItemAsync(string itemId)
    {
        if (_registry.Find(itemId) is { } content)
        {
            await content.RestartAsync();
        }
    }

    /// <summary>True when the dock tab with <paramref name="paneId"/> can be popped out into a standalone window.</summary>
    public bool CanOpenPaneInNewWindow(string paneId)
    {
        if (string.IsNullOrWhiteSpace(paneId) || IsSharedBotMode)
        {
            return false;
        }
        if (IsBotMode && _bots?.CurrentBot is { } bot)
        {
            return _bots.FindItem(paneId) is not null || bot.Chats.Any(c => string.Equals(c.Id, paneId, StringComparison.Ordinal));
        }
        return !IsBotMode && _projects.FindItem(paneId) is not null;
    }

    /// <summary>True when <paramref name="paneId"/> is currently hosted in an open standalone detached window.</summary>
    public bool IsPaneDetached(string paneId) =>
        !string.IsNullOrWhiteSpace(paneId)
        && ResolveDetachedWindows() is { } detached
        && detached.IsDetached(Windows.DetachedWindowKeys.ForItem(paneId));

    /// <summary>Focuses (and expands if collapsed) the detached window hosting <paramref name="paneId"/>, if open.</summary>
    public bool TryFocusDetachedPane(string paneId) =>
        !string.IsNullOrWhiteSpace(paneId)
        && ResolveDetachedWindows() is { } detached
        && detached.FocusIfOpen(Windows.DetachedWindowKeys.ForItem(paneId));

    /// <summary>Opens the dock tab with <paramref name="paneId"/> in a standalone detached window.</summary>
    public void OpenPaneInNewWindow(string paneId)
    {
        if (string.IsNullOrWhiteSpace(paneId)) return;
        if (ResolveDetachedWindows() is not { } detached) return;
        if (IsBotMode && !IsSharedBotMode && _bots?.CurrentBot is { } bot)
        {
            detached.OpenBotItem(bot.Id, paneId);
            return;
        }
        if (!IsBotMode)
        {
            detached.OpenProjectItem(paneId);
        }
    }

    private Windows.IDetachedWindowService? ResolveDetachedWindows() =>
        _detachedWindows ?? Composition.AppHost.Services.GetService(typeof(Windows.IDetachedWindowService)) as Windows.IDetachedWindowService;

    /// <summary>True when the dock tab with <paramref name="paneId"/> represents a renameable session or bot chat.</summary>
    public bool CanRenamePane(string paneId)
    {
        if (string.IsNullOrWhiteSpace(paneId))
        {
            return false;
        }
        if (IsBotMode && !IsSharedBotMode && _bots?.CurrentBot is { } bot)
        {
            return bot.Chats.Any(c => string.Equals(c.Id, paneId, StringComparison.Ordinal));
        }
        if (!IsBotMode && _projects.Current is { } project)
        {
            var item = project.Items.FirstOrDefault(i => string.Equals(i.Id, paneId, StringComparison.Ordinal));
            return item is { Kind: ProjectItemKind.Agent or ProjectItemKind.Terminal };
        }
        return false;
    }

    /// <summary>
    /// The file a pane shows, when that pane is a file tab: what to reveal in the file manager and what to copy. Null for
    /// other pane kinds. <see cref="IsRemoteCopy"/> marks a copy of a file on an SSH host, which exists only here.
    /// </summary>
    public PaneFileTarget? GetPaneFile(string paneId)
    {
        if (IsBotMode || string.IsNullOrWhiteSpace(paneId) || _projects.Current is not { } project)
        {
            return null;
        }
        if (project.Items.FirstOrDefault(i => string.Equals(i.Id, paneId, StringComparison.Ordinal)) is not { Kind: ProjectItemKind.File } item
            || string.IsNullOrWhiteSpace(item.FilePath))
        {
            return null;
        }
        return item.RemotePath is { Length: > 0 } remote
            ? new PaneFileTarget(item.FilePath, remote, IsRemoteCopy: true)
            : new PaneFileTarget(item.FilePath, item.FilePath, IsRemoteCopy: false);
    }

    /// <summary>Returns the editable title of a renameable pane (without transient workspace branch prefixes).</summary>
    public string? GetPaneRenameInitialTitle(string paneId)
    {
        if (string.IsNullOrWhiteSpace(paneId))
        {
            return null;
        }
        if (IsBotMode && !IsSharedBotMode && _bots?.CurrentBot is { } bot)
        {
            return bot.Chats.FirstOrDefault(c => string.Equals(c.Id, paneId, StringComparison.Ordinal))?.DisplayTitle;
        }
        if (!IsBotMode && _projects.Current is { } project)
        {
            var item = project.Items.FirstOrDefault(i => string.Equals(i.Id, paneId, StringComparison.Ordinal));
            return item is { Kind: ProjectItemKind.Agent or ProjectItemKind.Terminal } ? item.DisplayTitle : null;
        }
        return null;
    }

    /// <summary>Commits a manual rename from the top tab bar to the owning store (blank clears custom title).</summary>
    public bool CommitPaneRename(string paneId, string? newTitle)
    {
        if (string.IsNullOrWhiteSpace(paneId))
        {
            return false;
        }
        if (IsBotMode && !IsSharedBotMode && _bots?.CurrentBot is { } bot
            && bot.Chats.Any(c => string.Equals(c.Id, paneId, StringComparison.Ordinal)))
        {
            _bots.RenameChat(bot.Id, paneId, newTitle);
            return true;
        }
        if (!IsBotMode && _projects.Current is { } project
            && project.Items.FirstOrDefault(i => string.Equals(i.Id, paneId, StringComparison.Ordinal))
                is { Kind: ProjectItemKind.Agent or ProjectItemKind.Terminal } item)
        {
            _projects.RenameItem(item.Id, newTitle);
            return true;
        }
        return false;
    }
}

/// <summary>A file tab's target for the tab context menu: the local file to reveal, and the address to copy.</summary>
/// <param name="LocalPath">The file on this computer (for an SSH copy, the read-only local copy).</param>
/// <param name="Address">What "copy path" puts on the clipboard: the remote path when the file lives on an SSH host.</param>
/// <param name="IsRemoteCopy">True for a copy of a file on an SSH host: it cannot be revealed in this computer's file manager.</param>
public sealed record PaneFileTarget(string LocalPath, string Address, bool IsRemoteCopy);

