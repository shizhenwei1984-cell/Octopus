using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Octopus.Agents;
using Octopus.Agents.Accounts;
using Octopus.Agents.Providers;
using Octopus.App.Collab;
using Octopus.App.Common;
using Octopus.App.Explorer.Files;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.App.Services.Workspaces;
using Octopus.App.Settings;
using Octopus.App.Settings.Sandboxes;
using Octopus.App.Shell;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Git;
using Octopus.Platform;
using Octopus.Sandbox;
using Octopus.Storage;
using TKCode.Arc.Localization;

namespace Octopus.App.Sidebar;

/// <summary>The 230 px panel: project name and path, a filter, and the agents and terminals grouped by workspace when worktrees exist.</summary>
public sealed partial class ProjectPanelViewModel : ObservableObject, IRecipient<RenameProjectRequested>, IRecipient<SubagentPanelClosed>, IDisposable
{
    private readonly IProjectService _projects;
    private readonly IItemOpener _opener;
    private readonly IAgentCatalog _catalog;
    private readonly IWorkspaceCommands _workspace;
    private readonly Activity.IItemActivityService _activity;
    private readonly Activity.ISubagentService? _subagents;
    private readonly IAgentAccountService? _accounts;
    private readonly IModelProviderService? _providers;
    private readonly IAgentBackendResolver? _backends;
    private readonly ISettingsStore? _settings;
    private readonly IGitService? _git;
    private readonly IWorkspaceManager? _workspaces;
    private readonly IFileOpener? _fileOpener;
    private readonly ISettingsNavigator? _settingsNavigator;
    private readonly DeviceSwitcherViewModel? _devices;
    private readonly ICollabCoordinator? _collab;
    private readonly ISandboxManager? _sandboxes;
    private readonly IWorkspaceConvergenceService? _convergence;
    private readonly IDialogService? _dialogs;
    /// <summary>Per item, outliving the rows: a rebuild (a filter, a new tab) keeps what the user opened.</summary>
    private readonly Dictionary<string, SubagentListViewModel> _subagentLists = [];
    private readonly Dictionary<string, bool> _childrenCollapsed = [];
    private readonly Dictionary<string, bool> _defaultCollapsed = [];
    private readonly ConcurrentDictionary<string, (bool PathExists, bool IsGit, string? Branch)> _gitProbeCache =
        new(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _pendingRelocatePreviousPaths = new(StringComparer.Ordinal);
    private Dictionary<string, WorkspacePathIssue> _workspacePathIssues = new(StringComparer.Ordinal);
    private bool _updatingName;
    private bool _moving;
    private bool _isActive = true;
    private bool _dirty;
    private bool _collabRefreshQueued;
    private bool _disposed;
    private int _gitCheckVersion;
    private string? _gitCheckedProjectId;
    private string? _gitCheckedProjectPath;

    /// <summary>Debounce window before running background worktree sync after a project switch settles.</summary>
    internal TimeSpan WorkspaceSyncDelay { get; set; } = TimeSpan.FromMilliseconds(150);

    /// <summary>When false (Codex/plugin sidebar mode or collapsed), project changes only mark dirty and skip synchronous rebuilds.</summary>
    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value) return;
            _isActive = value;
            if (value && _dirty)
            {
                _dirty = false;
                Rebuild();
            }
        }
    }

    public ProjectPanelViewModel(
        IProjectService projects,
        IItemOpener opener,
        IAgentCatalog catalog,
        IWorkspaceCommands workspace,
        Activity.IItemActivityService activity,
        Activity.ISubagentService? subagents = null,
        IAgentAccountService? accounts = null,
        ISettingsStore? settings = null,
        IGitService? git = null,
        IWorkspaceManager? workspaces = null,
        IFileOpener? fileOpener = null,
        ISettingsNavigator? settingsNavigator = null,
        DeviceSwitcherViewModel? devices = null,
        ICollabCoordinator? collab = null,
        IModelProviderService? providers = null,
        IAgentBackendResolver? backends = null,
        ISandboxManager? sandboxes = null,
        IWorkspaceConvergenceService? convergence = null,
        IDialogService? dialogs = null)
    {
        _subagents = subagents;
        _accounts = accounts;
        _providers = providers;
        _backends = backends;
        _settings = settings;
        _git = git;
        _workspaces = workspaces;
        _fileOpener = fileOpener;
        _settingsNavigator = settingsNavigator;
        _devices = devices;
        _collab = collab;
        _sandboxes = sandboxes;
        _convergence = convergence;
        _dialogs = dialogs;
        _sandboxes?.BindingChanged += OnSandboxBindingChanged;
        _collab?.Changed += OnCollabChanged;
        _devices?.Changed += OnDevicesChanged;
        _accounts?.Changed += OnRebuildEvent;
        _providers?.Changed += OnRebuildEvent;
        _agentProfileSignature = AgentProfileSignature();
        _settings?.Changed += OnSettingsChanged;
        if (_subagents is not null)
        {
            _subagents.Changed += OnSubagentsChanged;
            _subagents.Tick += OnSubagentsTick;
        }
        _activity = activity;
        _activity.Changed += OnActivityChanged;
        _projects = projects;
        _opener = opener;
        _catalog = catalog;
        _workspace = workspace;
        _projects.Changed += OnProjectsChanged;
        ArcLanguage.Changed += OnLanguageChanged;
        WeakReferenceMessenger.Default.Register<RenameProjectRequested>(this);
        WeakReferenceMessenger.Default.Register<SubagentPanelClosed>(this);
        Rebuild();
    }

    private string _agentProfileSignature = "";

    // One delegation raises a burst of these (the caller, the target, everyone in the threads they share), and each
    // badge refresh walks every row: the burst becomes one walk, after input and rendering.
    private void OnCollabChanged(string? itemId) => UiContext.Run(() =>
    {
        if (!_isActive) { _dirty = true; return; }
        if (_collabRefreshQueued) return;
        _collabRefreshQueued = true;
        UiContext.PostToUi(() =>
        {
            _collabRefreshQueued = false;
            if (_disposed) return;
            if (!_isActive) { _dirty = true; return; }
            RefreshCollabBadges();
        }, Avalonia.Threading.DispatcherPriority.Background);
    });
    private void OnDevicesChanged(object? sender, EventArgs e) => UiContext.Run(() =>
    {
        if (!_isActive) { _dirty = true; return; }
        NotifyDeviceState();
    });
    private void OnRebuildEvent(object? sender, EventArgs e) => UiContext.Run(RequestRebuild);
    private void OnSettingsChanged(object? sender, EventArgs e) => UiContext.Run(() =>
    {
        var sig = AgentProfileSignature();
        if (string.Equals(sig, _agentProfileSignature, StringComparison.Ordinal))
        {
            return;
        }
        _agentProfileSignature = sig;
        RequestRebuild();
    });

    private void RequestRebuild()
    {
        if (!_isActive)
        {
            _dirty = true;
            return;
        }
        Rebuild();
    }

    private string AgentProfileSignature() =>
        _settings is null
            ? ""
            : string.Join("|", _settings.Current.Agents.Profiles
                .OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => $"{p.Key}:{p.Value.Enabled}:{p.Value.DefaultAccountId}:{p.Value.DefaultBackend}"));
    private void OnSubagentsChanged(object? sender, string id) => SyncSubagents(id);
    private void OnSubagentsTick(object? sender, EventArgs e)
    {
        var now = DateTimeOffset.Now;
        foreach (var list in _subagentLists.Values)
        {
            list.Tick(now);
        }
    }
    private void OnActivityChanged(object? sender, string id) => UpdateActivityRecursive(id);
    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e) => UiContext.Run(RequestRebuild);

    private void OnSandboxBindingChanged(object? sender, SandboxBindingChangedEventArgs e) => UiContext.Run(RequestRebuild);

    public void Dispose()
    {
        _disposed = true;
        ArcLanguage.Changed -= OnLanguageChanged;
        _sandboxes?.BindingChanged -= OnSandboxBindingChanged;
        _collab?.Changed -= OnCollabChanged;
        _devices?.Changed -= OnDevicesChanged;
        _accounts?.Changed -= OnRebuildEvent;
        _providers?.Changed -= OnRebuildEvent;
        _settings?.Changed -= OnSettingsChanged;
        if (_subagents is not null)
        {
            _subagents.Changed -= OnSubagentsChanged;
            _subagents.Tick -= OnSubagentsTick;
        }
        _activity.Changed -= OnActivityChanged;
        _projects.Changed -= OnProjectsChanged;
        WeakReferenceMessenger.Default.UnregisterAll(this);
    }

    private readonly BatchObservableCollection<ItemRowViewModel> _items = [];
    private readonly BatchObservableCollection<ItemRowViewModel> _flatItems = [];
    private readonly BatchObservableCollection<WorkspaceGroupViewModel> _workspaceGroups = [];

    /// <summary>The project's terminals and agents in one list, in the order the user arranged them.</summary>
    public ObservableCollection<ItemRowViewModel> Items => _items;

    /// <summary>Flat list bound by the non-workspace ItemsControl; stays empty when <see cref="HasWorkspaces"/> is true so hidden containers aren't materialized twice.</summary>
    public ObservableCollection<ItemRowViewModel> FlatItems => _flatItems;

    /// <summary>Workspace groups (default folder + git worktrees) shown when the project has branch workspaces.</summary>
    public ObservableCollection<WorkspaceGroupViewModel> WorkspaceGroups => _workspaceGroups;

    [ObservableProperty] public partial bool HasProject { get; private set; }
    [ObservableProperty] public partial string? ProjectId { get; private set; }
    /// <summary>Visual rail direction of the most recent project switch (<c>+1</c> down, <c>-1</c> up, <c>0</c> neutral).</summary>
    public int LastProjectSwitchDirection { get; private set; }
    [ObservableProperty] public partial string ProjectName { get; set; } = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProjectNameTooltip))]
    public partial bool CanRenameProject { get; private set; }
    public string ProjectNameTooltip => CanRenameProject
        ? AppLangResources.Get(AppLangResourceKind.RenameProject)
        : Plugins.PluginText.Get("由远程主机管理（请在主机端重命名）", "Managed on the remote host (rename on the host computer)");
    [ObservableProperty] public partial string ProjectPath { get; private set; } = "";
    /// <summary>True when the current local project's root folder no longer exists on disk.</summary>
    [ObservableProperty] public partial bool IsProjectPathMissing { get; private set; }
    [ObservableProperty] public partial bool HasProjectSandbox { get; private set; }
    [ObservableProperty] public partial string ProjectSandboxBadge { get; private set; } = "";
    public string ProjectSandboxTip => SandboxText.Get("点击修改项目沙盒配置", "Click to configure project sandbox");
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowProjectPills))]
    public partial bool CanManageRunConfigs { get; private set; }
    [ObservableProperty] public partial string RunConfigsBadge { get; private set; } = "";
    public bool ShowProjectPills => CanManageRunConfigs || HasProjectSandbox;
    public string RunConfigsLabel => RunConfigs.RunConfigText.Get("运行 / 测试配置", "Run / Test Configurations");
    public string RunConfigsTip => RunConfigs.RunConfigText.Get("查看、编辑或按当前 worktree 启动命令", "Configure and launch Run/Test commands in the active worktree");

    [RelayCommand]
    private async Task ConfigureProjectSandboxAsync()
    {
        var project = _projects.Current;
        if (project is null) return;
        if (Composition.AppHost.Services.GetService(typeof(IDialogService)) is not IDialogService dialogs) return;
        var config = await dialogs.AskProjectSandboxAsync(project);
        if (config is not null)
        {
            _projects.SetProjectSandbox(project.Id, config);
        }
    }
    [ObservableProperty] public partial string Filter { get; set; } = "";
    /// <summary>The name of the group the project is in; empty when it is in none.</summary>
    [ObservableProperty] public partial string GroupName { get; private set; } = "";
    /// <summary>True when the project is local and shares working directories with at least one other local project in its group.</summary>
    [ObservableProperty] public partial bool IsGroupMerged { get; private set; }
    /// <summary>True when the current project is a local git repository (shows the "+ New branch" button).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCreateWorkspace))]
    public partial bool IsGitProject { get; private set; }
    /// <summary>Current branch checked out in the project's default directory; null when unknown or not git.</summary>
    [ObservableProperty] public partial string? DefaultBranchName { get; private set; }
    /// <summary>True when the project has at least one branch workspace: the sidebar switches to the workspace grouping tree.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowFlatList), nameof(SectionHeaderText))]
    public partial bool HasWorkspaces { get; private set; }

    public DeviceSwitcherViewModel? Devices => _devices;
    public bool ShowDeviceHeader => _devices is { ShowDeviceHeader: true };
    public bool ShowOfflineBanner => _devices is { ShowOfflineBanner: true };
    public string EmptyTitle => _devices?.CurrentDevice is { IsLocal: false } dev
        ? AppLangResources.Format(AppLangResourceKind.DeviceNoProjectsTitle, dev.Name)
        : AppLangResources.Get(AppLangResourceKind.NoProjectTitle);
    public string EmptyHint => _devices?.CurrentDevice is { IsLocal: false }
        ? AppLangResources.Get(AppLangResourceKind.DeviceNoProjectsHint)
        : AppLangResources.Get(AppLangResourceKind.NoProjectHint);

    public bool HasNoProject => !HasProject;
    /// <summary>The group line is shown only when it adds information, i.e. its name differs from the project's own.</summary>
    public bool HasGroup => GroupName.Length > 0 && !string.Equals(GroupName, ProjectName, StringComparison.Ordinal);
    public bool NoItems => !HasWorkspaces && Items.Count == 0;
    public bool ShowFlatList => !HasWorkspaces;
    public bool CanCreateWorkspace => HasProject && IsGitProject && _workspaces is not null;
    public string SectionHeaderText => AppLangResources.Get(HasWorkspaces ? AppLangResourceKind.WorkspaceSectionHeader : AppLangResourceKind.ItemList);

    private void NotifyDeviceState()
    {
        OnPropertyChanged(nameof(ShowDeviceHeader));
        OnPropertyChanged(nameof(ShowOfflineBanner));
        OnPropertyChanged(nameof(EmptyTitle));
        OnPropertyChanged(nameof(EmptyHint));
    }

    /// <summary>Asks the view to put the project name into editing.</summary>
    public event EventHandler? RenameRequested;

    partial void OnHasProjectChanged(bool value) => OnPropertyChanged(nameof(HasNoProject));

    partial void OnGroupNameChanged(string value) => OnPropertyChanged(nameof(HasGroup));

    partial void OnFilterChanged(string value) => Rebuild();

    partial void OnProjectNameChanged(string value)
    {
        OnPropertyChanged(nameof(HasGroup));
        if (!_updatingName && _projects.Current is { } project)
        {
            CommitProjectRename(project.Id, value);
        }
    }

    /// <summary>Normalizes single-line whitespace and renames the targeted project when non-empty and changed.</summary>
    public bool CommitProjectRename(string? projectId, string? draft)
    {
        if (string.IsNullOrEmpty(projectId))
        {
            return false;
        }
        var normalized = NormalizeProjectName(draft);
        if (normalized.Length == 0)
        {
            return false;
        }
        var target = _projects.Projects.FirstOrDefault(p => p.Id == projectId);
        if (target is null || ProjectLocation.IsOnRemoteHost(target) || string.Equals(target.Name, normalized, StringComparison.Ordinal))
        {
            return false;
        }
        _projects.RenameProject(projectId, normalized);
        return true;
    }

    /// <summary>Trims and collapses whitespace/newlines so pasted multi-line text stays a single clean project name.</summary>
    public static string NormalizeProjectName(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? ""
            : string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    public void Receive(RenameProjectRequested message)
    {
        if (!CanRenameProject)
        {
            return;
        }
        RenameRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Closing the right-panel subagent view folds every expanded sidebar subagent list back to its pill.</summary>
    public void Receive(SubagentPanelClosed message)
    {
        foreach (var list in _subagentLists.Values)
        {
            list.Collapse();
        }
    }

    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e)
    {
        if (e.Kind == ProjectChangeKind.Projects && e.PreviousPath is not null)
        {
            _gitProbeCache.TryRemove(e.PreviousPath, out _);
            if (e.Project?.Id is { Length: > 0 } relocatedId)
            {
                _pendingRelocatePreviousPaths[relocatedId] = e.PreviousPath;
            }
            if (e.Project?.Path is { Length: > 0 } nextPath)
            {
                _gitProbeCache.TryRemove(nextPath, out _);
            }
            if (e.Project?.Id == _gitCheckedProjectId)
            {
                _gitCheckedProjectPath = null;
            }
        }
        if (!_isActive)
        {
            if (e.Kind is not (ProjectChangeKind.Layout or ProjectChangeKind.GroupExpanded or ProjectChangeKind.Tunnels) && !_moving)
            {
                _dirty = true;
            }
            return;
        }
        // A session renames its item as it goes: the row is updated in place, so a rename being typed in another
        // row, or a drag, is not interrupted by a rebuild. With a filter the row may have to appear or go.
        if (e.Kind == ProjectChangeKind.ItemTitle && Filter.Trim().Length == 0 && e.Item is { } renamed
            && FindRowRecursive(renamed.Id) is { } row)
        {
            row.RefreshTitle();
            return;
        }
        // Another tab was clicked: only the highlight moves. The rows (and their views) stay, so a tab click does not
        // rebuild the whole list.
        if (e.Kind == ProjectChangeKind.Active)
        {
            RefreshActiveRows();
            return;
        }
        // Open files are tabs only (Rebuild skips them), so opening or closing a file never alters the sidebar rows.
        if (e.Kind == ProjectChangeKind.Items && e.Item?.Kind == ProjectItemKind.File)
        {
            RefreshActiveRows();
            return;
        }
        if (e.Kind is not (ProjectChangeKind.Layout or ProjectChangeKind.GroupExpanded or ProjectChangeKind.Tunnels) && !_moving)
        {
            Rebuild();
        }
    }

    private void RefreshActiveRows()
    {
        var active = _projects.Current?.ActiveItemId;
        foreach (var item in Items)
        {
            item.RefreshActiveRecursive(active);
        }
        foreach (var group in WorkspaceGroups)
        {
            group.RefreshActive();
        }
    }

    [RelayCommand]
    private Task NewProjectAsync() => _opener.PickAndAddProjectAsync();

    [RelayCommand]
    private Task RelocateProjectAsync() =>
        _projects.Current is { } project && ProjectLocation.IsOnThisComputer(project)
            ? _opener.PickAndRelocateProjectAsync(project.Id)
            : Task.CompletedTask;

    [RelayCommand]
    private async Task NewBranchWorkspaceAsync()
    {
        if (_workspaces is not null && _projects.Current is { } project)
        {
            await _workspaces.PromptAndCreateAsync(project);
        }
    }

    [RelayCommand]
    private void OpenWorkspaceCleanup() => _settingsNavigator?.OpenSettings("workspace-cleanup");

    public string ConvergenceTooltip => Octopus.App.Plugins.PluginText.Get(
        "并行工作区聚合评审与收敛合并",
        "Review & Converge Parallel Worktrees");

    [RelayCommand]
    private async Task OpenWorktreeConvergenceAsync()
    {
        if (_projects.Current is not { } project || _convergence is null || _dialogs is null || _git is null) return;
        await _dialogs.ShowWorktreeConvergenceAsync(
            project,
            _convergence,
            _git,
            _opener,
            openDiff: req => _workspace.OpenDiff(req),
            switchToWorkspace: wsId =>
            {
                var target = project.Items.FirstOrDefault(i => string.Equals(i.WorkspaceId, wsId, StringComparison.Ordinal));
                if (target is not null)
                {
                    _projects.ActivateItem(target.Id);
                }
            });
    }

    /// <summary>
    /// Saves a move the list already made in <see cref="Items"/>: the row now at <paramref name="newIndex"/> came from
    /// <paramref name="oldIndex"/>. The saved order follows the row's new neighbour, so it also holds while a filter hides rows.
    /// </summary>
    public void CommitMove(int oldIndex, int newIndex)
    {
        if (oldIndex == newIndex || oldIndex < 0 || newIndex < 0 || oldIndex >= _items.Count || newIndex >= _items.Count || _items.Count < 2)
        {
            return;
        }
        // ReorderableList mutates its bound FlatItems collection in-place; mirror that move into Items before saving.
        if (_flatItems.Count == _items.Count && !ReferenceEquals(_items[newIndex], _flatItems[newIndex]))
        {
            _items.Move(oldIndex, newIndex);
        }
        var down = newIndex > oldIndex;
        var anchor = Items[down ? newIndex - 1 : newIndex + 1];
        _moving = true;
        try
        {
            _projects.MoveItem(Items[newIndex].Id, anchor.Id, after: down);
        }
        finally
        {
            _moving = false;
        }
    }

    private void Rebuild()
    {
        _dirty = false;
        var project = _projects.Current;
        var previousProjectId = ProjectId;
        if (!string.Equals(previousProjectId, project?.Id, StringComparison.Ordinal))
        {
            LastProjectSwitchDirection = ProjectSwitchMotion.ResolveDirection(_projects, previousProjectId, project?.Id);
            _workspacePathIssues.Clear();
            if (project is not null && ProjectLocation.IsOnThisComputer(project)
                && _gitProbeCache.TryGetValue(project.Path, out var cachedGit))
            {
                IsProjectPathMissing = !cachedGit.PathExists;
                IsGitProject = cachedGit.IsGit;
                DefaultBranchName = cachedGit.Branch;
            }
            else
            {
                IsProjectPathMissing = false;
            }
        }
        HasProject = project is not null;
        ProjectId = project?.Id;
        CanRenameProject = project is not null && !ProjectLocation.IsOnRemoteHost(project);
        _updatingName = true;
        ProjectName = project?.Name ?? "";
        _updatingName = false;
        ProjectPath = project?.Path ?? "";
        var activeSandboxProfile = project is not null && _sandboxes?.IsSandboxed(project) == true
            ? _sandboxes.ResolveProfile(project)
            : null;
        HasProjectSandbox = activeSandboxProfile is not null;
        CanManageRunConfigs = project is not null && ProjectLocation.IsOnThisComputer(project);
        var runConfigCount = project?.RunConfigurations.Count ?? 0;
        RunConfigsBadge = runConfigCount > 0
            ? RunConfigs.RunConfigText.Get($"运行 · {runConfigCount}", $"Run · {runConfigCount}")
            : RunConfigs.RunConfigText.Get("运行 / 测试", "Run / Test");
        OnPropertyChanged(nameof(ShowProjectPills));
        if (activeSandboxProfile is not null && project is not null)
        {
            var modeTag = project.Sandbox?.WorktreeMode == Octopus.Core.Sandboxes.SandboxWorktreeMode.PerWorktree
                ? SandboxText.Get("1-Worktree-1-沙盒", "Per-Worktree")
                : SandboxText.Get("项目共享", "Shared");
            ProjectSandboxBadge = $"{SandboxText.ProviderName(activeSandboxProfile.ProviderKind)} · {modeTag}";
        }
        else
        {
            ProjectSandboxBadge = "";
        }
        var group = _projects.Groups.FirstOrDefault(g => g.Id == project?.GroupId);
        GroupName = group?.Name ?? "";
        IsGroupMerged = project is not null
            && group is { MergeWorkspaces: true }
            && ProjectLocation.IsOnThisComputer(project)
            && _projects.Projects.Any(p => p.Id != project.Id && p.GroupId == group.Id && ProjectLocation.IsOnThisComputer(p));
        var nextItems = new List<ItemRowViewModel>();
        var nextWorkspaceGroups = new List<WorkspaceGroupViewModel>();
        HasWorkspaces = project is not null && ProjectLocation.IsOnThisComputer(project) && project.Workspaces.Count > 0;
        if (project is not null)
        {
            var filter = Filter.Trim();
            var rowsById = new Dictionary<string, ItemRowViewModel>(StringComparer.Ordinal);
            var orderedRows = new List<ItemRowViewModel>();

            foreach (var item in project.Items)
            {
                // Open files are tabs only; the panel lists what runs (agents and terminals).
                if (item.Kind is not (ProjectItemKind.Agent or ProjectItemKind.Terminal))
                {
                    continue;
                }
                var wsBranch = item.WorkspaceId is { } wid ? _projects.FindWorkspace(project, wid)?.Branch : null;
                if (filter.Length > 0
                    && !item.DisplayTitle.Contains(filter, StringComparison.OrdinalIgnoreCase)
                    && (wsBranch is null || !wsBranch.Contains(filter, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
                var row = new ItemRowViewModel(
                    item,
                    SubtitleOf(project, item),
                    item.Id == project.ActiveItemId,
                    r => _projects.ActivateItem(r.Id),
                    (r, title) => _projects.RenameItem(r.Id, title),
                    r => _workspace.RestartItemAsync(r.Id),
                    r => _workspace.MoveToNewGroup(r.Id),
                    r => _workspace.CloseItemAsync(r.Id),
                    (id, expanded) => _childrenCollapsed[id] = !expanded);
                row.IsChildrenExpanded = !_childrenCollapsed.GetValueOrDefault(item.Id, false);
                row.Show(_activity.Of(item.Id));
                row.Subagents = _subagentLists.GetValueOrDefault(item.Id);
                DescribeOrigin(project, item, row);
                rowsById[item.Id] = row;
                orderedRows.Add(row);
            }

            // Delegates this project's sessions started in other projects (on another computer, usually) are nested
            // under their parent here too, with the computer's name; clicking one switches to it.
            foreach (var other in _projects.Projects)
            {
                if (ReferenceEquals(other, project)) continue;
                foreach (var child in other.Items)
                {
                    if (child.Kind != ProjectItemKind.Agent || child.ParentItemId is not { } parentId || !rowsById.ContainsKey(parentId)) continue;
                    var ghost = new ItemRowViewModel(
                        child,
                        SubtitleOf(other, child),
                        false,
                        r => _projects.ActivateItem(r.Id),
                        (r, title) => _projects.RenameItem(r.Id, title),
                        r => _workspace.RestartItemAsync(r.Id),
                        r => _workspace.MoveToNewGroup(r.Id),
                        r => _workspace.CloseItemAsync(r.Id));
                    var host = _collab?.HostNameOf(child.Id) ?? other.Name;
                    ghost.HostBadge = host;
                    ghost.HostBadgeTip = AppLangResources.Format(AppLangResourceKind.SidebarCollabRunsOnHostTip, host);
                    ghost.Show(_activity.Of(child.Id));
                    rowsById[parentId].AddSpawnedChild(ghost);
                }
            }

            // Nest spawned child agents directly underneath the parent agent that created them (Scheme C).
            foreach (var row in orderedRows)
            {
                if (!string.IsNullOrEmpty(row.Item.ParentItemId)
                    && rowsById.TryGetValue(row.Item.ParentItemId, out var parentRow)
                    && !ReferenceEquals(parentRow, row))
                {
                    parentRow.AddSpawnedChild(row);
                }
                else
                {
                    nextItems.Add(row);
                }
            }

            // Running delegates first; the rest keep the order they were started in.
            foreach (var top in nextItems)
            {
                top.SortChildrenRunningFirst();
            }

            if (_collab is not null)
            {
                foreach (var top in nextItems)
                {
                    ApplyCollabBadgeRecursive(top);
                }
            }

            if (HasWorkspaces)
            {
                BuildWorkspaceGroups(project, filter, nextItems, nextWorkspaceGroups);
            }
        }
        if (_items.Count > 0 || nextItems.Count > 0)
        {
            _items.ReplaceAll(nextItems);
        }
        var nextFlatItems = HasWorkspaces ? [] : nextItems;
        if (_flatItems.Count > 0 || nextFlatItems.Count > 0)
        {
            _flatItems.ReplaceAll(nextFlatItems);
        }
        if (_workspaceGroups.Count > 0 || nextWorkspaceGroups.Count > 0)
        {
            _workspaceGroups.ReplaceAll(nextWorkspaceGroups);
        }
        OnPropertyChanged(nameof(NoItems));
        OnPropertyChanged(nameof(CanCreateWorkspace));
        OnPropertyChanged(nameof(SectionHeaderText));
        NotifyDeviceState();
        // Lists of items that are gone (closed, or another project's) go with them; a project switch builds them anew.
        foreach (var id in _subagentLists.Keys.Where(id => _projects.FindItem(id) is null).ToList())
        {
            _subagentLists.Remove(id);
        }

        if (project?.Id != _gitCheckedProjectId
            || !string.Equals(project?.Path, _gitCheckedProjectPath, StringComparison.Ordinal))
        {
            _gitCheckedProjectId = project?.Id;
            _gitCheckedProjectPath = project?.Path;
            _ = RefreshGitStateAsync(project);
        }
    }

    private void BuildWorkspaceGroups(Project project, string filter, List<ItemRowViewModel> items, List<WorkspaceGroupViewModel> target)
    {
        var home = _workspaces?.HomeDirectory;
        var defaultTitle = string.IsNullOrWhiteSpace(DefaultBranchName)
            ? AppLangResources.Get(AppLangResourceKind.WorkspaceDefaultName)
            : AppLangResources.Format(AppLangResourceKind.WorkspaceDefaultWithBranch, DefaultBranchName);
        var defaultItems = items.Where(r => string.IsNullOrEmpty(r.Item.WorkspaceId)).ToList();
        var defaultExpanded = !_defaultCollapsed.GetValueOrDefault(project.Id, false);
        target.Add(new WorkspaceGroupViewModel(
            workspace: null,
            displayName: defaultTitle,
            fullPath: project.Path,
            shortPath: WorkspacePaths.FormatHomePath(project.Path, home),
            isExpanded: defaultExpanded,
            items: defaultItems,
            onCollapsedChanged: (_, collapsed) => _defaultCollapsed[project.Id] = collapsed,
            reveal: g => _fileOpener?.Reveal(g.FullPath),
            hasSandbox: _sandboxes?.IsSandboxed(project, null) == true,
            startSandbox: _sandboxes is not null ? _ => _sandboxes.EnsureRunningAsync(project, null) : null,
            stopSandbox: _sandboxes is not null ? _ => _sandboxes.StopAsync(project, null) : null,
            resetSandbox: _sandboxes is not null ? _ => _sandboxes.ResetAsync(project, null) : null,
            openUrl: url => _fileOpener?.OpenUrl(url),
            viewSandboxLogs: _sandboxes is not null ? _ => ShowSandboxLogsAsync(project, null) : null,
            sandboxStateOverride: project.Sandbox?.SharedState,
            sandboxPortsOverride: project.Sandbox?.SharedPortMappings,
            pushBranch: _git is not null ? _ => PushSandboxBranchAsync(project, null) : null,
            isPathMissing: IsProjectPathMissing));

        foreach (var ws in project.Workspaces)
        {
            var groupItems = items.Where(r => r.Item.WorkspaceId == ws.Id).ToList();
            if (filter.Length > 0
                && groupItems.Count == 0
                && !ws.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase)
                && (ws.Task?.Key is null || !ws.Task.Key.Contains(filter, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            var onDevice = ws.IsOnOtherDevice();
            var sandboxes = onDevice ? null : _sandboxes;
            target.Add(new WorkspaceGroupViewModel(
                workspace: ws,
                displayName: ws.DisplayName,
                fullPath: ws.Path,
                shortPath: onDevice ? $"{ws.Device!.HostName}: {ws.Path}" : WorkspacePaths.FormatHomePath(ws.Path, home),
                isExpanded: !ws.IsCollapsed,
                items: groupItems,
                onCollapsedChanged: (g, collapsed) =>
                {
                    if (g.Workspace is not null) _projects.SetWorkspaceCollapsed(project, g.Workspace.Id, collapsed);
                },
                reveal: g => _fileOpener?.Reveal(g.FullPath),
                openTask: g =>
                {
                    if (!string.IsNullOrWhiteSpace(g.TaskUrl)) _fileOpener?.OpenUrl(g.TaskUrl);
                },
                remove: g => _workspaces is not null && g.Workspace is not null
                    ? _workspaces.RemoveWithConfirmAsync(project, g.Workspace)
                    : Task.CompletedTask,
                togglePin: (g, pinned) =>
                {
                    if (g.Workspace is not null) _projects.SetWorkspacePinned(project, g.Workspace.Id, pinned);
                },
                hasSandbox: sandboxes?.IsSandboxed(project, ws) == true || ws.Sandbox is not null,
                startSandbox: sandboxes is not null
                    ? g => g.Workspace is not null ? sandboxes.EnsureRunningAsync(project, g.Workspace) : Task.CompletedTask
                    : null,
                stopSandbox: sandboxes is not null
                    ? g => g.Workspace is not null ? sandboxes.StopAsync(project, g.Workspace) : Task.CompletedTask
                    : null,
                resetSandbox: sandboxes is not null
                    ? g => g.Workspace is not null ? sandboxes.ResetAsync(project, g.Workspace) : Task.CompletedTask
                    : null,
                openUrl: url => _fileOpener?.OpenUrl(url),
                viewSandboxLogs: sandboxes is not null
                    ? g => ShowSandboxLogsAsync(project, g.Workspace)
                    : null,
                pushBranch: _git is not null && !onDevice
                    ? g => PushSandboxBranchAsync(project, g.Workspace)
                    : null,
                fetchBack: onDevice && _workspaces is not null
                    ? g => g.Workspace is not null ? _workspaces.FetchBackFromDeviceAsync(project, g.Workspace) : Task.CompletedTask
                    : null,
                pathIssue: onDevice ? WorkspacePathIssue.None : _workspacePathIssues.GetValueOrDefault(ws.Id, WorkspacePathIssue.None)));
        }
    }

    private Task ShowSandboxLogsAsync(Project project, ProjectWorkspace? workspace)
    {
        if (_sandboxes is null) return Task.CompletedTask;
        if (Composition.AppHost.Services.GetService(typeof(IDialogService)) is not IDialogService dialogs)
        {
            return Task.CompletedTask;
        }
        var label = workspace is not null ? workspace.DisplayName : project.Name;
        var title = SandboxText.Get($"沙盒日志 · {label}", $"Sandbox Logs · {label}");
        return dialogs.ShowSandboxLogsAsync(title, () => _sandboxes.GetLogsAsync(project, workspace));
    }

    private async Task PushSandboxBranchAsync(Project project, ProjectWorkspace? workspace)
    {
        if (_git is null) return;
        if (Composition.AppHost.Services.GetService(typeof(IDialogService)) is not IDialogService dialogs)
        {
            return;
        }

        var path = workspace?.Path ?? project.Path;
        var status = await _git.GetStatusAsync(path);
        var branchName = status?.Branch ?? workspace?.Branch ?? "HEAD";
        var dirtyCount = status?.Changes.Count ?? 0;
        var dirtyWarning = dirtyCount > 0
            ? SandboxText.Get(
                $"\n\n注意：当前工作区还有 {dirtyCount} 个未提交改动（仅已提交的 Commit 会被推送）。",
                $"\n\nNote: {dirtyCount} uncommitted change(s) exist (only committed changes will be pushed).")
            : "";

        var confirmed = await dialogs.ConfirmAsync(
            SandboxText.Get($"推送分支 {branchName}", $"Push branch {branchName}"),
            SandboxText.Get(
                $"即将使用宿主机 Git 凭据将沙盒工作区分支「{branchName}」推送到远端仓库。容器本身不会接触您的 ~/.ssh 或 Git 凭据。{dirtyWarning}",
                $"Push sandbox branch '{branchName}' to remote using host Git credentials. The sandbox container never accesses your ~/.ssh or Git credentials.{dirtyWarning}"),
            SandboxText.Get("确认推送", "Push"));
        if (!confirmed)
        {
            return;
        }

        var result = await _git.PushAsync(path);
        var summary = result.Succeeded
            ? SandboxText.Get($"已成功推送分支「{branchName}」。", $"Successfully pushed branch '{branchName}'.")
            : SandboxText.Get($"推送失败：{result.Error}", $"Push failed: {result.Error}");
        await dialogs.ConfirmAsync(
            SandboxText.Get("推送结果", "Push Result"),
            summary,
            SandboxText.Get("确定", "OK"));
    }

    private async Task RefreshGitStateAsync(Project? project)
    {
        var version = ++_gitCheckVersion;
        if (project is null || !ProjectLocation.IsOnThisComputer(project) || string.IsNullOrWhiteSpace(project.Path))
        {
            IsProjectPathMissing = false;
            _workspacePathIssues.Clear();
            IsGitProject = false;
            DefaultBranchName = null;
            return;
        }
        var projectPath = project.Path;
        var workspaceSnapshots = project.Workspaces.Where(w => !w.IsOnOtherDevice()).Select(w => (w.Id, w.Path)).ToList();
        var checkGit = _git is not null;
        var pendingPreviousPath = _pendingRelocatePreviousPaths.TryRemove(project.Id, out var prevPath) ? prevPath : null;

        static Dictionary<string, WorkspacePathIssue> ProbeWorkspaces(
            IReadOnlyList<(string Id, string Path)> snapshots,
            string? repoProjectPath)
        {
            var issues = new Dictionary<string, WorkspacePathIssue>(StringComparer.Ordinal);
            foreach (var (id, wsPath) in snapshots)
            {
                var issue = WorktreeHealth.Check(wsPath, repoProjectPath);
                if (issue != WorkspacePathIssue.None)
                {
                    issues[id] = issue;
                }
            }
            return issues;
        }

        // Fast, zero-subprocess folder + .git/HEAD + linked-worktree probe off the UI thread.
        var (pathExists, isGit, branch, wsIssues) = await Task.Run(() =>
        {
            var (exists, gitFound, gitBranch) = checkGit
                ? ProbeGitHeadFast(projectPath)
                : (Directory.Exists(projectPath), false, null);
            var issues = ProbeWorkspaces(workspaceSnapshots, gitFound ? projectPath : null);
            return (exists, gitFound, gitBranch, issues);
        }).ConfigureAwait(false);
        if (version != _gitCheckVersion) return;

        // After relocating a git project, repair linked worktrees non-destructively before finalizing UI badges.
        if (isGit && _git is not null && pendingPreviousPath is not null)
        {
            await WorktreeHealth.RepairAfterRelocateAsync(_git, project, pendingPreviousPath).ConfigureAwait(false);
            if (version != _gitCheckVersion) return;
            wsIssues = await Task.Run(() => ProbeWorkspaces(workspaceSnapshots, projectPath)).ConfigureAwait(false);
            if (version != _gitCheckVersion) return;
        }

        _gitProbeCache[projectPath] = (pathExists, isGit, branch);

        UiContext.PostToUi(() =>
        {
            if (version != _gitCheckVersion) return;
            var branchChanged = DefaultBranchName != branch;
            var missingChanged = IsProjectPathMissing != !pathExists || !WorkspaceIssuesEqual(_workspacePathIssues, wsIssues);
            IsProjectPathMissing = !pathExists;
            _workspacePathIssues = wsIssues;
            IsGitProject = isGit;
            DefaultBranchName = branch;
            if ((branchChanged || missingChanged) && HasWorkspaces && _isActive) Rebuild();
        });
        if (isGit && _workspaces is not null)
        {
            if (WorkspaceSyncDelay > TimeSpan.Zero)
            {
                await Task.Delay(WorkspaceSyncDelay).ConfigureAwait(false);
                if (version != _gitCheckVersion) return;
            }
            await _workspaces.SyncAsync(project).ConfigureAwait(false);
            if (version != _gitCheckVersion) return;

            // Re-probe after sync in case SyncAsync repaired a broken worktree link.
            var postSyncSnapshots = project.Workspaces.Where(w => !w.IsOnOtherDevice()).Select(w => (w.Id, w.Path)).ToList();
            var postSyncIssues = await Task.Run(() => ProbeWorkspaces(postSyncSnapshots, projectPath)).ConfigureAwait(false);
            if (version != _gitCheckVersion) return;
            UiContext.PostToUi(() =>
            {
                if (version != _gitCheckVersion) return;
                if (!WorkspaceIssuesEqual(_workspacePathIssues, postSyncIssues))
                {
                    _workspacePathIssues = postSyncIssues;
                    if (HasWorkspaces && _isActive) Rebuild();
                }
            });
        }
    }

    private static bool WorkspaceIssuesEqual(
        Dictionary<string, WorkspacePathIssue> a,
        Dictionary<string, WorkspacePathIssue> b)
    {
        if (a.Count != b.Count) return false;
        foreach (var (key, value) in a)
        {
            if (!b.TryGetValue(key, out var other) || other != value) return false;
        }
        return true;
    }

    private static (bool PathExists, bool IsGit, string? Branch) ProbeGitHeadFast(string projectPath)
    {
        try
        {
            if (!Directory.Exists(projectPath))
            {
                return (false, false, null);
            }
            var dir = new DirectoryInfo(projectPath);
            while (dir is not null)
            {
                var dotGitPath = Path.Combine(dir.FullName, ".git");
                string? gitDir = null;
                if (Directory.Exists(dotGitPath))
                {
                    gitDir = dotGitPath;
                }
                else if (File.Exists(dotGitPath))
                {
                    var line = File.ReadLines(dotGitPath).FirstOrDefault()?.Trim();
                    const string prefix = "gitdir:";
                    if (line is not null && line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        var target = line[prefix.Length..].Trim();
                        gitDir = Path.IsPathRooted(target) ? target : Path.GetFullPath(Path.Combine(dir.FullName, target));
                    }
                }
                if (gitDir is not null)
                {
                    var headPath = Path.Combine(gitDir, "HEAD");
                    string? branch = null;
                    if (File.Exists(headPath))
                    {
                        var head = File.ReadAllText(headPath).Trim();
                        const string refPrefix = "ref: refs/heads/";
                        if (head.StartsWith(refPrefix, StringComparison.Ordinal))
                        {
                            branch = head[refPrefix.Length..].Trim();
                        }
                        else if (head.StartsWith("ref:", StringComparison.Ordinal))
                        {
                            var refName = head[4..].Trim();
                            var slash = refName.LastIndexOf('/');
                            branch = slash >= 0 ? refName[(slash + 1)..] : refName;
                        }
                        else if (head.Length >= 7)
                        {
                            branch = head[..7];
                        }
                    }
                    return (true, true, string.IsNullOrWhiteSpace(branch) ? null : branch);
                }
                dir = dir.Parent;
            }
            return (true, false, null);
        }
        catch
        {
            // Fall through as non-git if directory cannot be read.
        }
        return (Directory.Exists(projectPath), false, null);
    }

    /// <summary>Creates, updates or drops the subagent list of an item, and hands it to the item's row.</summary>
    private void SyncSubagents(string itemId)
    {
        var runs = _subagents!.Of(itemId);
        if (!_subagentLists.TryGetValue(itemId, out var list))
        {
            if (runs.Count == 0)
            {
                return;
            }
            list = new SubagentListViewModel(
                () => _projects.ActivateItem(itemId),
                subId => WeakReferenceMessenger.Default.Send(new FocusSubagentRequested(itemId, subId)));
            _subagentLists[itemId] = list;
        }
        list.Sync(runs, DateTimeOffset.Now);
        if (FindRowRecursive(itemId) is { } row)
        {
            row.Subagents = list;
        }
    }

    private ItemRowViewModel? FindRowRecursive(string itemId)
    {
        foreach (var row in Items)
        {
            if (row.FindRecursive(itemId) is { } found) return found;
        }
        return null;
    }

    private void UpdateActivityRecursive(string itemId)
    {
        foreach (var top in Items)
        {
            if (top.FindRecursive(itemId) is { } row)
            {
                row.Show(_activity.Of(itemId));
                if (!ReferenceEquals(row, top) && top.HasSpawnedChildren)
                {
                    top.NotifyChildrenChanged();
                }
                return;
            }
        }
    }

    private void RefreshCollabBadges()
    {
        if (_collab is null) return;
        foreach (var top in Items)
        {
            ApplyCollabBadgeRecursive(top);
        }
    }

    private void ApplyCollabBadgeRecursive(ItemRowViewModel row)
    {
        if (_collab is null) return;
        var threads = _collab.GetThreadsForItem(row.Id);
        // Show peer badge for sibling-to-sibling threads (threads involving an item that isn't a direct parent/child).
        var peerCount = threads.Count(t =>
            t.ParticipantItemIds.Any(pid =>
                pid != row.Id
                && pid != row.Item.ParentItemId
                && row.SpawnedChildren.All(c => c.Id != pid)));
        row.ActivePeerThreadCount = peerCount;
        row.RefreshWaitingChild();
        foreach (var child in row.SpawnedChildren)
        {
            ApplyCollabBadgeRecursive(child);
        }
    }

    /// <summary>Combines the non-default / multi-account label (if any) with the model's short name.</summary>
    /// <summary>
    /// Says where a delegated session's work came from: a session of this computer (when the delegate runs in a project of
    /// another one) or another computer's session (when that computer's agent delegated it here).
    /// </summary>
    private void DescribeOrigin(Project project, ProjectItem item, ItemRowViewModel row)
    {
        (string Title, bool SameProject, string? Host)? parent = null;
        if (item.ParentItemId is { } parentId && _projects.FindItem(parentId) is { } parentItem && _projects.FindProjectOf(parentId) is { } parentProject)
        {
            var host = _collab?.HostNameOf(parentId) ?? (ProjectLocation.IsOnThisComputer(parentProject) ? null : parentProject.Name);
            parent = (parentItem.DisplayTitle, ReferenceEquals(parentProject, project), host);
        }
        var origin = CollabOrigin.Describe(parent, item.CollabOriginDevice, item.CollabOriginSession);
        // A parent in the same project needs no text: the row is nested under it.
        switch (origin.Kind)
        {
            case CollabOriginKind.LocalParentElsewhere:
                row.OriginText = AppLangResources.Format(AppLangResourceKind.SidebarCollabDelegatedByLocal, origin.Session ?? "");
                row.OriginTip = row.OriginText;
                break;
            case CollabOriginKind.OtherDevice:
                row.OriginText = AppLangResources.Format(AppLangResourceKind.SidebarCollabDelegatedFromDevice, origin.Device ?? "");
                row.OriginTip = AppLangResources.Format(AppLangResourceKind.SidebarCollabDelegatedFromDeviceTip, origin.Device ?? "", origin.Session ?? "?");
                break;
        }
    }

    private string? SubtitleOf(Project project, ProjectItem item)
    {
        var model = ModelNameOf(item);
        var account = AccountBadgeOf(project, item);
        if (string.IsNullOrEmpty(account)) return model;
        if (string.IsNullOrEmpty(model)) return account;
        return $"{account} · {model}";
    }

    private string? AccountBadgeOf(Project project, ProjectItem item)
    {
        if (item.Kind != ProjectItemKind.Agent || item.AgentId is null || _settings is null)
        {
            return null;
        }
        // Check remote tunnel or managed provider first.
        if (item.Launch?.BackendRef is { } launchRef)
        {
            if (AgentBackendRefs.TryParseTunnel(launchRef, out var tpid))
            {
                var name = _providers?.Find(tpid)?.Name ?? tpid;
                return $"⚡ {name}";
            }
            if (AgentBackendRefs.TryParseProvider(launchRef, out var pid) && _providers?.Find(pid) is { } p)
            {
                return p.Name;
            }
        }
        var definition = _catalog.Find(item.AgentId);
        if (definition is null) return null;
        var profile = _settings.Current.Agents.ProfileOf(definition.Id);
        if (_backends is not null && ProjectLocation.IsOnThisComputer(project))
        {
            var preferredRef = !string.IsNullOrWhiteSpace(item.Launch?.BackendRef)
                ? item.Launch!.BackendRef
                : _backends.ResolvePreferredBackendRef(definition, profile, project);
            if (AgentBackendRefs.TryParseProvider(preferredRef, out var resolvedPid)
                && _providers?.Find(resolvedPid) is { Enabled: true } resolvedProv)
            {
                return resolvedProv.Name;
            }
        }
        if (definition.Accounts is null || _accounts is null) return null;
        var list = _accounts.GetAccounts(definition);
        if (list.Count < 2) return null;

        var resolved = _accounts.Resolve(definition, profile, project, item.Launch);
        if (resolved.Account is not { } acc) return null;
        return acc.IsDefaultOrigin && acc.Label == "Default"
            ? AppLangResources.Get(AppLangResourceKind.AccountDefaultName)
            : acc.Label;
    }

    /// <summary>The model's short name: its label without the agent's own name in front ("Fable 5.2"), or the custom id.</summary>
    private string? ModelNameOf(ProjectItem item)
    {
        var model = item.Launch?.Model;
        if (item.Kind != ProjectItemKind.Agent || string.IsNullOrEmpty(model))
        {
            return null;
        }
        var definition = item.AgentId is null ? null : _catalog.Find(item.AgentId);
        var label = definition?.Capabilities.Model?.Options.FirstOrDefault(o => o.Id == model)?.LabelFor(AgentLanguage.Current) ?? model;
        var words = label.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var first = definition?.Name.Split(' ')[0];
        return words.Length > 1 && first is not null && string.Equals(words[0], first, StringComparison.OrdinalIgnoreCase)
            ? string.Join(' ', words.Skip(1))
            : label;
    }
}
