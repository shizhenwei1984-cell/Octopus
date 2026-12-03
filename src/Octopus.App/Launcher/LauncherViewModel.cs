using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Agents;
using Octopus.Agents.Accounts;
using Octopus.Agents.Providers;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.App.Services.Workspaces;
using Octopus.App.Shell;
using Octopus.App.Shell.Keymap;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Storage;

namespace Octopus.App.Launcher;

/// <summary>The "+" menu: new terminal, open file, pinned quick launches, and the installed and enabled agents with their launch panels (Scheme C).</summary>
public sealed partial class LauncherViewModel : ObservableObject
{
    private readonly IAgentScanner _scanner;
    private readonly IAgentCatalog _catalog;
    private readonly ISettingsStore _settings;
    private readonly IAppKeymap _keymap;
    private readonly IProjectService _projects;
    private readonly IAgentCommandCompiler _compiler;
    private readonly IModelDiscovery _discovery;
    private readonly IItemOpener _opener;
    private readonly ISettingsNavigator _navigator;
    private readonly IAgentAccountService? _accounts;
    private readonly IWorkspaceManager? _workspaces;
    private readonly IModelProviderService? _providers;
    private readonly IAgentBackendResolver? _backends;
    private readonly Remote.RemoteClientRuntime? _remoteRuntime;
    private readonly Dictionary<string, AgentLaunchViewModel> _panels = [];
    private readonly Plugins.PluginWorkbench? _plugins;
    private string? _targetWorkspaceId;
    private int _refreshPending;
    private int _pendingInvalidatePanels;
    private bool _hasInitialized;
    private bool _lastHasProject;
    private bool _lastProjectIsRemote;
    private string? _lastProjectRemoteHost;
    private bool _lastProjectHasBackends;
    private bool _lastProjectHasAccounts;
    private bool _lastProjectHasSandbox;
    private bool _lastIsRemoteProject;
    private bool _lastHasPinnedPresets;
    private bool _lastShowScanning;
    private bool _lastShowNoAgents;
    private readonly Onboarding.IOnboardingLauncher? _onboarding;
    private bool _lastHasViews;

    private readonly record struct AgentRowSpec(
        string Id,
        string Name,
        bool IsDefault,
        bool SupportsAcp,
        string? SourceBadge,
        bool IsTunnelSource);

    private readonly record struct PinnedPresetSpec(
        string Id,
        string AgentId,
        string AgentName,
        string Title,
        string Subtitle,
        bool IsTunnel);

    private readonly record struct ViewEntrySpec(
        string Id,
        string Title,
        string PluginName,
        TKCode.Arc.Icons.Lucide.LucideIconKind Icon);

    public LauncherViewModel(
        IAgentScanner scanner,
        IAgentCatalog catalog,
        ISettingsStore settings,
        IAgentCommandCompiler compiler,
        IModelDiscovery discovery,
        IItemOpener opener,
        ISettingsNavigator navigator,
        IAppKeymap keymap,
        IProjectService projects,
        Plugins.PluginWorkbench? plugins = null,
        IAgentAccountService? accounts = null,
        IWorkspaceManager? workspaces = null,
        IModelProviderService? providers = null,
        IAgentBackendResolver? backends = null,
        Onboarding.IOnboardingLauncher? onboarding = null,
        Remote.RemoteClientRuntime? remoteRuntime = null)
    {
        _onboarding = onboarding;
        _plugins = plugins;
        _accounts = accounts;
        _workspaces = workspaces;
        _providers = providers;
        _backends = backends;
        _remoteRuntime = remoteRuntime;
        _scanner = scanner;
        _catalog = catalog;
        _settings = settings;
        _keymap = keymap;
        _compiler = compiler;
        _discovery = discovery;
        _opener = opener;
        _navigator = navigator;
        _projects = projects;
        _projects.Changed += (_, e) =>
        {
            if (e.Kind == ProjectChangeKind.ProjectAccounts)
            {
                ScheduleRefresh(invalidatePanels: true);
            }
            else if (e.Kind == ProjectChangeKind.CurrentProject)
            {
                OnCurrentProjectChanged();
            }
        };
        NewTerminalHint = keymap.Hint(AppCommand.NewTerminal);
        _keymap.Changed += (_, _) => UiContext.Run(() => NewTerminalHint = _keymap.Hint(AppCommand.NewTerminal));
        _scanner.Changed += (_, _) => ScheduleRefresh(invalidatePanels: true);
        _catalog.Changed += (_, _) => ScheduleRefresh(invalidatePanels: true);
        _settings.Changed += (_, _) => ScheduleRefresh(invalidatePanels: true);
        _accounts?.Changed += (_, _) => ScheduleRefresh(invalidatePanels: true);
        _providers?.Changed += (_, _) => ScheduleRefresh(invalidatePanels: true);
        _remoteRuntime?.StateChanged += OnRemoteHostStateChanged;
        plugins?.Manager.HostChanged += (_, _) => UiContext.PostToUi(RefreshViews);
        RefreshCore(forceResetPanels: true, refreshViews: true);
    }

    private void OnRemoteHostStateChanged(string hostId)
    {
        if (string.Equals(_projects.Current?.RemoteHost, hostId, StringComparison.Ordinal))
        {
            ScheduleRefresh(invalidatePanels: true);
        }
    }

    private void OnCurrentProjectChanged()
    {
        var current = _projects.Current;
        var hasProject = current is not null;
        var isRemoteProject = current is not null && !ProjectLocation.CanRunAgents(current);
        var remoteHost = TargetHost();
        var hasBackends = current?.AgentBackends is { Count: > 0 };
        var hasAccounts = current?.AgentAccounts is { Count: > 0 };
        var hasSandbox = current?.Sandbox is not null;
        if (_hasInitialized
            && hasProject == _lastHasProject
            && isRemoteProject == _lastProjectIsRemote
            && string.Equals(remoteHost, _lastProjectRemoteHost, StringComparison.Ordinal)
            && !hasBackends && !_lastProjectHasBackends
            && !hasAccounts && !_lastProjectHasAccounts
            && !hasSandbox && !_lastProjectHasSandbox)
        {
            return;
        }
        ScheduleRefresh(invalidatePanels: true);
    }

    private void ScheduleRefresh(bool invalidatePanels)
    {
        if (invalidatePanels)
        {
            Interlocked.Exchange(ref _pendingInvalidatePanels, 1);
        }
        if (Interlocked.Exchange(ref _refreshPending, 1) != 0)
        {
            return;
        }
        UiContext.PostToUi(() =>
        {
            Interlocked.Exchange(ref _refreshPending, 0);
            var resetPanels = Interlocked.Exchange(ref _pendingInvalidatePanels, 0) != 0;
            RefreshCore(forceResetPanels: resetPanels, refreshViews: false);
        });
    }

    /// <summary>Plugin views offered in the menu, under the agents.</summary>
    public ObservableCollection<LauncherViewEntry> Views { get; } = [];
    public bool HasViews => Views.Count > 0;

    /// <summary>Pinned quick-launch combos (Agent + Provider + Model + Effort) shown at the top of the agent section.</summary>
    public ObservableCollection<LauncherPinnedPresetViewModel> PinnedPresets { get; } = [];
    public bool HasPinnedPresets => PinnedPresets.Count > 0 && !IsRemoteProject;

    private void RefreshViews()
    {
        var specs = new List<ViewEntrySpec>();
        if (_plugins is not null)
        {
            foreach (var (host, view) in _plugins.LauncherViews)
            {
                var icon = Plugins.Rendering.UiIcons.Parse(view.Icon) ?? TKCode.Arc.Icons.Lucide.LucideIconKind.LayoutGrid;
                specs.Add(new ViewEntrySpec(view.Id, Plugins.PluginWorkbench.LocalizedTitle(view), Plugins.PluginWorkbench.NameOf(host), icon));
            }
        }
        if (!ViewsMatch(specs))
        {
            Views.Clear();
            if (_plugins is { } plugins)
            {
                foreach (var spec in specs)
                {
                    Views.Add(new LauncherViewEntry(spec.Id, spec.Title, spec.PluginName, spec.Icon, entry =>
                    {
                        Close();
                        if (plugins.FindView(entry.Id) is var (owner, contribution)) plugins.OpenView(owner, contribution);
                    }));
                }
            }
        }
        var hasViews = HasViews;
        if (!_hasInitialized || hasViews != _lastHasViews)
        {
            _lastHasViews = hasViews;
            OnPropertyChanged(nameof(HasViews));
        }
    }

    [ObservableProperty] public partial string NewTerminalHint { get; private set; } = "";
    public ObservableCollection<LauncherAgentViewModel> Agents { get; } = [];

    [ObservableProperty] public partial bool IsScanning { get; private set; }
    [ObservableProperty] public partial LauncherAgentViewModel? ExpandedAgent { get; private set; }
    [ObservableProperty] public partial AgentLaunchViewModel? Panel { get; private set; }

    /// <summary>Shown at the top of the menu when the project has branch workspaces, naming which folder new items open in.</summary>
    [ObservableProperty] public partial bool ShowWorkspaceBanner { get; private set; }
    [ObservableProperty] public partial string TargetWorkspaceScopeText { get; private set; } = "";
    [ObservableProperty] public partial bool IsTargetWorktree { get; private set; }
    [ObservableProperty] public partial bool CanCreateBranchWorkspace { get; private set; }

    /// <summary>Sets which workspace the next menu action targets (<c>""</c> = default folder, id = worktree, null = active tab's workspace).</summary>
    public void SetTargetWorkspace(string? workspaceId, bool isGitProject = false)
    {
        _targetWorkspaceId = workspaceId;
        UpdateWorkspaceBanner(isGitProject);
        // A workspace on another computer lists that computer's agents: a different target host means other rows.
        if (_hasInitialized && !string.Equals(TargetHost(), _lastProjectRemoteHost, StringComparison.Ordinal))
        {
            ScheduleRefresh(invalidatePanels: true);
        }
    }

    /// <summary>
    /// The workspace on another computer the next launch goes to (the target one, or the active tab's when none is
    /// set), or null when it goes to this computer or the project's own host (design/27).
    /// </summary>
    private ProjectWorkspace? TargetDeviceWorkspace()
    {
        var project = _projects.Current;
        if (project is null || !ProjectLocation.IsOnThisComputer(project) || _targetWorkspaceId == IItemOpener.DefaultWorkspaceId) return null;
        var id = _targetWorkspaceId;
        if (id is null && project.ActiveItemId is { } activeId)
        {
            id = project.Items.FirstOrDefault(i => i.Id == activeId)?.WorkspaceId;
        }
        return _projects.FindWorkspace(project, id) is { } ws && ws.IsOnOtherDevice() ? ws : null;
    }

    /// <summary>The host agents of the next launch run on: the project's own, or its target workspace's; null: here.</summary>
    private string? TargetHost() => _projects.Current?.RemoteHost ?? TargetDeviceWorkspace()?.Device?.HostId;

    /// <summary>The default model source of an agent on a device workspace's computer (D4: a local tunnel when one fits).</summary>
    private string? DeviceDefaultBackend(string agentId, Project project, string hostId) =>
        Remote.DeviceBackendDefaults.Resolve(
            agentId,
            project,
            _providers,
            _catalog,
            _settings.Current.Agents.ProfileOf(agentId),
            TryGetRemoteRuntime()?.ClientOf(hostId)?.SupportsLlmTunnel);

    private void UpdateWorkspaceBanner(bool isGitProject)
    {
        var project = _projects.Current;
        CanCreateBranchWorkspace = _workspaces is not null && project is not null && ProjectLocation.IsOnThisComputer(project) && isGitProject;
        if (project is null || !ProjectLocation.IsOnThisComputer(project) || project.Workspaces.Count == 0)
        {
            ShowWorkspaceBanner = false;
            TargetWorkspaceScopeText = "";
            IsTargetWorktree = false;
            return;
        }
        ProjectWorkspace? resolved = null;
        if (_targetWorkspaceId != IItemOpener.DefaultWorkspaceId)
        {
            var id = _targetWorkspaceId;
            if (id is null && project.ActiveItemId is { } activeId)
            {
                id = project.Items.FirstOrDefault(i => i.Id == activeId)?.WorkspaceId;
            }
            resolved = _projects.FindWorkspace(project, id);
        }
        IsTargetWorktree = resolved is not null;
        var label = resolved is not null
            ? resolved.DisplayName
            : AppLangResources.Get(AppLangResourceKind.WorkspaceDefaultName);
        TargetWorkspaceScopeText = AppLangResources.Format(AppLangResourceKind.WorkspaceLauncherScope, label);
        ShowWorkspaceBanner = true;
    }

    /// <summary>The current project is somewhere agents cannot run (an SSH host): the menu says so instead of listing them.</summary>
    public bool IsRemoteProject => _projects.Current is { } current && !ProjectLocation.CanRunAgents(current);
    public bool IsRemoteHostProject => _projects.Current?.RemoteHost is not null;
    public bool CanRescanAgents => !IsRemoteProject;
    public string RescanAgentsLabel => AppLangResources.Get(IsScanning ? AppLangResourceKind.ScanningAgents : AppLangResourceKind.LauncherRescanAgents);
    public bool ShowRemoteNote => IsRemoteProject;
    public bool ShowScanning => IsScanning && Agents.Count == 0 && !IsRemoteProject;
    public bool ShowNoAgents => !IsScanning && Agents.Count == 0 && !IsRemoteProject;

    /// <summary>Raised when the menu should close (something was launched).</summary>
    public event EventHandler? CloseRequested;

    /// <summary>Reads the installed agents again and collapses the second panel.</summary>
    public void Refresh()
    {
        RefreshCore(forceResetPanels: true, refreshViews: true);
        if (TargetHost() is { } remoteHost
            && ResolveRemoteRuntime() is { } remoteRuntime
            && remoteRuntime.ClientOf(remoteHost) is not null)
        {
            // Ask the remote/cloud host to re-scan in the background (coalesced if one is already running) so agents
            // installed manually in a remote terminal appear automatically without restarting the host or reconnecting.
            _ = remoteRuntime.RefreshAgentsAsync(remoteHost, rescan: true, minInterval: null);
        }
    }

    private void RefreshCore(bool forceResetPanels, bool refreshViews)
    {
        var agents = _settings.Current.Agents;
        var currentProject = _projects.Current;
        var isRemoteProject = IsRemoteProject;
        var targetHost = TargetHost();
        var isRemoteHost = targetHost is not null;

        _lastHasProject = currentProject is not null;
        _lastProjectIsRemote = isRemoteProject;
        _lastProjectRemoteHost = targetHost;
        _lastProjectHasBackends = currentProject?.AgentBackends is { Count: > 0 };
        _lastProjectHasAccounts = currentProject?.AgentAccounts is { Count: > 0 };
        _lastProjectHasSandbox = currentProject?.Sandbox is not null;

        var rows = new List<AgentRowSpec>();
        var installed = isRemoteProject ? Enumerable.Empty<AgentInstallation>() : _scanner.Current.Installations;
        var remoteRuntime = isRemoteHost ? ResolveRemoteRuntime() : null;
        if (currentProject is not null && targetHost is { } remoteHost)
        {
            // A project on another computer: the agents that computer has, with its own default first.
            installed = [];
            foreach (var agent in remoteRuntime?.AgentsOf(remoteHost) ?? [])
            {
                var (badge, isTunnel) = ResolveSourceBadge(agent.Id, currentProject, isRemoteHost: true, remoteHost);
                var canUseGui = CanUseRemoteGui(remoteRuntime, remoteHost, agent, _catalog.Find(agent.Id));
                rows.Add(new AgentRowSpec(
                    agent.Id,
                    agent.Name,
                    agent.IsDefault,
                    canUseGui,
                    badge,
                    isTunnel));
            }
        }
        foreach (var installation in installed)
        {
            var definition = _catalog.Find(installation.AgentId);
            if (definition is null || !agents.ProfileOf(definition.Id).Enabled || rows.Any(r => r.Id == definition.Id))
            {
                continue;
            }
            var (badge, isTunnel) = ResolveSourceBadge(definition.Id, currentProject, isRemoteHost: false);
            rows.Add(new AgentRowSpec(
                definition.Id,
                definition.Name,
                definition.Id == agents.DefaultAgentId,
                definition.SupportsAcp,
                badge,
                isTunnel));
        }
        // The default agent first; the rest keep the catalog's order.
        var ordered = rows.OrderByDescending(r => r.IsDefault).ToList();
        var agentsChanged = !AgentsMatch(ordered);
        if (agentsChanged)
        {
            Agents.Clear();
            foreach (var row in ordered)
            {
                Agents.Add(new LauncherAgentViewModel(
                    row.Id,
                    row.Name,
                    row.IsDefault,
                    LaunchAgent,
                    Expand,
                    supportsAcp: row.SupportsAcp,
                    sourceBadge: row.SourceBadge,
                    isTunnelSource: row.IsTunnelSource));
            }
        }

        RefreshPinnedPresets(ordered, isRemoteHost);

        IsScanning = currentProject is { RemoteHost: { } scanningHost }
            ? remoteRuntime?.IsRefreshingAgents(scanningHost) == true
                || remoteRuntime?.StateOf(scanningHost) == Octopus.Remote.Client.RemoteHostState.Connecting
            : _scanner.IsScanning;
        if (refreshViews)
        {
            RefreshViews();
        }
        if (forceResetPanels || agentsChanged)
        {
            var expandedId = ExpandedAgent?.Id;
            ClearPanels();
            if (expandedId is not null)
            {
                Expand(Agents.FirstOrDefault(a => a.Id == expandedId));
            }
        }

        var hasPinned = HasPinnedPresets;
        var showScanning = ShowScanning;
        var showNoAgents = ShowNoAgents;
        if (!_hasInitialized || hasPinned != _lastHasPinnedPresets)
        {
            _lastHasPinnedPresets = hasPinned;
            OnPropertyChanged(nameof(HasPinnedPresets));
        }
        if (!_hasInitialized || showScanning != _lastShowScanning)
        {
            _lastShowScanning = showScanning;
            OnPropertyChanged(nameof(ShowScanning));
        }
        if (!_hasInitialized || showNoAgents != _lastShowNoAgents)
        {
            _lastShowNoAgents = showNoAgents;
            OnPropertyChanged(nameof(ShowNoAgents));
        }
        if (!_hasInitialized || isRemoteProject != _lastIsRemoteProject)
        {
            _lastIsRemoteProject = isRemoteProject;
            OnPropertyChanged(nameof(IsRemoteProject));
            OnPropertyChanged(nameof(CanRescanAgents));
            OnPropertyChanged(nameof(ShowRemoteNote));
            RescanAgentsCommand.NotifyCanExecuteChanged();
        }
        OnPropertyChanged(nameof(IsRemoteHostProject));
        OnPropertyChanged(nameof(CanOpenOnboarding));
        _hasInitialized = true;
    }

    private bool AgentsMatch(IReadOnlyList<AgentRowSpec> specs)
    {
        if (Agents.Count != specs.Count)
        {
            return false;
        }
        for (var i = 0; i < specs.Count; i++)
        {
            var existing = Agents[i];
            var next = specs[i];
            if (!string.Equals(existing.Id, next.Id, StringComparison.Ordinal)
                || !string.Equals(existing.Name, next.Name, StringComparison.Ordinal)
                || existing.IsDefault != next.IsDefault
                || existing.SupportsAcp != next.SupportsAcp
                || !string.Equals(existing.SourceBadge, next.SourceBadge, StringComparison.Ordinal)
                || existing.IsTunnelSource != next.IsTunnelSource)
            {
                return false;
            }
        }
        return true;
    }

    private bool PinnedPresetsMatch(IReadOnlyList<PinnedPresetSpec> specs)
    {
        if (PinnedPresets.Count != specs.Count)
        {
            return false;
        }
        for (var i = 0; i < specs.Count; i++)
        {
            var existing = PinnedPresets[i];
            var next = specs[i];
            if (!string.Equals(existing.Id, next.Id, StringComparison.Ordinal)
                || !string.Equals(existing.AgentId, next.AgentId, StringComparison.Ordinal)
                || !string.Equals(existing.AgentName, next.AgentName, StringComparison.Ordinal)
                || !string.Equals(existing.Title, next.Title, StringComparison.Ordinal)
                || !string.Equals(existing.Subtitle, next.Subtitle, StringComparison.Ordinal)
                || existing.IsTunnel != next.IsTunnel)
            {
                return false;
            }
        }
        return true;
    }

    private bool ViewsMatch(IReadOnlyList<ViewEntrySpec> specs)
    {
        if (Views.Count != specs.Count)
        {
            return false;
        }
        for (var i = 0; i < specs.Count; i++)
        {
            var existing = Views[i];
            var next = specs[i];
            if (!string.Equals(existing.Id, next.Id, StringComparison.Ordinal)
                || !string.Equals(existing.Title, next.Title, StringComparison.Ordinal)
                || !string.Equals(existing.PluginName, next.PluginName, StringComparison.Ordinal)
                || existing.Icon != next.Icon)
            {
                return false;
            }
        }
        return true;
    }

    private (string? Badge, bool IsTunnel) ResolveSourceBadge(string agentId, Project? project, bool isRemoteHost, string? hostId = null)
    {
        if (isRemoteHost && project is { RemoteHost: null } && hostId is not null)
        {
            // A device workspace of a local project: the tunnel it starts with, if any (D4).
            return DeviceDefaultBackend(agentId, project, hostId) is { } deviceRef
                && AgentBackendRefs.TryParseTunnel(deviceRef, out var devicePid)
                && _providers?.Find(devicePid) is { } deviceProv
                ? ($"⚡ {deviceProv.Name}", true)
                : (null, false);
        }
        if (isRemoteHost)
        {
            if (project?.AgentBackends is not null
                && project.AgentBackends.TryGetValue(agentId, out var remoteRef)
                && AgentBackendRefs.TryParseTunnel(remoteRef, out var tunnelPid)
                && _providers?.Find(tunnelPid) is { Enabled: true, AllowRemoteTunnel: true } tunnelProv)
            {
                return ($"⚡ {tunnelProv.Name}", true);
            }
            return (null, false);
        }

        if (_backends is null) return (null, false);
        var definition = _catalog.Find(agentId);
        if (definition is null) return (null, false);
        var profile = _settings.Current.Agents.ProfileOf(agentId);
        var preferredRef = _backends.ResolvePreferredBackendRef(definition, profile, project);
        if (AgentBackendRefs.TryParseProvider(preferredRef, out var pid)
            && _providers?.Find(pid) is { Enabled: true } prov)
        {
            return (prov.Name, false);
        }
        return (null, false);
    }

    private void RefreshPinnedPresets(IReadOnlyList<AgentRowSpec> availableAgents, bool isRemoteHost)
    {
        var specs = new List<PinnedPresetSpec>();
        if (_providers is not null && !IsRemoteProject)
        {
            var agentMap = availableAgents.ToDictionary(a => a.Id, a => a.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var preset in _providers.ListPinnedPresets())
            {
                if (!agentMap.TryGetValue(preset.AgentId, out var agentName))
                {
                    continue;
                }
                var isTunnel = false;
                string? sourceName = null;
                if (!string.IsNullOrWhiteSpace(preset.BackendRef))
                {
                    if (AgentBackendRefs.TryParseProvider(preset.BackendRef, out var pid)
                        || AgentBackendRefs.TryParseTunnel(preset.BackendRef, out pid))
                    {
                        var prov = _providers.Find(pid);
                        if (prov is null || !prov.Enabled) continue;
                        if (isRemoteHost && !prov.AllowRemoteTunnel) continue;
                        isTunnel = isRemoteHost || AgentBackendRefs.TryParseTunnel(preset.BackendRef, out _);
                        sourceName = isTunnel ? $"⚡ {prov.Name}" : prov.Name;
                    }
                }
                var parts = new List<string>();
                if (!string.IsNullOrWhiteSpace(sourceName)) parts.Add(sourceName);
                if (!string.IsNullOrWhiteSpace(preset.ModelId)) parts.Add(preset.ModelId);
                if (!string.IsNullOrWhiteSpace(preset.Effort)) parts.Add(preset.Effort);
                var title = string.IsNullOrWhiteSpace(preset.CustomLabel) ? agentName : preset.CustomLabel;
                var subtitle = string.Join(" · ", parts);
                specs.Add(new PinnedPresetSpec(
                    preset.Id,
                    preset.AgentId,
                    agentName,
                    title,
                    subtitle,
                    isTunnel));
            }
        }
        if (PinnedPresetsMatch(specs))
        {
            return;
        }
        PinnedPresets.Clear();
        foreach (var spec in specs)
        {
            PinnedPresets.Add(new LauncherPinnedPresetViewModel(
                spec.Id,
                spec.AgentId,
                spec.AgentName,
                spec.Title,
                spec.Subtitle,
                spec.IsTunnel,
                LaunchPinnedPreset,
                UnpinPreset));
        }
    }

    private void LaunchPinnedPreset(LauncherPinnedPresetViewModel item)
    {
        if (_providers is null) return;
        var preset = _providers.ListPinnedPresets().FirstOrDefault(p => p.Id == item.Id);
        if (preset is null) return;

        var presetTargetHost = TargetHost();
        var isRemoteHost = presetTargetHost is not null;
        var backendRef = string.IsNullOrWhiteSpace(preset.BackendRef) ? null : preset.BackendRef;
        if (isRemoteHost && backendRef is not null && AgentBackendRefs.TryParseProvider(backendRef, out var pid))
        {
            backendRef = AgentBackendRefs.Tunnel(pid);
        }
        string? accountId = null;
        if (!isRemoteHost && backendRef is not null && AgentBackendRefs.TryParseAccount(backendRef, out var accId))
        {
            accountId = accId;
        }
        AgentSurface? resolvedSurface = null;
        if (presetTargetHost is { } presetHostId)
        {
            var remoteRuntime = ResolveRemoteRuntime();
            var remoteAgent = remoteRuntime?.AgentsOf(presetHostId)
                .FirstOrDefault(a => string.Equals(a.Id, preset.AgentId, StringComparison.OrdinalIgnoreCase));
            resolvedSurface = ResolveRemoteDefaultSurface(remoteRuntime, presetHostId, remoteAgent, _catalog.Find(preset.AgentId));
        }
        var options = new AgentLaunchOptions
        {
            Model = preset.ModelId,
            Effort = preset.Effort,
            AccountId = accountId,
            BackendRef = backendRef,
            Surface = resolvedSurface,
        };
        _opener.OpenAgent(preset.AgentId, options, _targetWorkspaceId);
        Close();
    }

    private void UnpinPreset(LauncherPinnedPresetViewModel item) => _providers?.UnpinPreset(item.Id);

    partial void OnIsScanningChanged(bool value)
    {
        _lastShowScanning = ShowScanning;
        _lastShowNoAgents = ShowNoAgents;
        OnPropertyChanged(nameof(ShowScanning));
        OnPropertyChanged(nameof(ShowNoAgents));
        OnPropertyChanged(nameof(RescanAgentsLabel));
        RescanAgentsCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Shows the second panel of an agent; null collapses it.</summary>
    public void Expand(LauncherAgentViewModel? agent)
    {
        if (ReferenceEquals(agent, ExpandedAgent) && (agent is null || Panel is not null))
        {
            return;
        }
        if (!ReferenceEquals(agent, ExpandedAgent))
        {
            ExpandedAgent?.IsExpanded = false;
            ExpandedAgent = agent;
            agent?.IsExpanded = true;
        }
        Panel = agent is null ? null : PanelOf(agent);
    }

    [RelayCommand]
    private void NewTerminal()
    {
        _opener.OpenTerminal(_targetWorkspaceId);
        Close();
    }

    [RelayCommand]
    private async Task OpenFileAsync()
    {
        var target = _targetWorkspaceId;
        Close();
        await _opener.PickAndOpenFileAsync(target);
    }

    [RelayCommand]
    private async Task NewBranchWorkspaceAsync()
    {
        Close();
        if (_workspaces is not null)
        {
            await _workspaces.PromptAndCreateAsync();
        }
    }

    /// <summary>Clicking the agent row itself: start it with its default configuration.</summary>
    private void LaunchAgent(LauncherAgentViewModel? agent)
    {
        if (agent is null)
        {
            return;
        }
        if (_projects.Current is { } remoteProject && TargetHost() is { } remoteHostId)
        {
            var remoteRuntime = ResolveRemoteRuntime();
            var remoteAgent = remoteRuntime?.AgentsOf(remoteHostId)
                .FirstOrDefault(a => string.Equals(a.Id, agent.Id, StringComparison.OrdinalIgnoreCase));
            var remoteSurface = ResolveRemoteDefaultSurface(remoteRuntime, remoteHostId, remoteAgent, _catalog.Find(agent.Id));
            string? tunnelRef = null;
            if (remoteProject.RemoteHost is null)
            {
                tunnelRef = DeviceDefaultBackend(agent.Id, remoteProject, remoteHostId);
            }
            else if (remoteProject.AgentBackends is not null
                && remoteProject.AgentBackends.TryGetValue(agent.Id, out var savedRef)
                && AgentBackendRefs.TryParseTunnel(savedRef, out _))
            {
                tunnelRef = savedRef;
            }
            var remoteOptions = new AgentLaunchOptions
            {
                BackendRef = tunnelRef,
                Surface = remoteSurface,
            };
            _opener.OpenAgent(agent.Id, remoteOptions, _targetWorkspaceId);
            Close();
            return;
        }
        var profile = _settings.Current.Agents.ProfileOf(agent.Id);
        _opener.OpenAgent(agent.Id, new AgentLaunchOptions { Model = profile.Model, Effort = profile.Effort, Fast = profile.Fast }, _targetWorkspaceId);
        Close();
    }

    [RelayCommand(CanExecute = nameof(CanExecuteRescanAgents))]
    private async Task RescanAgentsAsync()
    {
        if (IsRemoteProject) return;
        if (_projects.Current is { RemoteHost: { } remoteHost })
        {
            var remoteRuntime = ResolveRemoteRuntime();
            if (remoteRuntime is null) return;
            IsScanning = true;
            try
            {
                if (remoteRuntime.ClientOf(remoteHost) is null)
                {
                    try
                    {
                        if (remoteRuntime.Hosts.Find(remoteHost) is not null)
                        {
                            await remoteRuntime.ConnectAsync(remoteHost);
                        }
                        else
                        {
                            await remoteRuntime.ConnectCloudAsync(remoteHost);
                        }
                    }
                    catch (Exception e) when (e is IOException or Octopus.Remote.Protocol.RemoteException or OperationCanceledException or ObjectDisposedException)
                    {
                        return;
                    }
                }
                await remoteRuntime.RefreshAgentsAsync(remoteHost, rescan: true, minInterval: null);
            }
            finally
            {
                ScheduleRefresh(invalidatePanels: true);
            }
            return;
        }

        IsScanning = true;
        try
        {
            await _scanner.ScanAsync();
        }
        finally
        {
            ScheduleRefresh(invalidatePanels: true);
        }
    }

    private bool CanExecuteRescanAgents() => !IsScanning && !IsRemoteProject;

    [RelayCommand]
    private void OpenAgentSettings()
    {
        Close();
        _navigator.OpenSettings("agents");
    }

    public bool CanOpenOnboarding => _onboarding is not null && !IsRemoteHostProject;

    /// <summary>No agent found: the setup guide walks through scanning or installing one.</summary>
    [RelayCommand]
    private void OpenOnboarding()
    {
        Close();
        _onboarding?.Open();
    }

    [RelayCommand]
    private void OpenProviderSettings()
    {
        Close();
        _navigator.OpenSettings("providers");
    }

    private AgentLaunchViewModel? PanelOf(LauncherAgentViewModel agent)
    {
        if (_panels.TryGetValue(agent.Id, out var existing))
        {
            return existing;
        }
        var definition = _catalog.Find(agent.Id);
        if (definition is null)
        {
            return null;
        }
        var current = _settings.Current.Agents;
        var profile = current.ProfileOf(agent.Id);
        var currentProject = _projects.Current;
        var panelTargetHost = TargetHost();
        var isRemoteHost = panelTargetHost is not null;

        IReadOnlyList<AgentAccountRecord>? accounts = null;
        string? preferredAccountId = null;
        if (_accounts is not null && !isRemoteHost && currentProject is { RemoteHost: null } localProject)
        {
            accounts = _accounts.GetAccounts(definition);
            preferredAccountId = _accounts.ResolvePreferredAccountId(definition, profile, localProject);
        }

        IReadOnlyList<ModelProviderRecord>? compatibleProviders = null;
        string? preferredBackendRef = null;
        if (_providers is not null && definition.SupportsManagedProviders)
        {
            compatibleProviders = _providers.ListCompatibleProviders(definition, requireRemoteTunnel: isRemoteHost);

            if (isRemoteHost && currentProject is { RemoteHost: null } deviceProject)
            {
                preferredBackendRef = DeviceDefaultBackend(definition.Id, deviceProject, panelTargetHost!);
            }
            else if (isRemoteHost)
            {
                currentProject?.AgentBackends?.TryGetValue(definition.Id, out preferredBackendRef);
            }
            else if (_backends is not null)
            {
                preferredBackendRef = _backends.ResolvePreferredBackendRef(definition, profile, currentProject);
            }
        }

        var isLocal = currentProject is null || (ProjectLocation.IsOnThisComputer(currentProject) && !isRemoteHost);
        bool allowGui;
        AgentSurface defaultSurface;
        if (isLocal)
        {
            allowGui = definition.SupportsAcp;
            defaultSurface = AgentSurfaceResolver.Resolve(definition, current);
        }
        else if (panelTargetHost is { } panelHostId)
        {
            var remoteRuntime = ResolveRemoteRuntime();
            var remoteAgent = remoteRuntime?.AgentsOf(panelHostId)
                .FirstOrDefault(a => string.Equals(a.Id, agent.Id, StringComparison.OrdinalIgnoreCase));
            allowGui = CanUseRemoteGui(remoteRuntime, panelHostId, remoteAgent, definition);
            defaultSurface = ResolveRemoteDefaultSurface(remoteRuntime, panelHostId, remoteAgent, definition);
        }
        else
        {
            allowGui = false;
            defaultSurface = AgentSurface.Terminal;
        }
        string? sandboxNotice = null;
        if (currentProject is not null && ProjectLocation.IsOnThisComputer(currentProject) && !isRemoteHost)
        {
            if (Composition.AppHost.Services.GetService(typeof(Octopus.Sandbox.ISandboxManager))
                is Octopus.Sandbox.ISandboxManager sandboxMgr)
            {
                var targetWs = !string.IsNullOrEmpty(_targetWorkspaceId)
                    ? currentProject.Workspaces.FirstOrDefault(w => w.Id == _targetWorkspaceId)
                    : null;
                if (sandboxMgr.IsSandboxed(currentProject, targetWs))
                {
                    var sbxProfile = sandboxMgr.ResolveProfile(currentProject, targetWs);
                    var providerLabel = sbxProfile is not null
                        ? Settings.Sandboxes.SandboxText.ProviderName(sbxProfile.ProviderKind)
                        : "Sandbox";
                    var scopeLabel = targetWs is not null
                        ? Settings.Sandboxes.SandboxText.Get($"Worktree 独立沙盒 ({targetWs.DisplayName})", $"Per-Worktree Sandbox ({targetWs.DisplayName})")
                        : Settings.Sandboxes.SandboxText.Get("项目沙盒", "Project Sandbox");
                    var canUseSandboxGui = definition.SupportsAcp && sandboxMgr.SupportsAcpStdio(currentProject, targetWs);
                    var modeHint = canUseSandboxGui
                        ? Settings.Sandboxes.SandboxText.Get("支持 GUI/终端", "GUI & Terminal")
                        : Settings.Sandboxes.SandboxText.Get("仅终端", "Terminal Only");
                    sandboxNotice = $"{providerLabel} · {scopeLabel} ({modeHint})";
                    if (!canUseSandboxGui)
                    {
                        allowGui = false;
                        defaultSurface = AgentSurface.Terminal;
                    }
                }
            }
        }
        var panel = new AgentLaunchViewModel(
            definition,
            profile,
            current.DefaultPermission,
            _compiler,
            _discovery,
            _scanner.Find(agent.Id)?.Path,
            options =>
            {
                _opener.OpenAgent(agent.Id, options, _targetWorkspaceId);
                Close();
            },
            accounts,
            preferredAccountId,
            defaultSurface,
            allowGui: allowGui,
            compatibleProviders: compatibleProviders,
            preferredBackendRef: preferredBackendRef,
            isRemoteHostProject: isRemoteHost,
            onPin: _providers is null ? null : preset => _providers.PinPreset(preset),
            onOpenProviders: OpenProviderSettings,
            sandboxNotice: sandboxNotice,
            globalDefaultModel: current.DefaultModel);
        _panels[agent.Id] = panel;
        return panel;
    }

    private Remote.RemoteClientRuntime? ResolveRemoteRuntime() => _remoteRuntime ?? TryGetRemoteRuntime();

    private static Remote.RemoteClientRuntime? TryGetRemoteRuntime()
    {
        try { return Composition.AppHost.Get<Remote.RemoteClientRuntime>(); }
        catch { return null; }
    }

    private static bool CanUseRemoteGui(
        Remote.RemoteClientRuntime? runtime,
        string hostId,
        Octopus.Remote.Protocol.AgentMessage? remoteAgent,
        AgentDefinition? definition)
    {
        var client = runtime?.ClientOf(hostId);
        if (client is not null && !client.SupportsAcpGui)
        {
            return false;
        }
        return remoteAgent?.SupportsAcp ?? definition?.SupportsAcp ?? false;
    }

    private AgentSurface ResolveRemoteDefaultSurface(
        Remote.RemoteClientRuntime? runtime,
        string hostId,
        Octopus.Remote.Protocol.AgentMessage? remoteAgent,
        AgentDefinition? definition)
    {
        if (!CanUseRemoteGui(runtime, hostId, remoteAgent, definition))
        {
            return AgentSurface.Terminal;
        }
        if (definition is not null)
        {
            return AgentSurfaceResolver.Resolve(definition, _settings.Current.Agents);
        }
        return string.Equals(remoteAgent?.DefaultSurface, Octopus.Remote.Protocol.ItemSurfaces.Gui, StringComparison.Ordinal)
            ? AgentSurface.Gui
            : AgentSurface.Terminal;
    }

    private void ClearPanels()
    {
        if (_panels.Count == 0 && Panel is null)
        {
            return;
        }
        foreach (var panel in _panels.Values)
        {
            panel.Dispose();
        }
        _panels.Clear();
        Panel = null;
    }

    private void Close() => CloseRequested?.Invoke(this, EventArgs.Empty);
}
