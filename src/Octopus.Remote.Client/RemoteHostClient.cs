using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Threading.Channels;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Octopus.Terminal;

namespace Octopus.Remote.Client;

/// <summary>
/// A connection to a host: its projects, items and agents as calls, its changes as events, and its terminals as
/// connections a terminal control can show. Made with <see cref="ConnectAsync"/>; when the connection ends
/// (<see cref="Completion"/>) every call throws <see cref="IOException"/> and a new client has to be made.
/// </summary>
public sealed class RemoteHostClient : IAsyncDisposable
{
    private readonly RemoteConnection _connection;
    private readonly ConcurrentDictionary<uint, RemoteTerminalConnection> _terminals = new();
    private readonly ConcurrentDictionary<uint, ClientStreamReader> _streamReaders = new();
    private readonly ConcurrentDictionary<uint, ClientStreamWindow> _streamWindows = new();
    private FrozenSet<string> _sharedCapabilities = FrozenSet<string>.Empty;
    private int _nextChannel;

    private RemoteHostClient(RemoteConnection connection, HelloMessage own, bool wasPaired)
    {
        _connection = connection;
        OwnHello = own;
        WasPaired = wasPaired;
    }

    /// <summary>
    /// Connects over <paramref name="transport"/>: the secure channel's handshake, the exchange of <c>hello</c>, and the
    /// host's description of itself. Throws <see cref="HandshakeException"/> when the host is not the expected one or
    /// refuses this device, <see cref="RemoteException"/> when the two speak different protocol versions.
    /// </summary>
    public static async Task<RemoteHostClient> ConnectAsync(IMessageTransport transport, DeviceIdentity identity, DeviceDescription description,
        PeerExpectation expected, HelloMessage hello, ConnectOptions? options = null, CancellationToken cancellationToken = default)
    {
        var channel = await SecureChannel.ConnectAsync(transport, identity, description, expected, options, cancellationToken).ConfigureAwait(false);
        var client = new RemoteHostClient(new RemoteConnection(channel), hello, channel.WasPaired);
        try
        {
            var json = RemoteJsonContext.Default;
            client._connection.On(RemoteMethods.WorkspaceChanged, json.Nothing, _ => client.WorkspaceChanged?.Invoke());
            client._connection.On(RemoteMethods.ItemChanged, json.ItemMessage, item => client.ItemChanged?.Invoke(item));
            client._connection.On(RemoteMethods.FsChanged, json.PathMessage, changed => client.FolderChanged?.Invoke(changed.Path));
            client._connection.On(RemoteMethods.AcpUpdate, json.AcpUpdateMessage, update => client.AcpUpdated?.Invoke(update));
            client._connection.On(RemoteMethods.SessionExited, json.ExitedMessage, exited =>
            {
                if (client._terminals.TryGetValue(exited.Channel, out var terminal)) terminal.OnExited(exited.ExitCode);
            });
            client._connection.On(RemoteMethods.SessionResync, json.ChannelMessage, resync =>
            {
                if (client._terminals.TryGetValue(resync.Channel, out var terminal)) terminal.OnResync();
            });
            client._connection.DataReceived = (header, payload) =>
            {
                if ((header.Channel & 0x8000_0000u) != 0)
                {
                    client.LlmTunnelFrameReceived?.Invoke(header, payload);
                    return;
                }
                if (client._terminals.TryGetValue(header.Channel, out var terminal))
                {
                    terminal.OnFrame(header.Type, payload);
                    return;
                }
                if (header.Type is FrameType.StreamData or FrameType.StreamEnd
                    && client._streamReaders.TryGetValue(header.Channel, out var reader))
                {
                    reader.OnFrame(header.Type, payload);
                    return;
                }
                if (header.Type == FrameType.StreamWindow && payload.Length >= 8
                    && client._streamWindows.TryGetValue(header.Channel, out var window))
                {
                    window.Advance(BinaryPrimitives.ReadUInt64LittleEndian(payload.Span));
                }
            };
            client._connection.Start();
            _ = client._connection.Completion.ContinueWith(_ =>
            {
                foreach (var terminal in client._terminals.Values) terminal.OnConnectionLost();
                foreach (var reader in client._streamReaders.Values) reader.OnConnectionLost();
                foreach (var window in client._streamWindows.Values) window.Abort();
            }, TaskScheduler.Default);
            client.HostHello = await RemoteHello.SendAsync(client._connection, hello, cancellationToken).ConfigureAwait(false);
            client._sharedCapabilities = RemoteHello.Shared(client.OwnHello, client.HostHello).ToFrozenSet(StringComparer.Ordinal);
            client.Info = client.HostHello.HostInfo
                ?? await client.CallAsync(RemoteMethods.HostInfo, new Nothing(), json.Nothing, json.HostInfoMessage, cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>The underlying protocol connection.</summary>
    public RemoteConnection Connection => _connection;
    /// <summary>The host's device key, proven by the handshake.</summary>
    public DevicePublicKey Host => _connection.Peer;
    public DeviceDescription HostDescription => _connection.PeerDescription;
    public HelloMessage OwnHello { get; }
    public HelloMessage HostHello { get; private set; } = new();
    public HostInfoMessage Info { get; private set; } = new();
    /// <summary>True when this connection paired the two devices: the caller then remembers <see cref="Host"/>.</summary>
    public bool WasPaired { get; }
    /// <summary>Completes when the connection has ended.</summary>
    public Task Completion => _connection.Completion;
    /// <summary>The negotiated protocol version (1 or 2).</summary>
    public int NegotiatedVersion => _connection.NegotiatedVersion;
    /// <summary>The negotiated frame payload compression algorithm.</summary>
    public FrameCompressionKind Compression => _connection.Compression;
    /// <summary>The most recently measured round-trip time from <see cref="PingAsync"/>.</summary>
    public TimeSpan? LastRtt => _connection.LastRtt;

    public Task<TimeSpan> PingAsync(CancellationToken cancellationToken = default) => _connection.PingAsync(cancellationToken);

    public Task MigrateTransportAsync(SecureChannel newChannel, CancellationToken cancellationToken = default) =>
        _connection.MigrateTransportAsync(newChannel, cancellationToken);

    /// <summary>
    /// Negotiates and punches a direct WebRTC P2P UDP channel over this active connection (e.g. a relay tunnel),
    /// authenticates a new <see cref="SecureChannel"/> with the host, and seamlessly migrates this client to the P2P
    /// transport without dropping attached terminals or conversations (v2).
    /// </summary>
    public async Task UpgradeToP2pAsync(DeviceIdentity identity, DeviceDescription description, System.Net.IPEndPoint? stunServer = null, bool loopbackOnly = false, CancellationToken cancellationToken = default)
    {
        using var endpoint = new IceP2pEndpoint(loopbackOnly ? System.Net.IPAddress.Loopback : System.Net.IPAddress.Any, 0);
        var ownHandshake = await endpoint.GatherAsync(stunServer, includeLoopback: true, cancellationToken).ConfigureAwait(false);
        var hostHandshake = await CallAsync(RemoteMethods.TransportP2pHandshake, ownHandshake,
            RemoteJsonContext.Default.P2pHandshakeMessage, RemoteJsonContext.Default.P2pHandshakeMessage, cancellationToken).ConfigureAwait(false);
        var punchLimit = TimeSpan.FromSeconds(8);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(punchLimit + TimeSpan.FromSeconds(15));
        await _connection.MigrateAfterHandshakeAsync(async token =>
        {
            var p2pTransport = await endpoint.PunchAsync(hostHandshake, punchLimit, token).ConfigureAwait(false);
            return await SecureChannel.ConnectAsync(p2pTransport, identity, description, PeerExpectation.Paired(Host), cancellationToken: token).ConfigureAwait(false);
        }, deadline.Token).ConfigureAwait(false);
    }

    /// <summary>Both sides carry the same build of the terminal library: terminals are handed over as its own snapshot.</summary>
    public bool NativeSnapshots =>
        OwnHello.TerminalBuild is { Length: > 0 } own && own == HostHello.TerminalBuild
        && _sharedCapabilities.Contains(RemoteMethods.CapabilityNativeSnapshot);

    /// <summary>The host supports browsing folders for picking a new project (<see cref="RemoteMethods.FsBrowse"/>).</summary>
    public bool SupportsBrowse =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityBrowse);

    /// <summary>The host shows its GUI conversations (<see cref="RemoteMethods.CapabilityAcpGui"/>).</summary>
    public bool SupportsAcpGui =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityAcpGui);

    /// <summary>Both sides support host-checked collaboration turn cancellation (<see cref="RemoteMethods.CapabilityAcpCollabCancel"/>).</summary>
    public bool SupportsAcpCollabCancel =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityAcpCollabCancel);

    /// <summary>The host attributes GUI turns to collaboration deliveries (<see cref="RemoteMethods.CapabilityCollabRemote"/>).</summary>
    public bool SupportsCollabRemote =>
        SupportsAcpGui && _sharedCapabilities.Contains(RemoteMethods.CapabilityCollabRemote);

    /// <summary>The host sends a typed stop kind on assistant turns (<see cref="RemoteMethods.CapabilityCollabStopReasons"/>).</summary>
    public bool SupportsCollabStopReasons =>
        SupportsCollabRemote && _sharedCapabilities.Contains(RemoteMethods.CapabilityCollabStopReasons);

    /// <summary>Both sides support ACP 2.0 chronological block streams and incremental block deltas (<see cref="RemoteMethods.CapabilityAcpV2"/>).</summary>
    public bool SupportsAcpV2 =>
        SupportsAcpGui && _sharedCapabilities.Contains(RemoteMethods.CapabilityAcpV2);

    /// <summary>The host supports branch workspaces (<see cref="RemoteMethods.WorkspaceOptions"/> and <see cref="RemoteMethods.WorkspaceCreate"/>).</summary>
    public bool SupportsWorkspaces =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityWorkspaces);

    /// <summary>
    /// The host makes branch workspaces for other computers' projects: repository identity, base commit, delegated
    /// flag, fetch before options, <see cref="RemoveWorkspaceAsync"/> and <see cref="GetWorkspaceStatusAsync"/>.
    /// </summary>
    public bool SupportsWorkspacesV2 =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityWorkspacesV2);

    /// <summary>The host takes pictures for its sessions (<see cref="RemoteMethods.FsUpload"/>).</summary>
    public bool SupportsUpload =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityUpload);

    /// <summary>The host answers <see cref="RemoteMethods.SystemMetrics"/>.</summary>
    public bool SupportsSystemMetrics =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilitySystemMetrics);

    /// <summary>The host answers <see cref="RemoteMethods.SystemSignalProcess"/>.</summary>
    public bool SupportsSystemSignal =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilitySystemSignal);

    /// <summary>The host answers <see cref="RemoteMethods.ProcessRun"/>.</summary>
    public bool SupportsProcessRun =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityProcessRun);

    /// <summary>Both sides support raw binary file and image streaming (<see cref="RemoteMethods.CapabilityFileStream"/>).</summary>
    public bool SupportsFileStream =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityFileStream);

    /// <summary>Both sides support terminal ring-buffer delta reconnection (<see cref="RemoteMethods.CapabilitySessionResume"/>).</summary>
    public bool SupportsSessionResume =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilitySessionResume);

    /// <summary>Both sides support WebRTC P2P direct transport negotiation (<see cref="RemoteMethods.CapabilityTransportP2p"/>).</summary>
    public bool SupportsTransportP2p =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityTransportP2p);

    /// <summary>Both sides support live transport migration (<see cref="RemoteMethods.CapabilityTransportMigrate"/>).</summary>
    public bool SupportsTransportMigrate =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityTransportMigrate);

    /// <summary>Both sides support syncing custom project thumbnail images (<see cref="RemoteMethods.ProjectIcon"/>).</summary>
    public bool SupportsProjectIcons =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityProjectIcons);

    /// <summary>Both sides support syncing and managing Desktop project groups (<see cref="RemoteMethods.CapabilityProjectGroups"/>).</summary>
    public bool SupportsProjectGroups =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityProjectGroups);

    /// <summary>Both sides support Bots and Bot multi-chat session management (<c>bot/*</c>).</summary>
    public bool SupportsBots =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityBots);

    /// <summary>Both sides support multi-bot Group Rooms (<c>botGroup/*</c>).</summary>
    public bool SupportsBotGroups =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityBotGroups);

    /// <summary>Both sides support encrypted reverse LLM API tunneling (<c>llm/proxy/*</c>).</summary>
    public bool SupportsLlmTunnel =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityLlmTunnel);

    /// <summary>The host exposes global ACP inbox pending approvals (<see cref="RemoteMethods.AcpPendingApprovals"/>).</summary>
    public bool SupportsAcpInbox =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityAcpInbox);

    /// <summary>The host exposes multi-agent usage &amp; quota snapshots (<see cref="RemoteMethods.UsageSummary"/>).</summary>
    public bool SupportsUsageSummary =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityUsageSummary);

    /// <summary>The host exposes SSH hosts &amp; port-forwarding tunnels (<c>ssh/*</c>, <c>tunnel/*</c>).</summary>
    public bool SupportsSshTunnels =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilitySshTunnels);

    /// <summary>The host exposes remote Desktop settings &amp; cleanup controls (<c>host/settings/*</c>).</summary>
    public bool SupportsHostSettings =>
        _sharedCapabilities.Contains(RemoteMethods.CapabilityHostSettings);

    /// <summary>Internal hook for <see cref="RemoteLlmProxyHandler"/> to receive high-bit LLM tunnel stream frames.</summary>
    internal Action<FrameHeader, ReadOnlyMemory<byte>>? LlmTunnelFrameReceived { get; set; }

    /// <summary>Projects or their items changed on the host. Raised on the receiving thread.</summary>
    public event Action? WorkspaceChanged;
    /// <summary>One item's title or activity changed. Raised on the receiving thread.</summary>
    public event Action<ItemMessage>? ItemChanged;
    /// <summary>Something changed under a folder this device asked to watch; the argument is that folder. Raised on the receiving thread.</summary>
    public event Action<string>? FolderChanged;

    public async Task<IReadOnlyList<ProjectMessage>> ListProjectsAsync(CancellationToken cancellationToken = default) =>
        (await ListProjectsWithGroupsAsync(cancellationToken).ConfigureAwait(false)).Projects ?? [];

    public Task<ProjectListMessage> ListProjectsWithGroupsAsync(CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.ProjectList, new Nothing(), RemoteJsonContext.Default.Nothing, RemoteJsonContext.Default.ProjectListMessage, cancellationToken);

    public Task<ProjectGroupMessage> CreateProjectGroupAsync(CreateProjectGroupMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.ProjectGroupCreate, request, RemoteJsonContext.Default.CreateProjectGroupMessage, RemoteJsonContext.Default.ProjectGroupMessage, cancellationToken);

    public Task<ProjectGroupMessage> UpdateProjectGroupAsync(UpdateProjectGroupMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.ProjectGroupUpdate, request, RemoteJsonContext.Default.UpdateProjectGroupMessage, RemoteJsonContext.Default.ProjectGroupMessage, cancellationToken);

    public Task DeleteProjectGroupAsync(string groupId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.ProjectGroupDelete, new ProjectGroupRefMessage { GroupId = groupId }, RemoteJsonContext.Default.ProjectGroupRefMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task SetProjectGroupAsync(string projectId, string? groupId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.ProjectSetGroup, new SetProjectGroupMessage { ProjectId = projectId, GroupId = groupId }, RemoteJsonContext.Default.SetProjectGroupMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task<ProjectMessage> CreateProjectAsync(string path, string? name = null, bool createFolder = false, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.ProjectCreate, new CreateProjectMessage { Path = path, Name = name, CreateFolder = createFolder },
            RemoteJsonContext.Default.CreateProjectMessage, RemoteJsonContext.Default.ProjectMessage, cancellationToken);

    public Task<ProjectIconMessage> GetProjectIconAsync(string projectId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.ProjectIcon, new ProjectRefMessage { ProjectId = projectId },
            RemoteJsonContext.Default.ProjectRefMessage, RemoteJsonContext.Default.ProjectIconMessage, cancellationToken);

    public async Task<IReadOnlyList<ItemMessage>> ListItemsAsync(string projectId, CancellationToken cancellationToken = default) =>
        (await CallAsync(RemoteMethods.ItemList, new ProjectRefMessage { ProjectId = projectId }, RemoteJsonContext.Default.ProjectRefMessage, RemoteJsonContext.Default.ItemListMessage, cancellationToken).ConfigureAwait(false)).Items;

    public Task<ItemMessage> CreateItemAsync(CreateItemMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.ItemCreate, request, RemoteJsonContext.Default.CreateItemMessage, RemoteJsonContext.Default.ItemMessage, cancellationToken);

    public Task RemoveItemAsync(string itemId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.ItemRemove, new ItemRefMessage { ItemId = itemId }, RemoteJsonContext.Default.ItemRefMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    /// <summary>Starts an item's program again on the host; a view attached to it sees its terminal cleared.</summary>
    public Task RestartItemAsync(string itemId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.SessionRestart, new ItemRefMessage { ItemId = itemId }, RemoteJsonContext.Default.ItemRefMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task RenameItemAsync(string itemId, string? title, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.ItemRename, new RenameItemMessage { ItemId = itemId, Title = title }, RemoteJsonContext.Default.RenameItemMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task<WorkspaceOptionsMessage> GetWorkspaceOptionsAsync(string projectId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.WorkspaceOptions, new ProjectRefMessage { ProjectId = projectId }, RemoteJsonContext.Default.ProjectRefMessage, RemoteJsonContext.Default.WorkspaceOptionsMessage, cancellationToken);

    /// <summary>Workspace options, after a <c>git fetch</c> on the host when <paramref name="fetch"/> (workspaces.v2).</summary>
    public Task<WorkspaceOptionsMessage> GetWorkspaceOptionsAsync(string projectId, bool fetch, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.WorkspaceOptions, new WorkspaceOptionsRequestMessage { ProjectId = projectId, Fetch = fetch }, RemoteJsonContext.Default.WorkspaceOptionsRequestMessage, RemoteJsonContext.Default.WorkspaceOptionsMessage, cancellationToken);

    public Task<RemoveWorkspaceResultMessage> RemoveWorkspaceAsync(RemoveWorkspaceMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.WorkspaceRemove, request, RemoteJsonContext.Default.RemoveWorkspaceMessage, RemoteJsonContext.Default.RemoveWorkspaceResultMessage, cancellationToken);

    public Task<WorkspaceStatusMessage> GetWorkspaceStatusAsync(string projectId, string workspaceId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.WorkspaceStatus, new WorkspaceRefMessage { ProjectId = projectId, WorkspaceId = workspaceId }, RemoteJsonContext.Default.WorkspaceRefMessage, RemoteJsonContext.Default.WorkspaceStatusMessage, cancellationToken);

    /// <summary>Has the host clone a repository with its own credentials and add it as a project (workspaces.v2).</summary>
    public Task<ProjectMessage> CloneRepositoryAsync(RepoCloneMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.RepoClone, request, RemoteJsonContext.Default.RepoCloneMessage, RemoteJsonContext.Default.ProjectMessage, cancellationToken);

    /// <summary>The branch and tag tips of a project's repository on the host (workspaces.v2).</summary>
    public async Task<IReadOnlyList<RepoRefMessage>> GetRepositoryRefsAsync(string projectId, CancellationToken cancellationToken = default) =>
        (await CallAsync(RemoteMethods.RepoHaveRefs, new RepoRefsRequestMessage { ProjectId = projectId },
            RemoteJsonContext.Default.RepoRefsRequestMessage, RemoteJsonContext.Default.RepoRefsMessage, cancellationToken).ConfigureAwait(false)).Refs;

    /// <summary>
    /// Streams the git bundle at <paramref name="bundlePath"/> to the host and returns its upload id, for
    /// <see cref="ImportBundleAsync"/> on this connection (workspaces.v2, which implies the binary stream).
    /// </summary>
    public async Task<string> UploadBundleAsync(string bundlePath, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        await using var file = new FileStream(bundlePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var size = file.Length;
        if (size > RemoteMethods.BundleMaxBytes) throw new InvalidDataException($"The bundle has {size} bytes, more than the {RemoteMethods.BundleMaxBytes} bytes allowed.");
        var channel = AllocateStreamChannel();
        var window = new ClientStreamWindow();
        _streamWindows[channel] = window;
        try
        {
            await CallAsync(RemoteMethods.RepoBundleStream, new RepoBundleStreamMessage { Channel = channel, Size = size },
                RemoteJsonContext.Default.RepoBundleStreamMessage, RemoteJsonContext.Default.Nothing, cancellationToken).ConfigureAwait(false);
            var chunkSize = Math.Clamp(_connection.MaxChunkBytes, 16 * 1024, RemoteMethods.FilePieceBytes);
            var buffer = new byte[chunkSize];
            long offset = 0;
            while (offset < size)
            {
                var read = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(chunkSize, size - offset)), cancellationToken).ConfigureAwait(false);
                if (read == 0) throw new IOException("The bundle file ended early.");
                await window.WaitForCreditAsync((ulong)offset, read, cancellationToken).ConfigureAwait(false);
                await _connection.SendDataAsync(FrameType.StreamData, channel, buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                offset += read;
                progress?.Report((double)offset / size);
            }
            await _connection.SendDataAsync(FrameType.StreamEnd, channel, new byte[] { 0 }, cancellationToken).ConfigureAwait(false);
            if (size == 0) progress?.Report(1);
            var answer = await CallAsync(RemoteMethods.RepoBundleFinish, new ChannelMessage { Channel = channel },
                RemoteJsonContext.Default.ChannelMessage, RemoteJsonContext.Default.RepoBundleUploadedMessage, cancellationToken).ConfigureAwait(false);
            return answer.UploadId is { Length: > 0 } id ? id : throw new RemoteException(RemoteProtocol.InternalError, "The host did not name the bundle it received.");
        }
        finally
        {
            _streamWindows.TryRemove(channel, out _);
        }
    }

    /// <summary>Fetches an uploaded bundle into a project of the host, or clones a new project from it (workspaces.v2).</summary>
    public Task<RepoImportResultMessage> ImportBundleAsync(RepoImportBundleMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.RepoImportBundle, request, RemoteJsonContext.Default.RepoImportBundleMessage, RemoteJsonContext.Default.RepoImportResultMessage, cancellationToken);

    /// <summary>Has the host bundle a branch workspace's commits this computer lacks (workspaces.v2).</summary>
    public Task<WorkspaceExportMessage> ExportWorkspaceAsync(WorkspaceExportRequestMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.WorkspaceExport, request, RemoteJsonContext.Default.WorkspaceExportRequestMessage, RemoteJsonContext.Default.WorkspaceExportMessage, cancellationToken);

    /// <summary>Streams a bundle made by <see cref="ExportWorkspaceAsync"/> into <paramref name="destination"/>; it can be read once.</summary>
    public async Task<long> DownloadBundleAsync(string uploadId, Stream destination, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var reader = new ClientStreamReader(this);
        var channel = AllocateStreamChannel();
        _streamReaders[channel] = reader;
        try
        {
            var ready = await CallAsync(RemoteMethods.RepoBundleRead, new RepoBundleReadMessage { UploadId = uploadId, Channel = channel },
                RemoteJsonContext.Default.RepoBundleReadMessage, RemoteJsonContext.Default.ReadStreamReadyMessage, cancellationToken).ConfigureAwait(false);
            return await reader.CopyToAsync(channel, destination, ready.Size, RemoteMethods.BundleMaxBytes, progress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _streamReaders.TryRemove(channel, out _);
        }
    }

    public Task<WorkspaceMessage> CreateWorkspaceAsync(CreateWorkspaceMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.WorkspaceCreate, request, RemoteJsonContext.Default.CreateWorkspaceMessage, RemoteJsonContext.Default.WorkspaceMessage, cancellationToken);

    public Task<IReadOnlyList<AgentMessage>> ListAgentsAsync(CancellationToken cancellationToken = default) =>
        ListAgentsAsync(rescan: false, cancellationToken);

    /// <summary>Lists the agents installed and enabled on the host; when <paramref name="rescan"/> is true, asks the host to re-scan before replying.</summary>
    public async Task<IReadOnlyList<AgentMessage>> ListAgentsAsync(bool rescan, CancellationToken cancellationToken = default) =>
        (await CallAsync(
            RemoteMethods.AgentCatalog,
            new AgentCatalogRequestMessage { Rescan = rescan },
            RemoteJsonContext.Default.AgentCatalogRequestMessage,
            RemoteJsonContext.Default.AgentListMessage,
            cancellationToken).ConfigureAwait(false)).Agents;

    // ---- Bots (BotMessages.cs) ----

    public async Task<IReadOnlyList<BotMessage>> ListBotsAsync(CancellationToken cancellationToken = default) =>
        (await CallAsync(RemoteMethods.BotList, new Nothing(), RemoteJsonContext.Default.Nothing, RemoteJsonContext.Default.BotListMessage, cancellationToken).ConfigureAwait(false)).Bots;

    public Task<BotMessage> CreateBotAsync(CreateBotMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotCreate, request, RemoteJsonContext.Default.CreateBotMessage, RemoteJsonContext.Default.BotMessage, cancellationToken);

    public Task<BotMessage> ImportBotAsync(string shareLink, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotImport, new ImportBotMessage { ShareLink = shareLink }, RemoteJsonContext.Default.ImportBotMessage, RemoteJsonContext.Default.BotMessage, cancellationToken);

    public Task<BotDefaultModelsMessage> ListBotDefaultModelsAsync(BotDefaultModelsRequest request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotDefaultModels, request, RemoteJsonContext.Default.BotDefaultModelsRequest, RemoteJsonContext.Default.BotDefaultModelsMessage, cancellationToken);

    public Task<BotMessage> UpdateBotAsync(UpdateBotMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotUpdate, request, RemoteJsonContext.Default.UpdateBotMessage, RemoteJsonContext.Default.BotMessage, cancellationToken);

    public Task DeleteBotAsync(string botId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotDelete, new BotRefMessage { BotId = botId }, RemoteJsonContext.Default.BotRefMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task<BotChatMessage> CreateBotChatAsync(CreateBotChatMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotChatCreate, request, RemoteJsonContext.Default.CreateBotChatMessage, RemoteJsonContext.Default.BotChatMessage, cancellationToken);

    public Task<BotChatMessage> OpenBotChatAsync(string botId, string chatId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotChatOpen, new BotChatRefMessage { BotId = botId, ChatId = chatId }, RemoteJsonContext.Default.BotChatRefMessage, RemoteJsonContext.Default.BotChatMessage, cancellationToken);

    public Task CloseBotChatAsync(string botId, string chatId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotChatClose, new BotChatRefMessage { BotId = botId, ChatId = chatId }, RemoteJsonContext.Default.BotChatRefMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task RenameBotChatAsync(string botId, string chatId, string? title, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotChatRename, new RenameBotChatMessage { BotId = botId, ChatId = chatId, Title = title }, RemoteJsonContext.Default.RenameBotChatMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task DeleteBotChatAsync(string botId, string chatId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotChatDelete, new BotChatRefMessage { BotId = botId, ChatId = chatId }, RemoteJsonContext.Default.BotChatRefMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task ResolveBotItemAsync(string botId, string itemId, string? chosenOption, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotItemResolve, new ResolveBotItemMessage { BotId = botId, ItemId = itemId, ChosenOption = chosenOption }, RemoteJsonContext.Default.ResolveBotItemMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task ToggleBotConnectorAsync(string botId, string connectorId, bool enabled, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotConnectorToggle, new ToggleBotConnectorMessage { BotId = botId, ConnectorId = connectorId, Enabled = enabled }, RemoteJsonContext.Default.ToggleBotConnectorMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task<BotMessage> ConfigureBotConnectorAsync(ConfigureBotConnectorMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotConnectorConfigure, request, RemoteJsonContext.Default.ConfigureBotConnectorMessage, RemoteJsonContext.Default.BotMessage, cancellationToken);

    // ---- Bot Groups (BotGroupMessages.cs) ----

    public async Task<IReadOnlyList<BotGroupMessageDto>> ListBotGroupsAsync(CancellationToken cancellationToken = default) =>
        (await CallAsync(RemoteMethods.BotGroupList, new Nothing(), RemoteJsonContext.Default.Nothing, RemoteJsonContext.Default.BotGroupListMessage, cancellationToken).ConfigureAwait(false)).Groups;

    public Task<BotGroupMessageDto> CreateBotGroupAsync(CreateBotGroupMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotGroupCreate, request, RemoteJsonContext.Default.CreateBotGroupMessage, RemoteJsonContext.Default.BotGroupMessageDto, cancellationToken);

    public Task<BotGroupMessageDto> UpdateBotGroupAsync(UpdateBotGroupMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotGroupUpdate, request, RemoteJsonContext.Default.UpdateBotGroupMessage, RemoteJsonContext.Default.BotGroupMessageDto, cancellationToken);

    public Task DeleteBotGroupAsync(string groupId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotGroupDelete, new BotGroupRefMessage { GroupId = groupId }, RemoteJsonContext.Default.BotGroupRefMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task<BotGroupRoomSnapshotMessage> ReadBotGroupRoomAsync(BotGroupRoomReadRequestMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotGroupRead, request, RemoteJsonContext.Default.BotGroupRoomReadRequestMessage, RemoteJsonContext.Default.BotGroupRoomSnapshotMessage, cancellationToken);

    public Task<BotGroupEntryDto> SendBotGroupMessageAsync(BotGroupSendMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotGroupSend, request, RemoteJsonContext.Default.BotGroupSendMessage, RemoteJsonContext.Default.BotGroupEntryDto, cancellationToken);

    public Task StopBotGroupAsync(BotGroupStopMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotGroupStop, request, RemoteJsonContext.Default.BotGroupStopMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task ContinueBotGroupHandoffAsync(BotGroupContinueHandoffMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotGroupContinueHandoff, request, RemoteJsonContext.Default.BotGroupContinueHandoffMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task<BotGroupThreadDto> CreateBotGroupThreadAsync(string groupId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotGroupThreadCreate, new BotGroupRefMessage { GroupId = groupId }, RemoteJsonContext.Default.BotGroupRefMessage, RemoteJsonContext.Default.BotGroupThreadDto, cancellationToken);

    public Task RespondBotGroupApprovalAsync(BotGroupApprovalRespondMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.BotGroupApprovalRespond, request, RemoteJsonContext.Default.BotGroupApprovalRespondMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    // ---- GUI conversations (AcpMessages.cs) ----

    /// <summary>An attached GUI conversation changed. Raised on the receiving thread.</summary>
    public event Action<AcpUpdateMessage>? AcpUpdated;

    /// <summary>Starts receiving <see cref="AcpUpdated"/> for a GUI conversation; returns how it is now.</summary>
    public Task<AcpSnapshotMessage> AttachConversationAsync(string itemId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.AcpAttach, new AcpRefMessage { ItemId = itemId }, RemoteJsonContext.Default.AcpRefMessage, RemoteJsonContext.Default.AcpSnapshotMessage, cancellationToken);

    public Task DetachConversationAsync(string itemId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.AcpDetach, new AcpRefMessage { ItemId = itemId }, RemoteJsonContext.Default.AcpRefMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task SendPromptAsync(string itemId, string text, IReadOnlyList<string>? attachments = null, CancellationToken cancellationToken = default) =>
        SendPromptAsync(itemId, text, attachments, mentions: null, immediate: false, cancellationToken);

    /// <summary>Sends a prompt with inline @mentions (<see cref="RemoteMethods.CapabilityAcpMentions"/>).</summary>
    public Task SendPromptAsync(string itemId, string text, IReadOnlyList<string>? attachments, IReadOnlyList<AcpMentionMessage>? mentions,
        CancellationToken cancellationToken = default) =>
        SendPromptAsync(itemId, text, attachments, mentions, immediate: false, cancellationToken);

    /// <summary>Sends a prompt with optional inline @mentions and immediate-interrupt delivery.</summary>
    public Task SendPromptAsync(string itemId, string text, IReadOnlyList<string>? attachments, IReadOnlyList<AcpMentionMessage>? mentions,
        bool immediate, CancellationToken cancellationToken = default) =>
        SendPromptAsync(itemId, text, attachments, mentions, immediate, collabDeliveryId: null, cancellationToken);

    /// <summary>Sends a prompt with optional inline @mentions, immediate-interrupt delivery, and collaboration delivery identity.</summary>
    public Task SendPromptAsync(string itemId, string text, IReadOnlyList<string>? attachments, IReadOnlyList<AcpMentionMessage>? mentions,
        bool immediate, string? collabDeliveryId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.AcpPrompt, new AcpPromptMessage
        {
            ItemId = itemId,
            Text = text,
            Attachments = attachments is { Count: > 0 } ? [.. attachments] : null,
            Mentions = mentions is { Count: > 0 } ? [.. mentions] : null,
            Immediate = immediate,
            CollabDeliveryId = string.IsNullOrWhiteSpace(collabDeliveryId) ? null : collabDeliveryId,
        }, RemoteJsonContext.Default.AcpPromptMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    /// <summary>Sessions and agents a prompt of the conversation may @-mention (<see cref="RemoteMethods.CapabilityAcpMentions"/>).</summary>
    public Task<AcpMentionTargetsMessage> ListMentionTargetsAsync(string itemId, string query, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.AcpMentionTargets, new AcpMentionTargetsRequestMessage { ItemId = itemId, Query = query },
            RemoteJsonContext.Default.AcpMentionTargetsRequestMessage, RemoteJsonContext.Default.AcpMentionTargetsMessage, cancellationToken);

    public Task CancelTurnAsync(string itemId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.AcpCancel, new AcpCancelMessage { ItemId = itemId }, RemoteJsonContext.Default.AcpCancelMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    /// <summary>
    /// Cancels a matching queued prompt or active turn on <paramref name="itemId"/> on hosts supporting
    /// <see cref="RemoteMethods.CapabilityAcpCollabCancel"/>.
    /// </summary>
    public Task CancelTurnAsync(
        string itemId,
        string? collabThreadId,
        string? collabTaskId,
        string? collabDeliveryId,
        CancellationToken cancellationToken = default) =>
        CallAsync(
            RemoteMethods.AcpCancel,
            new AcpCancelMessage
            {
                ItemId = itemId,
                CollabThreadId = string.IsNullOrWhiteSpace(collabThreadId) ? null : collabThreadId,
                CollabTaskId = string.IsNullOrWhiteSpace(collabTaskId) ? null : collabTaskId,
                CollabDeliveryId = string.IsNullOrWhiteSpace(collabDeliveryId) ? null : collabDeliveryId,
            },
            RemoteJsonContext.Default.AcpCancelMessage,
            RemoteJsonContext.Default.Nothing,
            cancellationToken);

    public Task RespondAsync(AcpRespondMessage answer, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.AcpRespond, answer, RemoteJsonContext.Default.AcpRespondMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task SetConversationOptionAsync(string itemId, string kind, string value, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.AcpSetOption, new AcpSetOptionMessage { ItemId = itemId, Kind = kind, Value = value },
            RemoteJsonContext.Default.AcpSetOptionMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    /// <summary>Manages queued follow-up prompts on the host (send now, move up/down, remove, or clear).</summary>
    public Task ManageQueueAsync(string itemId, string action, string? promptId = null, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.AcpQueueAction, new AcpQueueActionMessage { ItemId = itemId, Action = action, PromptId = promptId },
            RemoteJsonContext.Default.AcpQueueActionMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    // ---- files of the host's projects ----

    public async Task<string> ResolveAsync(string path, CancellationToken cancellationToken = default) =>
        (await CallAsync(RemoteMethods.FsResolve, new PathMessage { Path = path }, RemoteJsonContext.Default.PathMessage, RemoteJsonContext.Default.ResolvedMessage, cancellationToken).ConfigureAwait(false)).Path;

    public async Task<IReadOnlyList<FileEntryMessage>> ListFolderAsync(string directory, CancellationToken cancellationToken = default) =>
        (await CallAsync(RemoteMethods.FsList, new PathMessage { Path = directory }, RemoteJsonContext.Default.PathMessage, RemoteJsonContext.Default.FileListMessage, cancellationToken).ConfigureAwait(false)).Entries;

    public async Task<bool> ExistsAsync(string path, CancellationToken cancellationToken = default) =>
        (await CallAsync(RemoteMethods.FsExists, new PathMessage { Path = path }, RemoteJsonContext.Default.PathMessage, RemoteJsonContext.Default.ExistsMessage, cancellationToken).ConfigureAwait(false)).Exists;

    /// <summary>The whole file, read piece by piece (or as a binary stream when <see cref="SupportsFileStream"/>). Throws <see cref="InvalidDataException"/> when it has more than <paramref name="maxBytes"/> (nothing more is read then).</summary>
    public async Task<byte[]> ReadFileAsync(string path, long maxBytes, CancellationToken cancellationToken = default)
    {
        using var content = new MemoryStream();
        await DownloadFileAsync(path, content, maxBytes, progress: null, cancellationToken).ConfigureAwait(false);
        return content.ToArray();
    }

    /// <summary>
    /// Streams a remote file directly into <paramref name="destination"/> piece by piece (or as a pipelined binary stream
    /// when <see cref="SupportsFileStream"/>), reporting transfer progress from 0 to 1. Throws <see cref="InvalidDataException"/>
    /// (with <c>Data["size"]</c> set) when the file is larger than <paramref name="maxBytes"/>.
    /// </summary>
    public async Task<long> DownloadFileAsync(string path, Stream destination, long maxBytes, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (SupportsFileStream)
        {
            return await DownloadFileStreamAsync(path, destination, maxBytes, progress, cancellationToken).ConfigureAwait(false);
        }
        long written = 0;
        while (true)
        {
            var piece = await CallAsync(RemoteMethods.FsRead, new ReadFileMessage { Path = path, Offset = written, Length = RemoteMethods.FilePieceBytes },
                RemoteJsonContext.Default.ReadFileMessage, RemoteJsonContext.Default.FilePieceMessage, cancellationToken).ConfigureAwait(false);
            if (piece.Size > maxBytes) throw new InvalidDataException($"{piece.Size} bytes is more than the {maxBytes} bytes that are copied.") { Data = { ["size"] = piece.Size } };
            var bytes = Convert.FromBase64String(piece.Data);
            if (bytes.Length > 0)
            {
                if (written + bytes.Length > maxBytes) throw new InvalidDataException($"{written + bytes.Length} bytes is more than the {maxBytes} bytes that are copied.") { Data = { ["size"] = written + bytes.Length } };
                await destination.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                written += bytes.Length;
            }
            progress?.Report(piece.Size <= 0 ? 1 : Math.Clamp((double)written / piece.Size, 0, 1));
            if (bytes.Length == 0 || written >= piece.Size) return written;
        }
    }

    private async Task<long> DownloadFileStreamAsync(string path, Stream destination, long maxBytes, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var reader = new ClientStreamReader(this);
        var channel = AllocateStreamChannel();
        _streamReaders[channel] = reader;
        try
        {
            var ready = await CallAsync(RemoteMethods.FsReadStream, new ReadStreamMessage { Path = path, Channel = channel, MaxBytes = maxBytes },
                RemoteJsonContext.Default.ReadStreamMessage, RemoteJsonContext.Default.ReadStreamReadyMessage, cancellationToken).ConfigureAwait(false);
            if (ready.Size > maxBytes)
            {
                throw new InvalidDataException($"{ready.Size} bytes is more than the {maxBytes} bytes that are copied.") { Data = { ["size"] = ready.Size } };
            }
            return await reader.CopyToAsync(channel, destination, ready.Size, maxBytes, progress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _streamReaders.TryRemove(channel, out _);
        }
    }

    /// <summary>Replaces a file's content, piece by piece (or via a pipelined binary stream when <see cref="SupportsFileStream"/>); the host swaps the file in when the last piece arrived.</summary>
    public async Task WriteFileAsync(string path, byte[] bytes, CancellationToken cancellationToken = default)
    {
        if (SupportsFileStream)
        {
            await WriteFileStreamAsync(path, bytes, cancellationToken).ConfigureAwait(false);
            return;
        }
        var upload = Guid.NewGuid().ToString("N");
        var offset = 0;
        do
        {
            var length = Math.Min(RemoteMethods.FilePieceBytes, bytes.Length - offset);
            var last = offset + length >= bytes.Length;
            await CallAsync(RemoteMethods.FsWrite, new WriteFileMessage { Path = path, Upload = upload, Data = Convert.ToBase64String(bytes, offset, length), Last = last },
                RemoteJsonContext.Default.WriteFileMessage, RemoteJsonContext.Default.Nothing, cancellationToken).ConfigureAwait(false);
            offset += length;
        }
        while (offset < bytes.Length);
    }

    private async Task WriteFileStreamAsync(string path, byte[] bytes, CancellationToken cancellationToken)
    {
        var channel = AllocateStreamChannel();
        var window = new ClientStreamWindow();
        _streamWindows[channel] = window;
        try
        {
            await CallAsync(RemoteMethods.FsWriteStream, new WriteStreamMessage { Path = path, Channel = channel, Size = bytes.Length },
                RemoteJsonContext.Default.WriteStreamMessage, RemoteJsonContext.Default.Nothing, cancellationToken).ConfigureAwait(false);
            await PumpStreamDataAsync(channel, bytes, window, progress: null, cancellationToken).ConfigureAwait(false);
            await CallAsync(RemoteMethods.FsWriteFinish, new ChannelMessage { Channel = channel },
                RemoteJsonContext.Default.ChannelMessage, RemoteJsonContext.Default.Nothing, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _streamWindows.TryRemove(channel, out _);
        }
    }

    /// <summary>
    /// Hands the host a picture for a session, piece by piece, and returns where the host keeps it (its own temporary
    /// folder). <paramref name="progress"/> hears the share sent so far, from 0 to 1, after every piece.
    /// </summary>
    public async Task<string> UploadAsync(string itemId, string name, byte[] bytes, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        if (bytes.Length > RemoteMethods.UploadMaxBytes) throw new InvalidDataException($"{bytes.Length} bytes is more than the {RemoteMethods.UploadMaxBytes} bytes a picture may have.");
        if (SupportsFileStream)
        {
            return await UploadStreamAsync(itemId, name, bytes, progress, cancellationToken).ConfigureAwait(false);
        }
        var upload = Guid.NewGuid().ToString("N");
        var offset = 0;
        while (true)
        {
            var length = Math.Min(RemoteMethods.FilePieceBytes, bytes.Length - offset);
            var last = offset + length >= bytes.Length;
            var answer = await CallAsync(RemoteMethods.FsUpload,
                new UploadMessage { ItemId = itemId, Upload = upload, Name = name, Data = Convert.ToBase64String(bytes, offset, length), Last = last },
                RemoteJsonContext.Default.UploadMessage, RemoteJsonContext.Default.UploadedMessage, cancellationToken).ConfigureAwait(false);
            offset += length;
            progress?.Report(bytes.Length == 0 ? 1 : (double)offset / bytes.Length);
            if (last) return answer.Path is { Length: > 0 } path ? path : throw new RemoteException(RemoteProtocol.InternalError, "The host did not say where it kept the picture.");
        }
    }

    private async Task<string> UploadStreamAsync(string itemId, string name, byte[] bytes, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var channel = AllocateStreamChannel();
        var window = new ClientStreamWindow();
        _streamWindows[channel] = window;
        try
        {
            await CallAsync(RemoteMethods.FsUploadStream, new UploadStreamMessage { ItemId = itemId, Name = name, Channel = channel, Size = bytes.Length },
                RemoteJsonContext.Default.UploadStreamMessage, RemoteJsonContext.Default.Nothing, cancellationToken).ConfigureAwait(false);
            await PumpStreamDataAsync(channel, bytes, window, progress, cancellationToken).ConfigureAwait(false);
            var answer = await CallAsync(RemoteMethods.FsUploadFinish, new ChannelMessage { Channel = channel },
                RemoteJsonContext.Default.ChannelMessage, RemoteJsonContext.Default.UploadedMessage, cancellationToken).ConfigureAwait(false);
            return answer.Path is { Length: > 0 } path ? path : throw new RemoteException(RemoteProtocol.InternalError, "The host did not say where it kept the picture.");
        }
        finally
        {
            _streamWindows.TryRemove(channel, out _);
        }
    }

    private async Task PumpStreamDataAsync(uint channel, byte[] bytes, ClientStreamWindow window, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (bytes.Length == 0)
        {
            await _connection.SendDataAsync(FrameType.StreamEnd, channel, new byte[] { 0 }, cancellationToken).ConfigureAwait(false);
            progress?.Report(1);
            return;
        }
        var chunkSize = Math.Clamp(_connection.MaxChunkBytes, 16 * 1024, RemoteMethods.FilePieceBytes);
        var offset = 0;
        var nextReportAt = Math.Min(RemoteMethods.FilePieceBytes, bytes.Length);
        while (offset < bytes.Length)
        {
            var length = Math.Min(chunkSize, bytes.Length - offset);
            await window.WaitForCreditAsync((ulong)offset, length, cancellationToken).ConfigureAwait(false);
            await _connection.SendDataAsync(FrameType.StreamData, channel, bytes.AsMemory(offset, length), cancellationToken).ConfigureAwait(false);
            offset += length;
            if (progress is not null && (offset >= nextReportAt || offset == bytes.Length))
            {
                var reported = Math.Min(nextReportAt, bytes.Length);
                progress.Report((double)reported / bytes.Length);
                nextReportAt += RemoteMethods.FilePieceBytes;
            }
        }
        await _connection.SendDataAsync(FrameType.StreamEnd, channel, new byte[] { 0 }, cancellationToken).ConfigureAwait(false);
    }

    private uint AllocateStreamChannel()
    {
        while (true)
        {
            var channel = (uint)Interlocked.Increment(ref _nextChannel);
            if (channel != 0 && !_terminals.ContainsKey(channel) && !_streamReaders.ContainsKey(channel) && !_streamWindows.ContainsKey(channel))
            {
                return channel;
            }
        }
    }

    private sealed class ClientStreamReader(RemoteHostClient owner)
    {
        private readonly Channel<(FrameType Type, byte[] Payload)> _frames = Channel.CreateUnbounded<(FrameType, byte[])>(new UnboundedChannelOptions { SingleReader = true });

        public void OnFrame(FrameType type, ReadOnlyMemory<byte> payload) => _frames.Writer.TryWrite((type, payload.ToArray()));

        public void OnConnectionLost() => _frames.Writer.TryComplete(new IOException("The connection to the host was lost."));

        public async Task<long> CopyToAsync(uint channel, Stream destination, long expectedSize, long maxBytes, IProgress<double>? progress, CancellationToken cancellationToken)
        {
            ulong consumed = 0;
            ulong acknowledged = 0;
            var nextReportAt = Math.Min(RemoteMethods.FilePieceBytes, Math.Max(1, expectedSize));
            await foreach (var (type, payload) in _frames.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (type == FrameType.StreamData)
                {
                    if ((long)consumed + payload.Length > maxBytes)
                    {
                        throw new InvalidDataException($"{(long)consumed + payload.Length} bytes is more than the {maxBytes} bytes that are copied.")
                        {
                            Data = { ["size"] = (long)consumed + payload.Length },
                        };
                    }
                    await destination.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
                    consumed += (ulong)payload.Length;
                    if (progress is not null && expectedSize > 0 && ((long)consumed >= nextReportAt || (long)consumed >= expectedSize))
                    {
                        progress.Report(Math.Clamp((double)consumed / expectedSize, 0, 1));
                        nextReportAt = (long)consumed + RemoteMethods.FilePieceBytes;
                    }
                    if (consumed - acknowledged >= RemoteMethods.StreamAckEveryBytes)
                    {
                        acknowledged = consumed;
                        var win = new byte[8];
                        BinaryPrimitives.WriteUInt64LittleEndian(win, acknowledged);
                        await owner._connection.SendDataAsync(FrameType.StreamWindow, channel, (ReadOnlyMemory<byte>)win, cancellationToken).ConfigureAwait(false);
                    }
                }
                else if (type == FrameType.StreamEnd)
                {
                    if (payload.Length > 0 && payload[0] != 0) throw new IOException("The host aborted the file stream.");
                    progress?.Report(1);
                    return (long)consumed;
                }
            }
            throw new IOException("The connection ended before the file stream completed.");
        }
    }

    private sealed class ClientStreamWindow
    {
        private readonly object _gate = new();
        private ulong _acknowledged;
        private TaskCompletionSource? _waiter;
        private bool _aborted;

        public void Advance(ulong acknowledged)
        {
            TaskCompletionSource? wake = null;
            lock (_gate)
            {
                if (acknowledged > _acknowledged)
                {
                    _acknowledged = acknowledged;
                    wake = _waiter;
                    _waiter = null;
                }
            }
            wake?.TrySetResult();
        }

        public void Abort()
        {
            TaskCompletionSource? wake;
            lock (_gate)
            {
                _aborted = true;
                wake = _waiter;
                _waiter = null;
            }
            wake?.TrySetException(new IOException("The connection to the host was lost."));
        }

        public async ValueTask WaitForCreditAsync(ulong sentSoFar, int nextBytes, CancellationToken cancellationToken)
        {
            while (true)
            {
                Task wait;
                lock (_gate)
                {
                    if (_aborted) throw new IOException("The connection to the host was lost.");
                    if (sentSoFar + (ulong)nextBytes - _acknowledged <= RemoteMethods.StreamWindowBytes) return;
                    _waiter ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    wait = _waiter.Task;
                }
                await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public Task CreateFileAsync(string path, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.FsCreateFile, new PathMessage { Path = path }, RemoteJsonContext.Default.PathMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.FsCreateDirectory, new PathMessage { Path = path }, RemoteJsonContext.Default.PathMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task RenameAsync(string path, string newPath, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.FsRename, new MoveMessage { Path = path, NewPath = newPath }, RemoteJsonContext.Default.MoveMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task DeleteAsync(string path, bool isDirectory, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.FsDelete, new DeleteMessage { Path = path, IsDirectory = isDirectory }, RemoteJsonContext.Default.DeleteMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    /// <summary>Asks the host to report changes under a folder (<see cref="FolderChanged"/>) from now on.</summary>
    public Task WatchFolderAsync(string folder, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.FsWatch, new PathMessage { Path = folder }, RemoteJsonContext.Default.PathMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    public Task UnwatchFolderAsync(string folder, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.FsUnwatch, new PathMessage { Path = folder }, RemoteJsonContext.Default.PathMessage, RemoteJsonContext.Default.Nothing, cancellationToken);

    /// <summary>Lists folders (directories only) anywhere on the host for choosing a project folder.</summary>
    public Task<BrowseFolderResultMessage> BrowseFolderAsync(string? path = null, bool listRoots = false, bool fallbackToParent = false, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.FsBrowse, new BrowseFolderMessage { Path = path, ListRoots = listRoots, FallbackToParent = fallbackToParent },
            RemoteJsonContext.Default.BrowseFolderMessage, RemoteJsonContext.Default.BrowseFolderResultMessage, cancellationToken);

    /// <summary>Creates a new empty folder under <paramref name="parentPath"/> on the host and returns its full path.</summary>
    public async Task<string> BrowseCreateDirectoryAsync(string parentPath, string name, CancellationToken cancellationToken = default) =>
        (await CallAsync(RemoteMethods.FsBrowseCreateDirectory, new CreateBrowseFolderMessage { ParentPath = parentPath, Name = name },
            RemoteJsonContext.Default.CreateBrowseFolderMessage, RemoteJsonContext.Default.ResolvedMessage, cancellationToken).ConfigureAwait(false)).Path;

    /// <summary>A call of the host's git service; arguments and result are JSON the two apps agree on.</summary>
    public async Task<string> GitAsync(string method, string arguments, CancellationToken cancellationToken = default) =>
        (await CallAsync(RemoteMethods.GitCall, new CallMessage { Method = method, Arguments = arguments }, RemoteJsonContext.Default.CallMessage, RemoteJsonContext.Default.CallResultMessage, cancellationToken).ConfigureAwait(false)).Result;

    /// <summary>Collects a CPU/memory/disk/network/process telemetry snapshot from this remote host.</summary>
    public Task<SystemMetricsSnapshotMessage> GetSystemMetricsAsync(SystemMetricsRequestMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.SystemMetrics, request, RemoteJsonContext.Default.SystemMetricsRequestMessage, RemoteJsonContext.Default.SystemMetricsSnapshotMessage, cancellationToken);

    /// <summary>Sends a POSIX/termination signal to a process on this remote host.</summary>
    public async Task<bool> SignalProcessAsync(int pid, string signal, CancellationToken cancellationToken = default) =>
        (await CallAsync(RemoteMethods.SystemSignalProcess, new SignalProcessMessage { Pid = pid, Signal = signal }, RemoteJsonContext.Default.SignalProcessMessage, RemoteJsonContext.Default.SignalProcessResultMessage, cancellationToken).ConfigureAwait(false)).Ok;

    /// <summary>Runs an allowlisted executable on this remote host without a shell.</summary>
    public Task<RemoteProcessRunResultMessage> RunProcessAsync(RemoteProcessRunMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.ProcessRun, request, RemoteJsonContext.Default.RemoteProcessRunMessage, RemoteJsonContext.Default.RemoteProcessRunResultMessage, cancellationToken);

    // ---- Global ACP Inbox Approvals, Usage, SSH Tunnels & Remote Host Settings ----

    public async Task<IReadOnlyList<PendingApprovalMessage>> ListPendingApprovalsAsync(CancellationToken cancellationToken = default) =>
        (await CallAsync(RemoteMethods.AcpPendingApprovals, new Nothing(), RemoteJsonContext.Default.Nothing, RemoteJsonContext.Default.PendingApprovalListMessage, cancellationToken).ConfigureAwait(false)).Approvals;

    public Task<HostUsageSummaryMessage> GetUsageSummaryAsync(bool forceRefresh = false, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.UsageSummary, new UsageSummaryRequestMessage { ForceRefresh = forceRefresh }, RemoteJsonContext.Default.UsageSummaryRequestMessage, RemoteJsonContext.Default.HostUsageSummaryMessage, cancellationToken);

    public async Task<IReadOnlyList<SshHostMessage>> ListSshHostsAsync(CancellationToken cancellationToken = default) =>
        (await CallAsync(RemoteMethods.SshHostList, new Nothing(), RemoteJsonContext.Default.Nothing, RemoteJsonContext.Default.SshHostListMessage, cancellationToken).ConfigureAwait(false)).Hosts;

    public Task<SshHostTestResultMessage> TestSshHostAsync(string alias, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.SshHostTest, new SshHostTestRequestMessage { Alias = alias }, RemoteJsonContext.Default.SshHostTestRequestMessage, RemoteJsonContext.Default.SshHostTestResultMessage, cancellationToken);

    public async Task<IReadOnlyList<TunnelItemMessage>> ListTunnelsAsync(CancellationToken cancellationToken = default) =>
        (await CallAsync(RemoteMethods.TunnelList, new Nothing(), RemoteJsonContext.Default.Nothing, RemoteJsonContext.Default.TunnelListMessage, cancellationToken).ConfigureAwait(false)).Tunnels;

    public Task<TunnelItemMessage> CreateTunnelAsync(CreateTunnelMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.TunnelCreate, request, RemoteJsonContext.Default.CreateTunnelMessage, RemoteJsonContext.Default.TunnelItemMessage, cancellationToken);

    public Task<TunnelItemMessage> StartTunnelAsync(string projectId, string tunnelId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.TunnelStart, new TunnelRefMessage { ProjectId = projectId, TunnelId = tunnelId }, RemoteJsonContext.Default.TunnelRefMessage, RemoteJsonContext.Default.TunnelItemMessage, cancellationToken);

    public Task<TunnelItemMessage> StopTunnelAsync(string projectId, string tunnelId, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.TunnelStop, new TunnelRefMessage { ProjectId = projectId, TunnelId = tunnelId }, RemoteJsonContext.Default.TunnelRefMessage, RemoteJsonContext.Default.TunnelItemMessage, cancellationToken);

    public async Task DeleteTunnelAsync(string projectId, string tunnelId, CancellationToken cancellationToken = default) =>
        await CallAsync(RemoteMethods.TunnelDelete, new TunnelRefMessage { ProjectId = projectId, TunnelId = tunnelId }, RemoteJsonContext.Default.TunnelRefMessage, RemoteJsonContext.Default.Nothing, cancellationToken).ConfigureAwait(false);

    public Task<HostSettingsSnapshotMessage> GetHostSettingsAsync(CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.HostSettingsGet, new Nothing(), RemoteJsonContext.Default.Nothing, RemoteJsonContext.Default.HostSettingsSnapshotMessage, cancellationToken);

    public Task<HostSettingsSnapshotMessage> UpdateHostSettingsAsync(UpdateHostSettingsMessage request, CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.HostSettingsUpdate, request, RemoteJsonContext.Default.UpdateHostSettingsMessage, RemoteJsonContext.Default.HostSettingsSnapshotMessage, cancellationToken);

    public Task<CleanupRunResultMessage> RunWorkspaceCleanupAsync(CancellationToken cancellationToken = default) =>
        CallAsync(RemoteMethods.HostCleanupRun, new Nothing(), RemoteJsonContext.Default.Nothing, RemoteJsonContext.Default.CleanupRunResultMessage, cancellationToken);

    /// <summary>
    /// The terminal of an item on the host, as what a terminal control starts with. Each start attaches to the session
    /// (the launch spec is ignored: the host runs the program); a start after the program ended restarts it there.
    /// </summary>
    public ITerminalConnectionFactory OpenTerminal(string itemId) => new TerminalFactory(this, itemId, claimSize: true, null);

    /// <summary>
    /// A terminal of the host to look at without taking its size (a phone, design/12 §6.5): it is shown at the size it
    /// has, until this view claims the size, or someone types into it here.
    /// </summary>
    public RemoteTerminalView ViewTerminal(string itemId) => new(this, itemId);

    public ValueTask DisposeAsync() => _connection.DisposeAsync();

    internal Task<TResult> CallAsync<TParams, TResult>(string method, TParams parameters,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TParams> parametersType, System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResult> resultType,
        CancellationToken cancellationToken = default) =>
        _connection.RequestAsync(method, parameters, parametersType, resultType, cancellationToken);

    internal ValueTask SendDataAsync(FrameType type, uint channel, ReadOnlySpan<byte> payload) => _connection.SendDataAsync(type, channel, payload);

    internal uint Register(RemoteTerminalConnection terminal)
    {
        while (true)
        {
            var channel = (uint)Interlocked.Increment(ref _nextChannel);
            if (channel != 0 && _terminals.TryAdd(channel, terminal)) return channel;
        }
    }

    internal void Unregister(uint channel) => _terminals.TryRemove(channel, out _);

    internal sealed class TerminalFactory(RemoteHostClient client, string itemId, bool claimSize, Action<RemoteTerminalConnection>? started) : ITerminalConnectionFactory
    {
        private RemoteTerminalConnection? _last;

        public RemoteTerminalConnection? Last => _last;

        public ITerminalConnection Start(Core.Terminals.LaunchSpec spec, int columns, int rows)
        {
            // The previous connection saw the program end: starting again means running it again on the host.
            var restart = _last is { ProgramExited: true };
            var connection = _last = new RemoteTerminalConnection(client, itemId, columns, rows, restart, claimSize);
            started?.Invoke(connection);
            return connection;
        }
    }
}

/// <summary>
/// One device's view of a terminal on a host, which starts out only looking: the terminal keeps the size another view
/// gave it. <see cref="Factory"/> is what the terminal control is started with.
/// </summary>
public sealed class RemoteTerminalView
{
    private readonly RemoteHostClient.TerminalFactory _factory;

    internal RemoteTerminalView(RemoteHostClient client, string itemId) =>
        _factory = new RemoteHostClient.TerminalFactory(client, itemId, claimSize: false, connection => connection.SizeChanged += (columns, rows, owns) => SizeChanged?.Invoke(columns, rows, owns));

    public ITerminalConnectionFactory Factory => _factory;
    /// <summary>True while this view decides the terminal's size.</summary>
    public bool OwnsSize => _factory.Last?.OwnsSize ?? false;
    /// <summary>The terminal's size on the host, and whether this view decides it. Raised on a background thread.</summary>
    public event Action<int, int, bool>? SizeChanged;

    /// <summary>Makes this view decide the size. Nothing happens before the terminal control started.</summary>
    public Task ClaimSizeAsync(int columns, int rows) => _factory.Last?.ClaimSizeAsync(columns, rows) ?? Task.CompletedTask;

    /// <summary>Gives the size back to the view that had it before.</summary>
    public Task ReleaseSizeAsync() => _factory.Last?.ReleaseSizeAsync() ?? Task.CompletedTask;
}
