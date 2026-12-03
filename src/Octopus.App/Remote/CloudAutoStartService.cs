using Octopus.App.Common;
using Octopus.App.Services;
using Octopus.Core.Projects;
using Octopus.Remote.Client;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;
using Octopus.Storage;

namespace Octopus.App.Remote;

/// <summary>Host-level switch for <see cref="CloudAutoStartService"/> (disabled inside headless <c>octopus-host</c>).</summary>
public sealed class CloudAutoStartOptions
{
    public bool AutoStart { get; set; } = true;
}

/// <summary>
/// Coordinates Octopus Cloud machine lifecycle on the desktop client:
/// automatically provisions/wakes on launch or sign-in when <c>Remote.AutoStartCloud</c> is enabled,
/// tracks live machine state &amp; wake stages for the sidebar device switcher and settings page,
/// and performs zero-config account-trusted connection + initial workspace project import so users can
/// operate entirely on their Cloud machine without manual pairing.
/// </summary>
public sealed class CloudAutoStartService : IDisposable
{
    private readonly ISettingsStore _settings;
    private readonly RelayAccess _relay;
    private readonly CloudAutoStartOptions _options;
    private readonly RemoteClientRuntime? _remoteClient;
    private readonly RemoteProjects? _remoteProjects;
    private readonly IProjectService? _projects;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private CancellationTokenSource? _pollCts;
    private (string Url, string AccountId)? _startedFor;
    private CloudMachineInfo? _machine;
    private CloudWakeProgress? _wakeProgress;
    private DateTimeOffset _lastRefreshedAt;
    private bool _cloudEnabled;
    private bool _started;
    private bool _disposed;

    public CloudAutoStartService(
        ISettingsStore settings,
        RelayAccess relay,
        CloudAutoStartOptions? options = null,
        RemoteClientRuntime? remoteClient = null,
        RemoteProjects? remoteProjects = null,
        IProjectService? projects = null)
    {
        _settings = settings;
        _relay = relay;
        _options = options ?? new CloudAutoStartOptions();
        _remoteClient = remoteClient;
        _remoteProjects = remoteProjects;
        _projects = projects;
        _remoteProjects?.IsCloudHostCheck = IsCloudHost;
        if (_remoteClient is not null)
        {
            _remoteClient.CloudHostWaking += OnCloudHostWaking;
            _remoteClient.StateChanged += OnRemoteHostStateChanged;
        }
    }

    /// <summary>True when the signed-in relay server has Octopus Cloud enabled.</summary>
    public bool CloudEnabled => _cloudEnabled;

    /// <summary>Latest known snapshot of the account's primary Octopus Cloud machine, if any.</summary>
    public CloudMachineInfo? Machine => _machine;

    /// <summary>Live wake progress reported during tunnel negotiation for the cloud machine.</summary>
    public CloudWakeProgress? ActiveWakeProgress => _wakeProgress;

    /// <summary>Raised on any thread whenever <see cref="CloudEnabled"/>, <see cref="Machine"/>, or <see cref="ActiveWakeProgress"/> changes.</summary>
    public event Action? Changed;

    /// <summary>True when <paramref name="hostId"/> matches the account's known cloud machine device ID.</summary>
    public bool IsCloudHost(string? hostId) =>
        !string.IsNullOrWhiteSpace(hostId)
        && _machine is { DeviceId: { Length: > 0 } cloudDeviceId }
        && string.Equals(cloudDeviceId, hostId, StringComparison.Ordinal);

    /// <summary>Begins listening to <see cref="RelayAccess.Changed"/> and triggers an initial background check.</summary>
    public void Start()
    {
        if (_disposed || !_options.AutoStart || _started) return;
        _started = true;
        _relay.Changed += OnRelayChanged;
        _ = Task.Run(() => EnsureStartedAsync(_stop.Token));
    }

    /// <summary>
    /// Refreshes cloud availability and the account's cloud machine state from the relay without mutating it.
    /// </summary>
    public async Task<CloudMachineInfo?> RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return null;
        try
        {
            await _relay.LoadAsync().ConfigureAwait(false);
            if (_relay.Account is null)
            {
                UpdateSnapshot(enabled: false, machine: null);
                return null;
            }

            var list = await CallRelayAsync(ep => RelayCloudClient.ListMachinesAsync(ep, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (list is null || !list.Enabled)
            {
                UpdateSnapshot(enabled: false, machine: null);
                return null;
            }

            var machine = list.Machines.FirstOrDefault();
            _lastRefreshedAt = DateTimeOffset.UtcNow;
            UpdateSnapshot(enabled: true, machine: machine);
            ReconcileStaleCloudPeers(list.Machines);
            EnsureBackgroundPollingIfTransitioning(machine);
            if (machine is { State: "running", DeviceId.Length: > 0 })
            {
                _ = ConnectAndImportBestEffortAsync(machine.DeviceId);
            }
            return machine;
        }
        catch (Exception e) when (e is RelayException or IOException or OperationCanceledException)
        {
            return _machine;
        }
    }

    /// <summary>Refreshes cloud machine state in the background when the cached snapshot is older than <paramref name="minInterval"/>.</summary>
    public void RefreshIfStale(TimeSpan minInterval)
    {
        if (_disposed || _relay.Account is null) return;
        if (_lastRefreshedAt != default && DateTimeOffset.UtcNow - _lastRefreshedAt < minInterval) return;
        _lastRefreshedAt = DateTimeOffset.UtcNow;
        _ = Task.Run(() => RefreshAsync(_stop.Token));
    }

    /// <summary>
    /// Runs one auto-start check for the currently signed-in account. Exposed publicly for deterministic tests.
    /// Returns true when a provision or wake request was issued.
    /// </summary>
    public async Task<bool> EnsureStartedAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || !_options.AutoStart) return false;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed) return false;

            await _relay.LoadAsync().ConfigureAwait(false);
            if (_relay.Account is not { Id.Length: > 0 } account || RelayAccountClient.ParseUrl(_relay.Url) is not { } parsedUrl)
            {
                _startedFor = null;
                UpdateSnapshot(enabled: false, machine: null);
                return false;
            }

            var autoStartEnabled = _settings.Current.Remote.AutoStartCloud;
            var key = (parsedUrl.GetLeftPart(UriPartial.Authority), account.Id);
            if (_startedFor == key && autoStartEnabled) return false;

            var list = await CallRelayAsync(ep => RelayCloudClient.ListMachinesAsync(ep, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (list is null || !list.Enabled)
            {
                // Older or self-hosted relay without Octopus Cloud enabled: remember for this session and stay quiet.
                UpdateSnapshot(enabled: false, machine: null);
                if (autoStartEnabled) _startedFor = key;
                return false;
            }

            if (!autoStartEnabled)
            {
                // Respect the user's AutoStartCloud=false preference: still surface the cloud machine in UI,
                // and auto-connect if it is already running, without provisioning or waking automatically.
                var current = list.Machines.FirstOrDefault();
                _lastRefreshedAt = DateTimeOffset.UtcNow;
                UpdateSnapshot(enabled: true, machine: current);
                ReconcileStaleCloudPeers(list.Machines);
                EnsureBackgroundPollingIfTransitioning(current);
                if (current is { State: "running", DeviceId.Length: > 0 })
                {
                    _ = ConnectAndImportBestEffortAsync(current.DeviceId);
                }
                return false;
            }

            if (list.Machines.Count == 0)
            {
                ReconcileStaleCloudPeers(list.Machines);
                var created = await CallRelayAsync(ep => RelayCloudClient.CreateMachineAsync(ep, cancellationToken: cancellationToken), cancellationToken).ConfigureAwait(false);
                _lastRefreshedAt = DateTimeOffset.UtcNow;
                UpdateSnapshot(enabled: true, machine: created);
                EnsureBackgroundPollingIfTransitioning(created);
                _startedFor = key;
                return true;
            }

            var machine = list.Machines[0];
            _lastRefreshedAt = DateTimeOffset.UtcNow;
            UpdateSnapshot(enabled: true, machine: machine);
            ReconcileStaleCloudPeers(list.Machines);
            if (string.Equals(machine.State, "hibernated", StringComparison.OrdinalIgnoreCase))
            {
                var waking = await CallRelayAsync(ep => RelayCloudClient.StartMachineAsync(ep, machine.Id, cancellationToken), cancellationToken).ConfigureAwait(false);
                UpdateSnapshot(enabled: true, machine: waking);
                EnsureBackgroundPollingIfTransitioning(waking);
                _startedFor = key;
                return true;
            }

            EnsureBackgroundPollingIfTransitioning(machine);
            if (string.Equals(machine.State, "running", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(machine.DeviceId))
            {
                _ = ConnectAndImportBestEffortAsync(machine.DeviceId);
            }

            // Already running, provisioning, starting, or suspended: nothing to trigger.
            _startedFor = key;
            return false;
        }
        catch (Exception e) when (e is RelayException or IOException or OperationCanceledException)
        {
            // Best-effort prewarm: never disrupt app startup or sign-in on transient network/capacity errors.
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Wakes the specified cloud machine (if needed), polls until ready, and connects via account trust.</summary>
    public async Task<CloudMachineInfo?> WakeAndConnectAsync(string machineId, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(machineId)) return null;
        try
        {
            var started = await CallRelayAsync(ep => RelayCloudClient.StartMachineAsync(ep, machineId, cancellationToken), cancellationToken).ConfigureAwait(false);
            UpdateSnapshot(enabled: true, machine: started);
            if (started is { State: "running", DeviceId.Length: > 0 })
            {
                await ConnectAndImportBestEffortAsync(started.DeviceId, cancellationToken).ConfigureAwait(false);
                return started;
            }

            EnsureBackgroundPollingIfTransitioning(started);
            return started;
        }
        catch (Exception e) when (e is RelayException or IOException or OperationCanceledException)
        {
            return _machine;
        }
    }

    /// <summary>Provisions a new free cloud machine and polls until it comes online and auto-connects.</summary>
    public async Task<CloudMachineInfo?> ProvisionAndConnectAsync(string? name = null, CancellationToken cancellationToken = default)
    {
        if (_disposed) return null;
        var created = await CallRelayAsync(ep => RelayCloudClient.CreateMachineAsync(ep, name: name, cancellationToken: cancellationToken), cancellationToken).ConfigureAwait(false);
        UpdateSnapshot(enabled: true, machine: created);
        EnsureBackgroundPollingIfTransitioning(created);
        return created;
    }

    /// <summary>Updates the cached snapshot from another view model (e.g. AccountDevices settings actions).</summary>
    public void AcceptSnapshot(bool enabled, CloudMachineInfo? machine)
    {
        UpdateSnapshot(enabled, machine);
        EnsureBackgroundPollingIfTransitioning(machine);
        if (machine is { State: "running", DeviceId.Length: > 0 })
        {
            _ = ConnectAndImportBestEffortAsync(machine.DeviceId);
        }
    }

    /// <summary>Creates a short-lived private preview URL for a port listening inside the running cloud machine.</summary>
    public async Task<CloudPreviewInfo?> CreatePreviewAsync(int port, CancellationToken cancellationToken = default)
    {
        if (_disposed || _machine is not { Id.Length: > 0 } machine) return null;
        return await CallRelayAsync(ep => RelayCloudClient.CreatePreviewAsync(ep, machine.Id, port, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Ensures a cloud host is awake, account-trusted, connected, and its remote projects are imported.</summary>
    public async Task ConnectCloudHostAsync(string hostId, CancellationToken cancellationToken = default)
    {
        if (_disposed || _remoteClient is null || string.IsNullOrWhiteSpace(hostId)) return;
        if (_machine is { Id.Length: > 0, State: "hibernated" } m && string.Equals(m.DeviceId, hostId, StringComparison.Ordinal))
        {
            _ = await WakeAndConnectAsync(m.Id, cancellationToken).ConfigureAwait(false);
            return;
        }

        await ConnectAndImportBestEffortAsync(hostId, cancellationToken).ConfigureAwait(false);
    }

    private async Task ConnectAndImportBestEffortAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        if (_disposed || _remoteClient is null || string.IsNullOrWhiteSpace(deviceId)) return;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
            await _remoteClient.ConnectCloudAsync(deviceId, linked.Token).ConfigureAwait(false);
            if (_remoteProjects is not null)
            {
                await _remoteProjects.ImportHostProjectsAsync(deviceId, linked.Token).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Transient connection / handshake refusal (e.g., if user disabled cloudTrustAccountDevices):
            // the host remains visible and the user can connect with password or retry.
        }
    }

    private void EnsureBackgroundPollingIfTransitioning(CloudMachineInfo? machine)
    {
        if (machine is null || machine.State is not ("provisioning" or "starting" or "stopping"))
        {
            StopPolling();
            return;
        }

        if (_pollCts is not null) return;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        if (Interlocked.CompareExchange(ref _pollCts, cts, null) is not null)
        {
            cts.Dispose();
            return;
        }

        var machineId = machine.Id;
        _ = Task.Run(() => PollUntilSettledAsync(machineId, cts.Token));
    }

    private void StopPolling()
    {
        var cts = Interlocked.Exchange(ref _pollCts, null);
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        finally { cts.Dispose(); }
    }

    private async Task PollUntilSettledAsync(string machineId, CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(1500));
            for (var i = 0; i < 60 && await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false); i++)
            {
                var updated = await CallRelayAsync(ep => RelayCloudClient.GetMachineAsync(ep, machineId, cancellationToken), cancellationToken).ConfigureAwait(false);
                UpdateSnapshot(enabled: true, machine: updated);
                if (updated.State is not ("provisioning" or "starting" or "stopping"))
                {
                    if (string.Equals(updated.State, "running", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(updated.DeviceId))
                    {
                        _ = ConnectAndImportBestEffortAsync(updated.DeviceId);
                    }
                    break;
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or RelayException or IOException)
        {
        }
        finally
        {
            StopPolling();
        }
    }

    private async Task<T> CallRelayAsync<T>(Func<RelayEndpoint, Task<T>> call, CancellationToken cancellationToken)
    {
        var endpoint = await _relay.GetAsync(fresh: false, cancellationToken).ConfigureAwait(false)
            ?? throw new RelayException(RelayFailure.Unauthorized, "signed out");
        try
        {
            return await call(endpoint).ConfigureAwait(false);
        }
        catch (RelayException e) when (e.Failure == RelayFailure.Unauthorized)
        {
            endpoint = await _relay.GetAsync(fresh: true, cancellationToken).ConfigureAwait(false)
                ?? throw new RelayException(RelayFailure.Unauthorized, e.Message, e);
            return await call(endpoint).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Removes a retired Cloud host (after reset or deletion) from the local paired-hosts store and deletes its
    /// orphaned remote project references so it no longer lingers as an offline device in the sidebar switcher.
    /// </summary>
    public async Task CleanupRetiredCloudHostAsync(string? hostId, string? fallbackDeviceKey = null)
    {
        if (string.IsNullOrWhiteSpace(hostId)) return;
        var id = hostId.Trim();
        if (_remoteClient is not null)
        {
            try
            {
                await _remoteClient.RemoveHostAsync(id).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
        }
        if (_projects is not null)
        {
            UiContext.Run(() => _projects.RemoveRemoteHostProjects(id, fallbackDeviceKey));
        }
    }

    private void ReconcileStaleCloudPeers(IReadOnlyList<CloudMachineInfo> activeMachines)
    {
        if (_disposed || _remoteClient is null) return;
        var activeDeviceIds = activeMachines
            .Where(m => !string.IsNullOrWhiteSpace(m.DeviceId))
            .Select(m => m.DeviceId!)
            .ToHashSet(StringComparer.Ordinal);
        var fallbackDeviceKey = activeDeviceIds.FirstOrDefault() is { Length: > 0 } currentId
            ? DeviceKeys.Remote(currentId)
            : DeviceKeys.Local;

        // Cloud hosts are the only client-side peers recorded with PairedVia.Account. Any such peer that no longer
        // matches an active Cloud machine belongs to a reset or deleted container and can never connect again.
        var staleIds = _remoteClient.Hosts.Peers
            .Where(peer => string.Equals(peer.Via, PairedVia.Account, StringComparison.Ordinal) && !activeDeviceIds.Contains(peer.Id))
            .Select(peer => peer.Id)
            .ToList();
        foreach (var staleId in staleIds)
        {
            _ = CleanupRetiredCloudHostAsync(staleId, fallbackDeviceKey);
        }
    }

    private void UpdateSnapshot(bool enabled, CloudMachineInfo? machine)
    {
        var previousDeviceId = _machine?.DeviceId;
        _cloudEnabled = enabled;
        _machine = machine;
        if (machine is null || string.Equals(machine.State, "running", StringComparison.OrdinalIgnoreCase))
        {
            _wakeProgress = null;
        }
        if (enabled
            && !string.IsNullOrWhiteSpace(previousDeviceId)
            && !string.Equals(previousDeviceId, machine?.DeviceId, StringComparison.Ordinal))
        {
            var fallback = !string.IsNullOrWhiteSpace(machine?.DeviceId)
                ? DeviceKeys.Remote(machine!.DeviceId!)
                : DeviceKeys.Local;
            _ = CleanupRetiredCloudHostAsync(previousDeviceId, fallback);
        }
        Changed?.Invoke();
    }

    private void OnCloudHostWaking(string hostId, CloudWakeProgress progress)
    {
        if (_disposed) return;
        if (_machine is { DeviceId: { Length: > 0 } deviceId } && !string.Equals(deviceId, hostId, StringComparison.Ordinal))
        {
            return;
        }

        _wakeProgress = progress;
        Changed?.Invoke();
    }

    private void OnRemoteHostStateChanged(string hostId)
    {
        if (_disposed || !IsCloudHost(hostId)) return;
        if (_remoteClient?.StateOf(hostId) == RemoteHostState.Connected)
        {
            _wakeProgress = null;
            if (_machine is { State: not "running" } m)
            {
                _machine = m with { State = "running", Stage = "ready", Online = true };
            }
            if (_remoteProjects is not null)
            {
                _ = Task.Run(() => _remoteProjects.ImportHostProjectsAsync(hostId, _stop.Token));
            }
            Changed?.Invoke();
        }
    }

    private void OnRelayChanged()
    {
        if (_disposed) return;
        if (_relay.Account is null)
        {
            _startedFor = null;
            StopPolling();
            UpdateSnapshot(enabled: false, machine: null);
            return;
        }

        _ = Task.Run(() => EnsureStartedAsync(_stop.Token));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_started) _relay.Changed -= OnRelayChanged;
        if (_remoteClient is not null)
        {
            _remoteClient.CloudHostWaking -= OnCloudHostWaking;
            _remoteClient.StateChanged -= OnRemoteHostStateChanged;
        }
        StopPolling();
        _stop.Cancel();
        _stop.Dispose();
        _gate.Dispose();
    }
}
