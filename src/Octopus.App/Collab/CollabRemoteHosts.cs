using System.Runtime.CompilerServices;
using Octopus.App.Remote;
using Octopus.Core.Projects;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;

namespace Octopus.App.Collab;

/// <summary>
/// The paired Octopus hosts the collaboration bus can reach. Cross-host delegation only uses messages hosts already
/// answer for phones (<c>item/create</c> and <c>acp/*</c>), so it needs nothing new from the host.
/// </summary>
public interface ICollabRemoteHosts
{
    /// <summary>The connection to <paramref name="hostId"/>, made when there is none. Throws when it cannot be reached.</summary>
    Task<ICollabRemoteHost> ConnectAsync(string hostId, CancellationToken ct);

    string HostName(string hostId);

    /// <summary>Asks the sidebar to bring that host's projects in line (a delegate was started there).</summary>
    void RequestSync(string hostId);

    /// <summary>Paired desktop computers, with whether they are connected and the agents they offered when last connected.</summary>
    IReadOnlyList<Tools.CollabDeviceInfo> ListDevices() => [];

    /// <summary>
    /// Makes a branch workspace of the local <paramref name="project"/> on <paramref name="hostId"/> for a delegate:
    /// branch <paramref name="branch"/> from the HEAD of <paramref name="baseDirectory"/> here (commits the device lacks
    /// are sent), and the model source the agent should start with there (design/27 §7.4, D4).
    /// </summary>
    Task<CollabDeviceWorkspace> PrepareDeviceWorkspaceAsync(
        Project project, string hostId, string agentId, string branch, string baseDirectory, CancellationToken ct) =>
        throw new NotSupportedException("Branch workspaces on other computers are not available.");
}

/// <summary>A branch workspace made on another computer for a delegate, recorded in the local project.</summary>
public sealed record CollabDeviceWorkspace(
    ProjectWorkspace Workspace,
    string BaseCommit,
    LlmTunnelProviderMessage? TunnelProvider,
    string? BackendRef);

/// <summary>One paired host, as far as the collaboration bus uses it.</summary>
public interface ICollabRemoteHost
{
    /// <summary>The host shows its GUI conversations (<c>acp.gui</c>); without it a delegate cannot be followed.</summary>
    bool SupportsAcpGui { get; }

    /// <summary>True when the host verifies collaboration identity before cancelling an active turn (<c>acp.collabCancel</c>).</summary>
    bool SupportsScopedCancel => false;

    /// <summary>
    /// True when the host attributes GUI turns to collaboration deliveries (<c>collab.remote</c>): the mirror can trust
    /// the structured correlation instead of parsing the envelope. Older hosts leave it false and keep the text fallback.
    /// </summary>
    bool SupportsCollabRemote => false;

    /// <summary>
    /// True when the host sends typed stop kinds on assistant turns (<c>collab.stopReasons</c>). Older hosts leave it
    /// false and the mirror falls back to the raw stop reason, inventing no exit reason it cannot prove.
    /// </summary>
    bool SupportsCollabStopReasons => false;

    /// <summary>Completes when the connection ends.</summary>
    Task Completion { get; }

    event Action<AcpUpdateMessage>? AcpUpdated;

    Task<ItemMessage> CreateItemAsync(CreateItemMessage request, CancellationToken ct);
    Task<AcpSnapshotMessage> AttachConversationAsync(string itemId, CancellationToken ct);
    Task DetachConversationAsync(string itemId, CancellationToken ct);
    Task SendPromptAsync(string itemId, string text, CancellationToken ct);
    Task SendPromptAsync(string itemId, string text, string? collabDeliveryId, CancellationToken ct) =>
        SendPromptAsync(itemId, text, ct);
    Task CancelTurnAsync(string itemId, CancellationToken ct);
    Task CancelTurnAsync(string itemId, string? collabThreadId, string? collabTaskId, string? collabDeliveryId, CancellationToken ct) =>
        CancelTurnAsync(itemId, ct);
    Task RespondAsync(AcpRespondMessage answer, CancellationToken ct);
}

/// <summary>The real hosts: the desktop's device-side connections (<see cref="RemoteClientRuntime"/>).</summary>
public sealed class RuntimeCollabRemoteHosts(
    RemoteClientRuntime runtime,
    RemoteProjects? projects,
    Octopus.App.Services.Workspaces.IDeviceWorkspaceOperations? devices = null) : ICollabRemoteHosts
{
    public IReadOnlyList<Tools.CollabDeviceInfo> ListDevices() =>
    [
        .. runtime.Hosts.Peers
            .Where(p => p.Kind == Octopus.Remote.Security.DeviceKind.Desktop)
            .Select(p => new Tools.CollabDeviceInfo(
                p.Id,
                p.Name,
                runtime.StateOf(p.Id) == RemoteHostState.Connected,
                [.. runtime.AgentsOf(p.Id).Select(a => new Tools.CollabDeviceAgentInfo(a.Id, a.Name, a.IsDefault))])),
    ];

    public async Task<CollabDeviceWorkspace> PrepareDeviceWorkspaceAsync(
        Project project, string hostId, string agentId, string branch, string baseDirectory, CancellationToken ct)
    {
        if (devices is null || projects is null) throw new NotSupportedException("Branch workspaces on other computers are not available.");
        var made = await devices.CreateDelegatedAsync(project, hostId, branch, baseDirectory, ct).ConfigureAwait(false);
        if (made is not { Succeeded: true, Workspace: { } workspace }) throw new InvalidOperationException(made.Error ?? "The branch workspace could not be made.");
        var client = await runtime.ConnectAsync(hostId).WaitAsync(ct).ConfigureAwait(false);
        var backend = projects.DeviceBackend(project, hostId, agentId, client);
        var tunnel = projects.TunnelProviderFor(hostId, client, backend);
        return new CollabDeviceWorkspace(workspace, workspace.InitialHead ?? "", tunnel, tunnel is null ? null : backend);
    }

    // One adapter per live client, so every remote session of a host shares one AcpUpdated subscription.
    private readonly ConditionalWeakTable<RemoteHostClient, ClientAdapter> _adapters = new();

    public async Task<ICollabRemoteHost> ConnectAsync(string hostId, CancellationToken ct)
    {
        var client = await runtime.ConnectAsync(hostId).WaitAsync(ct).ConfigureAwait(false);
        return _adapters.GetValue(client, c => new ClientAdapter(c));
    }

    public string HostName(string hostId) => runtime.HostName(hostId);

    public void RequestSync(string hostId)
    {
        if (projects is null) return;
        _ = Task.Run(async () =>
        {
            try { await projects.SyncHostAsync(hostId).ConfigureAwait(false); }
            catch { /* the sidebar catches up on the host's next change */ }
        });
    }

    private sealed class ClientAdapter : ICollabRemoteHost
    {
        private readonly RemoteHostClient _client;

        public ClientAdapter(RemoteHostClient client)
        {
            _client = client;
            _client.AcpUpdated += update => AcpUpdated?.Invoke(update);
        }

        public bool SupportsAcpGui => _client.SupportsAcpGui;
        public bool SupportsScopedCancel => _client.SupportsAcpCollabCancel;
        public bool SupportsCollabRemote => _client.SupportsCollabRemote;
        public bool SupportsCollabStopReasons => _client.SupportsCollabStopReasons;
        public Task Completion => _client.Completion;
        public event Action<AcpUpdateMessage>? AcpUpdated;

        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request, CancellationToken ct) => _client.CreateItemAsync(request, ct);
        public Task<AcpSnapshotMessage> AttachConversationAsync(string itemId, CancellationToken ct) => _client.AttachConversationAsync(itemId, ct);
        public Task DetachConversationAsync(string itemId, CancellationToken ct) => _client.DetachConversationAsync(itemId, ct);
        public Task SendPromptAsync(string itemId, string text, CancellationToken ct) => _client.SendPromptAsync(itemId, text, null, ct);
        public Task SendPromptAsync(string itemId, string text, string? collabDeliveryId, CancellationToken ct) =>
            _client.SendPromptAsync(itemId, text, attachments: null, mentions: null, immediate: false, collabDeliveryId, ct);
        public Task CancelTurnAsync(string itemId, CancellationToken ct) => _client.CancelTurnAsync(itemId, ct);
        public Task CancelTurnAsync(string itemId, string? collabThreadId, string? collabTaskId, string? collabDeliveryId, CancellationToken ct) =>
            _client.CancelTurnAsync(itemId, collabThreadId, collabTaskId, collabDeliveryId, ct);
        public Task RespondAsync(AcpRespondMessage answer, CancellationToken ct) => _client.RespondAsync(answer, ct);
    }
}
