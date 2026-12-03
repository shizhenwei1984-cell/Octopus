using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Mobile.Account;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Common;
using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Updates;
using Octopus.Mobile.Workspace;
using TKCode.Arc;

namespace Octopus.Mobile.Hosts;

/// <summary>
/// Scheme A root dashboard: four bottom tabs (Activity inbox, Bots, Computers, Me / Account center).
/// Aggregates cross-host waiting/working sessions into Activity and cross-host Bots with multi-chat session management into Bots.
/// </summary>
public sealed partial class HostsViewModel : ObservableObject, IDisposable
{
    public const int TabActivity = 0;
    public const int TabBots = 1;
    public const int TabHosts = 2;
    public const int TabAccount = 3;

    private readonly IRemoteWorkspace _workspace;
    private readonly IAccountSession _account;
    private readonly INavigator _navigator;
    private readonly Action<Uri> _openBrowser;
    private readonly List<RemoteHost> _watchedHosts = [];
    private readonly List<RemoteProject> _watchedProjects = [];
    private readonly List<RemoteSession> _watchedSessions = [];
    private readonly Dictionary<RemoteHost, HostRowViewModel> _hostRows = [];
    private readonly Dictionary<RemoteSession, ActivitySessionRowViewModel> _activityRows = [];
    private readonly Dictionary<RemoteHost, DeviceSwitcherRowViewModel> _deviceSwitcherRows = [];
    private readonly Dictionary<string, WorkspaceQuickChipViewModel> _quickChips = new(StringComparer.Ordinal);
    private string? _activeWorkspaceHostId;
    private bool _disposed;

    public HostsViewModel(IRemoteWorkspace workspace, IAccountSession account, INavigator navigator, Action<Uri>? openBrowser = null, MobileUpdater? updater = null)
    {
        Updater = updater ?? MobileUpdater.Unsupported;
        Updater.PropertyChanged += OnUpdaterChanged;
        _workspace = workspace;
        _account = account;
        _navigator = navigator;
        _openBrowser = openBrowser ?? (_ => { });
        IsSignedIn = account.IsSignedIn;
        Bots = new BotsTabViewModel(workspace, navigator);
        QuickSearch = new QuickSearchViewModel(workspace, navigator);
        Bots.SummaryChanged += OnBotsSummaryChanged;
        MobileHost.Voice.Changed += OnVoiceChanged;
        workspace.Hosts.CollectionChanged += OnHostsChanged;
        workspace.OtherDevices.CollectionChanged += OnOtherDevicesChanged;
        workspace.ResumingChanged += OnResumingChanged;
        workspace.CloudChanged += OnCloudChanged;
        MobileDiagnostics.PendingNoticeChanged += OnDiagnosticsNoticeChanged;
        MobileDiagnostics.CollectionEnabledChanged += OnDiagnosticsConsentChanged;
        IsResuming = workspace.IsResuming;
        SyncCrashNotice(MobileDiagnostics.PendingNotice);
        RebuildAll();
        RebuildOtherDevices();
        _ = RefreshPendingApprovalsAsync();
    }

    /// <summary>The app's updater: the "Me" tab's update row binds to it.</summary>
    public MobileUpdater Updater { get; }

    /// <summary>Cross-host Bots tab state (accordion session cards, 1-tap approvals, New Bot &amp; Link Import sheets).</summary>
    public BotsTabViewModel Bots { get; }

    /// <summary>Cross-host Global Quick Search sheet state (hosts, groups, projects, sessions, bots).</summary>
    public QuickSearchViewModel QuickSearch { get; }

    /// <summary>Unresolved ACP permission / plan approvals surfaced inline in the Activity inbox for 1-tap approval.</summary>
    public ObservableCollection<InboxApprovalCardViewModel> PendingApprovals { get; } = [];

    /// <summary>1-tap project &amp; group quick chips shown on the active Desktop workspace hero card.</summary>
    public ObservableCollection<WorkspaceQuickChipViewModel> WorkspaceQuickChips { get; } = [];

    /// <summary>Online paired Desktop computers selectable inside the Device Switcher sheet.</summary>
    public ObservableCollection<DeviceSwitcherRowViewModel> DeviceSwitcherRows { get; } = [];

    public bool HasPendingApprovals => PendingApprovals.Count > 0;
    public bool HasWorkspaceQuickChips => WorkspaceQuickChips.Count > 0;

    [ObservableProperty] public partial RemoteHost? ActiveWorkspaceHost { get; private set; }
    [ObservableProperty] public partial bool IsDeviceSwitcherOpen { get; set; }
    public bool HasActiveWorkspaceHost => ActiveWorkspaceHost is not null;
    public bool CanSwitchDevices => Online.Count > 1;
    public string ActiveWorkspaceHostName => ActiveWorkspaceHost?.Name ?? "";
    public string ActiveWorkspaceHostInitial => ActiveWorkspaceHost?.Name.Trim() is { Length: > 0 } n
        ? char.ToUpperInvariant(n[0]).ToString()
        : "O";
    public string ActiveWorkspaceHostSubtitle => ActiveWorkspaceHost is { } h
        ? $"{LinkNameOf(h.Link)} · {MobileLangResources.Format(MobileLangResourceKind.ProjectCount, h.Projects.Count)}"
        : "";
    public bool ShowSearchAction => IsActivityTab || IsHostsTab;

    /// <summary>Active bottom tab: 0 = Activity, 1 = Bots, 2 = Computers, 3 = Me.</summary>
    [ObservableProperty] public partial int SelectedTab { get; set; } = TabActivity;

    public bool IsActivityTab => SelectedTab == TabActivity;
    public bool IsBotsTab => SelectedTab == TabBots;
    public bool IsHostsTab => SelectedTab == TabHosts;
    public bool IsAccountTab => SelectedTab == TabAccount;

    /// <summary>Shows the dismissible update reminder banner on Activity, Bots &amp; Computers tabs; Me tab has its own full section.</summary>
    public bool ShowUpdateBanner => Updater.IsBannerVisible && !IsAccountTab;

    public string CurrentTabTitle => SelectedTab switch
    {
        TabBots => MobileLangResources.Get(MobileLangResourceKind.TabBots),
        TabHosts => MobileLangResources.Get(MobileLangResourceKind.TabHosts),
        TabAccount => MobileLangResources.Get(MobileLangResourceKind.TabMe),
        _ => MobileLangResources.Get(MobileLangResourceKind.TabActivity),
    };

    /// <summary>"Bots", with a pending count while any Bot work item or chat needs attention.</summary>
    public string BotsTabLabel => Bots.TotalNeedsCount > 0
        ? MobileLangResources.Format(MobileLangResourceKind.TabBotsBadge, Bots.TotalNeedsCount)
        : MobileLangResources.Get(MobileLangResourceKind.TabBots);

    /// <summary>"Me", with a dot while a newer version waits in the update row.</summary>
    public string MeTabLabel => Updater.HasNews
        ? MobileLangResources.Get(MobileLangResourceKind.TabMeUpdate)
        : MobileLangResources.Get(MobileLangResourceKind.TabMe);

    public string ActivityTabLabel => AttentionSessions.Count > 0
        ? MobileLangResources.Format(MobileLangResourceKind.TabActivityBadge, AttentionSessions.Count)
        : MobileLangResources.Get(MobileLangResourceKind.TabActivity);

    /// <summary>Native badge text for <c>arc:GlassTab</c> on the Activity tab (null hides, "99+" caps).</summary>
    public string? ActivityTabBadge => AttentionSessions.Count > 0
        ? (AttentionSessions.Count > 99 ? "99+" : AttentionSessions.Count.ToString())
        : null;

    /// <summary>Numeric badge count for <c>arc:LiquidTabBarItem</c> on the Activity tab (0 hides).</summary>
    public int ActivityTabBadgeCount => AttentionSessions.Count;

    /// <summary>Native badge text for <c>arc:GlassTab</c> on the Bots tab.</summary>
    public string? BotsTabBadge => Bots.TotalNeedsCount > 0
        ? (Bots.TotalNeedsCount > 99 ? "99+" : Bots.TotalNeedsCount.ToString())
        : null;

    /// <summary>Numeric badge count for <c>arc:LiquidTabBarItem</c> on the Bots tab (0 hides).</summary>
    public int BotsTabBadgeCount => Bots.TotalNeedsCount;

    /// <summary>Dot badge (<c>""</c>) for <c>arc:GlassTab</c> on the Me tab when an update is available.</summary>
    public string? MeTabBadge => Updater.HasNews ? "" : null;

    /// <summary>Numeric badge count for <c>arc:LiquidTabBarItem</c> on the Me tab (1 while an update waits).</summary>
    public int MeTabBadgeCount => Updater.HasNews ? 1 : 0;

    private static readonly Geometry UsageBarsIcon = StreamGeometry.Parse("M18 20V10 M12 20V4 M6 20v-6");

    /// <summary>Contextual icon for Scheme A's detached floating glass FAB beside the bottom <c>GlassTabBar</c>.</summary>
    public Geometry HomeFabIcon => SelectedTab switch
    {
        TabBots => ArcIcons.Plus,
        TabHosts => ArcIcons.Plus,
        TabAccount => UsageBarsIcon,
        _ => ArcIcons.Search,
    };

    /// <summary>Contextual accessible name for Scheme A's detached floating glass FAB.</summary>
    public string HomeFabAutomationName => SelectedTab switch
    {
        TabBots => MobileLangResources.Get(MobileLangResourceKind.BotsNewButton),
        TabHosts => MobileLangResources.Get(MobileLangResourceKind.AddHost),
        TabAccount => MobileLangResources.Get(MobileLangResourceKind.UsageTitle),
        _ => MobileLangResources.Get(MobileLangResourceKind.GlobalSearchTitle),
    };

    [RelayCommand]
    private void RunHomeFab()
    {
        switch (SelectedTab)
        {
            case TabBots:
                if (Bots.OpenNewBotCommand.CanExecute(null)) Bots.OpenNewBotCommand.Execute(null);
                break;
            case TabHosts:
                if (AddHostCommand.CanExecute(null)) AddHostCommand.Execute(null);
                break;
            case TabAccount:
                if (OpenUsageCommand.CanExecute(null)) OpenUsageCommand.Execute(null);
                break;
            default:
                if (OpenQuickSearchCommand.CanExecute(null)) OpenQuickSearchCommand.Execute(null);
                break;
        }
    }

    public ObservableCollection<ActivitySessionRowViewModel> AttentionSessions { get; } = [];
    public ObservableCollection<ActivitySessionRowViewModel> WorkingSessions { get; } = [];
    public ObservableCollection<HostRowViewModel> Online { get; } = [];
    public ObservableCollection<HostRowViewModel> Offline { get; } = [];
    public ObservableCollection<HostRowViewModel> Unpaired { get; } = [];
    /// <summary>The account's phones, this one too: named under "Other devices", never opened.</summary>
    public ObservableCollection<AccountDeviceRowViewModel> OtherDevices { get; } = [];

    [ObservableProperty] public partial bool HasAttention { get; private set; }
    [ObservableProperty] public partial bool HasWorking { get; private set; }
    [ObservableProperty] public partial bool HasOnline { get; private set; }
    [ObservableProperty] public partial bool HasOffline { get; private set; }
    [ObservableProperty] public partial bool HasUnpaired { get; private set; }
    [ObservableProperty] public partial bool IsEmpty { get; private set; }
    [ObservableProperty] public partial bool HasOtherDevices { get; private set; }
    /// <summary>"Other devices" is folded open; it starts folded.</summary>
    [ObservableProperty] public partial bool IsOtherDevicesOpen { get; set; }
    /// <summary>The account sheet (its name and "Sign out") is showing.</summary>
    [ObservableProperty] public partial bool IsAccountOpen { get; set; }
    /// <summary>The sheet of a phone used without an account ("Sign in", "Leave local network mode") is showing.</summary>
    [ObservableProperty] public partial bool IsLocalOpen { get; set; }
    /// <summary>True while background-to-foreground connection probe and snapshot recovery runs asynchronously.</summary>
    [ObservableProperty] public partial bool IsResuming { get; private set; }
    [ObservableProperty] public partial bool ShowCrashNotice { get; set; }
    [ObservableProperty] public partial AlertTone CrashNoticeTone { get; private set; } = AlertTone.Danger;
    [ObservableProperty] public partial string CrashNoticeTitle { get; private set; } = "";
    [ObservableProperty] public partial string CrashNoticeSubtitle { get; private set; } = "";
    [ObservableProperty] public partial bool IsCloudBusy { get; private set; }
    [ObservableProperty] public partial string? CloudErrorText { get; private set; }
    [ObservableProperty] public partial bool IsCloudCoWorkRequired { get; private set; }

    public bool IsCloudEnabled => IsSignedIn && _workspace.IsCloudEnabled;
    public MobileCloudMachine? CloudMachine => IsCloudEnabled ? _workspace.CloudMachine : null;
    public bool HasCloudMachine => CloudMachine is not null;
    public bool ShowCloudProvisionCard => IsCloudEnabled && !HasCloudMachine;
    public bool ShowMeCloudCard => IsCloudEnabled;
    public bool HasCloudError => !string.IsNullOrEmpty(CloudErrorText);
    public bool IsCloudRunning => CloudMachine is { State: "running" };
    public bool IsCloudHibernated => CloudMachine is { State: "hibernated" };
    public bool IsCloudTransitioning => CloudMachine is { State: "provisioning" or "starting" or "stopping" };
    public bool CanStartCloud => !IsCloudBusy && IsCloudHibernated;
    public bool CanStopCloud => !IsCloudBusy && IsCloudRunning;
    public bool CanOpenCloudWorkspace => !IsCloudBusy && HasCloudMachine && !IsCloudTransitioning && CloudMachine?.State is not ("suspended" or "failed");

    public string CloudMachineName => CloudMachine?.Name ?? MobileLangResources.Get(MobileLangResourceKind.CloudFreeTitle);

    public string CloudProvisionButtonText => MobileLangResources.Get(
        IsCloudBusy ? MobileLangResourceKind.CloudProvisioning : MobileLangResourceKind.CloudProvisionButton);

    public string CloudStateText => CloudMachine?.State switch
    {
        "running" => MobileLangResources.Get(MobileLangResourceKind.CloudStateRunning),
        "hibernated" => MobileLangResources.Get(MobileLangResourceKind.CloudStateHibernated),
        "starting" => MobileLangResources.Get(MobileLangResourceKind.CloudStateStarting),
        "provisioning" => MobileLangResources.Get(MobileLangResourceKind.CloudStateProvisioning),
        "stopping" => MobileLangResources.Get(MobileLangResourceKind.CloudStateStopping),
        "suspended" => MobileLangResources.Get(MobileLangResourceKind.CloudStateSuspended),
        "failed" => MobileLangResources.Get(MobileLangResourceKind.CloudStateFailed),
        _ => CloudMachine?.State ?? "",
    };

    public string CloudStageText => IsCloudTransitioning && !string.IsNullOrWhiteSpace(CloudMachine?.Stage)
        ? FormatCloudStage(CloudMachine!.Stage)
        : "";

    public bool HasCloudStageText => CloudStageText.Length > 0;

    public string CloudSpecText => CloudMachine is { } m
        ? $"{m.CpuMilli / 1000.0:0.#} vCPU · {m.MemoryMb / 1024.0:0.#} GB RAM · {m.DiskGb} GB · {m.TrafficGb} GB/mo"
        : MobileLangResources.Get(MobileLangResourceKind.CloudFreeSpec);

    public string CloudUsageText => CloudMachine is { } m
        ? MobileLangResources.Format(
            MobileLangResourceKind.CloudUsageSummary,
            FormatCloudBytes(m.TotalTrafficBytes),
            FormatCloudBytes(m.TrafficLimitBytes),
            FormatCloudBytes(m.DiskPeakBytes),
            FormatCloudBytes(m.DiskLimitBytes))
        : "";

    partial void OnIsCloudBusyChanged(bool value) => NotifyCloudDerived();
    partial void OnCloudErrorTextChanged(string? value)
    {
        if (string.IsNullOrEmpty(value)) IsCloudCoWorkRequired = false;
        OnPropertyChanged(nameof(HasCloudError));
    }

    private void OnCloudChanged() => NotifyCloudDerived();

    private void NotifyCloudDerived()
    {
        OnPropertyChanged(nameof(IsCloudEnabled));
        OnPropertyChanged(nameof(CloudMachine));
        OnPropertyChanged(nameof(HasCloudMachine));
        OnPropertyChanged(nameof(ShowCloudProvisionCard));
        OnPropertyChanged(nameof(ShowMeCloudCard));
        OnPropertyChanged(nameof(IsCloudRunning));
        OnPropertyChanged(nameof(IsCloudHibernated));
        OnPropertyChanged(nameof(IsCloudTransitioning));
        OnPropertyChanged(nameof(CanStartCloud));
        OnPropertyChanged(nameof(CanStopCloud));
        OnPropertyChanged(nameof(CanOpenCloudWorkspace));
        OnPropertyChanged(nameof(CloudMachineName));
        OnPropertyChanged(nameof(CloudProvisionButtonText));
        OnPropertyChanged(nameof(CloudStateText));
        OnPropertyChanged(nameof(CloudStageText));
        OnPropertyChanged(nameof(HasCloudStageText));
        OnPropertyChanged(nameof(CloudSpecText));
        OnPropertyChanged(nameof(CloudUsageText));
    }

    internal static string FormatCloudStage(string? stage) => stage switch
    {
        "scheduling" => MobileLangResources.Get(MobileLangResourceKind.CloudStageScheduling),
        "starting_container" => MobileLangResources.Get(MobileLangResourceKind.CloudStageStartingContainer),
        "waiting_host" => MobileLangResources.Get(MobileLangResourceKind.CloudStageWaitingHost),
        "stopping_container" => MobileLangResources.Get(MobileLangResourceKind.CloudStageStoppingContainer),
        _ => MobileLangResources.Get(MobileLangResourceKind.CloudStateStarting),
    };

    private static string FormatCloudBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024L * 1024) return $"{bytes / 1024.0:0.#} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):0.#} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):0.##} GB";
    }

    partial void OnShowCrashNoticeChanged(bool value)
    {
        if (!value && MobileDiagnostics.PendingNotice is not null)
        {
            MobileDiagnostics.DismissPendingNotice();
        }
    }

    public bool IsActivityAllClear => HasHosts && !HasAttention && !HasWorking;
    public bool HasHosts => !IsEmpty;
    public int AttentionCount => AttentionSessions.Count;

    /// <summary>Fixed for the page's life: signing in or out replaces the page.</summary>
    public bool IsSignedIn { get; }
    public bool IsSignedOut => !IsSignedIn;
    public string AccountName => IsSignedIn
        ? _account.Name ?? MobileLangResources.Get(MobileLangResourceKind.Account)
        : MobileLangResources.Get(MobileLangResourceKind.NotSignedIn);
    public string AccountInitial
    {
        get
        {
            var name = _account.Name?.Trim();
            return string.IsNullOrEmpty(name) ? "O" : char.ToUpperInvariant(name[0]).ToString();
        }
    }

    public string? ActiveServerUrl => !string.IsNullOrWhiteSpace(_account.Server) ? _account.Server : _account.OfficialServer;
    public string ServerHostDisplay => WelcomeViewModel.FormatHost(ActiveServerUrl) ?? "octoterm.si";
    public string AccountHostSummary => MobileLangResources.Format(MobileLangResourceKind.MeHostSummary, ServerHostDisplay, Online.Count);
    public string AccountStatusBadge => MobileLangResources.Get(IsSignedIn ? MobileLangResourceKind.MeStatusOnline : MobileLangResourceKind.MeStatusLocal);
    public string UpgradeBannerHint => WelcomeViewModel.FormatHost(_account.OfficialServer) is { Length: > 0 } host
        ? MobileLangResources.Format(MobileLangResourceKind.UpgradeBannerHint, host)
        : MobileLangResources.Get(MobileLangResourceKind.UpgradeBannerHintGeneric);
    public string SignInButtonText => WelcomeViewModel.FormatHost(_account.OfficialServer) is { Length: > 0 } host
        ? MobileLangResources.Format(MobileLangResourceKind.SignInWithOfficial, host)
        : MobileLangResources.Get(MobileLangResourceKind.SignInStart);

    public Uri? AccountWebUri
    {
        get
        {
            if (!IsSignedIn || string.IsNullOrWhiteSpace(ActiveServerUrl)) return null;
            var raw = ActiveServerUrl.Trim();
            if (!raw.Contains("://", StringComparison.Ordinal)) raw = "https://" + raw;
            return Uri.TryCreate(raw.TrimEnd('/') + "/account", UriKind.Absolute, out var uri) ? uri : null;
        }
    }

    public Uri? CoWorkBindUri
    {
        get
        {
            if (string.IsNullOrWhiteSpace(ActiveServerUrl)) return null;
            var raw = ActiveServerUrl.Trim();
            if (!raw.Contains("://", StringComparison.Ordinal)) raw = "https://" + raw;
            return Uri.TryCreate(raw.TrimEnd('/') + "/account?view=settings", UriKind.Absolute, out var uri) ? uri : null;
        }
    }

    public bool HasAccountWeb => AccountWebUri is not null;

    /// <summary>What an empty list says: nothing of the account has remote access on, or nothing was added yet.</summary>
    public string EmptyText => MobileLangResources.Get(IsSignedIn ? MobileLangResourceKind.HostsEmpty : MobileLangResourceKind.HostsEmptyLocal);

    partial void OnSelectedTabChanged(int value)
    {
        OnPropertyChanged(nameof(IsActivityTab));
        OnPropertyChanged(nameof(IsBotsTab));
        OnPropertyChanged(nameof(IsHostsTab));
        OnPropertyChanged(nameof(IsAccountTab));
        OnPropertyChanged(nameof(ShowSearchAction));
        OnPropertyChanged(nameof(CurrentTabTitle));
        OnPropertyChanged(nameof(ShowUpdateBanner));
        OnPropertyChanged(nameof(HomeFabIcon));
        OnPropertyChanged(nameof(HomeFabAutomationName));
    }

    partial void OnActiveWorkspaceHostChanged(RemoteHost? value)
    {
        OnPropertyChanged(nameof(HasActiveWorkspaceHost));
        OnPropertyChanged(nameof(ActiveWorkspaceHostName));
        OnPropertyChanged(nameof(ActiveWorkspaceHostInitial));
        OnPropertyChanged(nameof(ActiveWorkspaceHostSubtitle));
    }

    partial void OnIsEmptyChanged(bool value)
    {
        OnPropertyChanged(nameof(HasHosts));
        OnPropertyChanged(nameof(IsActivityAllClear));
    }

    /// <summary>The header row of the folded section: its name and how many devices are in it.</summary>
    public string OtherDevicesTitle => MobileLangResources.Format(MobileLangResourceKind.OtherDevicesTitle, OtherDevices.Count);

    partial void OnHasAttentionChanged(bool value) => OnPropertyChanged(nameof(IsActivityAllClear));
    partial void OnHasWorkingChanged(bool value) => OnPropertyChanged(nameof(IsActivityAllClear));

    [RelayCommand]
    private void SelectTab(int tab) => SelectedTab = tab;

    [RelayCommand]
    private void SelectAccountTab() => SelectedTab = TabAccount;

    [RelayCommand]
    private void ToggleOtherDevices() => IsOtherDevicesOpen = !IsOtherDevicesOpen;

    [RelayCommand]
    private void OpenAccount()
    {
        if (_account.IsSignedIn) IsAccountOpen = true;
        else IsLocalOpen = true;
    }

    /// <summary>A computer by its address or pairing link: also one the account does not know.</summary>
    [RelayCommand]
    private void AddHost() => _navigator.ShowAddHost();

    [RelayCommand]
    private void SignIn()
    {
        IsLocalOpen = false;
        _navigator.ShowSignIn();
    }

    [RelayCommand]
    private void OpenCustomServer() => _navigator.ShowCustomServer();

    public BadgeTone DiagnosticsBadgeTone => MobileDiagnostics.IsCollectionEnabled ? BadgeTone.Success : BadgeTone.Neutral;
    public string DiagnosticsBadgeText => MobileLangResources.Get(
        MobileDiagnostics.IsCollectionEnabled ? MobileLangResourceKind.DiagnosticsStatusOn : MobileLangResourceKind.DiagnosticsStatusOff);

    /// <summary>Some voice engine could work on this phone: the "Voice input" row shows.</summary>
    public bool IsVoiceSupported => MobileHost.Voice.IsSupported;

    /// <summary>The engine voice input uses now, under the row.</summary>
    public string VoiceEngineName => Voice.VoiceService.NameOf(MobileHost.Voice.Settings.Engine);

    [RelayCommand]
    private void OpenVoiceSettings() => _navigator.ShowVoiceSettings();

    [RelayCommand]
    private void OpenSettings() => _navigator.ShowSettings();

    [RelayCommand]
    private void OpenDiagnostics() => _navigator.ShowDiagnostics();

    [RelayCommand]
    private void OpenQuickSearch() => QuickSearch.Open();

    [RelayCommand]
    private void OpenDeviceSwitcher()
    {
        if (Online.Count > 1) IsDeviceSwitcherOpen = true;
        else if (ActiveWorkspaceHost is { } host) _navigator.ShowHost(host);
    }

    [RelayCommand]
    private void OpenActiveWorkspace()
    {
        if (ActiveWorkspaceHost is { } host) _navigator.ShowHost(host);
    }

    [RelayCommand]
    private void OpenUsage() => _navigator.ShowUsage(ActiveWorkspaceHost);

    [RelayCommand]
    private void OpenTunnels() => _navigator.ShowTunnels(ActiveWorkspaceHost);

    [RelayCommand]
    private void OpenDesktopSettings() => _navigator.ShowDesktopSettings(ActiveWorkspaceHost);

    [RelayCommand]
    private async Task ProvisionCloudAsync()
    {
        if (IsCloudBusy) return;
        IsCloudBusy = true;
        CloudErrorText = null;
        try
        {
            await _workspace.ProvisionCloudAsync();
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            SetCloudError(e);
        }
        finally
        {
            IsCloudBusy = false;
        }
    }

    [RelayCommand]
    private async Task StartCloudAsync()
    {
        if (IsCloudBusy) return;
        IsCloudBusy = true;
        CloudErrorText = null;
        try
        {
            var host = await _workspace.WakeCloudAsync();
            if (host is not null && host.IsOnline && host.IsPaired)
            {
                _navigator.ShowHost(host);
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            SetCloudError(e);
        }
        finally
        {
            IsCloudBusy = false;
        }
    }

    [RelayCommand]
    private async Task StopCloudAsync()
    {
        if (IsCloudBusy || CloudMachine is not { Id.Length: > 0 } m) return;
        IsCloudBusy = true;
        CloudErrorText = null;
        try
        {
            await _workspace.StopCloudAsync(m.Id);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            SetCloudError(e);
        }
        finally
        {
            IsCloudBusy = false;
        }
    }

    [RelayCommand]
    private async Task OpenCloudWorkspaceAsync()
    {
        if (IsCloudBusy || CloudMachine is not { } m) return;
        var existing = !string.IsNullOrWhiteSpace(m.DeviceId)
            ? _workspace.Hosts.FirstOrDefault(h => string.Equals(h.Id, m.DeviceId, StringComparison.Ordinal))
            : null;
        if (existing is { IsOnline: true, IsPaired: true })
        {
            _navigator.ShowHost(existing);
            return;
        }

        IsCloudBusy = true;
        CloudErrorText = null;
        try
        {
            var ready = existing is { IsOnline: true }
                ? await _workspace.ConnectCloudHostAsync(existing)
                : await _workspace.WakeCloudAsync(existing);
            if (ready is not null)
            {
                _navigator.ShowHost(ready);
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            SetCloudError(e);
        }
        finally
        {
            IsCloudBusy = false;
        }
    }

    private void WakeAndOpenCloudHost(RemoteHost host) => _ = WakeAndOpenCloudHostCoreAsync(host);

    private async Task WakeAndOpenCloudHostCoreAsync(RemoteHost host)
    {
        if (IsCloudBusy) return;
        IsCloudBusy = true;
        CloudErrorText = null;
        try
        {
            var ready = await _workspace.WakeCloudAsync(host);
            if (ready is not null) _navigator.ShowHost(ready);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            SetCloudError(e);
        }
        finally
        {
            IsCloudBusy = false;
        }
    }

    private void ConnectAndOpenCloudHost(RemoteHost host) => _ = ConnectAndOpenCloudHostCoreAsync(host);

    private async Task ConnectAndOpenCloudHostCoreAsync(RemoteHost host)
    {
        if (IsCloudBusy) return;
        IsCloudBusy = true;
        CloudErrorText = null;
        try
        {
            var ready = await _workspace.ConnectCloudHostAsync(host);
            if (ready is not null && ready.IsPaired)
            {
                _navigator.ShowHost(ready);
            }
        }
        catch (Octopus.Remote.Security.HandshakeException)
        {
            // Cloud host disabled auto-trust: fall back to access password / pairing flow.
            GetIn(host);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            SetCloudError(e);
        }
        finally
        {
            IsCloudBusy = false;
        }
    }

    private void SetCloudError(Exception e)
    {
        var coworkRequired = e.Message.Contains("cowork_required", StringComparison.OrdinalIgnoreCase);
        IsCloudCoWorkRequired = coworkRequired;
        CloudErrorText = coworkRequired
            ? MobileLangResources.Get(MobileLangResourceKind.CloudCoWorkRequired)
            : MobileLangResources.Format(MobileLangResourceKind.CloudActionFailed, e.Message);
    }

    [RelayCommand]
    private void OpenCoWorkBindPage()
    {
        if (CoWorkBindUri is { } uri) _openBrowser(uri);
    }

    public void SelectActiveWorkspaceHost(RemoteHost host)
    {
        _activeWorkspaceHostId = host.Id;
        IsDeviceSwitcherOpen = false;
        RebuildActiveWorkspace();
    }

    [RelayCommand]
    private void DismissCrashNotice() => MobileDiagnostics.DismissPendingNotice();

    private void OnVoiceChanged() => Avalonia.Threading.Dispatcher.UIThread.Post(() => OnPropertyChanged(nameof(VoiceEngineName)));

    [RelayCommand]
    private void OpenAccountWeb()
    {
        if (AccountWebUri is { } uri) _openBrowser(uri);
    }

    /// <summary>Back to the welcome page. The computers stay paired.</summary>
    [RelayCommand]
    private void LeaveLocal()
    {
        IsLocalOpen = false;
        _account.LeaveLocalOnly();
    }

    /// <summary>Reads the account's computers again; the page asks while it is showing.</summary>
    public async Task RefreshAsync()
    {
        await _workspace.RefreshAsync();
        await RefreshPendingApprovalsAsync();
    }

    /// <summary>Fetches unresolved ACP permission/plan approvals across online paired hosts for inline Activity inbox cards.</summary>
    public async Task RefreshPendingApprovalsAsync()
    {
        if (_disposed || MobileHost.IsBackgrounded) return;
        var hosts = _workspace.Hosts.Where(h => h.IsOnline && h.IsPaired && _workspace.SupportsAcpInbox(h)).ToList();
        if (hosts.Count == 0)
        {
            if (PendingApprovals.Count > 0)
            {
                PendingApprovals.Clear();
                OnPropertyChanged(nameof(HasPendingApprovals));
            }
            return;
        }
        var results = await Task.WhenAll(hosts.Select(h => _workspace.ListPendingApprovalsAsync(h)));
        if (_disposed) return;
        var incoming = results.SelectMany(list => list).ToList();
        var existingByKey = PendingApprovals.ToDictionary(c => c.Key, StringComparer.Ordinal);
        var next = new List<InboxApprovalCardViewModel>(incoming.Count);
        foreach (var approval in incoming)
        {
            var key = $"{approval.Host.Id}\0{approval.ItemId}\0{approval.EntryId}";
            if (existingByKey.TryGetValue(key, out var existing))
            {
                next.Add(existing);
            }
            else
            {
                next.Add(new InboxApprovalCardViewModel(approval, RespondPendingApprovalAsync, OpenApprovalSession));
            }
        }
        MobileCollectionSync.SyncByReference(PendingApprovals, next);
        OnPropertyChanged(nameof(HasPendingApprovals));
    }

    private async Task RespondPendingApprovalAsync(RemotePendingApproval approval, string optionId)
    {
        try
        {
            await _workspace.RespondPendingApprovalAsync(approval, optionId);
            var key = $"{approval.Host.Id}\0{approval.ItemId}\0{approval.EntryId}";
            for (var i = PendingApprovals.Count - 1; i >= 0; i--)
            {
                if (string.Equals(PendingApprovals[i].Key, key, StringComparison.Ordinal))
                {
                    PendingApprovals.RemoveAt(i);
                }
            }
            OnPropertyChanged(nameof(HasPendingApprovals));
            RebuildActivity();
        }
        catch (IOException)
        {
        }
    }

    private void OpenApprovalSession(RemotePendingApproval approval)
    {
        var session = approval.Host.Projects
            .FirstOrDefault(p => p.Id == approval.ProjectId)?
            .Sessions.FirstOrDefault(s => s.Id == approval.ItemId);
        if (session is not null) _navigator.ShowSession(session);
        else _navigator.ShowHost(approval.Host);
    }

    [RelayCommand]
    private void SignOut()
    {
        IsAccountOpen = false;
        _account.SignOut();
    }

    public void Dispose()
    {
        _disposed = true;
        _workspace.Hosts.CollectionChanged -= OnHostsChanged;
        _workspace.OtherDevices.CollectionChanged -= OnOtherDevicesChanged;
        _workspace.ResumingChanged -= OnResumingChanged;
        _workspace.CloudChanged -= OnCloudChanged;
        MobileDiagnostics.PendingNoticeChanged -= OnDiagnosticsNoticeChanged;
        MobileDiagnostics.CollectionEnabledChanged -= OnDiagnosticsConsentChanged;
        Updater.PropertyChanged -= OnUpdaterChanged;
        Bots.SummaryChanged -= OnBotsSummaryChanged;
        MobileHost.Voice.Changed -= OnVoiceChanged;
        Bots.Dispose();
        UnwatchAll();
        ClearRows();
    }

    private void OnDiagnosticsConsentChanged(bool _) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            OnPropertyChanged(nameof(DiagnosticsBadgeTone));
            OnPropertyChanged(nameof(DiagnosticsBadgeText));
        });

    private void OnDiagnosticsNoticeChanged(PendingCrashNotice? notice)
    {
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) SyncCrashNotice(notice);
        else Avalonia.Threading.Dispatcher.UIThread.Post(() => SyncCrashNotice(notice));
    }

    private void SyncCrashNotice(PendingCrashNotice? notice)
    {
        if (notice is null)
        {
            ShowCrashNotice = false;
            CrashNoticeTitle = "";
            CrashNoticeSubtitle = "";
            return;
        }
        ShowCrashNotice = true;
        CrashNoticeTone = notice.IsRecovered ? AlertTone.Warning : AlertTone.Danger;
        CrashNoticeTitle = MobileLangResources.Get(
            notice.IsRecovered
                ? MobileLangResourceKind.DiagnosticsBannerRecoveredTitle
                : MobileLangResourceKind.DiagnosticsBannerCrashTitle);
        CrashNoticeSubtitle = $"{notice.ReportId} · {notice.Summary}";
    }

    private void OnResumingChanged(bool resuming) => IsResuming = resuming;

    private void OnBotsSummaryChanged()
    {
        OnPropertyChanged(nameof(BotsTabLabel));
        OnPropertyChanged(nameof(BotsTabBadge));
        OnPropertyChanged(nameof(BotsTabBadgeCount));
    }

    private void OnHostsChanged(object? sender, NotifyCollectionChangedEventArgs e) => RebuildAll();

    private void OnOtherDevicesChanged(object? sender, NotifyCollectionChangedEventArgs e) => RebuildOtherDevices();

    private void RebuildOtherDevices()
    {
        OtherDevices.Clear();
        foreach (var device in _workspace.OtherDevices) OtherDevices.Add(new AccountDeviceRowViewModel(device));
        HasOtherDevices = OtherDevices.Count > 0;
        OnPropertyChanged(nameof(OtherDevicesTitle));
    }

    private void OnUpdaterChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MobileUpdater.HasNews) or nameof(MobileUpdater.State))
        {
            OnPropertyChanged(nameof(MeTabLabel));
            OnPropertyChanged(nameof(MeTabBadge));
            OnPropertyChanged(nameof(MeTabBadgeCount));
        }
        if (e.PropertyName is nameof(MobileUpdater.IsBannerVisible) or nameof(MobileUpdater.State)) OnPropertyChanged(nameof(ShowUpdateBanner));
    }

    private void OnActivityStructureChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        UnwatchAll();
        WatchAll();
        RebuildActivity();
    }

    private void OnHostChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(RemoteHost.Link) or nameof(RemoteHost.IsPaired) or nameof(RemoteHost.AcceptsPassword)
            or nameof(RemoteHost.IsCloud) or nameof(RemoteHost.CloudState) or nameof(RemoteHost.CloudStage))
        {
            RebuildAll();
        }
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RemoteSession.Activity)) RebuildActivity();
    }

    private void RebuildAll()
    {
        UnwatchAll();
        WatchAll();
        RebuildHosts(updateWorkspace: false);
        RebuildActivity(updateWorkspace: false);
        RebuildActiveWorkspace();
    }

    private void WatchAll()
    {
        foreach (var host in _workspace.Hosts)
        {
            host.PropertyChanged += OnHostChanged;
            host.Projects.CollectionChanged += OnActivityStructureChanged;
            _watchedHosts.Add(host);
            foreach (var project in host.Projects)
            {
                project.Sessions.CollectionChanged += OnActivityStructureChanged;
                _watchedProjects.Add(project);
                foreach (var session in project.Sessions)
                {
                    session.PropertyChanged += OnSessionChanged;
                    _watchedSessions.Add(session);
                }
            }
        }
    }

    private void UnwatchAll()
    {
        foreach (var host in _watchedHosts)
        {
            host.PropertyChanged -= OnHostChanged;
            host.Projects.CollectionChanged -= OnActivityStructureChanged;
        }
        foreach (var project in _watchedProjects) project.Sessions.CollectionChanged -= OnActivityStructureChanged;
        foreach (var session in _watchedSessions) session.PropertyChanged -= OnSessionChanged;
        _watchedHosts.Clear();
        _watchedProjects.Clear();
        _watchedSessions.Clear();
    }

    private void OpenHostRow(RemoteHost host)
    {
        // Offline desktop hosts are informational only, whereas a hibernated Octopus Cloud host wakes on tap.
        if (!host.IsOnline)
        {
            if (host.IsCloudHibernated) WakeAndOpenCloudHost(host);
            return;
        }
        if (host.IsPaired) _navigator.ShowHost(host);
        else if (host.IsCloud) ConnectAndOpenCloudHost(host);
        else GetIn(host);
    }

    private void RebuildHosts(bool updateWorkspace = true)
    {
        var nextOnline = new List<HostRowViewModel>();
        var nextOffline = new List<HostRowViewModel>();
        var nextUnpaired = new List<HostRowViewModel>();
        var seen = new HashSet<RemoteHost>();
        foreach (var host in _workspace.Hosts)
        {
            seen.Add(host);
            if (!_hostRows.TryGetValue(host, out var row))
            {
                row = new HostRowViewModel(host, OpenHostRow);
                _hostRows[host] = row;
            }
            if (!host.IsOnline) nextOffline.Add(row);
            else if (host.IsPaired) nextOnline.Add(row);
            else nextUnpaired.Add(row);
        }
        MobileCollectionSync.SyncByReference(Online, nextOnline);
        MobileCollectionSync.SyncByReference(Offline, nextOffline);
        MobileCollectionSync.SyncByReference(Unpaired, nextUnpaired);
        foreach (var host in _hostRows.Keys.Where(h => !seen.Contains(h)).ToList())
        {
            _hostRows[host].Dispose();
            _hostRows.Remove(host);
        }
        HasOnline = Online.Count > 0;
        HasOffline = Offline.Count > 0;
        HasUnpaired = Unpaired.Count > 0;
        IsEmpty = _workspace.Hosts.Count == 0;
        OnPropertyChanged(nameof(AccountHostSummary));
        OnPropertyChanged(nameof(CanSwitchDevices));
        if (updateWorkspace) RebuildActiveWorkspace();
    }

    private void RebuildActiveWorkspace()
    {
        var onlineHosts = _workspace.Hosts.Where(h => h.IsOnline && h.IsPaired).ToList();
        var chosen = !string.IsNullOrWhiteSpace(_activeWorkspaceHostId)
            ? onlineHosts.FirstOrDefault(h => string.Equals(h.Id, _activeWorkspaceHostId, StringComparison.Ordinal))
            : null;
        chosen ??= onlineHosts.FirstOrDefault();
        _activeWorkspaceHostId = chosen?.Id;
        ActiveWorkspaceHost = chosen;
        OnPropertyChanged(nameof(ActiveWorkspaceHostSubtitle));

        var nextSwitchers = new List<DeviceSwitcherRowViewModel>(onlineHosts.Count);
        var seenSwitchers = new HashSet<RemoteHost>();
        foreach (var h in onlineHosts)
        {
            seenSwitchers.Add(h);
            var isSelected = ReferenceEquals(h, chosen);
            if (!_deviceSwitcherRows.TryGetValue(h, out var row))
            {
                row = new DeviceSwitcherRowViewModel(h, isSelected, SelectActiveWorkspaceHost);
                _deviceSwitcherRows[h] = row;
            }
            else
            {
                row.Update(isSelected);
            }
            nextSwitchers.Add(row);
        }
        MobileCollectionSync.SyncByReference(DeviceSwitcherRows, nextSwitchers);
        foreach (var host in _deviceSwitcherRows.Keys.Where(h => !seenSwitchers.Contains(h)).ToList())
        {
            _deviceSwitcherRows.Remove(host);
        }

        var nextChips = new List<WorkspaceQuickChipViewModel>();
        var seenChips = new HashSet<string>(StringComparer.Ordinal);
        if (chosen is not null)
        {
            foreach (var group in chosen.ProjectGroups)
            {
                var key = $"{chosen.Id}\0G\0{group.Id}";
                seenChips.Add(key);
                var activeCount = 0;
                foreach (var p in chosen.Projects)
                {
                    if (!string.Equals(p.GroupId, group.Id, StringComparison.Ordinal)) continue;
                    foreach (var s in p.Sessions)
                    {
                        if (s.Activity != SessionActivity.Idle) activeCount++;
                    }
                }
                var color = string.IsNullOrWhiteSpace(group.Color) ? ProjectGroupEditorViewModel.Palette[0] : group.Color;
                if (!_quickChips.TryGetValue(key, out var chip))
                {
                    var targetHost = chosen;
                    chip = new WorkspaceQuickChipViewModel(key, group.Name, color, activeCount, isGroup: true, () => _navigator.ShowHost(targetHost));
                    _quickChips[key] = chip;
                }
                else
                {
                    chip.Update(group.Name, color, activeCount);
                }
                nextChips.Add(chip);
            }
            var shownProjects = 0;
            foreach (var project in chosen.Projects)
            {
                if (shownProjects++ >= 8) break;
                var key = $"{chosen.Id}\0P\0{project.Id}";
                seenChips.Add(key);
                var activeCount = 0;
                foreach (var s in project.Sessions)
                {
                    if (s.Activity != SessionActivity.Idle) activeCount++;
                }
                if (!_quickChips.TryGetValue(key, out var chip))
                {
                    var p = project;
                    chip = new WorkspaceQuickChipViewModel(key, p.Name, p.Color, activeCount, isGroup: false, () => _navigator.ShowProjectHub(p));
                    _quickChips[key] = chip;
                }
                else
                {
                    chip.Update(project.Name, project.Color, activeCount);
                }
                nextChips.Add(chip);
            }
        }
        MobileCollectionSync.SyncByReference(WorkspaceQuickChips, nextChips);
        foreach (var key in _quickChips.Keys.Where(k => !seenChips.Contains(k)).ToList())
        {
            _quickChips.Remove(key);
        }
        OnPropertyChanged(nameof(HasWorkspaceQuickChips));
    }

    private static string LinkNameOf(HostLink link) => MobileLangResources.Get(link switch
    {
        HostLink.Lan => MobileLangResourceKind.LinkLan,
        HostLink.Relay => MobileLangResourceKind.LinkRelay,
        _ => MobileLangResourceKind.LinkOffline,
    });

    // A computer of the account that is not paired: its access password when it takes one, else the six digits.
    private void GetIn(RemoteHost host)
    {
        if (host.AcceptsPassword) _navigator.ShowAccessPassword(host);
        else _navigator.ShowPairing(host);
    }

    private void RebuildActivity(bool updateWorkspace = true)
    {
        var nextAttention = new List<ActivitySessionRowViewModel>();
        var nextWorking = new List<ActivitySessionRowViewModel>();
        var seen = new HashSet<RemoteSession>();
        foreach (var host in _workspace.Hosts)
        {
            if (!host.IsPaired || !host.IsOnline) continue;
            foreach (var project in host.Projects)
            {
                foreach (var session in project.Sessions)
                {
                    if (session.Activity is SessionActivity.Waiting or SessionActivity.Error)
                    {
                        seen.Add(session);
                        nextAttention.Add(GetOrCreateActivityRow(session));
                    }
                    else if (session.Activity == SessionActivity.Working)
                    {
                        seen.Add(session);
                        nextWorking.Add(GetOrCreateActivityRow(session));
                    }
                }
            }
        }
        MobileCollectionSync.SyncByReference(AttentionSessions, nextAttention);
        MobileCollectionSync.SyncByReference(WorkingSessions, nextWorking);
        foreach (var session in _activityRows.Keys.Where(s => !seen.Contains(s)).ToList())
        {
            _activityRows[session].Dispose();
            _activityRows.Remove(session);
        }
        HasAttention = AttentionSessions.Count > 0;
        HasWorking = WorkingSessions.Count > 0;
        OnPropertyChanged(nameof(AttentionCount));
        OnPropertyChanged(nameof(ActivityTabLabel));
        OnPropertyChanged(nameof(ActivityTabBadge));
        OnPropertyChanged(nameof(ActivityTabBadgeCount));
        OnPropertyChanged(nameof(IsActivityAllClear));
        if (updateWorkspace) RebuildActiveWorkspace();
    }

    private ActivitySessionRowViewModel GetOrCreateActivityRow(RemoteSession session)
    {
        if (!_activityRows.TryGetValue(session, out var row))
        {
            row = new ActivitySessionRowViewModel(session, _navigator.ShowSession);
            _activityRows[session] = row;
        }
        return row;
    }

    private void ClearRows()
    {
        foreach (var row in _hostRows.Values) row.Dispose();
        foreach (var row in _activityRows.Values) row.Dispose();
        _hostRows.Clear();
        _activityRows.Clear();
        _deviceSwitcherRows.Clear();
        _quickChips.Clear();
        Online.Clear();
        Offline.Clear();
        Unpaired.Clear();
        AttentionSessions.Clear();
        WorkingSessions.Clear();
        DeviceSwitcherRows.Clear();
        WorkspaceQuickChips.Clear();
    }
}

/// <summary>One cross-host session row in the Scheme A Activity inbox: names the host, project/branch, preview and status.</summary>
public sealed partial class ActivitySessionRowViewModel : ObservableObject, IDisposable
{
    private readonly Action<RemoteSession> _open;

    public ActivitySessionRowViewModel(RemoteSession session, Action<RemoteSession> open)
    {
        Session = session;
        _open = open;
        var agent = session.AgentId is null ? null : session.Project.Host.Agents.FirstOrDefault(a => a.Id == session.AgentId);
        IsAgent = session.Kind == SessionKind.Agent;
        Initial = agent?.Initial ?? (IsAgent ? "A" : "");
        Tint = agent is not null && Color.TryParse(agent.Color, out var color) ? new SolidColorBrush(color) : null;
        session.PropertyChanged += OnSessionChanged;
    }

    public RemoteSession Session { get; }
    public bool IsAgent { get; }
    public bool IsTerminal => !IsAgent;
    public string Initial { get; }
    public IBrush? Tint { get; }
    public string Title => Session.Title;
    public string ContextLine => (Session.WorkspaceBranch is { Length: > 0 } branch
        ? $"{Session.Project.Name} ({branch}) · {Session.Project.Host.Name}"
        : $"{Session.Project.Name} · {Session.Project.Host.Name}")
        + (SessionRowViewModel.OriginOf(Session) is { } origin ? $" · {origin}" : "");
    public string? Preview => Session.Preview;
    public bool HasPreview => !string.IsNullOrEmpty(Session.Preview);
    public string? WorkspaceTaskKey => Session.WorkspaceTaskKey;
    public bool HasWorkspaceTask => !string.IsNullOrEmpty(Session.WorkspaceTaskKey);
    public bool IsWaiting => Session.Activity == SessionActivity.Waiting;
    public bool IsWorking => Session.Activity == SessionActivity.Working;
    public bool IsError => Session.Activity == SessionActivity.Error;
    public bool HasStatus => Session.Activity != SessionActivity.Idle;
    public string StatusText => SessionRowViewModel.StatusOf(Session.Activity);

    [RelayCommand]
    private void Open() => _open(Session);

    public void Dispose() => Session.PropertyChanged -= OnSessionChanged;

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(RemoteSession.Title):
                OnPropertyChanged(nameof(Title));
                break;
            case nameof(RemoteSession.Preview):
                OnPropertyChanged(nameof(Preview));
                OnPropertyChanged(nameof(HasPreview));
                break;
            case nameof(RemoteSession.WorkspaceBranch):
            case nameof(RemoteSession.ParentItemId):
            case nameof(RemoteSession.OriginDevice):
            case nameof(RemoteSession.OriginSession):
                OnPropertyChanged(nameof(ContextLine));
                break;
            case nameof(RemoteSession.WorkspaceTaskKey):
                OnPropertyChanged(nameof(WorkspaceTaskKey));
                OnPropertyChanged(nameof(HasWorkspaceTask));
                break;
            case nameof(RemoteSession.Activity):
                OnPropertyChanged(nameof(IsWaiting));
                OnPropertyChanged(nameof(IsWorking));
                OnPropertyChanged(nameof(IsError));
                OnPropertyChanged(nameof(HasStatus));
                OnPropertyChanged(nameof(StatusText));
                break;
            case null or "":
                OnPropertyChanged(string.Empty);
                break;
        }
    }
}

/// <summary>One computer in the list: how it is reached, and how many of its sessions wait, failed or work.</summary>
public sealed partial class HostRowViewModel : ObservableObject, IDisposable
{
    private readonly Action<RemoteHost> _open;
    private readonly List<RemoteProject> _projects = [];
    private readonly List<RemoteSession> _sessions = [];

    public HostRowViewModel(RemoteHost host, Action<RemoteHost> open)
    {
        Host = host;
        _open = open;
        host.PropertyChanged += OnHostChanged;
        host.Projects.CollectionChanged += OnStructureChanged;
        Watch();
    }

    public RemoteHost Host { get; }
    public string Name => Host.Name;
    public bool IsCloud => Host.IsCloud;
    public bool IsCloudHibernated => Host.IsCloudHibernated;
    public bool IsCloudTransitioning => Host.IsCloudTransitioning;
    public bool IsOnline => Host.IsOnline;
    public bool IsPaired => Host.IsPaired;
    public bool IsLan => Host.Link == HostLink.Lan;
    /// <summary>Offline desktop hosts are drawn faded; hibernated/waking cloud hosts stay active and tappable.</summary>
    public bool IsDimmed => !Host.IsOnline && !Host.IsCloudHibernated && !Host.IsCloudTransitioning;
    public string LinkLabel => Host.IsCloud
        ? MobileLangResources.Get(MobileLangResourceKind.CloudBadge)
        : MobileLangResources.Get(Host.Link == HostLink.Lan ? MobileLangResourceKind.LinkLan : MobileLangResourceKind.LinkRelay);
    /// <summary>A paired, online host opens; an unpaired one connects/pairs; a hibernated cloud host wakes on tap.</summary>
    public bool CanOpen => Host.IsOnline || Host.IsCloudHibernated;
    public bool ShowChevron => Host.IsOnline && Host.IsPaired;
    public Geometry RowIcon => Host.IsCloud ? CloudGlyphGeometry : ArcIcons.Monitor;

    private static readonly Geometry CloudGlyphGeometry = Geometry.Parse("M17.5 19H9a7 7 0 1 1 6.71-9h1.79a4.5 4.5 0 1 1 0 9Z");

    public string Summary
    {
        get
        {
            if (Host.IsCloudTransitioning)
            {
                return !string.IsNullOrWhiteSpace(Host.CloudStage)
                    ? HostsViewModel.FormatCloudStage(Host.CloudStage)
                    : MobileLangResources.Get(Host.CloudState == "provisioning" ? MobileLangResourceKind.CloudStateProvisioning : MobileLangResourceKind.CloudStateStarting);
            }
            if (Host.IsCloudHibernated)
            {
                return MobileLangResources.Get(MobileLangResourceKind.CloudHibernatedHint);
            }
            if (!Host.IsOnline)
            {
                return Host.LastSeen is { } seen ? LastSeenText(seen, DateTimeOffset.Now) : MobileLangResources.Get(MobileLangResourceKind.LinkOffline);
            }
            var link = LinkLabel;
            return Host.IsPaired ? link + " · " + string.Format(MobileLangResources.Get(MobileLangResourceKind.ProjectCount), Host.Projects.Count)
                : Host.IsCloud ? link + " · " + MobileLangResources.Get(MobileLangResourceKind.CloudConnectAction)
                : Host.AcceptsPassword ? link + " · " + MobileLangResources.Get(MobileLangResourceKind.HostAccessByPassword)
                : link;
        }
    }

    private int Count(SessionActivity activity) => _sessions.Count(session => session.Activity == activity);

    public bool IsWaiting => Host.IsPaired && Count(SessionActivity.Waiting) > 0;
    public bool IsError => Host.IsPaired && !IsWaiting && Count(SessionActivity.Error) > 0;
    public bool IsWorking => (Host.IsPaired && !IsWaiting && !IsError && Count(SessionActivity.Working) > 0) || Host.IsCloudTransitioning;
    /// <summary>The pill says "Pair"/"Connect"/"Wake" for actionable unpaired or hibernated cloud hosts.</summary>
    public bool IsPairAction => (!Host.IsPaired && Host.IsOnline) || Host.IsCloudHibernated;
    /// <summary>Not paired, online, and it takes its access password: the pill has a lock.</summary>
    public bool IsPasswordAction => !Host.IsCloud && !Host.IsPaired && Host.IsOnline && Host.AcceptsPassword;
    public bool HasPill => IsWaiting || IsError || IsWorking || IsPairAction;
    public bool IsIdle => Host.IsOnline && Host.IsPaired && !HasPill;

    public string PillText =>
        Host.IsCloudTransitioning ? MobileLangResources.Get(Host.CloudState == "provisioning" ? MobileLangResourceKind.CloudStateProvisioning : MobileLangResourceKind.CloudStateStarting)
        : Host.IsCloudHibernated ? MobileLangResources.Get(MobileLangResourceKind.CloudWakeAction)
        : Host.IsCloud && !Host.IsPaired && Host.IsOnline ? MobileLangResources.Get(MobileLangResourceKind.CloudConnectAction)
        : IsPasswordAction ? MobileLangResources.Get(MobileLangResourceKind.AccessPasswordAction)
        : IsPairAction ? MobileLangResources.Get(MobileLangResourceKind.Pair)
        : IsWaiting ? string.Format(MobileLangResources.Get(MobileLangResourceKind.WaitingCount), Count(SessionActivity.Waiting))
        : IsError ? string.Format(MobileLangResources.Get(MobileLangResourceKind.ErrorCount), Count(SessionActivity.Error))
        : IsWorking ? string.Format(MobileLangResources.Get(MobileLangResourceKind.WorkingCount), Count(SessionActivity.Working))
        : "";

    [RelayCommand(CanExecute = nameof(CanOpen))]
    private void Open() => _open(Host);

    /// <summary>"Online just now", "Online 5 minutes ago", "Online 3 days ago"; the date when it is longer ago than a month.</summary>
    public static string LastSeenText(DateTimeOffset seen, DateTimeOffset now)
    {
        var ago = now - seen;
        if (ago < TimeSpan.FromMinutes(1)) return MobileLangResources.Get(MobileLangResourceKind.LastSeenJustNow);
        if (ago < TimeSpan.FromHours(1)) return MobileLangResources.Format(MobileLangResourceKind.LastSeenMinutes, (int)ago.TotalMinutes);
        if (ago < TimeSpan.FromDays(1)) return MobileLangResources.Format(MobileLangResourceKind.LastSeenHours, (int)ago.TotalHours);
        if (ago < TimeSpan.FromDays(31)) return MobileLangResources.Format(MobileLangResourceKind.LastSeenDays, (int)ago.TotalDays);
        return MobileLangResources.Format(MobileLangResourceKind.LastSeen, seen.LocalDateTime.ToString("yyyy-MM-dd"));
    }

    public void Dispose()
    {
        Host.PropertyChanged -= OnHostChanged;
        Host.Projects.CollectionChanged -= OnStructureChanged;
        Unwatch();
    }

    private void Watch()
    {
        foreach (var project in Host.Projects)
        {
            project.Sessions.CollectionChanged += OnStructureChanged;
            _projects.Add(project);
            foreach (var session in project.Sessions)
            {
                session.PropertyChanged += OnSessionChanged;
                _sessions.Add(session);
            }
        }
    }

    private void Unwatch()
    {
        foreach (var project in _projects) project.Sessions.CollectionChanged -= OnStructureChanged;
        foreach (var session in _sessions) session.PropertyChanged -= OnSessionChanged;
        _projects.Clear();
        _sessions.Clear();
    }

    private void OnStructureChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        Unwatch();
        Watch();
        OnPropertyChanged(string.Empty);
    }

    private void OnHostChanged(object? sender, PropertyChangedEventArgs e)
    {
        OnPropertyChanged(string.Empty);
        OpenCommand.NotifyCanExecuteChanged();
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Only session Activity affects the host row's Waiting/Error/Working pill counts; ignore high-frequency Preview/Title updates.
        if (!string.IsNullOrEmpty(e.PropertyName) && e.PropertyName != nameof(RemoteSession.Activity)) return;
        OnPropertyChanged(nameof(IsWaiting));
        OnPropertyChanged(nameof(IsError));
        OnPropertyChanged(nameof(IsWorking));
        OnPropertyChanged(nameof(HasPill));
        OnPropertyChanged(nameof(IsIdle));
        OnPropertyChanged(nameof(PillText));
    }
}

/// <summary>A phone of the account under "Other devices": its name, "This phone" for itself, and when it was online. Not opened.</summary>
public sealed class AccountDeviceRowViewModel(AccountDevice device)
{
    public AccountDevice Device { get; } = device;
    public string Name => Device.Name;
    public bool IsCurrent => Device.IsCurrent;
    public string Summary
    {
        get
        {
            var state = Device.IsCurrent ? MobileLangResources.Get(MobileLangResourceKind.ThisPhoneSummary)
                : Device.IsOnline ? MobileLangResources.Get(MobileLangResourceKind.HostsOnline)
                : Device.LastSeen is { } seen ? HostRowViewModel.LastSeenText(seen, DateTimeOffset.Now)
                : MobileLangResources.Get(MobileLangResourceKind.LinkOffline);
            return Device.Platform is { Length: > 0 } platform ? platform + " · " + state : state;
        }
    }
}
