using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Localization;
using Octopus.App.Remote;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;
using Octopus.Storage;

namespace Octopus.App.Settings.Remote;

/// <summary>What a device of the account is to this computer.</summary>
public enum AccountDeviceState
{
    /// <summary>This computer itself.</summary>
    Self,
    /// <summary>A phone: it reaches computers, nobody reaches it.</summary>
    Phone,
    /// <summary>A computer this one may already reach (paired, by numbers, a link or its password).</summary>
    Authorized,
    /// <summary>Online and takes its access password.</summary>
    NeedsPassword,
    /// <summary>Online but does not take passwords (an older version, or turned off there): pairing by numbers or a link.</summary>
    NeedsPairing,
    /// <summary>Not connected to the relay now.</summary>
    Offline,
}

/// <summary>One device of the account in the list, with the inline password entry of a computer that needs one.</summary>
public sealed partial class AccountDeviceRow : ObservableObject
{
    private readonly AccountDevicesSettingsViewModel _owner;

    internal AccountDeviceRow(AccountDevicesSettingsViewModel owner, RelayDevice device, AccountDeviceState state, string details)
    {
        _owner = owner;
        Device = device;
        State = state;
        Details = details;
    }

    internal RelayDevice Device { get; }
    public string Id => Device.Id;
    public string Name => Device.Name;
    public bool IsPhone => Device.Kind == "phone";
    public bool IsCloud => Device.Kind == "cloud";
    public bool IsDesktop => !IsPhone && !IsCloud;
    public bool CanWakeCloud => IsCloud && !IsOnline && Device.Cloud is { State: "hibernated" } && !IsWaking;
    public bool CanConnectCloud => IsCloud && IsOnline && !IsAuthorized && !IsConnecting;
    public string Details { get; }
    public AccountDeviceState State { get; }

    [ObservableProperty] public partial bool IsWaking { get; private set; }
    partial void OnIsWakingChanged(bool value) => OnPropertyChanged(nameof(CanWakeCloud));

    [RelayCommand]
    private async Task WakeAsync()
    {
        if (!CanWakeCloud || Device.Cloud is not { MachineId.Length: > 0 } cloud) return;
        IsWaking = true;
        try
        {
            await _owner.WakeCloudMachineAsync(cloud.MachineId);
        }
        finally
        {
            IsWaking = false;
        }
    }

    [RelayCommand]
    private async Task ConnectCloudAsync()
    {
        if (!CanConnectCloud) return;
        IsConnecting = true;
        ErrorText = null;
        try
        {
            ErrorText = await _owner.ConnectCloudDeviceAsync(this);
        }
        finally
        {
            IsConnecting = false;
        }
    }

    public bool IsSelf => State == AccountDeviceState.Self;
    public bool IsOnline => Device.Online;
    public bool IsOffline => State == AccountDeviceState.Offline;
    public bool IsAuthorized => State == AccountDeviceState.Authorized;
    public bool NeedsPassword => State == AccountDeviceState.NeedsPassword;
    public bool NeedsPairing => State == AccountDeviceState.NeedsPairing && !IsCloud;
    public double RowOpacity => IsOffline ? 0.55 : 1;
    public bool HasDetails => Details.Length > 0;
    /// <summary>The button that opens the password entry, while it is closed.</summary>
    public bool ShowEnterButton => NeedsPassword && !IsCloud && !IsEntering;

    partial void OnIsEnteringChanged(bool value) => OnPropertyChanged(nameof(ShowEnterButton));

    /// <summary>The password entry under the row is open.</summary>
    [ObservableProperty] public partial bool IsEntering { get; set; }
    [ObservableProperty] public partial string Password { get; set; } = "";
    [ObservableProperty] public partial bool IsConnecting { get; private set; }
    [ObservableProperty] public partial string? ErrorText { get; private set; }

    public bool HasError => !string.IsNullOrEmpty(ErrorText);
    /// <summary>Eight letters and digits typed (dashes and spaces aside), and nothing under way.</summary>
    public bool CanSubmit => !IsConnecting && AccessPassword.Normalize(Password) is not null;

    partial void OnPasswordChanged(string value)
    {
        ErrorText = null;
        OnPropertyChanged(nameof(CanSubmit));
    }

    partial void OnIsConnectingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSubmit));
        OnPropertyChanged(nameof(CanConnectCloud));
    }
    partial void OnErrorTextChanged(string? value) => OnPropertyChanged(nameof(HasError));

    /// <summary>The attempt under way (or the last one), for tests to wait on.</summary>
    internal Task Connecting { get; private set; } = Task.CompletedTask;

    [RelayCommand]
    private void BeginEntering()
    {
        (Password, ErrorText, IsEntering) = ("", null, true);
    }

    [RelayCommand]
    private void CancelEntering()
    {
        if (!IsConnecting) (IsEntering, Password, ErrorText) = (false, "", null);
    }

    [RelayCommand]
    private Task SubmitAsync() => Connecting = SubmitCoreAsync();

    private async Task SubmitCoreAsync()
    {
        if (!CanSubmit) return;
        IsConnecting = true;
        ErrorText = null;
        try
        {
            ErrorText = await _owner.AccessAsync(this, Password);
        }
        finally
        {
            IsConnecting = false;
        }
        if (ErrorText is null) IsEntering = false;
    }
}

/// <summary>
/// The "Account &amp; devices" page (design/16-账号设备与访问密码.md): this computer's access password, and every device
/// signed in to the account — online or not — with getting into a computer of the account by its password.
/// </summary>
public sealed partial class AccountDevicesSettingsViewModel : ObservableObject, IDisposable
{
    private const string Mask = "••••-••••";

    private readonly ISettingsStore _settings;
    private readonly RemoteHostRuntime _host;
    private readonly RemoteClientRuntime _client;
    private readonly RelayAccess _relay;
    private readonly CloudAutoStartService? _cloud;
    private readonly Services.IProjectService? _projects;
    private readonly RemoteProjects? _remoteProjects;
    private string? _password;
    private CancellationTokenSource? _cloudPollCts;
    private bool _disposed;

    public AccountDevicesSettingsViewModel(
        ISettingsStore settings,
        RemoteHostRuntime host,
        RemoteClientRuntime client,
        RelayAccess relay,
        CloudAutoStartService? cloud = null,
        Services.IProjectService? projects = null,
        RemoteProjects? remoteProjects = null)
    {
        _settings = settings;
        _host = host;
        _client = client;
        _relay = relay;
        _cloud = cloud;
        _projects = projects;
        _remoteProjects = remoteProjects;
        host.Changed += OnChanged;
        relay.Changed += OnRelayChanged;
        client.Hosts.Changed += OnHostsChanged;
        Loaded = LoadAsync();
    }

    /// <summary>The first load (password and device list), for tests to wait on.</summary>
    internal Task Loaded { get; }

    // ---- account ----

    [ObservableProperty] public partial bool IsSignedIn { get; private set; }
    [ObservableProperty] public partial string AccountText { get; private set; } = "";

    // ---- this computer's access password ----

    public bool PasswordAccessEnabled
    {
        get => _settings.Current.Remote.PasswordAccessEnabled;
        set
        {
            if (value == _settings.Current.Remote.PasswordAccessEnabled) return;
            _settings.Update(s => s.Remote.PasswordAccessEnabled = value);
            OnPropertyChanged();
            Applied = ApplyAsync();
        }
    }

    /// <summary>"Reachable through the relay": without it, the account's other devices see this computer offline.</summary>
    public bool RelayHostEnabled
    {
        get => _settings.Current.Remote.RelayHostEnabled;
        set
        {
            if (value == _settings.Current.Remote.RelayHostEnabled) return;
            _settings.Update(s => s.Remote.RelayHostEnabled = value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowRelayOffHint));
            Applied = ApplyAsync();
        }
    }

    [ObservableProperty] public partial bool IsPasswordRevealed { get; private set; }
    /// <summary>The password as the page shows it: dots until revealed.</summary>
    [ObservableProperty] public partial string PasswordText { get; private set; } = Mask;
    [ObservableProperty] public partial bool IsEditingPassword { get; private set; }
    [ObservableProperty] public partial string NewPassword { get; set; } = "";
    [ObservableProperty] public partial string? PasswordErrorText { get; private set; }
    /// <summary>A change of password also forgets the devices that came in with the old one.</summary>
    [ObservableProperty] public partial bool RevokeOnChange { get; set; }
    [ObservableProperty] public partial bool IsSuspended { get; private set; }
    [ObservableProperty] public partial bool Copied { get; private set; }
    [ObservableProperty] public partial string PasswordDevicesText { get; private set; } = "";

    public bool HasPasswordError => !string.IsNullOrEmpty(PasswordErrorText);
    public bool ShowRelayOffHint => IsSignedIn && !RelayHostEnabled;
    public string RevealText => AppLangResources.Get(IsPasswordRevealed ? AppLangResourceKind.AccountDevicesHide : AppLangResourceKind.AccountDevicesShow);

    partial void OnPasswordErrorTextChanged(string? value) => OnPropertyChanged(nameof(HasPasswordError));
    partial void OnIsPasswordRevealedChanged(bool value) => OnPropertyChanged(nameof(RevealText));
    partial void OnIsSignedInChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowRelayOffHint));
        NotifyCloudDerived();
    }
    partial void OnNewPasswordChanged(string value) => PasswordErrorText = null;

    /// <summary>The last change of the setting or the password, for tests to wait on.</summary>
    internal Task Applied { get; private set; } = Task.CompletedTask;

    [RelayCommand]
    private void ToggleReveal()
    {
        IsPasswordRevealed = !IsPasswordRevealed;
        RefreshPassword();
    }

    /// <summary>What "Copy" puts on the clipboard (the view does the copying): the password as shown when revealed.</summary>
    public string? PasswordToCopy => _password is null ? null : AccessPassword.Format(_password);

    /// <summary>The view copied the password: the button says so for a moment.</summary>
    public void MarkCopied()
    {
        Copied = true;
        _ = Task.Delay(TimeSpan.FromSeconds(2)).ContinueWith(_ => Post(() => Copied = false), TaskScheduler.Default);
    }

    [RelayCommand]
    private void BeginEditPassword() => (NewPassword, PasswordErrorText, IsEditingPassword) = ("", null, true);

    [RelayCommand]
    private void CancelEditPassword() => (IsEditingPassword, NewPassword, PasswordErrorText) = (false, "", null);

    [RelayCommand]
    private Task SavePasswordAsync() => Applied = ChangePasswordAsync(NewPassword);

    [RelayCommand]
    private Task RegeneratePasswordAsync() => Applied = ChangePasswordAsync(null);

    private async Task ChangePasswordAsync(string? typed)
    {
        if (typed is not null && AccessPassword.Normalize(typed) is null)
        {
            PasswordErrorText = AppLangResources.Get(AppLangResourceKind.AccountDevicesPasswordInvalid);
            return;
        }
        _password = await _host.ChangeAccessPasswordAsync(typed, RevokeOnChange);
        (IsEditingPassword, NewPassword, PasswordErrorText) = (false, "", null);
        // A new password is shown once, so the person can pass it on.
        IsPasswordRevealed = true;
        RefreshPassword();
    }

    [RelayCommand]
    private void ResumePasswordAccess()
    {
        _host.ResumePasswordAccess();
        RefreshPassword();
    }

    // ---- Octopus Cloud (design/cloud/01 §15) ----

    public bool AutoStartCloud
    {
        get => _settings.Current.Remote.AutoStartCloud;
        set
        {
            if (value == _settings.Current.Remote.AutoStartCloud) return;
            _settings.Update(s => s.Remote.AutoStartCloud = value);
            OnPropertyChanged();
        }
    }

    [ObservableProperty] public partial bool CloudEnabled { get; private set; }
    [ObservableProperty] public partial bool IsLoadingCloud { get; private set; }
    [ObservableProperty] public partial bool IsCloudBusy { get; private set; }
    [ObservableProperty] public partial CloudMachineInfo? CloudMachine { get; private set; }
    [ObservableProperty] public partial string? CloudErrorText { get; private set; }
    [ObservableProperty] public partial string? PendingCloudConfirm { get; private set; }

    public bool ShowCloudSection => IsSignedIn && CloudEnabled;
    public bool HasCloudMachine => CloudMachine is not null;
    public bool ShowCloudProvision => ShowCloudSection && !HasCloudMachine;
    public bool HasCloudError => !string.IsNullOrEmpty(CloudErrorText);
    public bool IsCloudRunning => CloudMachine is { State: "running" };
    public bool IsCloudHibernated => CloudMachine is { State: "hibernated" };
    public bool IsCloudTransitioning => CloudMachine is { State: "provisioning" or "starting" or "stopping" };
    public bool IsCloudFailed => string.Equals(CloudMachine?.State, "failed", StringComparison.OrdinalIgnoreCase);
    public bool IsCloudThrottled => CloudMachine is { Throttled: true };
    public string? CloudMachineErrorText => FormatCloudLastError(CloudMachine);
    public bool HasCloudMachineError => !string.IsNullOrEmpty(CloudMachineErrorText);
    public bool CanStartCloud => !IsCloudBusy && CloudMachine is { State: "hibernated" };
    public bool CanStopCloud => !IsCloudBusy && CloudMachine is { State: "running" };
    public bool CanOpenCloudWorkspace => CloudMachine is { DeviceId.Length: > 0 } && _projects is not null;
    public bool CanResetOrDeleteCloud => !IsCloudBusy && CloudMachine is not null && !IsCloudTransitioning;
    public string CloudStageHint => IsCloudTransitioning && !string.IsNullOrWhiteSpace(CloudMachine?.Stage)
        ? Sidebar.DeviceSwitcherViewModel.FormatCloudStage(CloudMachine!.Stage)
        : "";
    public bool HasCloudStageHint => CloudStageHint.Length > 0;
    public bool HasPendingCloudConfirm => !string.IsNullOrEmpty(PendingCloudConfirm);
    public string CloudConfirmPrompt => PendingCloudConfirm switch
    {
        "reset" => AppLangResources.Get(AppLangResourceKind.AccountCloudConfirmReset),
        "delete" => AppLangResources.Get(AppLangResourceKind.AccountCloudConfirmDelete),
        _ => "",
    };

    public string CloudMachineName => CloudMachine?.Name ?? AppLangResources.Get(AppLangResourceKind.AccountCloudFreeTitle);

    public string CloudStateText => CloudMachine?.State switch
    {
        "running" => AppLangResources.Get(AppLangResourceKind.AccountCloudStateRunning),
        "hibernated" => AppLangResources.Get(AppLangResourceKind.AccountCloudStateHibernated),
        "starting" => AppLangResources.Get(AppLangResourceKind.AccountCloudStateStarting),
        "provisioning" => AppLangResources.Get(AppLangResourceKind.AccountCloudStateProvisioning),
        "stopping" => AppLangResources.Get(AppLangResourceKind.AccountCloudStateStopping),
        "suspended" => AppLangResources.Get(AppLangResourceKind.AccountCloudStateSuspended),
        "failed" => AppLangResources.Get(AppLangResourceKind.AccountCloudStateFailed),
        _ => CloudMachine?.State ?? "",
    };

    public string CloudSpecText => CloudMachine is { Plan: { } p }
        ? $"{p.CpuMilli / 1000.0:0.#} vCPU · {p.MemoryMb / 1024.0:0.#} GB RAM · {p.DiskGb} GB · {p.TrafficGb} GB/mo"
        : AppLangResources.Get(AppLangResourceKind.AccountCloudFreeSpec);

    public string CloudUsageText => CloudMachine is { Usage: { } u }
        ? string.Format(
            AppLangResources.Get(AppLangResourceKind.AccountCloudUsageSummary),
            FormatBytes(u.TotalTrafficBytes),
            FormatBytes(u.TrafficLimitBytes),
            FormatBytes(u.DiskPeakBytes),
            FormatBytes(u.DiskLimitBytes))
        : "";

    partial void OnCloudEnabledChanged(bool value) => NotifyCloudDerived();
    partial void OnCloudMachineChanged(CloudMachineInfo? value) => NotifyCloudDerived();
    partial void OnIsCloudBusyChanged(bool value) => NotifyCloudDerived();
    partial void OnCloudErrorTextChanged(string? value) => OnPropertyChanged(nameof(HasCloudError));
    partial void OnPendingCloudConfirmChanged(string? value)
    {
        OnPropertyChanged(nameof(HasPendingCloudConfirm));
        OnPropertyChanged(nameof(CloudConfirmPrompt));
    }

    private void NotifyCloudDerived()
    {
        OnPropertyChanged(nameof(ShowCloudSection));
        OnPropertyChanged(nameof(HasCloudMachine));
        OnPropertyChanged(nameof(ShowCloudProvision));
        OnPropertyChanged(nameof(IsCloudRunning));
        OnPropertyChanged(nameof(IsCloudHibernated));
        OnPropertyChanged(nameof(IsCloudTransitioning));
        OnPropertyChanged(nameof(IsCloudFailed));
        OnPropertyChanged(nameof(IsCloudThrottled));
        OnPropertyChanged(nameof(CloudMachineErrorText));
        OnPropertyChanged(nameof(HasCloudMachineError));
        OnPropertyChanged(nameof(CanStartCloud));
        OnPropertyChanged(nameof(CanStopCloud));
        OnPropertyChanged(nameof(CanOpenCloudWorkspace));
        OnPropertyChanged(nameof(CanResetOrDeleteCloud));
        OnPropertyChanged(nameof(CloudStageHint));
        OnPropertyChanged(nameof(HasCloudStageHint));
        OnPropertyChanged(nameof(CloudMachineName));
        OnPropertyChanged(nameof(CloudStateText));
        OnPropertyChanged(nameof(CloudSpecText));
        OnPropertyChanged(nameof(CloudUsageText));
    }

    [RelayCommand]
    private Task ProvisionCloudAsync() => RunCloudActionAsync(ep => RelayCloudClient.CreateMachineAsync(ep));

    [RelayCommand]
    private Task StartCloudAsync() => CloudMachine is { } m ? RunCloudActionAsync(ep => RelayCloudClient.StartMachineAsync(ep, m.Id)) : Task.CompletedTask;

    [RelayCommand]
    private Task StopCloudAsync() => CloudMachine is { } m ? RunCloudActionAsync(ep => RelayCloudClient.StopMachineAsync(ep, m.Id)) : Task.CompletedTask;

    [RelayCommand]
    private async Task OpenCloudWorkspaceAsync()
    {
        if (CloudMachine is not { DeviceId: { Length: > 0 } deviceId } machine || _projects is null) return;
        _projects.SetActiveDevice(Octopus.Core.Projects.DeviceKeys.Remote(deviceId));
        if (_cloud is not null)
        {
            await _cloud.ConnectCloudHostAsync(deviceId);
        }
        else
        {
            try
            {
                await _client.ConnectCloudAsync(deviceId);
                if (_remoteProjects is not null) await _remoteProjects.ImportHostProjectsAsync(deviceId);
            }
            catch (Exception e) when (e is IOException or HandshakeException or Octopus.Remote.Protocol.RemoteException)
            {
                CloudErrorText = string.Format(AppLangResources.Get(AppLangResourceKind.AccountCloudActionFailed), e.Message);
            }
        }
    }

    [RelayCommand]
    private void RequestResetCloud() => PendingCloudConfirm = "reset";

    [RelayCommand]
    private void RequestDeleteCloud() => PendingCloudConfirm = "delete";

    [RelayCommand]
    private void CancelCloudConfirm() => PendingCloudConfirm = null;

    [RelayCommand]
    private async Task ConfirmCloudActionAsync()
    {
        var action = PendingCloudConfirm;
        PendingCloudConfirm = null;
        if (CloudMachine is not { } m) return;
        var previousDeviceId = m.DeviceId;
        if (action == "reset")
        {
            await RunCloudActionAsync(ep => RelayCloudClient.ResetMachineAsync(ep, m.Id));
            if (CloudErrorText is null && !string.IsNullOrWhiteSpace(previousDeviceId))
            {
                await CleanupRetiredCloudHostAsync(previousDeviceId);
            }
        }
        else if (action == "delete")
        {
            await RunCloudDeleteAsync(m.Id);
            if (CloudErrorText is null && !string.IsNullOrWhiteSpace(previousDeviceId))
            {
                await CleanupRetiredCloudHostAsync(previousDeviceId);
            }
        }
    }

    private async Task CleanupRetiredCloudHostAsync(string hostId)
    {
        if (_cloud is not null)
        {
            await _cloud.CleanupRetiredCloudHostAsync(hostId);
            return;
        }
        await _client.RemoveHostAsync(hostId);
        _projects?.RemoveRemoteHostProjects(hostId);
    }

    internal Task WakeCloudMachineAsync(string machineId) =>
        RunCloudActionAsync(ep => RelayCloudClient.StartMachineAsync(ep, machineId));

    private async Task LoadCloudAsync()
    {
        if (_relay.Account is null)
        {
            StopCloudPolling();
            CloudEnabled = false;
            CloudMachine = null;
            CloudErrorText = null;
            return;
        }

        IsLoadingCloud = true;
        try
        {
            var result = await CallRelayAsync(ep => RelayCloudClient.ListMachinesAsync(ep));
            if (result is null)
            {
                CloudEnabled = false;
                CloudMachine = null;
                CloudErrorText = null;
                return;
            }

            CloudEnabled = result.Enabled;
            CloudMachine = result.Machines.FirstOrDefault();
            CloudErrorText = null;
            _cloud?.AcceptSnapshot(CloudEnabled, CloudMachine);
            EnsureCloudPolling();
        }
        catch (RelayException e)
        {
            CloudErrorText = e.Message.Contains("cowork_required", StringComparison.OrdinalIgnoreCase)
                ? "使用 Octopus Cloud 需要先绑定 CoWork 账号，请先在账号设置中完成 CoWork 绑定。"
                : string.Format(AppLangResources.Get(AppLangResourceKind.AccountCloudActionFailed), e.Message);
        }
        finally
        {
            IsLoadingCloud = false;
        }
    }

    private async Task RunCloudActionAsync(Func<RelayEndpoint, Task<CloudMachineInfo>> action)
    {
        if (IsCloudBusy) return;
        IsCloudBusy = true;
        CloudErrorText = null;
        try
        {
            CloudMachine = await CallRelayAsync(action);
            _cloud?.AcceptSnapshot(true, CloudMachine);
            EnsureCloudPolling();
            Reloaded = LoadDevicesAsync();
        }
        catch (RelayException e)
        {
            CloudErrorText = e.Message.Contains("cowork_required", StringComparison.OrdinalIgnoreCase)
                ? "使用 Octopus Cloud 需要先绑定 CoWork 账号，请先在账号设置中完成 CoWork 绑定。"
                : string.Format(AppLangResources.Get(AppLangResourceKind.AccountCloudActionFailed), e.Message);
        }
        finally
        {
            IsCloudBusy = false;
        }
    }

    private async Task RunCloudDeleteAsync(string machineId)
    {
        if (IsCloudBusy) return;
        IsCloudBusy = true;
        CloudErrorText = null;
        try
        {
            await CallRelayAsync(async ep =>
            {
                await RelayCloudClient.DeleteMachineAsync(ep, machineId);
                return true;
            });
            StopCloudPolling();
            CloudMachine = null;
            _cloud?.AcceptSnapshot(true, null);
            Reloaded = LoadDevicesAsync();
        }
        catch (RelayException e)
        {
            CloudErrorText = e.Message.Contains("cowork_required", StringComparison.OrdinalIgnoreCase)
                ? "使用 Octopus Cloud 需要先绑定 CoWork 账号，请先在账号设置中完成 CoWork 绑定。"
                : string.Format(AppLangResources.Get(AppLangResourceKind.AccountCloudActionFailed), e.Message);
        }
        finally
        {
            IsCloudBusy = false;
        }
    }

    private async Task<T> CallRelayAsync<T>(Func<RelayEndpoint, Task<T>> call)
    {
        var endpoint = await _relay.GetAsync() ?? throw new RelayException(RelayFailure.Unauthorized, "signed out");
        try { return await call(endpoint); }
        catch (RelayException e) when (e.Failure == RelayFailure.Unauthorized)
        {
            endpoint = await _relay.GetAsync(fresh: true) ?? throw new RelayException(RelayFailure.Unauthorized, e.Message, e);
            return await call(endpoint);
        }
    }

    private void EnsureCloudPolling()
    {
        if (!IsCloudTransitioning || CloudMachine is not { } machine)
        {
            StopCloudPolling();
            return;
        }

        if (_cloudPollCts is not null) return;
        var cts = new CancellationTokenSource();
        _cloudPollCts = cts;
        var machineId = machine.Id;
        _ = PollCloudUntilSettledAsync(machineId, cts.Token);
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
            for (var i = 0; i < 60 && await timer.WaitForNextTickAsync(cancellationToken); i++)
            {
                var updated = await CallRelayAsync(ep => RelayCloudClient.GetMachineAsync(ep, machineId));
                Post(() =>
                {
                    CloudMachine = updated;
                    _cloud?.AcceptSnapshot(true, updated);
                    if (!IsCloudTransitioning)
                    {
                        StopCloudPolling();
                        Reloaded = LoadDevicesAsync();
                    }
                });
                if (updated.State is not ("provisioning" or "starting" or "stopping")) break;
            }
        }
        catch (Exception e) when (e is OperationCanceledException or RelayException)
        {
        }
        finally
        {
            Post(StopCloudPolling);
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024L * 1024) return $"{bytes / 1024.0:0.#} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):0.#} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):0.##} GB";
    }

    // ---- the account's devices ----

    public ObservableCollection<AccountDeviceRow> Devices { get; } = [];
    [ObservableProperty] public partial bool IsLoadingDevices { get; private set; }
    [ObservableProperty] public partial string? DevicesErrorText { get; private set; }
    [ObservableProperty] public partial bool HasDevices { get; private set; }

    public bool HasDevicesError => !string.IsNullOrEmpty(DevicesErrorText);
    partial void OnDevicesErrorTextChanged(string? value) => OnPropertyChanged(nameof(HasDevicesError));

    /// <summary>The last reload of the list, for tests to wait on.</summary>
    internal Task Reloaded { get; private set; } = Task.CompletedTask;

    [RelayCommand]
    private Task RefreshDevicesAsync() => Reloaded = LoadDevicesAsync();

    /// <summary>
    /// Gets into a computer of the account with its password. Null when it worked (the computer is now among the remote
    /// hosts), otherwise what to tell the person.
    /// </summary>
    internal async Task<string?> ConnectCloudDeviceAsync(AccountDeviceRow row)
    {
        try
        {
            await _client.ConnectCloudAsync(row.Id);
            if (_remoteProjects is not null)
            {
                await _remoteProjects.ImportHostProjectsAsync(row.Id);
            }
            Reloaded = LoadDevicesAsync();
            return null;
        }
        catch (HandshakeException e)
        {
            // Cloud host disabled auto-trust: fall back cleanly to password entry when supported.
            if (row.Device.PasswordAccess)
            {
                row.IsEntering = true;
                return null;
            }
            return AppLangResources.Get(e.Failure == HandshakeFailure.WrongPeer
                ? AppLangResourceKind.AccountDevicesNotVerified
                : AppLangResourceKind.AccountDevicesRefused);
        }
        catch (IOException e)
        {
            return string.Format(AppLangResources.Get(AppLangResourceKind.AccountDevicesUnreachable), e.Message);
        }
    }

    internal async Task<string?> AccessAsync(AccountDeviceRow row, string password)
    {
        try
        {
            var peer = await _client.AccessWithPasswordAsync(row.Id, password);
            if (_remoteProjects is not null)
            {
                try { await _remoteProjects.SyncHostAsync(peer.Id); }
                catch (Exception e) when (e is IOException or Octopus.Remote.Protocol.RemoteException or OperationCanceledException or ObjectDisposedException) { }
            }
            Reloaded = LoadDevicesAsync();
            return null;
        }
        catch (HandshakeException e)
        {
            return AppLangResources.Get(e.Status switch
            {
                HandshakeStatus.WrongPassword => AppLangResourceKind.AccountDevicesWrongPassword,
                HandshakeStatus.PasswordLocked => AppLangResourceKind.AccountDevicesLocked,
                HandshakeStatus.PairingClosed => AppLangResourceKind.AccountDevicesPasswordOff,
                _ when e.Failure == HandshakeFailure.WrongPeer => AppLangResourceKind.AccountDevicesNotVerified,
                _ => AppLangResourceKind.AccountDevicesRefused,
            });
        }
        catch (ArgumentException)
        {
            return AppLangResources.Get(AppLangResourceKind.AccountDevicesPasswordInvalid);
        }
        catch (IOException e)
        {
            return string.Format(AppLangResources.Get(AppLangResourceKind.AccountDevicesUnreachable), e.Message);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        StopCloudPolling();
        _host.Changed -= OnChanged;
        _relay.Changed -= OnRelayChanged;
        _client.Hosts.Changed -= OnHostsChanged;
    }

    private async Task LoadAsync()
    {
        await _relay.LoadAsync();
        RefreshAccount();
        _password = await _host.GetAccessPasswordAsync();
        RefreshPassword();
        await Task.WhenAll(LoadDevicesAsync(), LoadCloudAsync());
    }

    private async Task ApplyAsync()
    {
        await _host.ApplyAsync();
        RefreshPassword();
    }

    private async Task LoadDevicesAsync()
    {
        if (_relay.Account is null)
        {
            Devices.Clear();
            (HasDevices, DevicesErrorText) = (false, null);
            return;
        }
        IsLoadingDevices = true;
        try
        {
            IReadOnlyList<RelayDevice> devices;
            try
            {
                var endpoint = await _relay.GetAsync() ?? throw new RelayException(RelayFailure.Unauthorized, "signed out");
                try { devices = await RelayAccountClient.ListDevicesAsync(endpoint); }
                catch (RelayException e) when (e.Failure == RelayFailure.Unauthorized)
                {
                    endpoint = await _relay.GetAsync(fresh: true) ?? throw new RelayException(RelayFailure.Unauthorized, e.Message, e);
                    devices = await RelayAccountClient.ListDevicesAsync(endpoint);
                }
            }
            catch (RelayException e)
            {
                DevicesErrorText = string.Format(AppLangResources.Get(AppLangResourceKind.AccountDevicesListFailed), e.Message);
                return;
            }
            DevicesErrorText = null;
            Show(devices);
        }
        finally
        {
            IsLoadingDevices = false;
        }
    }

    private void Show(IReadOnlyList<RelayDevice> devices)
    {
        // This computer first, then the computers that can be reached, then the rest; by name within each.
        var rows = devices.Select(device => (Device: device, State: StateOf(device)))
            .OrderBy(entry => entry.State switch
            {
                AccountDeviceState.Self => 0,
                AccountDeviceState.Authorized or AccountDeviceState.NeedsPassword or AccountDeviceState.NeedsPairing => 1,
                AccountDeviceState.Offline => 2,
                _ => 3,
            })
            .ThenBy(entry => entry.Device.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(entry => new AccountDeviceRow(this, entry.Device, entry.State, DetailsOf(entry.Device)))
            .ToList();
        Devices.Clear();
        foreach (var row in rows) Devices.Add(row);
        HasDevices = Devices.Count > 0;
    }

    private AccountDeviceState StateOf(RelayDevice device) =>
        device.Current ? AccountDeviceState.Self
        : device.Kind == "phone" ? AccountDeviceState.Phone
        : _client.Hosts.Find(device.Id) is not null ? AccountDeviceState.Authorized
        : !device.Online ? AccountDeviceState.Offline
        : device.PasswordAccess ? AccountDeviceState.NeedsPassword
        : AccountDeviceState.NeedsPairing;

    private static string DetailsOf(RelayDevice device)
    {
        // Online is the badge's to say; otherwise when it was last heard of.
        var parts = new List<string>();
        if (device.Platform is { } platform) parts.Add(platform);
        if (!device.Online) parts.Add(string.Format(AppLangResources.Get(AppLangResourceKind.AccountDevicesLastActive), device.LastSeenAt.LocalDateTime.ToString("yyyy-MM-dd HH:mm")));
        return string.Join(" · ", parts);
    }

    private void RefreshAccount()
    {
        IsSignedIn = _relay.Account is not null;
        AccountText = _relay.Account is { } account
            ? string.IsNullOrEmpty(account.Email) || account.Email == account.Name ? account.Name : $"{account.Name} · {account.Email}"
            : AppLangResources.Get(AppLangResourceKind.SettingsRemoteRelaySignedOut);
        OnPropertyChanged(nameof(ShowRelayOffHint));
    }

    private void RefreshPassword()
    {
        PasswordText = _password is null ? Mask : IsPasswordRevealed ? AccessPassword.Format(_password) : Mask;
        IsSuspended = PasswordAccessEnabled && _host.PasswordAccessSuspended;
        var count = _host.Service?.Devices.Peers.Count(peer => peer.Via == PairedVia.Password) ?? 0;
        PasswordDevicesText = string.Format(AppLangResources.Get(AppLangResourceKind.AccountDevicesPasswordDevices), count);
        OnPropertyChanged(nameof(RelayHostEnabled));
        OnPropertyChanged(nameof(ShowRelayOffHint));
    }

    // From the services' threads.
    private void OnChanged() => Post(RefreshPassword);

    private void OnRelayChanged() => Post(() =>
    {
        var was = IsSignedIn;
        RefreshAccount();
        if (was != IsSignedIn)
        {
            Reloaded = LoadDevicesAsync();
            _ = LoadCloudAsync();
        }
    });

    private void OnHostsChanged() => Post(() =>
    {
        // Who is authorized changed (paired here, or removed on the remote hosts page): the states follow.
        if (Devices.Count > 0 && Devices.Any(row => (_client.Hosts.Find(row.Id) is not null) != (row.State == AccountDeviceState.Authorized) && row.State is not (AccountDeviceState.Self or AccountDeviceState.Phone)))
        {
            Show([.. Devices.Select(row => row.Device)]);
        }
    });

    private const int MaxCloudLastErrorLength = 240;
    private const string RedactedPlaceholder = "[REDACTED]";

    [GeneratedRegex(@"(?i)\b((?:Bearer|Basic)\s+)[A-Za-z0-9\-._~+/=]{4,}", RegexOptions.CultureInvariant)]
    private static partial Regex AuthHeaderSecretRegex();

    [GeneratedRegex(@"(https?://)([^/\s:@]+:[^/\s@]+@)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex UrlUserInfoRegex();

    [GeneratedRegex(@"(?i)([?&](?:token|access_token|refresh_token|secret|key|api_key|code|password|sig|signature)=)[^&\s""'<>]+", RegexOptions.CultureInvariant)]
    private static partial Regex UrlSecretQueryRegex();

    [GeneratedRegex(@"(?i)([""']?(?:access[_-]?token|refresh[_-]?token|id[_-]?token|relay[_-]?token|sandbox[_-]?token|token|api[_-]?key|apikey|password|passwd|secret|private[_-]?key|authorization|cookie|set-cookie)[""']?\s*[:=]\s*[""']?)(?!Bearer\b|Basic\b|\[REDACTED\])([^\s""',;&\r\n\}]+)", RegexOptions.CultureInvariant)]
    private static partial Regex SecretKeyValueRegex();

    [GeneratedRegex(@"\b([A-Z][A-Z0-9_]{2,}=)([^\s""',;&\r\n\}]+)", RegexOptions.CultureInvariant)]
    private static partial Regex EnvAssignmentRegex();

    [GeneratedRegex(@"\b(?:sk-[A-Za-z0-9_-]{8,}|gh[pousr]_[A-Za-z0-9_]{8,}|octo_[A-Za-z0-9_-]{6,}|xox[baprs]-[A-Za-z0-9-]{8,}|AKIA[0-9A-Z]{12,})\b", RegexOptions.CultureInvariant)]
    private static partial Regex KnownTokenPrefixRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex MultiWhitespaceRegex();

    internal static string? FormatCloudLastError(CloudMachineInfo? machine)
    {
        if (machine is null
            || !string.Equals(machine.State, "failed", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(machine.LastError))
        {
            return null;
        }

        var text = MultiWhitespaceRegex().Replace(machine.LastError, " ").Trim();
        text = AuthHeaderSecretRegex().Replace(text, "$1" + RedactedPlaceholder);
        text = UrlUserInfoRegex().Replace(text, "$1" + RedactedPlaceholder + "@");
        text = UrlSecretQueryRegex().Replace(text, "$1" + RedactedPlaceholder);
        text = SecretKeyValueRegex().Replace(text, "$1" + RedactedPlaceholder);
        text = EnvAssignmentRegex().Replace(text, "$1" + RedactedPlaceholder);
        text = KnownTokenPrefixRegex().Replace(text, RedactedPlaceholder);
        text = text.Trim();

        if (text.Length == 0) return null;
        if (text.Length > MaxCloudLastErrorLength)
        {
            text = text[..(MaxCloudLastErrorLength - 1)].TrimEnd() + "…";
        }
        return string.Format(AppLangResources.Get(AppLangResourceKind.AccountCloudLastErrorPrefix), text);
    }

    private void Post(Action action)
    {
        if (_disposed) return;
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(() => { if (!_disposed) action(); });
    }
}
