using Avalonia.Threading;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.Activity;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Core.Terminals;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;
using Octopus.Terminal;

namespace Octopus.App.Remote;

/// <summary>
/// The projects and project groups of this app that live on another computer running Octopus (design/12-远程操作.md §7.2).
/// Their metadata, group membership, appearance (color, icon, thumbnail) and sessions are reconciled from the host on
/// initial connection/pairing, reconnect, and every workspace change notification. What the person does here (a new
/// terminal, closing a tab, renaming an item, moving a project between groups) is forwarded to the host.
/// </summary>
public sealed class RemoteProjects : IDisposable
{
    internal const int MaxConcurrentItemFetches = 4;
    private const int MaxConcurrentIconFetches = 4;
    private static readonly TimeSpan InvalidIconInitialBackoff = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan InvalidIconMaxBackoff = TimeSpan.FromHours(1);
    private static readonly TimeSpan TransientIconInitialBackoff = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan TransientIconMaxBackoff = TimeSpan.FromMinutes(5);

    private readonly IProjectService _projects;
    private readonly RemoteClientRuntime _runtime;
    private readonly IItemActivityService _activity;
    private readonly IModelProviderService? _providers;
    private readonly IAgentCatalog? _catalog;
    private readonly Octopus.Storage.ISettingsStore? _settings;
    private readonly IProjectIconStore? _icons;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly CancellationToken _disposeToken;
    // The names the person gave, as last sent or received: only a change of one is sent to the host.
    private readonly Dictionary<string, string?> _customTitles = new(StringComparer.Ordinal);
    private readonly Lock _syncGate = new();
    private readonly Dictionary<string, HostSyncState> _hostStates = new(StringComparer.Ordinal);
    private bool _applying;
    private bool _disposed;

    private sealed record IconFailureState(int Failures, DateTimeOffset NextRetryUtc, bool IsInvalidPayload);

    private sealed class HostSyncState
    {
        public RemoteHostClient? LastConnectedClient;
        public long Generation;
        public bool IsRunning;
        public TaskCompletionSource<int>? PendingNext;
        public Dictionary<string, IconFailureState> FailedIcons { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Task> PendingGroupCreates { get; } = new(StringComparer.Ordinal);
    }

    public RemoteProjects(
        IProjectService projects,
        RemoteClientRuntime runtime,
        IItemActivityService activity,
        IModelProviderService? providers = null,
        IAgentCatalog? catalog = null,
        Octopus.Storage.ISettingsStore? settings = null,
        IProjectIconStore? icons = null)
    {
        _settings = settings;
        _projects = projects;
        _runtime = runtime;
        _activity = activity;
        _providers = providers;
        _catalog = catalog;
        _icons = icons;
        _disposeToken = _disposeCts.Token;
        projects.Changed += OnProjectsChanged;
        runtime.StateChanged += OnHostStateChanged;
        runtime.WorkspaceChanged += OnHostWorkspaceChanged;
        runtime.ItemChanged += OnHostItemChanged;

        // If any paired hosts connected before RemoteProjects was instantiated, sync them immediately.
        foreach (var hostId in runtime.ConnectedHostIds())
        {
            if (runtime.ClientOf(hostId) is { } client)
            {
                OnHostConnected(hostId, client);
            }
        }
    }

    /// <summary>Set by <see cref="CloudAutoStartService"/> to identify Octopus Cloud host IDs without circular DI.</summary>
    internal Func<string, bool>? IsCloudHostCheck { get; set; }

    /// <summary>The client runtime managing live connections to paired remote hosts and Octopus Cloud.</summary>
    internal RemoteClientRuntime Runtime => _runtime;

    /// <summary>True when <paramref name="hostId"/> belongs to the user's Octopus Cloud computer.</summary>
    internal bool IsCloudHost(string hostId) => IsCloudHostCheck?.Invoke(hostId) == true;

    /// <summary>The last sync of each host or project, for tests to wait on.</summary>
    internal Task LastSync { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// Adds a folder of a paired host as a project: the host makes the project (and the folder when it is missing), or
    /// returns the one that folder already is; it then appears here with the terminals and agents it has there.
    /// </summary>
    public async Task<Project> AddAsync(string hostId, string path, string? name)
    {
        var client = _runtime.Hosts.Find(hostId) is not null
            ? await _runtime.ConnectAsync(hostId)
            : await _runtime.ConnectCloudAsync(hostId);
        var created = await client.CreateProjectAsync(path, string.IsNullOrWhiteSpace(name) ? null : name, createFolder: true);
        var project = _projects.AddRemoteProject(hostId, created.Id, created.Path, string.IsNullOrWhiteSpace(name) ? created.Name : name!.Trim());
        await SyncHostAsync(hostId);
        return _projects.Projects.FirstOrDefault(p => p.RemoteHost == hostId && p.RemoteId == created.Id) ?? project;
    }

    /// <summary>
    /// Connects to a remote/cloud host if needed and reconciles its projects, groups, appearance metadata and sessions.
    /// Returns the number of newly added remote projects.
    /// </summary>
    public async Task<int> ImportHostProjectsAsync(string hostId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(hostId)) return 0;
        cancellationToken.ThrowIfCancellationRequested();
        var client = _runtime.ClientOf(hostId);
        if (client is null)
        {
            try
            {
                client = _runtime.Hosts.Find(hostId) is not null
                    ? await _runtime.ConnectAsync(hostId).WaitAsync(cancellationToken).ConfigureAwait(false)
                    : await _runtime.ConnectCloudAsync(hostId, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
            {
                return 0;
            }
        }
        return await EnqueueHostSyncAsync(hostId).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Starts a terminal or agent in a project on its host; it becomes the tab in front here.</summary>
    public Task<ProjectItem?> CreateItemAsync(Project project, string? agentId = null, AgentLaunchOptions? launch = null) =>
        CreateItemAsync(project, ExecutionTargets.For(project, (ProjectWorkspace?)null), agentId, launch);

    /// <summary>
    /// The model source an agent of <paramref name="hostId"/> starts with in a workspace of this computer's
    /// <paramref name="project"/> there (D4): a tunnelled provider of this computer when one fits; null for the host's own.
    /// </summary>
    internal string? DeviceBackend(Project project, string hostId, string agentId, RemoteHostClient client)
    {
        if (_catalog is null || _settings is null) return null;
        return DeviceBackendDefaults.Resolve(
            agentId, project, _providers, _catalog, _settings.Current.Agents.ProfileOf(agentId),
            client.SupportsLlmTunnel);
    }

    /// <summary>
    /// The provider handed to the host for a <c>tunnel:&lt;id&gt;</c> backend (with a grant bound to that host); null
    /// for any other backend. Throws when the host cannot tunnel or the provider may not be tunnelled.
    /// </summary>
    internal LlmTunnelProviderMessage? TunnelProviderFor(string hostId, RemoteHostClient client, string? backendRef)
    {
        if (AgentBackendRefs.TryParseTunnel(backendRef, out var providerId)
            && _providers is not null
            && _runtime.LlmProxy is not null)
        {
            if (!client.SupportsLlmTunnel)
            {
                throw new RemoteException(RemoteMethods.NotAllowed, "The remote host does not support encrypted API tunneling. Update Octopus on the remote host.");
            }
            var provider = _providers.Find(providerId);
            if (provider is null || !provider.Enabled || !provider.AllowRemoteTunnel)
            {
                throw new RemoteException(RemoteMethods.NotAllowed, "The selected local model provider is disabled or does not allow remote tunneling.");
            }
            var grantToken = _runtime.LlmProxy.IssueGrant(hostId, provider.Id);
            return new LlmTunnelProviderMessage
            {
                GrantToken = grantToken,
                DisplayName = provider.Name,
                Protocol = ProviderProtocolNames.ToConfigName(provider.Protocol),
                AuthEnvPreference = provider.AuthEnvPreference,
                IsolateConfigDir = provider.IsolateConfigDir,
                EnableAutoModeServer = provider.EnableAutoModeServer,
                Models =
                [
                    .. provider.Models.Where(m => m.Enabled).Select(m => new LlmTunnelModelMessage
                    {
                        Id = m.Id,
                        DisplayName = m.DisplayName,
                        Tier = m.Tier.ToString(),
                        SupportedEfforts = m.SupportedEfforts is { Count: > 0 } ? [.. m.SupportedEfforts] : null,
                    }),
                ],
            };
        }
        return null;
    }

    /// <summary>
    /// Starts a terminal or agent where <paramref name="target"/> says: a project on a host, or a branch workspace of a
    /// local project that lives on another computer (design/27). It becomes the tab in front here.
    /// </summary>
    public async Task<ProjectItem?> CreateItemAsync(Project project, ExecutionTarget target, string? agentId = null, AgentLaunchOptions? launch = null)
    {
        if (!target.IsRemote || target.HostId is not { } hostId || target.RemoteProjectId is not { } remoteId) return null;
        var client = _runtime.Hosts.Find(hostId) is not null
            ? await _runtime.ConnectAsync(hostId)
            : await _runtime.ConnectCloudAsync(hostId);
        if (target.IsDeviceWorkspace && !client.SupportsWorkspaces)
        {
            throw new RemoteException(RemoteMethods.NotAllowed, "The device does not support branch workspaces. Update Octopus on that device.");
        }

        LlmTunnelProviderMessage? tunnelProvider = null;
        string? requestedSurface = null;
        if (agentId is not null)
        {
            if (launch?.Surface == AgentSurface.Gui && client.SupportsAcpGui)
            {
                requestedSurface = ItemSurfaces.Gui;
            }
            else if (launch?.Surface == AgentSurface.Terminal)
            {
                requestedSurface = ItemSurfaces.Terminal;
            }
            else if (launch?.Surface is null && client.SupportsAcpGui)
            {
                var remoteAgent = _runtime.AgentsOf(hostId)
                    .FirstOrDefault(a => string.Equals(a.Id, agentId, StringComparison.OrdinalIgnoreCase));
                if (remoteAgent is { SupportsAcp: true, DefaultSurface: ItemSurfaces.Gui })
                {
                    requestedSurface = ItemSurfaces.Gui;
                }
            }

            var effectiveRef = launch?.BackendRef;
            if (string.IsNullOrWhiteSpace(effectiveRef)
                && project.AgentBackends is not null
                && project.AgentBackends.TryGetValue(agentId, out var projectRef))
            {
                effectiveRef = projectRef;
            }

            if (target.IsDeviceWorkspace && launch?.BackendRef is null && !AgentBackendRefs.TryParseTunnel(effectiveRef, out _))
            {
                // A branch workspace of a local project on that computer, with no source chosen: a provider of this
                // one through the tunnel when one fits (D4), else that computer's own configuration.
                effectiveRef = DeviceBackend(project, hostId, agentId, client);
            }
            tunnelProvider = TunnelProviderFor(hostId, client, effectiveRef);
        }

        var created = await client.CreateItemAsync(new CreateItemMessage
        {
            ProjectId = remoteId,
            WorkspaceId = target.RemoteWorkspaceId,
            Kind = agentId is null ? ItemKinds.Terminal : ItemKinds.Agent,
            AgentId = agentId,
            Model = launch?.Model,
            Effort = launch?.Effort,
            Prompt = launch?.Prompt,
            Surface = requestedSurface,
            TunnelProvider = tunnelProvider,
        });
        if (target.IsDeviceWorkspace) await SyncDeviceWorkspacesAsync(hostId, client);
        else await SyncAsync(project);
        if (_projects.FindItem(created.Id) is not { } item) return null;
        if (tunnelProvider is not null && item.Launch is not null)
        {
            item.Launch.BackendRef = launch?.BackendRef;
        }
        _projects.ActivateItem(item.Id);
        return item;
    }

    /// <summary>What a terminal tab of an item on a host starts with.</summary>
    public ITerminalConnectionFactory TerminalFactory(Project project, ProjectItem item) =>
        new HostTerminalFactory(_runtime, project.RemoteHost ?? "", item.Id);

    /// <summary>What a terminal tab of an item on <paramref name="hostId"/> starts with.</summary>
    public ITerminalConnectionFactory TerminalFactory(string hostId, ProjectItem item) =>
        new HostTerminalFactory(_runtime, hostId, item.Id);

    /// <summary>Brings every project, group, icon, path and item of the host in line with it (after connect or change notification).</summary>
    public Task SyncHostAsync(string hostId) => EnqueueHostSyncAsync(hostId);

    /// <summary>
    /// The workspaces of local projects that live on <paramref name="hostId"/> (design/27 §5.3), each as the host has
    /// it now: a workspace the host no longer has is marked missing (never dropped silently); its sessions are the
    /// host's sessions of that workspace.
    /// </summary>
    private async Task SyncDeviceWorkspacesAsync(string hostId, RemoteHostClient client)
    {
        var bound = await OnUi(() => _projects.Projects
            .Where(ProjectLocation.IsOnThisComputer)
            .SelectMany(p => p.Workspaces
                .Where(w => w.Device is { } d && d.HostId == hostId && d.RemoteProjectId.Length > 0)
                .Select(w => (Project: p, Workspace: w)))
            .ToList());
        if (bound.Count == 0) return;

        IReadOnlyList<ProjectMessage> hostProjects;
        try { hostProjects = await client.ListProjectsAsync(); }
        catch (Exception e) when (e is IOException or RemoteException or ObjectDisposedException) { return; }
        var hostWorkspaces = hostProjects.ToDictionary(
            p => p.Id,
            p => (p.Workspaces ?? []).Select(w => w.Id).ToHashSet(StringComparer.Ordinal),
            StringComparer.Ordinal);

        foreach (var group in bound.GroupBy(b => b.Workspace.Device!.RemoteProjectId))
        {
            IReadOnlyList<ItemMessage> items;
            var projectGone = !hostWorkspaces.TryGetValue(group.Key, out var known);
            try { items = projectGone ? [] : await client.ListItemsAsync(group.Key); }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { continue; }
            catch (RemoteException) { items = []; projectGone = true; }
            await OnUi(() =>
            {
                _applying = true;
                try
                {
                    foreach (var (project, workspace) in group)
                    {
                        if (!_projects.Projects.Contains(project) || !project.Workspaces.Contains(workspace)) continue;
                        var device = workspace.Device!;
                        var exists = !projectGone && known!.Contains(device.RemoteWorkspaceId);
                        _projects.SetWorkspaceDeviceMissing(project, workspace.Id, !exists);
                        var theirs = items.Where(i => i.WorkspaceId == device.RemoteWorkspaceId).ToList();
                        var ids = theirs.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
                        foreach (var gone in project.Items.Where(i => i.WorkspaceId == workspace.Id && IsSession(i) && !ids.Contains(i.Id)).ToList())
                        {
                            _projects.RemoveItem(gone.Id);
                            _customTitles.Remove(gone.Id);
                        }
                        foreach (var message in theirs)
                        {
                            if (_projects.FindItem(message.Id) is null)
                            {
                                _projects.AddItem(project, NewMirror(message, workspace.Id, workspace.Path), activate: false);
                                _customTitles[message.Id] = null;
                            }
                            Apply(message);
                        }
                    }
                }
                finally
                {
                    _applying = false;
                }
            });
        }
    }

    /// <summary>True when a local project's device workspace already shows the host's sessions of that workspace.</summary>
    private bool IsClaimed(string hostId, string? remoteWorkspaceId) =>
        remoteWorkspaceId is { Length: > 0 }
        && _projects.Projects.Any(p => ProjectLocation.IsOnThisComputer(p) && ExecutionTargets.FindDeviceWorkspace(p, hostId, remoteWorkspaceId) is not null);

    private static ProjectItem NewMirror(ItemMessage message, string? workspaceId, string? workingDirectory)
    {
        var surface = ParseSurface(message.Surface);
        return new ProjectItem
        {
            Id = message.Id,
            Kind = message.Kind == ItemKinds.Agent ? ProjectItemKind.Agent : ProjectItemKind.Terminal,
            Title = message.Title,
            AgentId = message.AgentId,
            Surface = surface,
            Launch = message.Kind == ItemKinds.Agent ? new AgentLaunchOptions { Model = message.Model, Effort = message.Effort, Surface = surface } : null,
            ParentItemId = message.ParentItemId,
            CollabOriginDevice = message.OriginDevice,
            CollabOriginSession = message.OriginSession,
            WorkspaceId = workspaceId,
            WorkingDirectory = workingDirectory,
        };
    }

    public void Dispose()
    {
        List<TaskCompletionSource<int>> waiters;
        lock (_syncGate)
        {
            if (_disposed) return;
            _disposed = true;
            waiters = [];
            foreach (var state in _hostStates.Values)
            {
                state.Generation++;
                state.LastConnectedClient = null;
                state.IsRunning = false;
                state.FailedIcons.Clear();
                state.PendingGroupCreates.Clear();
                if (state.PendingNext is { } next)
                {
                    waiters.Add(next);
                    state.PendingNext = null;
                }
            }
            _hostStates.Clear();
        }
        try { _disposeCts.Cancel(); } catch (ObjectDisposedException) { }
        _disposeCts.Dispose();
        foreach (var waiter in waiters) waiter.TrySetResult(0);
        _projects.Changed -= OnProjectsChanged;
        _runtime.StateChanged -= OnHostStateChanged;
        _runtime.WorkspaceChanged -= OnHostWorkspaceChanged;
        _runtime.ItemChanged -= OnHostItemChanged;
    }

    private Task<int> EnqueueHostSyncAsync(string hostId)
    {
        if (string.IsNullOrWhiteSpace(hostId)) return Task.FromResult(0);
        Task<int> task;
        HostSyncState? startState = null;
        TaskCompletionSource<int>? startWaiter = null;
        lock (_syncGate)
        {
            if (_disposed) return Task.FromResult(0);
            if (!_hostStates.TryGetValue(hostId, out var state))
            {
                _hostStates[hostId] = state = new HostSyncState();
            }
            if (!state.IsRunning)
            {
                state.IsRunning = true;
                startState = state;
                startWaiter = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                task = startWaiter.Task;
            }
            else
            {
                state.PendingNext ??= new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                task = state.PendingNext.Task;
            }
        }
        LastSync = task;
        if (startState is not null && startWaiter is not null)
        {
            _ = RunHostSyncLoopAsync(hostId, startState, startWaiter);
        }
        return task;
    }

    private async Task RunHostSyncLoopAsync(string hostId, HostSyncState state, TaskCompletionSource<int>? initialWaiter)
    {
        var currentWaiter = initialWaiter;
        var exitedCleanly = false;
        try
        {
            while (true)
            {
                int added;
                try
                {
                    added = await SyncHostOnceAsync(hostId, state).ConfigureAwait(false);
                }
                catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
                {
                    added = 0;
                }

                currentWaiter?.TrySetResult(added);
                currentWaiter = null;

                lock (_syncGate)
                {
                    if (!_disposed && state.PendingNext is { } next)
                    {
                        currentWaiter = next;
                        state.PendingNext = null;
                        continue;
                    }
                    state.IsRunning = false;
                    exitedCleanly = true;
                    return;
                }
            }
        }
        finally
        {
            if (!exitedCleanly)
            {
                TaskCompletionSource<int>? orphan;
                lock (_syncGate)
                {
                    state.IsRunning = false;
                    orphan = state.PendingNext;
                    state.PendingNext = null;
                }
                currentWaiter?.TrySetResult(0);
                orphan?.TrySetResult(0);
            }
        }
    }

    private bool IsCurrent(string hostId, HostSyncState state, RemoteHostClient client, long generation)
    {
        lock (_syncGate)
        {
            if (_disposed || state.Generation != generation) return false;
        }
        return ReferenceEquals(_runtime.ClientOf(hostId), client);
    }

    private async Task<int> SyncHostOnceAsync(string hostId, HostSyncState state)
    {
        if (_runtime.ClientOf(hostId) is not { } client) return 0;
        long generation;
        lock (_syncGate)
        {
            if (_disposed) return 0;
            generation = ++state.Generation;
        }

        // Wait for any in-flight client-initiated group creation and flush offline-created groups before reading the
        // host snapshot, so a workspace/changed notification cannot race ahead of binding RemoteId and duplicate/drop it.
        await FlushPendingGroupsAsync(hostId, state, client, generation).ConfigureAwait(false);
        if (!IsCurrent(hostId, state, client, generation)) return 0;

        ProjectListMessage? projectList;
        try
        {
            projectList = await client.ListProjectsWithGroupsAsync(_disposeToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
            return 0;
        }

        if (!IsCurrent(hostId, state, client, generation)) return 0;
        // Treat malformed responses with null Projects as a failed sync rather than wiping local mirrors.
        if (projectList?.Projects is not { } rawRemoteProjects)
        {
            return 0;
        }

        var remoteProjects = rawRemoteProjects.Where(p => p is not null && !string.IsNullOrWhiteSpace(p.Id)).ToList();
        using var itemThrottle = new SemaphoreSlim(MaxConcurrentItemFetches, MaxConcurrentItemFetches);
        var itemPairs = await Task.WhenAll(remoteProjects.Select(async rp =>
        {
            try
            {
                await itemThrottle.WaitAsync(_disposeToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return (ProjectId: rp.Id, Items: (IReadOnlyList<ItemMessage>?)null);
            }
            try
            {
                if (_disposed || !IsCurrent(hostId, state, client, generation))
                {
                    return (ProjectId: rp.Id, Items: (IReadOnlyList<ItemMessage>?)null);
                }
                var items = await client.ListItemsAsync(rp.Id, _disposeToken).ConfigureAwait(false);
                return (ProjectId: rp.Id, Items: (IReadOnlyList<ItemMessage>?)items);
            }
            catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
            {
                return (ProjectId: rp.Id, Items: (IReadOnlyList<ItemMessage>?)null);
            }
            finally
            {
                itemThrottle.Release();
            }
        })).ConfigureAwait(false);

        if (!IsCurrent(hostId, state, client, generation)) return 0;

        var hasGroups = client.SupportsProjectGroups || projectList.Groups is not null;
        IReadOnlyList<RemoteProjectGroupSnapshot>? groupSnapshots = hasGroups
            ? (projectList.Groups ?? [])
                .Where(g => g is not null && !string.IsNullOrWhiteSpace(g.Id))
                .Select(g => new RemoteProjectGroupSnapshot(g.Id, g.Name, g.Color, g.MergeWorkspaces))
                .ToList()
            : null;

        var projectSnapshots = new List<RemoteProjectSnapshot>(remoteProjects.Count);
        var missingIcons = new List<(string RemoteProjectId, string RemoteImageKey, string LocalFileName)>();
        var activeLocalImages = new HashSet<string>(StringComparer.Ordinal);

        foreach (var rp in remoteProjects)
        {
            string? cachedLocalImage = null;
            if (!string.IsNullOrWhiteSpace(rp.Image))
            {
                var expectedLocal = ProjectIconStore.RemoteFileName(hostId, rp.Image);
                activeLocalImages.Add(expectedLocal);
                if (_icons is not null && _icons.Exists(expectedLocal))
                {
                    cachedLocalImage = expectedLocal;
                }
                else if (_icons is not null && client.SupportsProjectIcons && !IsIconFetchBackedOff(state, expectedLocal))
                {
                    missingIcons.Add((rp.Id, rp.Image, expectedLocal));
                }
            }
            projectSnapshots.Add(new RemoteProjectSnapshot(
                rp.Id,
                rp.Path,
                rp.Name,
                rp.Color,
                rp.Icon,
                rp.Image,
                cachedLocalImage,
                rp.GroupId,
                MapWorkspaces(rp.Workspaces)));
        }

        var syncResult = new RemoteHostSyncResult(0, 0, 0, new Dictionary<string, Project>(StringComparer.Ordinal));
        await OnUi(() =>
        {
            if (_disposed || !IsCurrent(hostId, state, client, generation)) return;
            _applying = true;
            try
            {
                syncResult = _projects.SyncRemoteHost(hostId, projectSnapshots, groupSnapshots);
                foreach (var (remoteProjectId, items) in itemPairs)
                {
                    if (items is null || !syncResult.ProjectsByRemoteId.TryGetValue(remoteProjectId, out var project))
                    {
                        continue;
                    }
                    ApplyProjectItems(project, items.Where(i => !IsClaimed(hostId, i.WorkspaceId)).ToList());
                }
                foreach (var staleId in _customTitles.Keys.Where(id => _projects.FindItem(id) is null).ToList())
                {
                    _customTitles.Remove(staleId);
                }
            }
            finally
            {
                _applying = false;
            }
        }).ConfigureAwait(false);

        if (IsCurrent(hostId, state, client, generation))
        {
            await SyncDeviceWorkspacesAsync(hostId, client).ConfigureAwait(false);
        }

        if (missingIcons.Count > 0 && _icons is not null && IsCurrent(hostId, state, client, generation))
        {
            var fetchedLock = new Lock();
            using var throttle = new SemaphoreSlim(MaxConcurrentIconFetches, MaxConcurrentIconFetches);
            await Task.WhenAll(missingIcons.Select(async icon =>
            {
                try
                {
                    await throttle.WaitAsync(_disposeToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                try
                {
                    if (_disposed || !IsCurrent(hostId, state, client, generation)) return;
                    var localFile = await FetchAndCacheIconAsync(hostId, state, client, icon.RemoteProjectId, icon.RemoteImageKey, icon.LocalFileName).ConfigureAwait(false);
                    if (localFile is null) return;
                    lock (fetchedLock) activeLocalImages.Add(localFile);
                    await OnUi(() =>
                    {
                        if (_disposed || !IsCurrent(hostId, state, client, generation)) return;
                        if (syncResult.ProjectsByRemoteId.TryGetValue(icon.RemoteProjectId, out var project)
                            && _projects.Projects.Contains(project))
                        {
                            _applying = true;
                            try
                            {
                                _projects.SetRemoteProjectImage(project.Id, localFile);
                            }
                            finally
                            {
                                _applying = false;
                            }
                        }
                    }).ConfigureAwait(false);
                }
                finally
                {
                    throttle.Release();
                }
            })).ConfigureAwait(false);
        }

        if (_icons is not null && IsCurrent(hostId, state, client, generation))
        {
            await OnUi(() =>
            {
                foreach (var p in _projects.Projects)
                {
                    if (string.Equals(p.RemoteHost, hostId, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(p.Image))
                    {
                        activeLocalImages.Add(p.Image);
                    }
                }
            }).ConfigureAwait(false);
            _icons.PruneByPrefix(ProjectIconStore.RemoteHostPrefix(hostId), activeLocalImages);
            PruneFailedIconCache(state, activeLocalImages);
        }

        return syncResult.AddedProjects;
    }

    private async Task<string?> FetchAndCacheIconAsync(
        string hostId,
        HostSyncState state,
        RemoteHostClient client,
        string remoteProjectId,
        string expectedRemoteImage,
        string expectedLocalFile)
    {
        if (_icons is null) return null;
        if (_icons.Exists(expectedLocalFile))
        {
            ClearIconFailure(state, expectedLocalFile);
            return expectedLocalFile;
        }
        try
        {
            var response = await client.GetProjectIconAsync(remoteProjectId, _disposeToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(response.Image) || string.IsNullOrWhiteSpace(response.Data))
            {
                RecordIconFailure(state, expectedLocalFile, null, isInvalidPayload: true);
                return null;
            }
            const int maxBase64Chars = ((RemoteMethods.ProjectIconMaxBytes + 2) / 3) * 4 + 16;
            if (response.Data.Length > maxBase64Chars)
            {
                RecordIconFailure(state, expectedLocalFile, null, isInvalidPayload: true);
                return null;
            }
            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(response.Data);
            }
            catch (FormatException)
            {
                RecordIconFailure(state, expectedLocalFile, null, isInvalidPayload: true);
                return null;
            }
            if (bytes.Length is <= 0 or > RemoteMethods.ProjectIconMaxBytes)
            {
                RecordIconFailure(state, expectedLocalFile, null, isInvalidPayload: true);
                return null;
            }
            var actualLocalFile = string.Equals(response.Image, expectedRemoteImage, StringComparison.Ordinal)
                ? expectedLocalFile
                : ProjectIconStore.RemoteFileName(hostId, response.Image);
            if (_icons.SaveBytes(actualLocalFile, bytes))
            {
                ClearIconFailure(state, expectedLocalFile);
                if (!string.Equals(actualLocalFile, expectedLocalFile, StringComparison.Ordinal))
                {
                    ClearIconFailure(state, actualLocalFile);
                }
                return actualLocalFile;
            }
            RecordIconFailure(state, expectedLocalFile, actualLocalFile, isInvalidPayload: true);
            return null;
        }
        catch (Exception e) when (e is IOException or RemoteException)
        {
            RecordIconFailure(state, expectedLocalFile, null, isInvalidPayload: false);
            return null;
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
        {
            return null;
        }
    }

    private bool IsIconFetchBackedOff(HostSyncState state, string localFileName)
    {
        lock (_syncGate)
        {
            if (!state.FailedIcons.TryGetValue(localFileName, out var failure))
            {
                return false;
            }
            return DateTimeOffset.UtcNow < failure.NextRetryUtc;
        }
    }

    private void RecordIconFailure(HostSyncState state, string expectedLocalFile, string? actualLocalFile, bool isInvalidPayload)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_syncGate)
        {
            if (_disposed) return;
            RecordSingleIconFailureLocked(state, expectedLocalFile, isInvalidPayload, now);
            if (!string.IsNullOrWhiteSpace(actualLocalFile)
                && !string.Equals(actualLocalFile, expectedLocalFile, StringComparison.Ordinal))
            {
                RecordSingleIconFailureLocked(state, actualLocalFile, isInvalidPayload, now);
            }
        }
    }

    private static void RecordSingleIconFailureLocked(HostSyncState state, string fileName, bool isInvalidPayload, DateTimeOffset now)
    {
        var failures = state.FailedIcons.TryGetValue(fileName, out var existing) ? existing.Failures + 1 : 1;
        var baseDelay = isInvalidPayload ? InvalidIconInitialBackoff : TransientIconInitialBackoff;
        var maxDelay = isInvalidPayload ? InvalidIconMaxBackoff : TransientIconMaxBackoff;
        var multiplier = 1L << Math.Min(failures - 1, 6);
        var delayTicks = Math.Min(maxDelay.Ticks, baseDelay.Ticks * multiplier);
        state.FailedIcons[fileName] = new IconFailureState(failures, now.AddTicks(delayTicks), isInvalidPayload);
    }

    private void ClearIconFailure(HostSyncState state, string fileName)
    {
        lock (_syncGate)
        {
            state.FailedIcons.Remove(fileName);
        }
    }

    private void PruneFailedIconCache(HostSyncState state, IReadOnlySet<string> activeLocalImages)
    {
        lock (_syncGate)
        {
            if (state.FailedIcons.Count == 0) return;
            foreach (var key in state.FailedIcons.Keys.Where(k => !activeLocalImages.Contains(k)).ToList())
            {
                state.FailedIcons.Remove(key);
            }
        }
    }

    private static IReadOnlyList<ProjectWorkspace>? MapWorkspaces(List<WorkspaceMessage>? workspaces)
    {
        if (workspaces is not { Count: > 0 }) return null;
        return
        [
            .. workspaces.Select(ws => new ProjectWorkspace
            {
                Id = ws.Id,
                Name = ws.Name,
                Branch = ws.Branch,
                Path = ws.Path,
                Task = string.IsNullOrWhiteSpace(ws.TaskKind) && string.IsNullOrWhiteSpace(ws.TaskTitle) && string.IsNullOrWhiteSpace(ws.TaskUrl)
                    ? null
                    : new WorkspaceTaskLink
                    {
                        Kind = ws.TaskKind switch
                        {
                            "issue" => WorkspaceTaskKind.GitHubIssue,
                            "pr" => WorkspaceTaskKind.GitHubPr,
                            "url" => WorkspaceTaskKind.Url,
                            _ => WorkspaceTaskKind.Note,
                        },
                        Key = ws.TaskKey ?? "",
                        Title = ws.TaskTitle ?? "",
                        Url = ws.TaskUrl,
                    },
            }),
        ];
    }

    // The host's list is the truth: what it no longer has goes, what it has and is missing here comes, names follow.
    private async Task SyncAsync(Project project)
    {
        if (project.RemoteHost is not { } hostId || project.RemoteId is not { } remoteId || _runtime.ClientOf(hostId) is not { } client) return;
        IReadOnlyList<ItemMessage> items;
        try { items = await client.ListItemsAsync(remoteId); }
        catch (Exception e) when (e is IOException or RemoteException) { return; }
        // A session of a workspace that a local project shows as its own is shown there only (one row per id).
        items = await OnUi(() => items.Where(i => !IsClaimed(hostId, i.WorkspaceId)).ToList());
        await OnUi(() =>
        {
            if (!_projects.Projects.Contains(project)) return;
            _applying = true;
            try
            {
                ApplyProjectItems(project, items);
            }
            finally
            {
                _applying = false;
            }
        });
    }

    private void ApplyProjectItems(Project project, IReadOnlyList<ItemMessage> items)
    {
        var known = items.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var gone in project.Items.Where(i => IsSession(i) && !known.Contains(i.Id)).ToList())
        {
            _projects.RemoveItem(gone.Id);
            _customTitles.Remove(gone.Id);
        }
        foreach (var message in items)
        {
            if (_projects.FindItem(message.Id) is null)
            {
                _projects.AddItem(project, NewMirror(message, message.WorkspaceId, null), activate: project.ActiveItemId is null);
                _customTitles[message.Id] = null;
            }
            Apply(message);
        }
    }

    // One item as the host has it now: its name, and what it is doing.
    private void Apply(ItemMessage message)
    {
        if (_projects.FindItem(message.Id) is not { } item) return;
        // Who started it, as the host knows. A parent this computer set (its own agent delegated there) is kept.
        if (message.ParentItemId is { } parent) item.ParentItemId = parent;
        if (message.OriginDevice is { } device)
        {
            item.CollabOriginDevice = device;
            item.CollabOriginSession = message.OriginSession;
        }
        if (ParseSurface(message.Surface) is { } surface) item.Surface = surface;
        if (item.Title != message.Title && string.IsNullOrEmpty(item.CustomTitle)) _projects.SetItemTitle(item.Id, message.Title);
        _activity.ReportRemote(item.Id, message.Activity switch
        {
            ItemActivities.Working => ItemActivity.Working,
            ItemActivities.Waiting => ItemActivity.Waiting,
            ItemActivities.Error => ItemActivity.Error,
            _ => ItemActivity.Idle,
        });
    }

    private static AgentSurface? ParseSurface(string? surface) => surface switch
    {
        ItemSurfaces.Gui => AgentSurface.Gui,
        ItemSurfaces.Terminal => AgentSurface.Terminal,
        _ => null,
    };

    private void OnHostStateChanged(string hostId)
    {
        if (_runtime.ClientOf(hostId) is { } client && _runtime.StateOf(hostId) == RemoteHostState.Connected)
        {
            OnHostConnected(hostId, client);
            return;
        }
        lock (_syncGate)
        {
            if (_hostStates.TryGetValue(hostId, out var state))
            {
                state.LastConnectedClient = null;
                state.Generation++;
            }
        }
    }

    private void OnHostConnected(string hostId, RemoteHostClient client)
    {
        lock (_syncGate)
        {
            if (_disposed) return;
            if (!_hostStates.TryGetValue(hostId, out var state))
            {
                _hostStates[hostId] = state = new HostSyncState();
            }
            // Ignore secondary StateChanged notifications (such as agent catalog load) for the same live connection.
            if (ReferenceEquals(state.LastConnectedClient, client)) return;
            state.LastConnectedClient = client;
            // Reconnecting clears transient icon fetch failures while preserving invalid-payload negative cache entries.
            foreach (var key in state.FailedIcons.Where(kv => !kv.Value.IsInvalidPayload).Select(kv => kv.Key).ToList())
            {
                state.FailedIcons.Remove(key);
            }
        }
        _ = SyncHostAsync(hostId);
    }

    private void OnHostWorkspaceChanged(string hostId) => _ = SyncHostAsync(hostId);

    private void OnHostItemChanged(string hostId, ItemMessage message) => _ = OnUi(() =>
    {
        _applying = true;
        try { Apply(message); }
        finally { _applying = false; }
    });

    // What the person did here to a project or group on a host is done there.
    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e)
    {
        if (e.Kind == ProjectChangeKind.Groups && !_applying && e.Project is null && e.Group is { RemoteHost: { } groupHostId } group)
        {
            ForwardGroupMutation(groupHostId, group);
            return;
        }
        if (e.Project is not { } project) return;
        if (project.RemoteHost is not { } hostId)
        {
            // A local project: only sessions of its workspaces on other computers are done there.
            if (e.Item is not { WorkspaceId: { Length: > 0 } wsId } || ExecutionTargets.FindWorkspace(project, wsId)?.Device is not { } device) return;
            hostId = device.HostId;
            if (e.Kind == ProjectChangeKind.CurrentProject) return;
        }
        switch (e.Kind)
        {
            case ProjectChangeKind.CurrentProject:
                // Looking at it: its host is wanted from now on, and connected in the background.
                _ = ConnectQuietlyAsync(hostId);
                break;
            case ProjectChangeKind.Items when !_applying && e.Item is { } removed && IsSession(removed) && !project.Items.Contains(removed):
                _customTitles.Remove(removed.Id);
                _ = OnHostAsync(hostId, client => client.RemoveItemAsync(removed.Id));
                break;
            case ProjectChangeKind.ItemTitle when !_applying && e.Item is { } renamed && IsSession(renamed):
                var custom = string.IsNullOrWhiteSpace(renamed.CustomTitle) ? null : renamed.CustomTitle;
                if (_customTitles.TryGetValue(renamed.Id, out var sent) && sent == custom) break;
                _customTitles[renamed.Id] = custom;
                _ = OnHostAsync(hostId, client => client.RenameItemAsync(renamed.Id, custom));
                break;
            case ProjectChangeKind.Groups when !_applying && project.RemoteId is { } remoteProjectId:
                var targetGroup = project.GroupId is null
                    ? null
                    : _projects.Groups.FirstOrDefault(g => g.Id == project.GroupId && string.Equals(g.RemoteHost, hostId, StringComparison.Ordinal));
                if (project.GroupId is null || targetGroup?.RemoteId is not null)
                {
                    var targetRemoteGroupId = targetGroup?.RemoteId;
                    _ = OnHostAsync(hostId, client => client.SupportsProjectGroups
                        ? client.SetProjectGroupAsync(remoteProjectId, targetRemoteGroupId)
                        : Task.CompletedTask);
                }
                break;
        }
    }

    /// <summary>
    /// Forwards client-initiated mutations of a remote host's project groups to the host.
    /// Newly created local groups (<c>RemoteId == null</c>) are serialized against host sync and flushed automatically
    /// on reconnect if created while offline; edits/deletes/moves to already-synced remote groups are not queued offline
    /// (host state remains authoritative upon reconnect).
    /// </summary>
    private void ForwardGroupMutation(string hostId, ProjectGroup group)
    {
        var exists = _projects.Groups.Contains(group);
        if (!exists)
        {
            if (group.RemoteId is { } removedRemoteId)
            {
                _ = OnHostAsync(hostId, client => client.SupportsProjectGroups
                    ? client.DeleteProjectGroupAsync(removedRemoteId)
                    : Task.CompletedTask);
            }
            return;
        }
        if (group.RemoteId is { } remoteId)
        {
            var update = new UpdateProjectGroupMessage
            {
                GroupId = remoteId,
                Name = group.Name,
                Color = group.Color,
                ClearColor = group.Color is null,
                MergeWorkspaces = group.MergeWorkspaces,
            };
            _ = OnHostAsync(hostId, client => client.SupportsProjectGroups
                ? client.UpdateProjectGroupAsync(update)
                : Task.CompletedTask);
            return;
        }

        // Newly created remote group on this device: if connected, create on host, bind its RemoteId, then resync.
        // If offline, leave RemoteId null so SyncRemoteHost preserves it and FlushPendingGroupsAsync pushes it on reconnect.
        if (_runtime.ClientOf(hostId) is { SupportsProjectGroups: true } connectedClient)
        {
            _ = EnsurePendingGroupCreatedAsync(hostId, group, connectedClient, triggerSyncAfter: true);
        }
    }

    private async Task FlushPendingGroupsAsync(string hostId, HostSyncState state, RemoteHostClient client, long generation)
    {
        List<Task> inFlight;
        lock (_syncGate)
        {
            inFlight = [.. state.PendingGroupCreates.Values];
        }
        if (inFlight.Count > 0)
        {
            try { await Task.WhenAll(inFlight).ConfigureAwait(false); } catch { }
        }
        if (!client.SupportsProjectGroups || !IsCurrent(hostId, state, client, generation))
        {
            return;
        }

        List<ProjectGroup> pendingGroups = [];
        await OnUi(() =>
        {
            pendingGroups = _projects.Groups
                .Where(g => string.Equals(g.RemoteHost, hostId, StringComparison.Ordinal) && string.IsNullOrWhiteSpace(g.RemoteId))
                .ToList();
        }).ConfigureAwait(false);

        foreach (var pendingGroup in pendingGroups)
        {
            if (!IsCurrent(hostId, state, client, generation)) return;
            await EnsurePendingGroupCreatedAsync(hostId, pendingGroup, client, triggerSyncAfter: false).ConfigureAwait(false);
        }
    }

    private Task EnsurePendingGroupCreatedAsync(string hostId, ProjectGroup group, RemoteHostClient client, bool triggerSyncAfter)
    {
        HostSyncState state;
        TaskCompletionSource tcs;
        lock (_syncGate)
        {
            if (_disposed) return Task.CompletedTask;
            if (!_hostStates.TryGetValue(hostId, out state!))
            {
                _hostStates[hostId] = state = new HostSyncState();
            }
            if (state.PendingGroupCreates.TryGetValue(group.Id, out var existing))
            {
                return existing;
            }
            tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            state.PendingGroupCreates[group.Id] = tcs.Task;
        }
        _ = RunCreatePendingGroupAsync(hostId, group, client, state, tcs, triggerSyncAfter);
        return tcs.Task;
    }

    private async Task RunCreatePendingGroupAsync(
        string hostId,
        ProjectGroup group,
        RemoteHostClient client,
        HostSyncState state,
        TaskCompletionSource tcs,
        bool triggerSyncAfter)
    {
        var createdOnHost = false;
        try
        {
            if (_disposed || !client.SupportsProjectGroups) return;
            CreateProjectGroupMessage? create = null;
            await OnUi(() =>
            {
                if (!_projects.Groups.Contains(group) || !string.IsNullOrWhiteSpace(group.RemoteId))
                {
                    return;
                }
                var memberRemoteIds = _projects.Projects
                    .Where(p => string.Equals(p.RemoteHost, hostId, StringComparison.Ordinal)
                        && string.Equals(p.GroupId, group.Id, StringComparison.Ordinal)
                        && !string.IsNullOrWhiteSpace(p.RemoteId))
                    .Select(p => p.RemoteId!)
                    .ToList();
                create = new CreateProjectGroupMessage
                {
                    Name = group.Name,
                    Color = group.Color,
                    MergeWorkspaces = group.MergeWorkspaces,
                    ProjectIds = memberRemoteIds.Count > 0 ? memberRemoteIds : null,
                };
            }).ConfigureAwait(false);

            if (create is null || _disposed) return;

            var created = await client.CreateProjectGroupAsync(create, _disposeToken).ConfigureAwait(false);
            await OnUi(() =>
            {
                if (_projects.Groups.Contains(group) && string.IsNullOrWhiteSpace(group.RemoteId))
                {
                    group.RemoteId = created.Id;
                }
            }).ConfigureAwait(false);
            createdOnHost = true;
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
        }
        finally
        {
            lock (_syncGate)
            {
                if (state.PendingGroupCreates.TryGetValue(group.Id, out var current) && ReferenceEquals(current, tcs.Task))
                {
                    state.PendingGroupCreates.Remove(group.Id);
                }
            }
            tcs.TrySetResult();
        }

        if (createdOnHost && triggerSyncAfter && !_disposed)
        {
            await SyncHostAsync(hostId).ConfigureAwait(false);
        }
    }

    /// <summary>Connects a host in the background: a failure only shows in the host's state, and is retried.</summary>
    public async Task ConnectQuietlyAsync(string hostId)
    {
        try
        {
            if (_runtime.Hosts.Find(hostId) is not null) await _runtime.ConnectAsync(hostId);
            else await _runtime.ConnectCloudAsync(hostId);
        }
        catch (Exception e) when (e is IOException or Octopus.Remote.Security.HandshakeException or ObjectDisposedException) { /* shown by the host's state; retried in the background */ }
    }

    private async Task OnHostAsync(string hostId, Func<RemoteHostClient, Task> action)
    {
        try
        {
            var client = _runtime.ClientOf(hostId)
                ?? (_runtime.Hosts.Find(hostId) is not null
                    ? await _runtime.ConnectAsync(hostId).ConfigureAwait(false)
                    : await _runtime.ConnectCloudAsync(hostId, _disposeToken).ConfigureAwait(false));
            await action(client).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException) { }
    }

    private static bool IsSession(ProjectItem item) => item.Kind is ProjectItemKind.Terminal or ProjectItemKind.Agent;

    private static Task<T> OnUi<T>(Func<T> func) =>
        Dispatcher.UIThread.CheckAccess() ? Task.FromResult(func()) : Dispatcher.UIThread.InvokeAsync(func).GetTask();

    private static Task OnUi(Action action)
    {
        if (!Dispatcher.UIThread.CheckAccess()) return Dispatcher.UIThread.InvokeAsync(action).GetTask();
        action();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Starts the terminal of an item on a host. While the host is not connected the terminal says so and ends; starting
    /// it again (Enter in the tab) tries again, and the host is being reconnected in the background meanwhile.
    /// </summary>
    private sealed class HostTerminalFactory(RemoteClientRuntime runtime, string hostId, string itemId) : ITerminalConnectionFactory
    {
        private RemoteHostClient? _client;
        private ITerminalConnectionFactory? _inner;

        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows)
        {
            if (runtime.ClientOf(hostId) is not { } client)
            {
                _ = Reconnect();
                var why = runtime.ErrorOf(hostId) ?? "Not connected to the host.";
                return new Unavailable(runtime.HostName(hostId) + ": " + why);
            }
            // The client's own factory knows that a start after the program ended means "run it again": kept per connection.
            if (!ReferenceEquals(client, _client)) (_client, _inner) = (client, client.OpenTerminal(itemId));
            return _inner!.Start(spec, columns, rows);
        }

        private async Task Reconnect()
        {
            try { await runtime.ConnectAsync(hostId); }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        }
    }

    /// <summary>A terminal that only says why there is nothing to show.</summary>
    private sealed class Unavailable(string message) : ITerminalConnection
    {
        private readonly TaskCompletionSource<TerminalExit> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ProcessId => 0;
        public Task<TerminalExit> Exited => _exit.Task;

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return System.Text.Encoding.UTF8.GetBytes("\u001b[31m" + message + "\u001b[0m\r\n");
            await Task.CompletedTask;
            _exit.TrySetResult(new TerminalExit(null, null));
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask ResizeAsync(int columns, int rows, int pixelWidth, int pixelHeight) => ValueTask.CompletedTask;
        public ValueTask SignalAsync(TerminalSignal signal) => ValueTask.CompletedTask;
        public ValueTask<string?> GetForegroundProcessNameAsync() => ValueTask.FromResult<string?>(null);
        public ValueTask DisposeAsync()
        {
            _exit.TrySetResult(new TerminalExit(null, null));
            return ValueTask.CompletedTask;
        }
    }
}
