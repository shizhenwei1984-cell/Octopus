using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Activity;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.Core.Projects;
using Octopus.Remote.Client;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;
using Octopus.Ssh;
using Octopus.Storage;
using TKCode.Arc.Icons.Lucide;
using TKCode.Arc.Localization;

namespace Octopus.App.Sidebar;

/// <summary>
/// Manages the Option B sidebar device switcher: the circular device badge at the top of the project rail,
/// the side flyout listing local / paired remote Octopus hosts / SSH hosts, cross-device activity aggregation,
/// and per-device custom icon/color/picture editing.
/// </summary>
public sealed partial class DeviceSwitcherViewModel : ObservableObject, IDisposable
{
    private readonly IProjectService _projects;
    private readonly IDialogService _dialogs;
    private readonly ISettingsNavigator _navigator;
    private readonly IProjectIconStore? _icons;
    private readonly IItemActivityService? _activity;
    private readonly RemoteClientRuntime? _remoteRuntime;
    private readonly RemoteProjects? _remoteProjects;
    private readonly ISshHostCatalog? _sshCatalog;
    private readonly ISettingsStore? _settings;
    private readonly RelayAccess? _relay;
    private readonly CloudAutoStartService? _cloud;
    private static readonly TimeSpan AccountDevicesCacheLifetime = TimeSpan.FromSeconds(15);
    private IReadOnlyList<RelayDevice> _accountDevices = [];
    private string? _accountDevicesAccountId;
    private DateTimeOffset _accountDevicesFetchedAt;
    private bool _accountDevicesLoading;
    private int _accountDevicesGeneration;

    public DeviceSwitcherViewModel(
        IProjectService projects,
        IDialogService dialogs,
        ISettingsNavigator navigator,
        IProjectIconStore? icons = null,
        IItemActivityService? activity = null,
        RemoteClientRuntime? remoteRuntime = null,
        RemoteProjects? remoteProjects = null,
        ISshHostCatalog? sshCatalog = null,
        ISettingsStore? settings = null,
        CloudAutoStartService? cloud = null,
        RelayAccess? relay = null)
    {
        _projects = projects;
        _dialogs = dialogs;
        _navigator = navigator;
        _icons = icons;
        _activity = activity;
        _remoteRuntime = remoteRuntime;
        _remoteProjects = remoteProjects;
        _sshCatalog = sshCatalog;
        _settings = settings;
        _cloud = cloud;
        _relay = relay;

        _projects.Changed += OnProjectsChanged;
        _activity?.Changed += OnActivityChanged;
        if (_remoteRuntime is not null)
        {
            _remoteRuntime.StateChanged += OnRemoteStateChanged;
            _remoteRuntime.Hosts.Changed += OnRemoteHostsChanged;
        }
        _cloud?.Changed += OnCloudChanged;
        _relay?.Changed += OnRelayChanged;
        _sshCatalog?.Changed += OnSshCatalogChanged;
        _lastDeviceName = _settings?.Current.Remote.DeviceName ?? "";
        _settings?.Changed += OnSettingsChanged;
        ArcLanguage.Changed += OnLanguageChanged;

        Rebuild();
    }

    private string _lastDeviceName = "";
    private string? _builtDeviceKey;

    private void OnActivityChanged(object? sender, string itemId) => UiContext.Run(RefreshActivity);
    private void OnRemoteStateChanged(string hostId) => UiContext.Run(Rebuild);
    private void OnRemoteHostsChanged() => UiContext.Run(Rebuild);
    private void OnSshCatalogChanged(object? sender, EventArgs e) => UiContext.Run(Rebuild);
    private void OnSettingsChanged(object? sender, EventArgs e) => UiContext.Run(() =>
    {
        var name = _settings?.Current.Remote.DeviceName ?? "";
        if (string.Equals(name, _lastDeviceName, StringComparison.Ordinal))
        {
            return;
        }
        _lastDeviceName = name;
        Rebuild();
    });

    private void OnCloudChanged() => UiContext.Run(() =>
    {
        PruneRetiredCloudOrphans();
        Rebuild();
    });

    /// <summary>Refreshes cached account/cloud state when the user opens the top-left switcher popover.</summary>
    public void RefreshOnOpen()
    {
        _cloud?.RefreshIfStale(AccountDevicesCacheLifetime);
        Rebuild();
    }

    private void OnRelayChanged() => UiContext.Run(() =>
    {
        _accountDevicesFetchedAt = default;
        _accountDevicesGeneration++;
        Rebuild();
    });

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e) => UiContext.Run(Rebuild);

    public void Dispose()
    {
        _projects.Changed -= OnProjectsChanged;
        _activity?.Changed -= OnActivityChanged;
        if (_remoteRuntime is not null)
        {
            _remoteRuntime.StateChanged -= OnRemoteStateChanged;
            _remoteRuntime.Hosts.Changed -= OnRemoteHostsChanged;
        }
        _sshCatalog?.Changed -= OnSshCatalogChanged;
        _relay?.Changed -= OnRelayChanged;
        _settings?.Changed -= OnSettingsChanged;
        ArcLanguage.Changed -= OnLanguageChanged;
        _cloud?.Changed -= OnCloudChanged;
        OwnerAccount = null;
    }

    public ObservableCollection<DeviceEntryViewModel> LocalDevices { get; } = [];
    public ObservableCollection<DeviceEntryViewModel> RemoteDevices { get; } = [];
    public ObservableCollection<DeviceEntryViewModel> SshDevices { get; } = [];
    public ObservableCollection<DeviceEntryViewModel> AllDevices { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentBadgeTip), nameof(ShowDeviceHeader), nameof(ShowOfflineBanner), nameof(OfflineBannerTitle),
        nameof(BadgeOffline), nameof(BadgeConnecting), nameof(BadgeSsh), nameof(BadgeOnline))]
    public partial DeviceEntryViewModel CurrentDevice { get; private set; } = null!;

    private Octopus.App.Account.AccountViewModel? _account;

    /// <summary>
    /// The signed-in account that owns this device list. The rail badge folds the account into the device avatar
    /// (a corner avatar plus one merged status dot), so the shell hands the account over after construction.
    /// </summary>
    public Octopus.App.Account.AccountViewModel? OwnerAccount
    {
        get => _account;
        set
        {
            if (ReferenceEquals(_account, value)) return;
            _account?.PropertyChanged -= OnAccountPropertyChanged;
            _account = value;
            _account?.PropertyChanged += OnAccountPropertyChanged;
            NotifyBadgeStatus();
        }
    }

    private void OnAccountPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null
            or nameof(Octopus.App.Account.AccountViewModel.IsSignedIn)
            or nameof(Octopus.App.Account.AccountViewModel.IsRelayConnecting)
            or nameof(Octopus.App.Account.AccountViewModel.IsRelayOnline)
            or nameof(Octopus.App.Account.AccountViewModel.SignInEnded)
            or nameof(Octopus.App.Account.AccountViewModel.AccountInitial)
            or nameof(Octopus.App.Account.AccountViewModel.AccountName))
        {
            NotifyBadgeStatus();
        }
    }

    private void NotifyBadgeStatus()
    {
        OnPropertyChanged(nameof(BadgeOffline));
        OnPropertyChanged(nameof(BadgeConnecting));
        OnPropertyChanged(nameof(BadgeSsh));
        OnPropertyChanged(nameof(BadgeOnline));
        OnPropertyChanged(nameof(ShowAccountCorner));
        OnPropertyChanged(nameof(ShowAccountEndedCorner));
        OnPropertyChanged(nameof(ShowChevronCorner));
        OnPropertyChanged(nameof(CurrentBadgeTip));
    }

    // One merged dot for the rail badge: the worst of the current device's connection and the account's relay link.
    // A relay that is simply switched off is a choice, not a fault, so it never downgrades the dot. The relay is this computer's
    // own host link, so it only colours the dot while the local device is the current one.
    private bool AccountRelayConnecting =>
        _account is { IsSignedIn: true, IsRelayConnecting: true } && CurrentDevice is { IsLocal: true };
    public bool BadgeOffline => CurrentDevice is { IsOffline: true };
    public bool BadgeConnecting => !BadgeOffline && (CurrentDevice is { IsConnecting: true } || AccountRelayConnecting);
    public bool BadgeSsh => !BadgeOffline && !BadgeConnecting && CurrentDevice is { IsSshStatus: true };
    public bool BadgeOnline => !BadgeOffline && !BadgeConnecting && !BadgeSsh;

    /// <summary>The signed-in account's initial rides on the badge's lower-left corner.</summary>
    public bool ShowAccountCorner => _account is { IsSignedIn: true };
    public bool ShowAccountEndedCorner => _account is { ShowEndedCapsule: true };
    public bool ShowChevronCorner => !ShowAccountCorner && !ShowAccountEndedCorner;

    [ObservableProperty] public partial bool HasRemoteDevices { get; private set; }
    [ObservableProperty] public partial bool HasSshDevices { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDeviceHeader))]
    public partial bool HasMultipleDevices { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOtherWaiting), nameof(OtherWaitingBadgeText), nameof(ShowOtherWorking), nameof(CurrentBadgeTip))]
    public partial int OtherWaitingCount { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowOtherWorking))]
    public partial bool HasOtherWorking { get; private set; }

    public bool HasOtherWaiting => OtherWaitingCount > 0;
    public string OtherWaitingBadgeText => OtherWaitingCount > 9 ? "9+" : OtherWaitingCount.ToString();
    public bool ShowOtherWorking => !HasOtherWaiting && HasOtherWorking;

    /// <summary>True when the panel should display the compact device echo chip at the top.</summary>
    public bool ShowDeviceHeader => HasMultipleDevices || (CurrentDevice is not null && !CurrentDevice.IsLocal);

    public bool ShowOfflineBanner => CurrentDevice is { IsRemote: true } d && (d.IsOffline || d.IsConnecting);

    public string OfflineBannerTitle
    {
        get
        {
            if (CurrentDevice is { IsCloud: true } cloudEntry)
            {
                if (cloudEntry.IsConnecting)
                {
                    var stage = _cloud?.ActiveWakeProgress?.Stage ?? _cloud?.Machine?.Stage;
                    return !string.IsNullOrWhiteSpace(stage)
                        ? AppLangResources.Format(AppLangResourceKind.DeviceCloudWakingBanner, FormatCloudStage(stage))
                        : AppLangResources.Get(AppLangResourceKind.DeviceCloudStarting);
                }

                if (_cloud?.Machine is { State: "hibernated" })
                {
                    return AppLangResources.Get(AppLangResourceKind.DeviceCloudHibernated);
                }
            }

            return CurrentDevice is { IsConnecting: true }
                ? AppLangResources.Get(AppLangResourceKind.DeviceOfflineConnecting)
                : AppLangResources.Get(AppLangResourceKind.DeviceOfflineTitle);
        }
    }

    public string CurrentBadgeTip
    {
        get
        {
            if (CurrentDevice is null) return "";
            var tip = AppLangResources.Format(
                AppLangResourceKind.DeviceSwitchTip,
                CurrentDevice.Name,
                CurrentDevice.StatusText,
                CurrentDevice.ProjectCountText);
            if (_account is { IsSignedIn: true } account)
            {
                tip += "\n" + account.CapsuleTooltip;
            }
            if (HasOtherWaiting)
            {
                tip += "\n" + AppLangResources.Format(AppLangResourceKind.DeviceOtherWaitingTip, OtherWaitingCount);
            }
            return tip;
        }
    }

    /// <summary>Raised when the switcher popover should close (after picking a device, editing an icon, or navigating to settings).</summary>
    public event EventHandler? CloseRequested;

    /// <summary>Raised whenever the device list or active device state is rebuilt, so dependents (e.g. panel header) can refresh.</summary>
    public event EventHandler? Changed;

    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e)
    {
        if (e.Kind is ProjectChangeKind.Projects or ProjectChangeKind.Device)
        {
            Rebuild();
        }
        else if (e.Kind == ProjectChangeKind.CurrentProject)
        {
            if (!string.Equals(_builtDeviceKey, _projects.ActiveDeviceKey, StringComparison.Ordinal))
            {
                Rebuild();
            }
        }
        else if (e.Kind == ProjectChangeKind.Items)
        {
            RefreshActivity();
        }
    }

    public void Rebuild()
    {
        var activeKey = _projects.ActiveDeviceKey;
        _builtDeviceKey = activeKey;
        LocalDevices.Clear();
        RemoteDevices.Clear();
        SshDevices.Clear();
        AllDevices.Clear();
        var accountId = _relay?.Account?.Id;
        if ((accountId is null || accountId != _accountDevicesAccountId) && _accountDevices.Count != 0)
        {
            _accountDevices = [];
            _accountDevicesAccountId = null;
        }
        RefreshAccountDevices();

        // 1. This computer (Local)
        var localEntry = BuildLocalDevice(activeKey);
        LocalDevices.Add(localEntry);
        AllDevices.Add(localEntry);

        var (activeKind, activeTarget) = DeviceKeys.Parse(activeKey);

        // 2. Paired remote Octopus hosts + account's Cloud computer (even when hibernated or before initial pairing)
        var cloudMachine = _cloud?.Machine;
        var cloudDeviceId = cloudMachine?.DeviceId;
        var allAccountDevicesById = _accountDevices.ToDictionary(device => device.Id, StringComparer.Ordinal);
        var accountDevicesById = _accountDevices
            .Where(device => !device.Current && device.Kind is not ("phone" or "cloud"))
            .ToDictionary(device => device.Id, StringComparer.Ordinal);
        var remoteIds = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(cloudDeviceId))
        {
            remoteIds[cloudDeviceId] = cloudMachine!.Name;
        }
        if (_remoteRuntime is not null)
        {
            foreach (var peer in _remoteRuntime.Hosts.Peers.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                if (!remoteIds.ContainsKey(peer.Id))
                {
                    remoteIds[peer.Id] = peer.Name;
                }
            }
        }
        foreach (var project in _projects.Projects)
        {
            if (project.RemoteHost is { Length: > 0 } hostId && !remoteIds.ContainsKey(hostId))
            {
                remoteIds[hostId] = _remoteRuntime?.HostName(hostId) ?? hostId;
            }
        }
        if (activeKind == ProjectLocationKind.Remote && activeTarget is { Length: > 0 } activeRemote && !remoteIds.ContainsKey(activeRemote))
        {
            remoteIds[activeRemote] = _remoteRuntime?.HostName(activeRemote) ?? activeRemote;
        }
        var renderedRemoteIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (hostId, name) in remoteIds
            .OrderByDescending(kv => string.Equals(kv.Key, cloudDeviceId, StringComparison.Ordinal))
            .ThenByDescending(kv => _remoteRuntime?.Hosts.Find(kv.Key) is not null)
            .ThenBy(kv => kv.Value, StringComparer.CurrentCultureIgnoreCase))
        {
            var isCloud = string.Equals(hostId, cloudDeviceId, StringComparison.Ordinal);
            var isPaired = _remoteRuntime?.Hosts.Find(hostId) is not null;
            if (!isCloud && !isPaired && accountDevicesById.ContainsKey(hostId))
            {
                continue;
            }
            allAccountDevicesById.TryGetValue(hostId, out var accountDevice);
            var entry = BuildRemoteDevice(hostId, name, activeKey, isCloud ? cloudMachine : null, isPaired, accountDevice);
            renderedRemoteIds.Add(hostId);
            RemoteDevices.Add(entry);
            AllDevices.Add(entry);
        }

        // Same-account computers that are not paired yet. Phones cannot be switched to; Cloud is already first-class above.
        foreach (var device in accountDevicesById.Values
            .Where(device => !renderedRemoteIds.Contains(device.Id))
            .OrderByDescending(device => device.Online)
            .ThenBy(device => device.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var entry = BuildAccountDevice(device, activeKey);
            RemoteDevices.Add(entry);
            AllDevices.Add(entry);
        }

        // 3. SSH hosts (configured in ~/.ssh/config, referenced by existing projects, or currently selected)
        var sshHosts = new Dictionary<string, string>(StringComparer.Ordinal);
        if (_sshCatalog is not null)
        {
            foreach (var host in _sshCatalog.Current.Hosts)
            {
                var addr = FormatSshSubtitle(host);
                sshHosts[host.Alias] = addr;
            }
        }
        foreach (var project in _projects.Projects)
        {
            if (project.SshHost is { Length: > 0 } alias && !sshHosts.ContainsKey(alias))
            {
                sshHosts[alias] = alias;
            }
        }
        if (activeKind == ProjectLocationKind.Ssh && activeTarget is { Length: > 0 } activeSsh && !sshHosts.ContainsKey(activeSsh))
        {
            sshHosts[activeSsh] = activeSsh;
        }
        foreach (var (alias, subtitle) in sshHosts.OrderBy(kv => kv.Key, StringComparer.CurrentCultureIgnoreCase))
        {
            var entry = BuildSshDevice(alias, subtitle, activeKey);
            SshDevices.Add(entry);
            AllDevices.Add(entry);
        }

        HasRemoteDevices = RemoteDevices.Count > 0;
        HasSshDevices = SshDevices.Count > 0;
        HasMultipleDevices = AllDevices.Count > 1;
        CurrentDevice = AllDevices.FirstOrDefault(d => string.Equals(d.Key, activeKey, StringComparison.Ordinal)) ?? localEntry;
        UpdateCrossDeviceActivity();
        OnPropertyChanged(nameof(CurrentBadgeTip));
        OnPropertyChanged(nameof(ShowDeviceHeader));
        OnPropertyChanged(nameof(ShowOfflineBanner));
        OnPropertyChanged(nameof(OfflineBannerTitle));
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void RefreshActivity()
    {
        foreach (var device in AllDevices)
        {
            var (waiting, working, done) = ActivityOf(device.Key);
            device.WaitingCount = waiting;
            device.IsWorking = working;
            device.IsDone = done;
        }
        UpdateCrossDeviceActivity();
    }

    private void UpdateCrossDeviceActivity()
    {
        var activeKey = _projects.ActiveDeviceKey;
        var otherWaiting = 0;
        var otherWorking = false;
        foreach (var device in AllDevices)
        {
            if (string.Equals(device.Key, activeKey, StringComparison.Ordinal)) continue;
            otherWaiting += device.WaitingCount;
            if (device.IsWorking) otherWorking = true;
        }
        OtherWaitingCount = otherWaiting;
        HasOtherWorking = otherWorking;
    }

    private void RefreshAccountDevices(bool force = false)
    {
        if (_relay?.Account is null || _accountDevicesLoading)
        {
            return;
        }
        if (!force && _accountDevicesFetchedAt != default && DateTimeOffset.UtcNow - _accountDevicesFetchedAt < AccountDevicesCacheLifetime)
        {
            return;
        }

        _accountDevicesLoading = true;
        var generation = ++_accountDevicesGeneration;
        _ = LoadAccountDevicesAsync(generation);
    }

    private async Task LoadAccountDevicesAsync(int generation)
    {
        IReadOnlyList<RelayDevice>? devices = null;
        try
        {
            var endpoint = await _relay!.GetAsync().ConfigureAwait(false);
            if (endpoint is not null)
            {
                try
                {
                    devices = await RelayAccountClient.ListDevicesAsync(endpoint).ConfigureAwait(false);
                }
                catch (RelayException e) when (e.Failure == RelayFailure.Unauthorized)
                {
                    endpoint = await _relay.GetAsync(fresh: true).ConfigureAwait(false);
                    if (endpoint is not null)
                    {
                        devices = await RelayAccountClient.ListDevicesAsync(endpoint).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (Exception e) when (e is RelayException or IOException or OperationCanceledException)
        {
            // The cached list stays; the next opening of the switcher tries again after the short cache lifetime.
        }

        UiContext.Run(() =>
        {
            if (generation != _accountDevicesGeneration)
            {
                _accountDevicesLoading = false;
                Rebuild();
                return;
            }
            _accountDevicesLoading = false;
            _accountDevicesFetchedAt = DateTimeOffset.UtcNow;
            if (devices is not null)
            {
                _accountDevices = devices;
                _accountDevicesAccountId = _relay?.Account?.Id;
                PruneRetiredCloudOrphans();
            }
            Rebuild();
        });
    }

    private DeviceEntryViewModel BuildAccountDevice(RelayDevice device, string activeKey)
    {
        var key = DeviceKeys.Remote(device.Id);
        var custom = _projects.GetDeviceAppearance(key);
        var (waiting, working, done) = ActivityOf(key);
        var count = _projects.Projects.Count(p => DeviceKeys.Matches(p, key));
        var isCloud = device.Kind == "cloud";
        var colorIndex = isCloud ? 2 : Math.Abs(StringComparer.Ordinal.GetHashCode(device.Id)) % (ProjectService.Palette.Length - 1) + 1;
        var statusText = !device.Online
            ? AppLangResources.Get(AppLangResourceKind.DeviceStatusOffline)
            : device.PasswordAccess
                ? AppLangResources.Get(AppLangResourceKind.AccountDevicesEnterPassword)
                : AppLangResources.Get(AppLangResourceKind.SettingsRemoteHostsPair);
        var subtitleParts = new List<string>();
        if (device.Platform is { Length: > 0 } platform)
        {
            subtitleParts.Add(platform);
        }
        subtitleParts.Add(AppLangResources.Get(AppLangResourceKind.SettingsRemoteHostsViaRelay));
        if (!device.Online)
        {
            subtitleParts.Add(string.Format(
                AppLangResources.Get(AppLangResourceKind.AccountDevicesLastActive),
                device.LastSeenAt.LocalDateTime.ToString("yyyy-MM-dd HH:mm")));
        }

        return new DeviceEntryViewModel(
            key: key,
            kind: ProjectLocationKind.Remote,
            targetId: device.Id,
            name: device.Name,
            subtitle: string.Join(" · ", subtitleParts),
            statusText: statusText,
            status: device.Online ? DeviceConnectionStatus.Online : DeviceConnectionStatus.Offline,
            isCurrent: string.Equals(activeKey, key, StringComparison.Ordinal),
            customAppearance: custom,
            defaultColor: ProjectService.Palette[colorIndex],
            defaultIcon: isCloud ? LucideIconKind.Cloud : LucideIconKind.Monitor,
            image: _icons?.Load(custom?.Image),
            projectCount: count,
            waitingCount: waiting,
            isWorking: working,
            isDone: done,
            select: SelectDevice,
            changeIcon: ChangeDeviceIconAsync,
            isCloud: isCloud,
            requiresPassword: device.Online && device.PasswordAccess,
            needsPairing: device.Online && !device.PasswordAccess,
            isAccountDevice: true);
    }

    private DeviceEntryViewModel BuildLocalDevice(string activeKey)
    {
        var name = string.IsNullOrWhiteSpace(_settings?.Current.Remote.DeviceName)
            ? Environment.MachineName
            : _settings!.Current.Remote.DeviceName!.Trim();
        var key = DeviceKeys.Local;
        var custom = _projects.GetDeviceAppearance(key);
        var (waiting, working, done) = ActivityOf(key);
        var count = _projects.Projects.Count(p => DeviceKeys.Matches(p, key));
        return new DeviceEntryViewModel(
            key: key,
            kind: ProjectLocationKind.Local,
            targetId: null,
            name: name,
            subtitle: AppLangResources.Get(AppLangResourceKind.DeviceSectionLocal),
            statusText: AppLangResources.Get(AppLangResourceKind.DeviceStatusLocal),
            status: DeviceConnectionStatus.Local,
            isCurrent: string.Equals(activeKey, key, StringComparison.Ordinal),
            customAppearance: custom,
            defaultColor: ProjectService.Palette[0],
            defaultIcon: LucideIconKind.Laptop,
            image: _icons?.Load(custom?.Image),
            projectCount: count,
            waitingCount: waiting,
            isWorking: working,
            isDone: done,
            select: SelectDevice,
            changeIcon: ChangeDeviceIconAsync);
    }

    private DeviceEntryViewModel BuildRemoteDevice(
        string hostId,
        string name,
        string activeKey,
        Octopus.Remote.Relay.CloudMachineInfo? cloudMachine = null,
        bool isPaired = false,
        RelayDevice? accountDevice = null)
    {
        var key = DeviceKeys.Remote(hostId);
        var state = _remoteRuntime?.StateOf(hostId) ?? RemoteHostState.Disconnected;
        var throughRelay = _remoteRuntime?.IsThroughRelay(hostId) ?? false;
        var peer = _remoteRuntime?.Hosts.Find(hostId);
        var isCloud = cloudMachine is not null;
        var isOrphaned = !isCloud && !isPaired;
        var address = isCloud
            ? AppLangResources.Get(AppLangResourceKind.AccountCloudDeviceBadge)
            : isOrphaned
                ? AppLangResources.Get(AppLangResourceKind.DeviceOrphanedSubtitle)
                : throughRelay || peer?.Addresses.Count == 0
                    ? AppLangResources.Get(AppLangResourceKind.SettingsRemoteHostsViaRelay)
                    : peer?.Addresses.FirstOrDefault() ?? hostId;

        var (status, statusText) = state switch
        {
            RemoteHostState.Connected => (
                DeviceConnectionStatus.Online,
                AppLangResources.Get(isCloud ? AppLangResourceKind.AccountCloudStateRunning : throughRelay ? AppLangResourceKind.DeviceStatusRelay : AppLangResourceKind.DeviceStatusLan)),
            RemoteHostState.Connecting => (
                DeviceConnectionStatus.Connecting,
                isCloud
                    ? (_cloud?.ActiveWakeProgress?.Stage is { Length: > 0 } wakeStage
                        ? FormatCloudStage(wakeStage)
                        : AppLangResources.Get(AppLangResourceKind.DeviceCloudStarting))
                    : AppLangResources.Get(AppLangResourceKind.DeviceStatusConnecting)),
            _ when isCloud && cloudMachine!.State is "starting" or "provisioning" => (
                DeviceConnectionStatus.Connecting,
                AppLangResources.Get(cloudMachine.State == "provisioning" ? AppLangResourceKind.DeviceCloudProvisioning : AppLangResourceKind.DeviceCloudStarting)),
            _ when isCloud && cloudMachine!.State == "stopping" => (
                DeviceConnectionStatus.Connecting,
                AppLangResources.Get(AppLangResourceKind.DeviceCloudStopping)),
            _ when isCloud && cloudMachine!.State == "hibernated" => (
                DeviceConnectionStatus.Offline,
                AppLangResources.Get(AppLangResourceKind.AccountCloudStateHibernated)),
            _ when isCloud && cloudMachine!.State == "running" => (
                DeviceConnectionStatus.Offline,
                AppLangResources.Get(AppLangResourceKind.SettingsRemoteHostsStateOffline)),
            _ when isPaired && accountDevice is { Online: false } => (
                DeviceConnectionStatus.Offline,
                AppLangResources.Get(AppLangResourceKind.DeviceStatusOffline)),
            _ when isPaired => (
                DeviceConnectionStatus.Offline,
                AppLangResources.Get(AppLangResourceKind.SettingsRemoteHostsStateOffline)),
            _ => (
                DeviceConnectionStatus.Offline,
                AppLangResources.Get(AppLangResourceKind.DeviceStatusOffline)),
        };

        if (isCloud && status == DeviceConnectionStatus.Offline && cloudMachine!.State == "hibernated")
        {
            address = AppLangResources.Get(AppLangResourceKind.DeviceCloudHibernated);
        }

        var custom = _projects.GetDeviceAppearance(key);
        var (waiting, working, done) = ActivityOf(key);
        var count = _projects.Projects.Count(p => DeviceKeys.Matches(p, key));
        var colorIndex = isCloud ? 2 : Math.Abs(StringComparer.Ordinal.GetHashCode(hostId)) % (ProjectService.Palette.Length - 1) + 1;
        return new DeviceEntryViewModel(
            key: key,
            kind: ProjectLocationKind.Remote,
            targetId: hostId,
            name: name,
            subtitle: address,
            statusText: statusText,
            status: status,
            isCurrent: string.Equals(activeKey, key, StringComparison.Ordinal),
            customAppearance: custom,
            defaultColor: ProjectService.Palette[colorIndex],
            defaultIcon: isCloud ? LucideIconKind.Cloud : LucideIconKind.Monitor,
            image: _icons?.Load(custom?.Image),
            projectCount: count,
            waitingCount: waiting,
            isWorking: working,
            isDone: done,
            select: SelectDevice,
            changeIcon: ChangeDeviceIconAsync,
            reconnect: isOrphaned ? null : ReconnectDeviceAsync,
            isCloud: isCloud,
            cloudMachineId: cloudMachine?.Id,
            isPaired: isPaired,
            isOrphaned: isOrphaned,
            disconnect: isOrphaned ? null : DisconnectDeviceAsync,
            remove: isOrphaned ? RemoveOrphanDeviceAsync : null);
    }

    internal static string FormatCloudStage(string? stage) => stage switch
    {
        "scheduling" => AppLangResources.Get(AppLangResourceKind.AccountCloudStageScheduling),
        "starting_container" => AppLangResources.Get(AppLangResourceKind.AccountCloudStageStartingContainer),
        "waiting_host" => AppLangResources.Get(AppLangResourceKind.AccountCloudStageWaitingHost),
        "stopping_container" => AppLangResources.Get(AppLangResourceKind.AccountCloudStageStoppingContainer),
        _ => AppLangResources.Get(AppLangResourceKind.AccountCloudStateStarting),
    };

    private DeviceEntryViewModel BuildSshDevice(string alias, string subtitle, string activeKey)
    {
        var key = DeviceKeys.Ssh(alias);
        var custom = _projects.GetDeviceAppearance(key);
        var (waiting, working, done) = ActivityOf(key);
        var count = _projects.Projects.Count(p => DeviceKeys.Matches(p, key));
        return new DeviceEntryViewModel(
            key: key,
            kind: ProjectLocationKind.Ssh,
            targetId: alias,
            name: alias,
            subtitle: subtitle,
            statusText: AppLangResources.Get(AppLangResourceKind.DeviceStatusSsh),
            status: DeviceConnectionStatus.Ssh,
            isCurrent: string.Equals(activeKey, key, StringComparison.Ordinal),
            customAppearance: custom,
            defaultColor: ProjectService.Palette[7],
            defaultIcon: LucideIconKind.Terminal,
            image: _icons?.Load(custom?.Image),
            projectCount: count,
            waitingCount: waiting,
            isWorking: working,
            isDone: done,
            select: SelectDevice,
            changeIcon: ChangeDeviceIconAsync);
    }

    private (int Waiting, bool Working, bool Done) ActivityOf(string deviceKey)
    {
        if (_activity is null) return (0, false, false);
        var waiting = 0;
        var working = false;
        var done = false;
        foreach (var project in _projects.Projects)
        {
            if (!DeviceKeys.Matches(project, deviceKey)) continue;
            foreach (var item in project.Items)
            {
                switch (_activity.Of(item.Id))
                {
                    case ItemActivity.Waiting: waiting++; break;
                    case ItemActivity.Working: working = true; break;
                    case ItemActivity.Done: done = true; break;
                }
            }
        }
        return (waiting, working, done);
    }

    private static string FormatSshSubtitle(SshHost host)
    {
        var user = host.User is null ? "" : host.User + "@";
        var port = host.Port is { } p ? ":" + p : "";
        var address = user + host.HostName + port;
        return string.IsNullOrWhiteSpace(address) || address == host.Alias ? "SSH" : address;
    }

    public void SelectDevice(DeviceEntryViewModel device)
    {
        if (device.IsAccountDevice)
        {
            if (device.RequiresPassword)
            {
                CloseRequested?.Invoke(this, EventArgs.Empty);
                _ = AccessAccountDeviceAsync(device);
            }
            else if (device.NeedsPairing)
            {
                CloseRequested?.Invoke(this, EventArgs.Empty);
                _navigator.OpenSettings("remote-hosts");
            }
            return;
        }

        CloseRequested?.Invoke(this, EventArgs.Empty);
        _projects.SetActiveDevice(device.Key);
        if (device is { IsCloud: true, TargetId: { } cloudHostId })
        {
            if (device.IsOffline && _cloud is not null)
            {
                _ = _cloud.ConnectCloudHostAsync(cloudHostId);
            }
            else if (_remoteProjects is not null && device.ProjectCount == 0)
            {
                _ = _remoteProjects.ImportHostProjectsAsync(cloudHostId);
            }
            return;
        }
        if (device is { IsRemote: true, IsOrphaned: false, TargetId: { } hostId } && _remoteProjects is not null)
        {
            if (device.IsOffline)
            {
                _ = _remoteProjects.ConnectQuietlyAsync(hostId);
            }
            else if (device.ProjectCount == 0)
            {
                _ = _remoteProjects.SyncHostAsync(hostId);
            }
        }
    }

    private async Task AccessAccountDeviceAsync(DeviceEntryViewModel device)
    {
        if (_remoteRuntime is null || device.TargetId is not { } hostId)
        {
            return;
        }

        string? error = null;
        while (true)
        {
            var password = await _dialogs.AskAccessPasswordAsync(device.Name, error);
            if (password is null)
            {
                return;
            }
            try
            {
                await _remoteRuntime.AccessWithPasswordAsync(hostId, password);
                if (_remoteProjects is not null)
                {
                    await _remoteProjects.ImportHostProjectsAsync(hostId);
                }
                _projects.SetActiveDevice(device.Key);
                _accountDevicesFetchedAt = default;
                Rebuild();
                return;
            }
            catch (HandshakeException e)
            {
                error = AppLangResources.Get(e.Status switch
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
                error = AppLangResources.Get(AppLangResourceKind.AccountDevicesPasswordInvalid);
            }
            catch (IOException e)
            {
                error = string.Format(AppLangResources.Get(AppLangResourceKind.AccountDevicesUnreachable), e.Message);
            }
        }
    }

    public async Task ChangeDeviceIconAsync(DeviceEntryViewModel device)
    {
        CloseRequested?.Invoke(this, EventArgs.Empty);
        var current = _projects.GetDeviceAppearance(device.Key);
        var choice = await _dialogs.AskDeviceAppearanceAsync(
            device.Key,
            device.Name,
            device.Subtitle,
            current,
            device.DefaultColor,
            device.DefaultIcon.ToString());
        if (choice is null)
        {
            return;
        }
        var previousImage = current?.Image;
        _projects.SetDeviceAppearance(device.Key, choice.Color, choice.Icon, choice.Image);
        if (previousImage is not null && previousImage != choice.Image)
        {
            _icons?.Delete(previousImage);
        }
    }

    public async Task ReconnectDeviceAsync(DeviceEntryViewModel device)
    {
        if (device is not { IsRemote: true, IsOrphaned: false, TargetId: { } hostId }) return;
        if (device.IsCloud && _cloud is not null)
        {
            await _cloud.ConnectCloudHostAsync(hostId);
            return;
        }
        if (_remoteProjects is not null)
        {
            await _remoteProjects.ConnectQuietlyAsync(hostId);
            if (_remoteRuntime?.StateOf(hostId) == RemoteHostState.Connected && device.ProjectCount == 0)
            {
                await _remoteProjects.ImportHostProjectsAsync(hostId);
            }
            return;
        }
        if (_remoteRuntime is not null)
        {
            try { await _remoteRuntime.ConnectAsync(hostId); }
            catch (Exception e) when (e is IOException or HandshakeException or Octopus.Remote.Protocol.RemoteException
                                          or System.Net.WebSockets.WebSocketException or System.Net.Sockets.SocketException
                                          or ObjectDisposedException)
            {
            }
        }
    }

    public async Task DisconnectDeviceAsync(DeviceEntryViewModel device)
    {
        if (device is not { IsRemote: true, IsOrphaned: false, TargetId: { } hostId } || _remoteRuntime is null) return;
        await _remoteRuntime.DisconnectAsync(hostId);
    }

    public Task RemoveOrphanDeviceAsync(DeviceEntryViewModel device)
    {
        if (device is not { IsOrphaned: true, TargetId: { } hostId }) return Task.CompletedTask;
        DeleteDeviceIcon(device.Key);
        _projects.RemoveRemoteHostProjects(hostId);
        return Task.CompletedTask;
    }

    private bool _pruningOrphans;

    /// <summary>
    /// Cleans up leftover project-only ghost entries left behind by Octopus Cloud containers that were reset or deleted
    /// before automatic cleanup existed (unpaired 26-char device IDs absent from the account's live devices whose projects
    /// live under the Cloud container's <c>/home/octo</c> home directory).
    /// </summary>
    private void PruneRetiredCloudOrphans()
    {
        if (_pruningOrphans) return;
        var accountId = _relay?.Account?.Id;
        if (accountId is null || _accountDevicesAccountId != accountId || _cloud?.CloudEnabled != true)
        {
            return;
        }

        var currentCloudDeviceId = _cloud.Machine?.DeviceId;
        var knownAccountIds = _accountDevices.Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
        var orphanHostIds = _projects.Projects
            .Where(p => p.RemoteHost is { Length: > 0 })
            .GroupBy(p => p.RemoteHost!, StringComparer.Ordinal)
            .Where(group =>
            {
                var hostId = group.Key;
                if (string.Equals(hostId, currentCloudDeviceId, StringComparison.Ordinal)) return false;
                if (_remoteRuntime?.Hosts.Find(hostId) is not null) return false;
                if (knownAccountIds.Contains(hostId)) return false;
                if (!IsDeviceId(hostId)) return false;
                return group.All(IsCloudHomeProject);
            })
            .Select(group => group.Key)
            .ToList();

        if (orphanHostIds.Count == 0)
        {
            return;
        }

        _pruningOrphans = true;
        try
        {
            var fallback = !string.IsNullOrWhiteSpace(currentCloudDeviceId)
                ? DeviceKeys.Remote(currentCloudDeviceId)
                : DeviceKeys.Local;
            foreach (var hostId in orphanHostIds)
            {
                DeleteDeviceIcon(DeviceKeys.Remote(hostId));
                _projects.RemoveRemoteHostProjects(hostId, fallback);
            }
        }
        finally
        {
            _pruningOrphans = false;
        }
    }

    private void DeleteDeviceIcon(string deviceKey)
    {
        var previousImage = _projects.GetDeviceAppearance(deviceKey)?.Image;
        if (!string.IsNullOrEmpty(previousImage))
        {
            _icons?.Delete(previousImage);
        }
    }

    private static bool IsDeviceId(string value) =>
        value.Length == 26 && value.All(c => (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'));

    private static bool IsCloudHomeProject(Project project) =>
        string.Equals(project.Path, "/home/octo", StringComparison.Ordinal)
        || project.Path.StartsWith("/home/octo/", StringComparison.Ordinal);

    [RelayCommand]
    private Task ChangeCurrentIconAsync() => CurrentDevice is { } current ? ChangeDeviceIconAsync(current) : Task.CompletedTask;

    [RelayCommand]
    private Task ReconnectCurrentAsync() => CurrentDevice is { } current ? ReconnectDeviceAsync(current) : Task.CompletedTask;

    [RelayCommand]
    private void OpenRemoteHostsSettings()
    {
        CloseRequested?.Invoke(this, EventArgs.Empty);
        _navigator.OpenSettings("remote-hosts");
    }

    [RelayCommand]
    private void OpenSshSettings()
    {
        CloseRequested?.Invoke(this, EventArgs.Empty);
        _navigator.OpenSettings("ssh");
    }
}
