using Octopus.Mobile.Workspace;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;

namespace Octopus.Mobile.Remote;

internal sealed partial class RemoteWorkspace
{
    private bool _cloudEnabled;
    private MobileCloudMachine? _cloudMachine;
    private CancellationTokenSource? _cloudPollCts;

    public bool IsCloudEnabled => _cloudEnabled;
    public MobileCloudMachine? CloudMachine => _cloudMachine;
    public event Action? CloudChanged;

    public async Task<MobileCloudMachine?> ProvisionCloudAsync(string? name = null, CancellationToken cancellationToken = default)
    {
        var created = await CallCloudRelayAsync(ep => RelayCloudClient.CreateMachineAsync(ep, name: name, cancellationToken: cancellationToken), cancellationToken).ConfigureAwait(false);
        var mapped = MapCloudMachine(created);
        await ApplyCloudStateOnUiAsync(enabled: true, machine: mapped).ConfigureAwait(false);
        EnsureCloudPolling(mapped);
        _ = RefreshAsync();
        return mapped;
    }

    public async Task<RemoteHost?> WakeCloudAsync(RemoteHost? host = null, CancellationToken cancellationToken = default)
    {
        var machineId = host?.CloudMachineId ?? _cloudMachine?.Id;
        if (string.IsNullOrWhiteSpace(machineId))
        {
            throw new IOException("No Octopus Cloud computer is provisioned for this account.");
        }

        var started = await CallCloudRelayAsync(ep => RelayCloudClient.StartMachineAsync(ep, machineId, cancellationToken), cancellationToken).ConfigureAwait(false);
        var mapped = MapCloudMachine(started);
        await ApplyCloudStateOnUiAsync(enabled: true, machine: mapped).ConfigureAwait(false);

        // Wait until the sandbox container finishes booting and Octopus.Host registers online on the relay.
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(65);
        while (!cancellationToken.IsCancellationRequested
               && (!string.Equals(mapped.State, "running", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(mapped.DeviceId)))
        {
            if (mapped.State is "failed" or "suspended" or "deleted")
            {
                throw new IOException(mapped.LastError ?? $"Cloud computer entered state '{mapped.State}'.");
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                EnsureCloudPolling(mapped);
                throw new IOException("The cloud computer is still starting up. Please try again shortly.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(1200), cancellationToken).ConfigureAwait(false);
            var latest = await CallCloudRelayAsync(ep => RelayCloudClient.GetMachineAsync(ep, machineId, cancellationToken), cancellationToken).ConfigureAwait(false);
            mapped = MapCloudMachine(latest);
            await ApplyCloudStateOnUiAsync(enabled: true, machine: mapped).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var deviceId = mapped.DeviceId!;
        await ConnectCloudWithRetryAsync(deviceId, cancellationToken).ConfigureAwait(false);
        await RefreshAsync().ConfigureAwait(false);
        return await UiAsync(() => _states.GetValueOrDefault(deviceId)?.Host).ConfigureAwait(false);
    }

    public async Task StopCloudAsync(string machineId, CancellationToken cancellationToken = default)
    {
        var stopped = await CallCloudRelayAsync(ep => RelayCloudClient.StopMachineAsync(ep, machineId, cancellationToken), cancellationToken).ConfigureAwait(false);
        var mapped = MapCloudMachine(stopped);
        await ApplyCloudStateOnUiAsync(enabled: true, machine: mapped).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(mapped.DeviceId))
        {
            await _connections.DisconnectAsync(mapped.DeviceId).ConfigureAwait(false);
        }
        _ = RefreshAsync();
    }

    public async Task<RemoteHost?> ConnectCloudHostAsync(RemoteHost host, CancellationToken cancellationToken = default)
    {
        if (host.IsCloudHibernated)
        {
            return await WakeCloudAsync(host, cancellationToken).ConfigureAwait(false);
        }

        if (host.Id.StartsWith("cloud:", StringComparison.Ordinal))
        {
            return await WakeCloudAsync(host, cancellationToken).ConfigureAwait(false);
        }

        await ConnectCloudWithRetryAsync(host.Id, cancellationToken).ConfigureAwait(false);
        await UiAsync(() =>
        {
            host.IsPaired = true;
            host.AcceptsPassword = false;
            if (_states.TryGetValue(host.Id, out var state)) Sync(state);
        }).ConfigureAwait(false);
        _ = RefreshAsync();
        return host;
    }

    public async Task<MobileCloudPreview?> CreateCloudPreviewAsync(string machineId, int port, CancellationToken cancellationToken = default)
    {
        var preview = await CallCloudRelayAsync(ep => RelayCloudClient.CreatePreviewAsync(ep, machineId, port, cancellationToken), cancellationToken).ConfigureAwait(false);
        return new MobileCloudPreview(preview.Port, preview.Url, preview.ExpiresAt);
    }

    private async Task<CloudMachinesResult?> TryFetchCloudAsync(RelayEndpoint relay)
    {
        try
        {
            return await RelayCloudClient.ListMachinesAsync(relay).ConfigureAwait(false);
        }
        catch (RelayException)
        {
            return null;
        }
    }

    private async Task<T> CallCloudRelayAsync<T>(Func<RelayEndpoint, Task<T>> call, CancellationToken cancellationToken)
    {
        var relay = await _session.GetAsync(fresh: false, cancellationToken).ConfigureAwait(false)
            ?? throw new IOException("Sign in to an Octopus account to manage Cloud computers.");
        try
        {
            return await call(relay).ConfigureAwait(false);
        }
        catch (RelayException e) when (e.Failure == RelayFailure.Unauthorized)
        {
            relay = await _session.GetAsync(fresh: true, cancellationToken).ConfigureAwait(false)
                ?? throw new IOException("Your session ended. Please sign in again.", e);
            return await call(relay).ConfigureAwait(false);
        }
        catch (RelayException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    private async Task ConnectCloudQuietlyAsync(string hostId)
    {
        try
        {
            await _connections.ConnectCloudAsync(hostId).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or HandshakeException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    private async Task ConnectCloudWithRetryAsync(string hostId, CancellationToken cancellationToken)
    {
        Exception? last = null;
        for (var attempt = 0; attempt < 3 && !cancellationToken.IsCancellationRequested; attempt++)
        {
            try
            {
                await _connections.ConnectCloudAsync(hostId, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (HandshakeException)
            {
                throw;
            }
            catch (Exception e) when (e is IOException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                last = e;
                await Task.Delay(TimeSpan.FromMilliseconds(1000), cancellationToken).ConfigureAwait(false);
            }
        }

        if (last is not null) throw new IOException(last.Message, last);
    }

    private void OnCloudHostWaking(string hostId, CloudWakeProgress progress)
    {
        Ui(() =>
        {
            if (_disposed) return;
            if (_states.TryGetValue(hostId, out var state))
            {
                state.Host.IsCloud = true;
                state.Host.CloudState = "starting";
                state.Host.CloudStage = progress.Stage;
            }
            if (_cloudMachine is { } m && (string.Equals(m.Id, progress.MachineId, StringComparison.Ordinal) || string.Equals(m.DeviceId, hostId, StringComparison.Ordinal)))
            {
                var updated = m with { State = "starting", Stage = progress.Stage };
                if (!Equals(_cloudMachine, updated))
                {
                    _cloudMachine = updated;
                    CloudChanged?.Invoke();
                }
            }
        });
    }

    private void EnsureCloudPolling(MobileCloudMachine? machine)
    {
        if (machine is null || machine.State is not ("provisioning" or "starting" or "stopping"))
        {
            StopCloudPolling();
            return;
        }

        if (_cloudPollCts is not null) return;
        var cts = new CancellationTokenSource();
        if (Interlocked.CompareExchange(ref _cloudPollCts, cts, null) is not null)
        {
            cts.Dispose();
            return;
        }

        var machineId = machine.Id;
        _ = Task.Run(() => PollCloudUntilSettledAsync(machineId, cts.Token));
    }

    private void StopCloudPolling()
    {
        var cts = Interlocked.Exchange(ref _cloudPollCts, null);
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        finally { cts.Dispose(); }
    }

    private async Task PollCloudUntilSettledAsync(string machineId, CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(1500));
            for (var i = 0; i < 60 && await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false); i++)
            {
                var updated = await CallCloudRelayAsync(ep => RelayCloudClient.GetMachineAsync(ep, machineId, cancellationToken), cancellationToken).ConfigureAwait(false);
                var mapped = MapCloudMachine(updated);
                await ApplyCloudStateOnUiAsync(enabled: true, machine: mapped).ConfigureAwait(false);
                if (mapped.State is not ("provisioning" or "starting" or "stopping"))
                {
                    if (string.Equals(mapped.State, "running", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(mapped.DeviceId))
                    {
                        _ = ConnectCloudQuietlyAsync(mapped.DeviceId);
                    }
                    _ = RefreshAsync();
                    break;
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or RelayException)
        {
        }
        finally
        {
            StopCloudPolling();
        }
    }

    private Task ApplyCloudStateOnUiAsync(bool enabled, MobileCloudMachine? machine) => UiAsync(() =>
    {
        var changed = _cloudEnabled != enabled || !Equals(_cloudMachine, machine);
        _cloudEnabled = enabled;
        _cloudMachine = machine;
        if (machine is not null)
        {
            var hostKey = !string.IsNullOrWhiteSpace(machine.DeviceId) ? machine.DeviceId : "cloud:" + machine.Id;
            if (_states.TryGetValue(hostKey, out var state))
            {
                state.Host.IsCloud = true;
                state.Host.CloudMachineId = machine.Id;
                state.Host.CloudState = machine.State;
                state.Host.CloudStage = machine.Stage;
            }
        }
        if (changed) CloudChanged?.Invoke();
    });

    private static MobileCloudMachine MapCloudMachine(CloudMachineInfo m) => new(
        Id: m.Id,
        Name: m.Name,
        DeviceId: m.DeviceId,
        State: m.State,
        Stage: m.Stage,
        Online: m.Online,
        Throttled: m.Throttled,
        CpuMilli: m.Plan.CpuMilli,
        MemoryMb: m.Plan.MemoryMb,
        DiskGb: m.Plan.DiskGb,
        TrafficGb: m.Plan.TrafficGb,
        TotalTrafficBytes: m.Usage.TotalTrafficBytes,
        TrafficLimitBytes: m.Usage.TrafficLimitBytes,
        DiskPeakBytes: m.Usage.DiskPeakBytes,
        DiskLimitBytes: m.Usage.DiskLimitBytes,
        LastError: m.LastError);
}
