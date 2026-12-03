using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;

namespace Octopus.Mobile.Platform;

public sealed partial class DesktopAgentRowViewModel : ObservableObject
{
    private readonly Func<string, bool, Task> _onToggle;
    private readonly bool _ready;

    public DesktopAgentRowViewModel(RemoteHostAgentSetting agent, Func<string, bool, Task> onToggle)
    {
        Agent = agent;
        _onToggle = onToggle;
        IsEnabled = agent.Enabled;
        _ready = true;
    }

    public RemoteHostAgentSetting Agent { get; }
    public string Name => Agent.Name;
    public string Subtitle
    {
        get
        {
            if (!Agent.Installed) return MobileLangResources.Get(MobileLangResourceKind.DesktopSettingsNotInstalled);
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(Agent.Version)) parts.Add($"v{Agent.Version}");
            if (!string.IsNullOrWhiteSpace(Agent.DefaultModel)) parts.Add(Agent.DefaultModel!);
            return parts.Count > 0 ? string.Join(" · ", parts) : Agent.Id;
        }
    }

    [ObservableProperty] public partial bool IsEnabled { get; set; }

    partial void OnIsEnabledChanged(bool value)
    {
        if (_ready) _ = _onToggle(Agent.Id, value);
    }
}

public sealed partial class DesktopProviderRowViewModel : ObservableObject
{
    private readonly Func<string, bool, Task> _onToggle;
    private readonly bool _ready;

    public DesktopProviderRowViewModel(RemoteHostProviderSummary provider, Func<string, bool, Task> onToggle)
    {
        Provider = provider;
        _onToggle = onToggle;
        IsEnabled = provider.Enabled;
        _ready = true;
    }

    public RemoteHostProviderSummary Provider { get; }
    public string Name => Provider.Name;
    public string Subtitle
    {
        get
        {
            var secret = MobileLangResources.Get(Provider.HasSecret
                ? MobileLangResourceKind.DesktopSettingsSecretReady
                : MobileLangResourceKind.DesktopSettingsSecretMissing);
            return $"{Provider.Protocol} · {Provider.ModelCount} models · {secret}";
        }
    }

    [ObservableProperty] public partial bool IsEnabled { get; set; }

    partial void OnIsEnabledChanged(bool value)
    {
        if (_ready) _ = _onToggle(Provider.Id, value);
    }
}

public sealed partial class DesktopPluginRowViewModel : ObservableObject
{
    private readonly Func<string, bool, Task> _onToggle;
    private readonly bool _ready;

    public DesktopPluginRowViewModel(RemoteHostPluginSummary plugin, Func<string, bool, Task> onToggle)
    {
        Plugin = plugin;
        _onToggle = onToggle;
        IsEnabled = plugin.Enabled;
        _ready = true;
    }

    public RemoteHostPluginSummary Plugin { get; }
    public string Name => Plugin.Name;
    public string Subtitle => string.IsNullOrWhiteSpace(Plugin.LastError)
        ? $"{Plugin.Version} · {Plugin.Source} · {Plugin.State}"
        : $"{Plugin.State} · {Plugin.LastError}";

    [ObservableProperty] public partial bool IsEnabled { get; set; }

    partial void OnIsEnabledChanged(bool value)
    {
        if (_ready) _ = _onToggle(Plugin.Id, value);
    }
}

/// <summary>
/// Remote Desktop Settings Hub: manages a paired Desktop host's Agents &amp; Collab, Model Providers,
/// General &amp; Terminal preferences, Workspace Auto-Cleanup, and Plugins live over <c>host/settings/*</c>.
/// </summary>
public sealed partial class DesktopSettingsViewModel : ObservableObject, IDisposable
{
    private readonly IRemoteWorkspace _workspace;
    private readonly INavigator _navigator;
    private readonly List<RemoteHost> _hosts;
    private bool _applyingSnapshot;
    private bool _disposed;

    public DesktopSettingsViewModel(IRemoteWorkspace workspace, INavigator navigator, RemoteHost? initialHost = null)
    {
        _workspace = workspace;
        _navigator = navigator;
        _hosts = [.. workspace.Hosts.Where(h => h.IsOnline && h.IsPaired)];
        HostNames = [.. _hosts.Select(h => h.Name)];
        SurfaceLabels =
        [
            MobileLangResources.Get(MobileLangResourceKind.DesktopSettingsSurfaceGui),
            MobileLangResources.Get(MobileLangResourceKind.DesktopSettingsSurfaceTerminal),
        ];
        var idx = initialHost is not null ? _hosts.FindIndex(h => h.Id == initialHost.Id) : 0;
        SelectedHostIndex = idx >= 0 ? idx : 0;
        if (HasHosts) _ = LoadAsync();
    }

    public event Action<string>? ToastRequested;

    public IReadOnlyList<string> HostNames { get; }
    public IReadOnlyList<string> SurfaceLabels { get; }
    public bool HasHosts => _hosts.Count > 0;
    public bool HasNoHost => _hosts.Count == 0;
    public bool ShowHostPicker => _hosts.Count > 1;
    public RemoteHost? SelectedHost => SelectedHostIndex >= 0 && SelectedHostIndex < _hosts.Count ? _hosts[SelectedHostIndex] : null;

    [ObservableProperty] public partial int SelectedHostIndex { get; set; }
    [ObservableProperty] public partial string SearchQuery { get; set; } = "";
    [ObservableProperty] public partial bool IsLoading { get; private set; }
    [ObservableProperty] public partial bool IsLoaded { get; private set; }
    [ObservableProperty] public partial bool IsRunningCleanup { get; private set; }
    [ObservableProperty] public partial string? ErrorMessage { get; private set; }

    // Agents & Collab
    [ObservableProperty] public partial int SelectedSurfaceIndex { get; set; }
    [ObservableProperty] public partial bool UseSystemProxy { get; set; }
    [ObservableProperty] public partial bool CollabEnabled { get; set; }
    [ObservableProperty] public partial bool AllowRemoteHosts { get; set; }

    // General & Terminal
    [ObservableProperty] public partial bool LaunchAtLogin { get; set; }
    [ObservableProperty] public partial bool CloseToTray { get; set; }
    [ObservableProperty] public partial double DesktopTerminalFontSize { get; set; } = 13;
    [ObservableProperty] public partial bool RestoreItemsOnStartup { get; set; }
    [ObservableProperty] public partial bool ResumeAgentsOnRestart { get; set; }
    [ObservableProperty] public partial bool ConfirmMultilinePaste { get; set; }

    // Workspace Cleanup
    [ObservableProperty] public partial bool CleanupDeleteMerged { get; set; }
    [ObservableProperty] public partial bool CleanupDeleteUnchanged { get; set; }
    [ObservableProperty] public partial bool CleanupDeleteInactive { get; set; }
    [ObservableProperty] public partial int CleanupCandidateCount { get; private set; }
    [ObservableProperty] public partial string? CleanupLastSummary { get; private set; }

    public ObservableCollection<DesktopAgentRowViewModel> Agents { get; } = [];
    public ObservableCollection<DesktopProviderRowViewModel> Providers { get; } = [];
    public ObservableCollection<DesktopPluginRowViewModel> Plugins { get; } = [];

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);
    public bool HasAgents => Agents.Count > 0;
    public bool HasProviders => Providers.Count > 0;
    public bool HasNoProviders => IsLoaded && Providers.Count == 0;
    public bool HasPlugins => Plugins.Count > 0;
    public bool HasNoPlugins => IsLoaded && Plugins.Count == 0;
    public string DesktopTerminalFontText => $"{DesktopTerminalFontSize:0.#} pt";
    public string CleanupSubtitle => !string.IsNullOrWhiteSpace(CleanupLastSummary)
        ? $"{MobileLangResources.Format(MobileLangResourceKind.DesktopSettingsCleanupCandidates, CleanupCandidateCount)} · {CleanupLastSummary}"
        : MobileLangResources.Format(MobileLangResourceKind.DesktopSettingsCleanupCandidates, CleanupCandidateCount);

    public bool ShowAgentsSection => IsLoaded && Matches("智能体", "协作", "代理", "对话", "agent", "collab", "proxy", "gui");
    public bool ShowProvidersSection => IsLoaded && Matches("模型", "提供商", "api", "key", "provider", "anthropic", "openai");
    public bool ShowGeneralSection => IsLoaded && Matches("通用", "终端", "字号", "托盘", "自启", "粘贴", "general", "terminal", "font", "tray");
    public bool ShowCleanupSection => IsLoaded && Matches("清理", "分支", "工作区", "worktree", "cleanup", "branch");
    public bool ShowPluginsSection => IsLoaded && Matches("插件", "plugin", "usage", "git");

    partial void OnSelectedHostIndexChanged(int value) => _ = LoadAsync();

    partial void OnSearchQueryChanged(string value) => NotifySectionVisibility();

    partial void OnSelectedSurfaceIndexChanged(int value) => PushIfInteractive(new UpdateHostSettingsMessage { DefaultSurface = value == 0 ? "gui" : "terminal" });
    partial void OnUseSystemProxyChanged(bool value) => PushIfInteractive(new UpdateHostSettingsMessage { UseSystemProxy = value });
    partial void OnCollabEnabledChanged(bool value) => PushIfInteractive(new UpdateHostSettingsMessage { CollabEnabled = value });
    partial void OnAllowRemoteHostsChanged(bool value) => PushIfInteractive(new UpdateHostSettingsMessage { AllowRemoteHosts = value });
    partial void OnLaunchAtLoginChanged(bool value) => PushIfInteractive(new UpdateHostSettingsMessage { LaunchAtLogin = value });
    partial void OnCloseToTrayChanged(bool value) => PushIfInteractive(new UpdateHostSettingsMessage { CloseToTray = value });
    partial void OnDesktopTerminalFontSizeChanged(double value)
    {
        OnPropertyChanged(nameof(DesktopTerminalFontText));
        PushIfInteractive(new UpdateHostSettingsMessage { TerminalFontSize = value });
    }
    partial void OnRestoreItemsOnStartupChanged(bool value) => PushIfInteractive(new UpdateHostSettingsMessage { RestoreItemsOnStartup = value });
    partial void OnResumeAgentsOnRestartChanged(bool value) => PushIfInteractive(new UpdateHostSettingsMessage { ResumeAgentsOnRestart = value });
    partial void OnConfirmMultilinePasteChanged(bool value) => PushIfInteractive(new UpdateHostSettingsMessage { ConfirmMultilinePaste = value });
    partial void OnCleanupDeleteMergedChanged(bool value) => PushIfInteractive(new UpdateHostSettingsMessage { CleanupDeleteMerged = value });
    partial void OnCleanupDeleteUnchangedChanged(bool value) => PushIfInteractive(new UpdateHostSettingsMessage { CleanupDeleteUnchanged = value });
    partial void OnCleanupDeleteInactiveChanged(bool value) => PushIfInteractive(new UpdateHostSettingsMessage { CleanupDeleteInactive = value });

    [RelayCommand]
    private void Back() => _navigator.Back();

    [RelayCommand]
    private Task RefreshAsync() => LoadAsync(rescanAgents: true);

    [RelayCommand]
    private void SmallerDesktopFont() => DesktopTerminalFontSize = Math.Max(8, DesktopTerminalFontSize - 1);

    [RelayCommand]
    private void LargerDesktopFont() => DesktopTerminalFontSize = Math.Min(24, DesktopTerminalFontSize + 1);

    [RelayCommand]
    private async Task RunCleanupNowAsync()
    {
        if (_disposed || SelectedHost is not { } host || IsRunningCleanup) return;
        IsRunningCleanup = true;
        try
        {
            var result = await _workspace.RunWorkspaceCleanupAsync(host);
            if (_disposed) return;
            ToastRequested?.Invoke(result.Summary);
            await LoadAsync();
        }
        catch (IOException e)
        {
            if (!_disposed)
            {
                ErrorMessage = e.Message;
                OnPropertyChanged(nameof(HasError));
            }
        }
        finally
        {
            IsRunningCleanup = false;
        }
    }

    public async Task LoadAsync(bool rescanAgents = false)
    {
        if (_disposed || SelectedHost is not { } host || IsLoading) return;
        IsLoading = true;
        ErrorMessage = null;
        OnPropertyChanged(nameof(HasError));
        try
        {
            if (rescanAgents)
            {
                await _workspace.RefreshAgentsAsync(host, rescan: true);
                if (_disposed) return;
            }
            var snapshot = await _workspace.GetHostSettingsAsync(host);
            if (_disposed) return;
            ApplySnapshot(snapshot);
            IsLoaded = true;
            NotifySectionVisibility();
        }
        catch (IOException e)
        {
            if (!_disposed)
            {
                ErrorMessage = e.Message;
                OnPropertyChanged(nameof(HasError));
            }
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void PushIfInteractive(UpdateHostSettingsMessage update)
    {
        if (_applyingSnapshot || _disposed) return;
        _ = ApplyUpdateAsync(update);
    }

    public async Task ApplyUpdateAsync(UpdateHostSettingsMessage update)
    {
        if (_disposed || SelectedHost is not { } host) return;
        try
        {
            var updated = await _workspace.UpdateHostSettingsAsync(host, update);
            if (_disposed) return;
            ApplySnapshot(updated);
            ToastRequested?.Invoke(MobileLangResources.Get(MobileLangResourceKind.DesktopSettingsSavedToast));
        }
        catch (IOException e)
        {
            if (!_disposed)
            {
                ErrorMessage = e.Message;
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    private void ApplySnapshot(RemoteHostSettings s)
    {
        _applyingSnapshot = true;
        try
        {
            SelectedSurfaceIndex = string.Equals(s.DefaultSurface, "gui", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
            UseSystemProxy = s.UseSystemProxy;
            CollabEnabled = s.CollabEnabled;
            AllowRemoteHosts = s.AllowRemoteHosts;
            LaunchAtLogin = s.LaunchAtLogin;
            CloseToTray = s.CloseToTray;
            DesktopTerminalFontSize = s.TerminalFontSize;
            RestoreItemsOnStartup = s.RestoreItemsOnStartup;
            ResumeAgentsOnRestart = s.ResumeAgentsOnRestart;
            ConfirmMultilinePaste = s.ConfirmMultilinePaste;
            CleanupDeleteMerged = s.CleanupDeleteMerged;
            CleanupDeleteUnchanged = s.CleanupDeleteUnchanged;
            CleanupDeleteInactive = s.CleanupDeleteInactive;
            CleanupCandidateCount = s.CleanupCandidateCount;
            CleanupLastSummary = s.CleanupLastSummary;

            Agents.Clear();
            foreach (var a in s.Agents) Agents.Add(new DesktopAgentRowViewModel(a, (id, enabled) => ApplyUpdateAsync(new UpdateHostSettingsMessage { ToggleAgentId = id, ToggleAgentEnabled = enabled })));

            Providers.Clear();
            foreach (var p in s.Providers) Providers.Add(new DesktopProviderRowViewModel(p, (id, enabled) => ApplyUpdateAsync(new UpdateHostSettingsMessage { ToggleProviderId = id, ToggleProviderEnabled = enabled })));

            Plugins.Clear();
            foreach (var pl in s.Plugins) Plugins.Add(new DesktopPluginRowViewModel(pl, (id, enabled) => ApplyUpdateAsync(new UpdateHostSettingsMessage { TogglePluginId = id, TogglePluginEnabled = enabled })));
        }
        finally
        {
            _applyingSnapshot = false;
        }
        OnPropertyChanged(nameof(HasAgents));
        OnPropertyChanged(nameof(HasProviders));
        OnPropertyChanged(nameof(HasNoProviders));
        OnPropertyChanged(nameof(HasPlugins));
        OnPropertyChanged(nameof(HasNoPlugins));
        OnPropertyChanged(nameof(CleanupSubtitle));
        OnPropertyChanged(nameof(DesktopTerminalFontText));
    }

    private void NotifySectionVisibility()
    {
        OnPropertyChanged(nameof(ShowAgentsSection));
        OnPropertyChanged(nameof(ShowProvidersSection));
        OnPropertyChanged(nameof(ShowGeneralSection));
        OnPropertyChanged(nameof(ShowCleanupSection));
        OnPropertyChanged(nameof(ShowPluginsSection));
    }

    private bool Matches(params string[] keywords)
    {
        var q = SearchQuery.Trim();
        if (q.Length == 0) return true;
        foreach (var kw in keywords)
        {
            if (kw.Contains(q, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public void Dispose() => _disposed = true;
}
