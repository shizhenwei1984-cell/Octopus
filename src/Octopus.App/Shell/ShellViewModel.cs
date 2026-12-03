using Avalonia.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Octopus.App.Activity;
using Octopus.App.Appearance;
using Octopus.App.Bots;
using Octopus.App.Bots.Groups;
using Octopus.App.Common;
using Octopus.App.Explorer.Subagent;
using Octopus.App.Launcher;
using Octopus.App.Localization;
using Octopus.App.Plugins.Marketplace;
using Octopus.App.RunConfigs;
using Octopus.App.Services;
using Octopus.App.Shell.Chrome;
using Octopus.App.Shell.Keymap;
using Octopus.App.Sidebar;
using Octopus.App.Workspace;
using Octopus.Storage;

namespace Octopus.App.Shell;

/// <summary>The main window: sidebar state, the settings overlay, and the keyboard shortcuts.</summary>
public sealed partial class ShellViewModel : ObservableObject, IRecipient<OpenSubagentPanelRequested>, IRecipient<FocusSubagentRequested>, IRecipient<OpenBotSettingsRequested>, IRecipient<OpenBotGroupRightPanelRequested>, IDisposable
{
    public const double MinPanelWidth = 200;
    public const double MaxPanelWidth = 420;
    public const double MinRightPanelWidth = 220;
    public const double MinSubagentPanelWidth = 400;
    public const double MaxRightPanelWidth = 900;

    private readonly ISettingsStore _settings;
    private readonly ThemeService _theme;
    private readonly double _baseLeftInset;
    private readonly IAppKeymap _keymap;
    private readonly IItemOpener _opener;
    private readonly IWorkspaceCommands _workspaceCommands;
    private readonly ISettingsNavigator _navigator;
    private readonly SettingsNavigator _navigatorEvents;
    private readonly Octopus.App.Plugins.PluginPanels? _pluginPanels;
    private readonly IProjectService _projects;
    private readonly ISubagentService? _subagents;
    private readonly IBotService? _bots;
    private readonly IBotGroupService? _botGroups;
    private readonly Octopus.Core.Usage.IUsageBudgetGuard? _budgetGuard;
    private readonly WorkbenchLayoutService? _layout;
    private readonly Activity.IItemActivityService? _activity;
    private readonly Octopus.Agents.IAgentCatalog? _agentCatalog;
    private string? _lastProjectId;

    public ShellViewModel(
        ISettingsStore settings,
        ThemeService theme,
        IWindowChrome chrome,
        IAppKeymap keymap,
        IItemOpener opener,
        IWorkspaceCommands workspaceCommands,
        IProjectService projects,
        SettingsNavigator navigator,
        DeviceSwitcherViewModel deviceSwitcher,
        Account.AccountViewModel account,
        ProjectRailViewModel rail,
        ProjectPanelViewModel panel,
        WorkspaceViewModel workspace,
        LauncherViewModel launcher,
        Octopus.App.Updates.UpdateCardViewModel updateCard,
        Octopus.App.StarPrompt.StarPromptViewModel starPrompt,
        Octopus.App.CoWorkPrompt.CoWorkPromptViewModel coWorkPrompt,
        Octopus.App.Plugins.PluginPanels? pluginPanels = null,
        ISubagentService? subagents = null,
        IBotService? bots = null,
        BotPanelViewModel? botPanel = null,
        BotRightPanelViewModel? botRightPanel = null,
        IBotGroupService? botGroups = null,
        BotGroupRightPanelViewModel? botGroupRightPanel = null,
        Octopus.Core.Usage.IUsageBudgetGuard? budgetGuard = null,
        PluginMarketplaceViewModel? pluginMarketplace = null,
        WorkbenchLayoutService? layout = null,
        CodexSidebarViewModel? codexSidebar = null,
        QuickJump.QuickJumpViewModel? quickJump = null,
        RunConfigsViewModel? runConfigs = null,
        Activity.IItemActivityService? activity = null,
        Octopus.Agents.IAgentCatalog? agentCatalog = null,
        Octopus.App.Onboarding.OnboardingViewModel? onboarding = null)
    {
        _settings = settings;
        _theme = theme;
        _keymap = keymap;
        _opener = opener;
        _workspaceCommands = workspaceCommands;
        _navigator = navigator;
        _navigatorEvents = navigator;
        _pluginPanels = pluginPanels;
        _projects = projects;
        _subagents = subagents;
        _bots = bots;
        _botGroups = botGroups;
        _budgetGuard = budgetGuard;
        _layout = layout;
        _activity = activity;
        _agentCatalog = agentCatalog;
        CodexSidebar = codexSidebar;
        PluginMarketplace = pluginMarketplace;
        _layout?.Changed += OnLayoutOrSettingsChanged;
        _settings.Changed += OnLayoutOrSettingsChanged;
        _keymap.Changed += OnKeymapChanged;
        _activity?.Changed += OnActivityChanged;
        if (PluginMarketplace is not null)
        {
            IsPluginMarketplaceMode = PluginMarketplace.IsActive;
            PluginMarketplace.ActiveChanged += OnPluginMarketplaceActiveChanged;
        }
        if (_budgetGuard is not null)
        {
            RefreshBudgetBanner(_budgetGuard.CurrentStatus);
            _budgetGuard.Changed += OnBudgetGuardChanged;
        }
        _theme.DensityChanged += OnThemeDensityChanged;
        projects.Changed += OnProjectsChanged;
        _bots?.Changed += OnBotsChanged;
        _botGroups?.Changed += OnBotGroupsChanged;
        BotPanel = botPanel;
        BotRightPanel = botRightPanel;
        BotGroupRightPanel = botGroupRightPanel;
        RefreshBotModeState();
        ReadProject();
        IsRightPanelOpen = settings.Current.RightPanel.IsOpen;
        RightPanelWidth = Math.Clamp(settings.Current.RightPanel.Width, MinRightPanelWidth, MaxRightPanelWidth);
        _navigatorEvents.Requested += OnSettingsRequested;
        _pluginPanels?.OpenRequested += OnPluginPanelOpenRequested;
        DeviceSwitcher = deviceSwitcher;
        DeviceSwitcher.Changed += OnDeviceSwitcherChanged;
        Account = account;
        DeviceSwitcher.OwnerAccount = account;
        Account.PropertyChanged += OnAccountChanged;
        Rail = rail;
        RefreshSidebarAttention();
        Panel = panel;
        Workspace = workspace;
        Workspace.PropertyChanged += OnWorkspacePropertyChanged;
        Launcher = launcher;
        RunConfigs = runConfigs;
        UpdateCard = updateCard;
        StarPrompt = starPrompt;
        CoWorkPrompt = coWorkPrompt;
        Onboarding = onboarding;
        QuickJump = quickJump ?? new QuickJump.QuickJumpViewModel(
            projects,
            keymap,
            opener,
            workspaceCommands,
            navigator,
            devices: deviceSwitcher,
            bots: bots,
            botGroups: botGroups,
            marketplace: pluginMarketplace);
        QuickJump.ConfigureShell(Execute, () => IsBotMode, CreateChatForCurrentBot);
        _baseLeftInset = chrome.LeftInset;
        LeftInset = _baseLeftInset;
        ShowsCaptionButtons = chrome.ShowsCaptionButtons;
        IsSidebarCollapsed = settings.Current.Sidebar.IsCollapsed;
        PanelWidth = Math.Clamp(settings.Current.Sidebar.Width, MinPanelWidth, MaxPanelWidth);
        WeakReferenceMessenger.Default.Register<OpenSubagentPanelRequested>(this);
        WeakReferenceMessenger.Default.Register<FocusSubagentRequested>(this);
        WeakReferenceMessenger.Default.Register<OpenBotSettingsRequested>(this);
        WeakReferenceMessenger.Default.Register<OpenBotGroupRightPanelRequested>(this);
    }

    private void OnLayoutOrSettingsChanged(object? sender, EventArgs e) => UiContext.Run(SyncLayoutState);

    private void OnKeymapChanged(object? sender, EventArgs e) => UiContext.Run(NotifyShortcutHintsChanged);

    private void OnPluginMarketplaceActiveChanged(object? sender, EventArgs e) => UiContext.Run(() =>
    {
        if (PluginMarketplace is null) return;
        IsPluginMarketplaceMode = PluginMarketplace.IsActive;
        if (IsPluginMarketplaceMode && IsSidebarCollapsed)
        {
            IsSidebarCollapsed = false;
        }
        RefreshCollapsedLead();
    });

    private void OnActivityChanged(object? sender, string itemId) => UiContext.Run(RefreshSidebarAttention);

    private void OnBudgetGuardChanged(object? sender, Octopus.Core.Usage.UsageBudgetStatus st) =>
        UiContext.Run(() => RefreshBudgetBanner(st));

    private void OnThemeDensityChanged(object? sender, UiDensityMetrics _)
    {
        OnPropertyChanged(nameof(RailWidth));
        OnPropertyChanged(nameof(LeftColumnWidth));
    }

    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e)
    {
        if (e.Kind == ProjectChangeKind.CurrentProject)
        {
            PluginMarketplace?.SetActive(false);
            if (_bots?.IsBotMode == true)
            {
                _bots.SetBotMode(false);
            }
        }
        if (e.Kind is ProjectChangeKind.Projects or ProjectChangeKind.CurrentProject or ProjectChangeKind.Active or ProjectChangeKind.Items or ProjectChangeKind.ItemTitle or ProjectChangeKind.Workspaces or ProjectChangeKind.Device)
        {
            var relocatedCurrent = e.Kind == ProjectChangeKind.Projects
                && e.PreviousPath is not null
                && ReferenceEquals(e.Project, _projects.Current);
            ReadProject(forceContextNotify: relocatedCurrent);
        }
    }

    private void OnBotsChanged(object? sender, BotChangedEventArgs e)
    {
        if (e.Kind == BotChangeKind.Mode && _bots?.IsBotMode == true)
        {
            PluginMarketplace?.SetActive(false);
        }
        if (e.Kind is BotChangeKind.Mode or BotChangeKind.CurrentBot or BotChangeKind.Bots or BotChangeKind.Chats or BotChangeKind.ActiveChat)
        {
            UiContext.Run(RefreshBotModeState);
        }
    }

    private void OnBotGroupsChanged(object? sender, BotGroupChangedEventArgs e)
    {
        if (e.Kind is BotGroupChangeKind.Selection or BotGroupChangeKind.Groups)
        {
            UiContext.Run(RefreshBotModeState);
        }
    }

    private void OnSettingsRequested(object? sender, string? section) => SettingsRequested?.Invoke(this, section);

    private void OnPluginPanelOpenRequested(object? sender, string panelId)
    {
        IsRightPanelOpen = true;
        PluginPanelOpenRequested?.Invoke(this, panelId);
    }

    private void OnDeviceSwitcherChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(StatusDeviceName));
        OnPropertyChanged(nameof(StatusModeText));
    }

    private void OnWorkspacePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WorkspaceViewModel.ShowDockLayout))
        {
            OnPropertyChanged(nameof(ShowWorkspaceToolbar));
            OnPropertyChanged(nameof(ShowRunConfigsButton));
        }
    }

    public void Dispose()
    {
        _layout?.Changed -= OnLayoutOrSettingsChanged;
        _settings.Changed -= OnLayoutOrSettingsChanged;
        _keymap.Changed -= OnKeymapChanged;
        _activity?.Changed -= OnActivityChanged;
        PluginMarketplace?.ActiveChanged -= OnPluginMarketplaceActiveChanged;
        _budgetGuard?.Changed -= OnBudgetGuardChanged;
        _theme.DensityChanged -= OnThemeDensityChanged;
        _projects.Changed -= OnProjectsChanged;
        _bots?.Changed -= OnBotsChanged;
        _botGroups?.Changed -= OnBotGroupsChanged;
        _navigatorEvents.Requested -= OnSettingsRequested;
        _pluginPanels?.OpenRequested -= OnPluginPanelOpenRequested;
        DeviceSwitcher.Changed -= OnDeviceSwitcherChanged;
        Account.PropertyChanged -= OnAccountChanged;
        Workspace.PropertyChanged -= OnWorkspacePropertyChanged;
        QuickJump.Dispose();
        WeakReferenceMessenger.Default.UnregisterAll(this);
    }

    public QuickJump.QuickJumpViewModel QuickJump { get; }

    public DeviceSwitcherViewModel DeviceSwitcher { get; }
    /// <summary>Top-bar account capsule, centered sign-in dialog, and account menu (Scheme B).</summary>
    public Account.AccountViewModel Account { get; }
    public ProjectRailViewModel Rail { get; }
    public ProjectPanelViewModel Panel { get; }
    public CodexSidebarViewModel? CodexSidebar { get; }
    public PluginMarketplaceViewModel? PluginMarketplace { get; }
    public BotPanelViewModel? BotPanel { get; }
    public BotRightPanelViewModel? BotRightPanel { get; }
    public BotGroupRightPanelViewModel? BotGroupRightPanel { get; }
    public WorkspaceViewModel Workspace { get; }
    public LauncherViewModel Launcher { get; }
    public RunConfigsViewModel? RunConfigs { get; }
    /// <summary>The update card at the bottom right (design/10-自动更新.md §10).</summary>
    public Octopus.App.Updates.UpdateCardViewModel UpdateCard { get; }
    /// <summary>The non-intrusive GitHub Star floating pill at the bottom right (Scheme C).</summary>
    public Octopus.App.StarPrompt.StarPromptViewModel StarPrompt { get; }
    /// <summary>The non-intrusive CoWork binding reminder pill at the bottom right.</summary>
    public Octopus.App.CoWorkPrompt.CoWorkPromptViewModel CoWorkPrompt { get; }
    /// <summary>The first-run setup guide, drawn over the workspace while open (issue #141).</summary>
    public Octopus.App.Onboarding.OnboardingViewModel? Onboarding { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowProjectSidebar), nameof(ShowClassicProjectSidebar), nameof(ShowCodexProjectSidebar), nameof(ShowPluginSidebarLayout), nameof(ShowBotSidebar), nameof(ShowRunConfigsButton), nameof(ShowSingleBotRightPanel), nameof(ShowGroupRightPanel), nameof(StatusContextName), nameof(HasStatusContext), nameof(HasCurrentWorkspaceBranch), nameof(StatusModeText))]
    public partial bool IsBotMode { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowProjectSidebar), nameof(ShowClassicProjectSidebar), nameof(ShowCodexProjectSidebar), nameof(ShowPluginSidebarLayout), nameof(ShowBotSidebar), nameof(ShowWorkspaceToolbar), nameof(ShowRunConfigsButton), nameof(StatusContextName), nameof(HasStatusContext), nameof(HasCurrentWorkspaceBranch), nameof(StatusModeText))]
    public partial bool IsPluginMarketplaceMode { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSingleBotRightPanel), nameof(ShowGroupRightPanel), nameof(StatusContextName), nameof(HasStatusContext), nameof(StatusModeText))]
    public partial bool IsBotGroupActive { get; private set; }

    public bool ShowProjectSidebar => !IsBotMode && !IsPluginMarketplaceMode;
    public bool IsCodexSidebarMode => CodexSidebar is not null && (_layout?.IsCodexSidebarMode ?? false);
    public string? ActivePluginSidebarLayoutId => _layout?.ActivePluginSidebarLayoutId;
    public bool IsPluginSidebarLayoutMode => !string.IsNullOrEmpty(ActivePluginSidebarLayoutId);
    public bool ShowClassicProjectSidebar => ShowProjectSidebar && !IsCodexSidebarMode && !IsPluginSidebarLayoutMode;
    public bool ShowCodexProjectSidebar => ShowProjectSidebar && IsCodexSidebarMode;
    public bool ShowPluginSidebarLayout => ShowProjectSidebar && IsPluginSidebarLayoutMode;
    public bool ShowBotSidebar => IsBotMode && !IsPluginMarketplaceMode;
    public bool ShowActivityBar => _layout?.ShowActivityBar ?? true;

    /// <summary>
    /// With the activity bar shown, a signed-in account lives on the rail's device badge and the top-left entry is just the brand.
    /// Without the rail (or while signed out / signing in / ended) the capsule keeps carrying the account and sign-in chip.
    /// </summary>
    public bool ShowAccountInCapsule => Account.IsSignedIn && !ShowActivityBar;
    public bool ShowBrandInCapsule => !Account.IsSignedIn || ShowActivityBar;
    public bool IsAccountCapsuleInteractive => !Account.IsSignedIn || !ShowActivityBar;

    private void OnAccountChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or nameof(Account.IsSignedIn))
        {
            NotifyCapsuleState();
        }
    }

    private void NotifyCapsuleState()
    {
        OnPropertyChanged(nameof(ShowAccountInCapsule));
        OnPropertyChanged(nameof(ShowBrandInCapsule));
        OnPropertyChanged(nameof(IsAccountCapsuleInteractive));
    }
    public bool ShowStatusBar => _layout?.ShowStatusBar ?? false;
    public bool ShowStatusProjectContext => _layout?.IsStatusBarItemVisible(WorkbenchLayoutService.StatusItemProject) ?? true;
    public bool ShowStatusModeText => _layout?.IsStatusBarItemVisible(WorkbenchLayoutService.StatusItemReady) ?? true;
    public bool ShowStatusSettingsButton => _layout?.IsStatusBarItemVisible(WorkbenchLayoutService.StatusItemSettings) ?? true;
    public bool ShowWorkspaceToolbar => Workspace.ShowDockLayout && !IsPluginMarketplaceMode;
    public bool ShowRunConfigsButton => RunConfigs is not null
        && ShowWorkspaceToolbar
        && !IsBotMode
        && _projects.Current is { } current
        && Octopus.Core.Projects.ProjectLocation.IsOnThisComputer(current);
    public string RunConfigsButtonTip => RunConfigText.Get("运行 / 测试配置", "Run / Test Configurations");
    public bool ShowSingleBotRightPanel => IsBotMode && !IsBotGroupActive;
    public bool ShowGroupRightPanel => IsBotMode && IsBotGroupActive;

    private void SyncLayoutState()
    {
        if (IsSidebarCollapsed != _settings.Current.Sidebar.IsCollapsed)
        {
            IsSidebarCollapsed = _settings.Current.Sidebar.IsCollapsed;
        }
        if (IsRightPanelOpen != _settings.Current.RightPanel.IsOpen)
        {
            IsRightPanelOpen = _settings.Current.RightPanel.IsOpen;
        }
        OnPropertyChanged(nameof(ShowActivityBar));
        NotifyCapsuleState();
        OnPropertyChanged(nameof(EffectiveRailWidth));
        OnPropertyChanged(nameof(LeftColumnWidth));
        OnPropertyChanged(nameof(ShowStatusBar));
        OnPropertyChanged(nameof(IsCodexSidebarMode));
        OnPropertyChanged(nameof(ActivePluginSidebarLayoutId));
        OnPropertyChanged(nameof(IsPluginSidebarLayoutMode));
        OnPropertyChanged(nameof(ShowClassicProjectSidebar));
        OnPropertyChanged(nameof(ShowCodexProjectSidebar));
        OnPropertyChanged(nameof(ShowPluginSidebarLayout));
        OnPropertyChanged(nameof(ShowStatusProjectContext));
        OnPropertyChanged(nameof(ShowStatusModeText));
        OnPropertyChanged(nameof(ShowStatusSettingsButton));
    }

    private void RefreshBotModeState()
    {
        IsBotMode = _bots?.IsBotMode == true;
        IsBotGroupActive = IsBotMode && _botGroups?.CurrentGroup is not null && BotGroupRightPanel is not null;
        OnPropertyChanged(nameof(StatusContextName));
        OnPropertyChanged(nameof(HasStatusContext));
        OnPropertyChanged(nameof(HasCurrentWorkspaceBranch));
        OnPropertyChanged(nameof(StatusModeText));
        RefreshCollapsedLead();
    }

    /// <summary>Ultra-simplified collapsed top-left capsule title (active session title or current project/bot).</summary>
    [ObservableProperty] public partial string CollapsedLeadTitle { get; private set; } = "Octopus";

    /// <summary>Compact secondary CLI/protocol info shown beside the title inside the collapsed capsule (e.g. "Antigravity CLI · ACP").</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCollapsedLeadSubtitle))]
    public partial string CollapsedLeadSubtitle { get; private set; } = "";

    public bool HasCollapsedLeadSubtitle => !string.IsNullOrWhiteSpace(CollapsedLeadSubtitle);

    /// <summary>True when any background session or bot awaits user decision/approval or hit an error (drives the tiny silent amber pip on the expand button).</summary>
    [ObservableProperty] public partial bool HasSidebarAttention { get; private set; }

    private void RefreshCollapsedLead()
    {
        string title;
        var subtitle = "";

        if (IsPluginMarketplaceMode)
        {
            title = AppLangResources.Get(AppLangResourceKind.PluginMarketplace);
        }
        else if (IsBotGroupActive)
        {
            title = _botGroups?.CurrentGroup?.Name ?? "Bot";
            subtitle = Octopus.App.Plugins.PluginText.Get("Bot 群组", "Bot Group");
        }
        else if (IsBotMode)
        {
            var bot = _bots?.CurrentBot;
            var activeChat = bot?.Chats.FirstOrDefault(c => string.Equals(c.Id, bot.ActiveChatId, StringComparison.Ordinal));
            title = !string.IsNullOrWhiteSpace(activeChat?.Title)
                ? activeChat!.Title
                : (bot?.Name ?? "Bot");
            subtitle = "Bot";
        }
        else
        {
            var project = _projects.Current;
            var activeItem = project is not null && !string.IsNullOrEmpty(project.ActiveItemId)
                ? project.Items.FirstOrDefault(i => string.Equals(i.Id, project.ActiveItemId, StringComparison.Ordinal))
                : null;
            title = !string.IsNullOrWhiteSpace(activeItem?.DisplayTitle)
                ? activeItem!.DisplayTitle
                : (!string.IsNullOrWhiteSpace(project?.Name) ? project!.Name : "Octopus");
            subtitle = FormatCollapsedItemMeta(activeItem);
        }

        CollapsedLeadTitle = title;
        CollapsedLeadSubtitle = subtitle;
        RefreshSidebarAttention();
    }

    private string FormatCollapsedItemMeta(Octopus.Core.Projects.ProjectItem? item)
    {
        if (item is null) return "";
        switch (item.Kind)
        {
            case Octopus.Core.Projects.ProjectItemKind.Agent:
            {
                var agentName = !string.IsNullOrWhiteSpace(item.AgentId)
                    ? (_agentCatalog?.Find(item.AgentId)?.Name ?? item.AgentId!)
                    : "Agent";
                var mode = item.Surface == Octopus.Core.Agents.AgentSurface.Gui ? "ACP" : "CLI";
                return $"{agentName} · {mode}";
            }
            case Octopus.Core.Projects.ProjectItemKind.Terminal:
                return "Terminal";
            case Octopus.Core.Projects.ProjectItemKind.File:
            {
                var ext = Path.GetExtension(item.FilePath ?? item.Title ?? "").TrimStart('.').ToUpperInvariant();
                return string.IsNullOrWhiteSpace(ext) ? "File" : ext;
            }
            case Octopus.Core.Projects.ProjectItemKind.Plugin:
                return "Plugin";
            default:
                return "";
        }
    }

    private void RefreshSidebarAttention()
    {
        var hasAttention = Rail?.HasBotAttention == true;
        if (!hasAttention && _activity is not null)
        {
            foreach (var project in _projects.Projects)
            {
                foreach (var item in project.Items)
                {
                    var act = _activity.Of(item.Id);
                    if (act is Activity.ItemActivity.Waiting or Activity.ItemActivity.Error)
                    {
                        hasAttention = true;
                        break;
                    }
                }
                if (hasAttention) break;
            }
        }
        HasSidebarAttention = hasAttention;
    }

    /// <summary>True while the host window is in fullscreen mode (macOS traffic lights hidden).</summary>
    [ObservableProperty] public partial bool IsFullScreen { get; private set; }

    /// <summary>Room kept free at the top left for the system's window buttons (0 in fullscreen).</summary>
    [ObservableProperty] public partial double LeftInset { get; private set; }
    public bool ShowsCaptionButtons { get; }

    /// <summary>Updates top-left traffic-light clearance when entering or leaving fullscreen.</summary>
    public void SetFullScreen(bool isFullScreen)
    {
        IsFullScreen = isFullScreen;
        LeftInset = isFullScreen ? 0 : _baseLeftInset;
    }

    [ObservableProperty] public partial bool IsSidebarCollapsed { get; set; }
    [ObservableProperty] public partial double PanelWidth { get; set; }

    [ObservableProperty] public partial bool IsRightPanelOpen { get; set; }
    [ObservableProperty] public partial double RightPanelWidth { get; set; }
    /// <summary>Visual rail direction of the most recent project switch (<c>+1</c> down, <c>-1</c> up, <c>0</c> neutral).</summary>
    public int LastProjectSwitchDirection { get; private set; }

    /// <summary>Folder and name of the current project (or the active tab's worktree folder), for the right panel; null without a project.</summary>
    [ObservableProperty] public partial string? CurrentProjectPath { get; private set; }
    /// <summary>The project's main root folder (always the project root even when viewing a worktree tab), used by the Sessions tab.</summary>
    [ObservableProperty] public partial string? CurrentProjectRootPath { get; private set; }
    /// <summary>The branch name of the active worktree workspace; null when on the project's default folder.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCurrentWorkspaceBranch))]
    public partial string? CurrentWorkspaceBranch { get; private set; }

    /// <summary>The SSH host of the current project; null when its folder is on this computer.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusModeText))]
    public partial string? CurrentProjectSshHost { get; private set; }

    /// <summary>The device id of the Octopus host the current project lives on; null otherwise.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusModeText))]
    public partial string? CurrentProjectRemoteHost { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusContextName), nameof(HasStatusContext))]
    public partial string? CurrentProjectName { get; private set; }

    /// <summary>Display name of the active device in the bottom status bar.</summary>
    public string StatusDeviceName => DeviceSwitcher?.CurrentDevice?.Name ?? Environment.MachineName;

    /// <summary>Active project, bot, or bot group name shown in the bottom status bar.</summary>
    public string? StatusContextName => IsBotMode
        ? (IsBotGroupActive ? _botGroups?.CurrentGroup?.Name : _bots?.CurrentBot?.Name)
        : CurrentProjectName;

    public bool HasStatusContext => !string.IsNullOrWhiteSpace(StatusContextName);

    public bool HasCurrentWorkspaceBranch => !IsBotMode && !string.IsNullOrWhiteSpace(CurrentWorkspaceBranch);

    /// <summary>Concise active mode or connection status shown on the right side of the bottom status bar.</summary>
    public string StatusModeText
    {
        get
        {
            if (IsPluginMarketplaceMode) return AppLangResources.Get(AppLangResourceKind.PluginMarketplace);
            if (IsBotGroupActive) return Octopus.App.Plugins.PluginText.Get("Bot 群组", "Bot Group");
            if (IsBotMode) return Octopus.App.Plugins.PluginText.Get("Bot 模式", "Bot Mode");
            if (!string.IsNullOrWhiteSpace(CurrentProjectSshHost)) return $"SSH · {CurrentProjectSshHost}";
            if (!string.IsNullOrWhiteSpace(CurrentProjectRemoteHost)) return Octopus.App.Plugins.PluginText.Get("远程主机", "Remote");
            return Octopus.App.Plugins.PluginText.Get("就绪", "Ready");
        }
    }

    [ObservableProperty] public partial bool ShowBudgetTrippedBanner { get; private set; }
    [ObservableProperty] public partial string BudgetBannerText { get; private set; } = "";
    public string BudgetBypassOnceLabel => Octopus.App.Plugins.PluginText.Get("放行一次", "Allow once");
    public string BudgetBypass30MinLabel => Octopus.App.Plugins.PluginText.Get("解除 30 分钟", "Bypass 30m");
    public string BudgetSettingsLabel => Octopus.App.Plugins.PluginText.Get("预算设置", "Budget settings");

    private void RefreshBudgetBanner(Octopus.Core.Usage.UsageBudgetStatus status)
    {
        ShowBudgetTrippedBanner = status.IsTripped && !status.IsBypassActive;
        BudgetBannerText = ShowBudgetTrippedBanner
            ? Octopus.App.Plugins.PluginText.Get($"用量预算熔断：{status.SummaryReason}", $"Budget circuit breaker tripped: {status.SummaryReason}")
            : "";
    }

    [RelayCommand]
    private void BypassBudgetOnce() => _budgetGuard?.GrantOneTimeBypass(1);

    [RelayCommand]
    private void BypassBudget30Min() => _budgetGuard?.GrantTemporaryBypass(TimeSpan.FromMinutes(30));

    [RelayCommand]
    private void OpenBudgetSettings() => _navigator.OpenSettings("budget");

    public GridLength RightColumnWidth => IsRightPanelOpen ? new GridLength(RightPanelWidth) : new GridLength(0);
    public string ToggleRightPanelHint => _keymap.Hint(AppCommand.ToggleRightPanel);

    partial void OnIsRightPanelOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(RightColumnWidth));
        // The constructor sets the saved value: that is no change to write (or to announce) before the first frame.
        if (_settings.Current.RightPanel.IsOpen != value) _settings.UpdateQuiet(s => s.RightPanel.IsOpen = value);
    }

    partial void OnRightPanelWidthChanged(double value) => OnPropertyChanged(nameof(RightColumnWidth));

    public void CommitRightPanelWidth(double width)
    {
        RightPanelWidth = Math.Clamp(width, MinRightPanelWidth, MaxRightPanelWidth);
        _settings.UpdateQuiet(s => s.RightPanel.Width = RightPanelWidth);
    }

    /// <summary>The right panel asked for a file: open it as a tab (an open one is activated).</summary>
    /// <summary>On an SSH host the file is copied here first (read-only); otherwise it is opened where it is.</summary>
    public void OpenFileFromPanel(string path)
    {
        if (CurrentProjectSshHost is not null || CurrentProjectRemoteHost is not null) _ = _opener.OpenRemoteFileAsync(path);
        else _opener.OpenFile(path);
    }

    public void OpenDiffFromPanel(Octopus.App.Files.DiffTabRequest request) => _workspaceCommands.OpenDiff(request);

    /// <summary>Raised once after all current-project context properties have updated atomically.</summary>
    public event EventHandler? ProjectContextChanged;

    /// <summary>Raised when a plugin asks to open one of its right-panel tabs (<c>panels.open</c>).</summary>
    public event EventHandler<string>? PluginPanelOpenRequested;

    /// <summary>Raised when a subagent should be opened in the right panel's dynamic Subagent tab (Scheme A).</summary>
    public event EventHandler<OpenSubagentPanelRequested>? SubagentOpenRequested;

    public void Receive(OpenSubagentPanelRequested message)
    {
        UiContext.Run(() => OpenSubagentInRightPanel(message));
    }

    public void Receive(OpenBotSettingsRequested message)
    {
        UiContext.Run(() =>
        {
            IsBotMode = true;
            IsRightPanelOpen = true;
            BotRightPanel?.OpenSettingsFor(message.BotId);
        });
    }

    public void Receive(OpenBotGroupRightPanelRequested message)
    {
        UiContext.Run(() =>
        {
            IsBotMode = true;
            if (message.InspectBotId is not null && RightPanelWidth < 340)
            {
                RightPanelWidth = 340;
            }
            IsRightPanelOpen = true;
            BotGroupRightPanel?.HandleOpenRequest(message);
        });
    }

    public void Receive(FocusSubagentRequested message)
    {
        if (_subagents is null) return;
        // Hook-tracked terminal subagents (Claude Code hooks) carry a local TranscriptPath and have no AgentGuiTabViewModel;
        // ACP GUI subagents are enriched and dispatched by AgentGuiTabViewModel via OpenSubagentPanelRequested.
        var hookRun = _subagents.Of(message.ItemId)
            .FirstOrDefault(r => string.Equals(r.Id, message.SubagentId, StringComparison.Ordinal));
        if (hookRun is null || string.IsNullOrWhiteSpace(hookRun.TranscriptPath)) return;
        UiContext.Run(() => OpenSubagentInRightPanel(
            new OpenSubagentPanelRequested(message.ItemId, message.SubagentId, CurrentProjectPath)));
    }

    private void OpenSubagentInRightPanel(OpenSubagentPanelRequested request)
    {
        if (RightPanelWidth < MinSubagentPanelWidth)
        {
            RightPanelWidth = MinSubagentPanelWidth;
        }
        IsRightPanelOpen = true;
        SubagentOpenRequested?.Invoke(this, request);
    }

    private void ReadProject(bool forceContextNotify = false)
    {
        var project = _projects.Current;
        var effectivePath = project?.Path;
        var effectiveRoot = project?.Path;
        var effectiveRemoteHost = project?.RemoteHost;
        string? activeBranch = null;
        if (project is not null
            && Octopus.Core.Projects.ProjectLocation.IsOnThisComputer(project)
            && project.ActiveItemId is { } deviceActiveId
            && project.Items.FirstOrDefault(i => i.Id == deviceActiveId) is { WorkspaceId: { Length: > 0 } deviceWsId }
            && _projects.FindWorkspace(project, deviceWsId) is { Device: { HostId.Length: > 0 } device } deviceWorkspace)
        {
            // A branch workspace on another computer (design/27): files and git are read there.
            effectivePath = deviceWorkspace.Path;
            effectiveRoot = deviceWorkspace.Path;
            effectiveRemoteHost = device.HostId;
            activeBranch = deviceWorkspace.DisplayName;
        }
        else if (project is not null
            && Octopus.Core.Projects.ProjectLocation.IsOnThisComputer(project)
            && project.ActiveItemId is { } activeId
            && project.Items.FirstOrDefault(i => i.Id == activeId) is { WorkspaceId: { Length: > 0 } wsId }
            && _projects.FindWorkspace(project, wsId) is { } workspace
            && Directory.Exists(workspace.Path))
        {
            effectivePath = workspace.Path;
            activeBranch = workspace.DisplayName;
        }
        var prevRootPath = CurrentProjectRootPath;
        var prevBranch = CurrentWorkspaceBranch;
        var prevPath = CurrentProjectPath;
        var prevRemoteHost = CurrentProjectRemoteHost;
        var prevName = CurrentProjectName;
        var prevSshHost = CurrentProjectSshHost;

        var nextProjectId = project?.Id;
        if (!string.Equals(_lastProjectId, nextProjectId, StringComparison.Ordinal))
        {
            LastProjectSwitchDirection = ProjectSwitchMotion.ResolveDirection(_projects, _lastProjectId, nextProjectId);
            _lastProjectId = nextProjectId;
        }

        CurrentProjectRootPath = effectiveRoot;
        CurrentWorkspaceBranch = activeBranch;
        CurrentProjectPath = effectivePath;
        CurrentProjectRemoteHost = effectiveRemoteHost;
        CurrentProjectName = project?.Name;
        CurrentProjectSshHost = project?.SshHost;
        OnPropertyChanged(nameof(ShowRunConfigsButton));
        RefreshCollapsedLead();

        if (forceContextNotify
            || !string.Equals(prevRootPath, CurrentProjectRootPath, StringComparison.Ordinal)
            || !string.Equals(prevBranch, CurrentWorkspaceBranch, StringComparison.Ordinal)
            || !string.Equals(prevPath, CurrentProjectPath, StringComparison.Ordinal)
            || !string.Equals(prevRemoteHost, CurrentProjectRemoteHost, StringComparison.Ordinal)
            || !string.Equals(prevName, CurrentProjectName, StringComparison.Ordinal)
            || !string.Equals(prevSshHost, CurrentProjectSshHost, StringComparison.Ordinal))
        {
            ProjectContextChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// The window is closing: asks once when programs still run (design 06 section 5.6), then saves the projects and ends
    /// every terminal. False when the person decided to keep the app open.
    /// </summary>
    public Task<bool> ShutDownAsync() => ShutDownAsync(onConfirmed: null);

    /// <summary>
    /// Runs the shutdown sequence, invoking <paramref name="onConfirmed"/> right after quit confirmation succeeds
    /// so the host window can hide immediately before background teardown runs.
    /// </summary>
    public async Task<bool> ShutDownAsync(Action? onConfirmed)
    {
        if (!await Workspace.ConfirmQuitAsync())
        {
            return false;
        }
        onConfirmed?.Invoke();
        try
        {
            await _projects.FlushAsync();
        }
        catch (Exception)
        {
            // A failed save must not keep the app open: the next start reads the last good file.
        }
        var pluginShutdown = DisposePluginsAsync();
        await Task.WhenAll(Workspace.CloseAllAsync(), pluginShutdown);
        return true;
    }

    private static async Task DisposePluginsAsync()
    {
        try
        {
            if (Composition.AppHost.Services.GetService(typeof(Octopus.Plugins.Runtime.PluginManager)) is Octopus.Plugins.Runtime.PluginManager plugins)
            {
                await plugins.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Best-effort async plugin shutdown; AppHost.Reset still runs on exit.
        }
    }

    [RelayCommand]
    private void ToggleRightPanel() => IsRightPanelOpen = !IsRightPanelOpen;

    public bool IsSidebarVisible => !IsSidebarCollapsed;

    /// <summary>Width of the project rail in the active layout style.</summary>
    public double RailWidth => _theme.Metrics.ProjectRailWidth;

    /// <summary>Effective width taken by the left activity bar (zero when hidden in Codex / custom layouts).</summary>
    public double EffectiveRailWidth => ShowActivityBar ? RailWidth : 0;

    /// <summary>Width of the whole left column; zero when the sidebar is collapsed, so it takes no room at all.</summary>
    public GridLength LeftColumnWidth => IsSidebarCollapsed ? new GridLength(0) : new GridLength(EffectiveRailWidth + PanelWidth);

    public string ToggleSidebarHint => _keymap.Hint(AppCommand.ToggleSidebar);
    public string NewTerminalHint => _keymap.Hint(AppCommand.NewTerminal);
    public string SplitRightHint => _keymap.Hint(AppCommand.SplitRight);

    private void NotifyShortcutHintsChanged()
    {
        OnPropertyChanged(nameof(ToggleSidebarHint));
        OnPropertyChanged(nameof(NewTerminalHint));
        OnPropertyChanged(nameof(SplitRightHint));
        OnPropertyChanged(nameof(ToggleRightPanelHint));
    }

    /// <summary>Raised when the settings page should open; the argument is the section key or null.</summary>
    public event EventHandler<string?>? SettingsRequested;

    partial void OnIsSidebarCollapsedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsSidebarVisible));
        OnPropertyChanged(nameof(LeftColumnWidth));
        if (_settings.Current.Sidebar.IsCollapsed != value) _settings.UpdateQuiet(s => s.Sidebar.IsCollapsed = value);
    }

    partial void OnPanelWidthChanged(double value) => OnPropertyChanged(nameof(LeftColumnWidth));

    /// <summary>Stores the width the user dragged the panel to.</summary>
    public void CommitPanelWidth(double width)
    {
        PanelWidth = Math.Clamp(width, MinPanelWidth, MaxPanelWidth);
        _settings.UpdateQuiet(s => s.Sidebar.Width = PanelWidth);
    }

    public void OpenSettings(string? section = null) => _navigator.OpenSettings(section);

    [RelayCommand]
    private void ToggleSidebar() => IsSidebarCollapsed = !IsSidebarCollapsed;

    [RelayCommand]
    private void OpenSettingsPage() => OpenSettings();

    [RelayCommand]
    private void SplitRight() => _workspaceCommands.SplitRight();

    public void CreateChatForCurrentBot()
    {
        if (_botGroups?.CurrentGroup is { } activeGroup)
        {
            _ = _botGroups.CreateThreadAsync(activeGroup.Id);
            return;
        }
        if (_bots?.CurrentBot is { } bot)
        {
            _bots.CreateChat(bot.Id);
        }
    }

    /// <summary>Runs the command of a shortcut.</summary>
    public void Execute(AppCommand command)
    {
        switch (command)
        {
            case AppCommand.ToggleSidebar: ToggleSidebar(); break;
            case AppCommand.ToggleRightPanel: ToggleRightPanel(); break;
            case AppCommand.NewBot:
                _bots?.SetBotMode(true);
                if (BotPanel is not null) _ = BotPanel.NewBotAsync();
                break;
            case AppCommand.NewTerminal:
                if (IsBotMode) CreateChatForCurrentBot();
                else _opener.OpenTerminal();
                break;
            case AppCommand.NewDefaultAgent:
                if (IsBotMode) CreateChatForCurrentBot();
                else _opener.OpenDefaultAgent();
                break;
            case AppCommand.CloseTab: _workspaceCommands.CloseActiveTab(); break;
            case AppCommand.PreviousTab: _workspaceCommands.CycleTab(-1); break;
            case AppCommand.NextTab: _workspaceCommands.CycleTab(1); break;
            case AppCommand.SplitRight: _workspaceCommands.SplitRight(); break;
            case AppCommand.OpenSettings: OpenSettings(); break;
            case AppCommand.TogglePluginMarketplace: PluginMarketplace?.Toggle(); break;
            case AppCommand.QuickOpen: QuickJump.Open(commandMode: false); break;
            case AppCommand.CommandPalette: QuickJump.Open(commandMode: true); break;
            default:
                if (command >= AppCommand.Tab1 && command <= AppCommand.Tab9)
                {
                    _workspaceCommands.SelectTab(command - AppCommand.Tab1 + 1);
                }
                break;
        }
    }
}
