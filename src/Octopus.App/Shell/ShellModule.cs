using Microsoft.Extensions.DependencyInjection;
using Octopus.App.Dialogs;
using Octopus.App.Launcher;
using Octopus.App.RunConfigs;
using Octopus.App.Services;
using Octopus.App.Shell.Chrome;
using Octopus.App.Shell.Keymap;
using Octopus.App.Sidebar;
using Octopus.App.Workspace;
using Octopus.Storage;

namespace Octopus.App.Shell;

/// <summary>Registers the services and view models of the main window: shell, sidebar, workspace, launcher, tabs, dialogs.</summary>
internal static class ShellModule
{
    public static void Register(IServiceCollection services)
    {
        // Platform differences
        services.AddSingleton(_ => WindowChromeFactory.Create());
        services.AddSingleton(sp => AppKeymapFactory.Create(sp.GetService<ISettingsStore>()));

        // Services
        services.AddSingleton<SettingsNavigator>();
        services.AddSingleton<ISettingsNavigator>(p => p.GetRequiredService<SettingsNavigator>());
        services.AddSingleton<IWindowAccessor, WindowAccessor>();
        services.AddSingleton<TrayService>();
        services.AddSingleton<Activity.AgentAttentionNotifier>();
        services.AddSingleton<IPickerService, PickerService>();
        services.AddSingleton<IProjectIconStore, ProjectIconStore>();
        services.AddSingleton<IDialogService, DialogService>();
        services.AddSingleton<IProjectService, ProjectService>();
        services.AddSingleton<WorkbenchLayoutService>();
        services.AddSingleton<IItemLaunchService, ItemLaunchService>();
        services.AddSingleton<Octopus.App.Activity.IItemActivityService>(sp => new Octopus.App.Activity.ItemActivityService(
            sp.GetRequiredService<IProjectService>(),
            sp.GetRequiredService<Octopus.Agents.IAgentCatalog>(),
            sp.GetService<Octopus.Agents.Signals.ISignalHub>(),
            () => sp.GetService<Octopus.App.Bots.IBotService>()));
        services.AddSingleton<Octopus.App.Activity.ISessionTelemetryService, Octopus.App.Activity.SessionTelemetryService>();
        services.AddSingleton<Octopus.App.Activity.ISubagentService, Octopus.App.Activity.SubagentService>();
        services.AddSingleton<IItemOpener, ItemOpener>();
        services.AddSingleton<IRunConfigurationService, RunConfigurationService>();
        services.AddSingleton<Octopus.App.Files.Lsp.ILanguageServerManager, Octopus.App.Files.Lsp.LanguageServerManager>();
        services.AddSingleton<Octopus.App.Services.Workspaces.IGitHubTaskProvider, Octopus.App.Services.Workspaces.GhCliTaskProvider>();
        services.AddSingleton<Octopus.App.Services.Forge.IPullRequestProvider, Octopus.App.Services.Forge.GhCliPullRequestProvider>();
        services.AddSingleton<Octopus.App.Services.Forge.IPullRequestReviewSessionStore, Octopus.App.Services.Forge.PullRequestReviewSessionStore>();
        services.AddSingleton<Octopus.App.Services.Workspaces.IWorkspaceManager, Octopus.App.Services.Workspaces.WorkspaceManager>();
        services.AddSingleton<Octopus.App.Services.Workspaces.IWorkspaceCleanupService, Octopus.App.Services.Workspaces.WorkspaceCleanupService>();
        services.AddSingleton<Octopus.App.Services.Workspaces.IWorkspaceConvergenceService, Octopus.App.Services.Workspaces.WorkspaceConvergenceService>();
        services.AddSingleton<Octopus.App.Services.Sandboxes.SandboxLifecycleCoordinator>();
        // Terminal sessions by item id: they live apart from the tabs that show them (design/12-远程操作.md §4.1).
        services.AddSingleton<Octopus.Terminal.Avalonia.TerminalSessionRegistry>();
        services.AddSingleton<ITabContentRegistry, TabContentRegistry>();
        // Remote operation, host side: this computer's workspace for paired devices, and the service that lets them in.
        services.AddSingleton<Octopus.App.Remote.RemoteIdentityProvider>();
        services.AddSingleton<Octopus.App.Remote.HostWorkspace>();
        // Device side: the hosts this computer is paired with and the connections to them.
        services.AddSingleton<Octopus.App.Remote.RelayAccess>();
        services.AddSingleton<Octopus.App.Remote.CoWorkIntegrationService>();
        services.AddSingleton<Octopus.App.Remote.ICoWorkIntegrationState>(p => p.GetRequiredService<Octopus.App.Remote.CoWorkIntegrationService>());
        services.AddSingleton<Octopus.Agents.Providers.ICoWorkProviderBridge>(p => p.GetRequiredService<Octopus.App.Remote.CoWorkIntegrationService>());
        services.AddSingleton<Octopus.App.Remote.RemoteClientRuntime>();
        services.AddSingleton<Octopus.App.Remote.RemoteProjects>();
        services.AddSingleton<Octopus.App.Remote.RemoteProjectAccess>();
        services.AddSingleton<Octopus.App.Remote.DeviceWorkspaces>();
        services.AddSingleton<Octopus.App.Services.Workspaces.IDeviceWorkspaceOperations>(sp => sp.GetRequiredService<Octopus.App.Remote.DeviceWorkspaces>());
        services.AddSingleton<MarkdownImageCacheService>();
        services.AddSingleton<Octopus.App.Remote.RemoteHostRuntime>();
        services.AddSingleton<Octopus.App.Remote.CloudAutoStartOptions>();
        services.AddSingleton<Octopus.App.Remote.CloudAutoStartService>();
        services.AddSingleton<CloseConfirmation>();

        // View models
        services.AddSingleton<EmptyStateViewModel>();
        services.AddSingleton<WorkspaceViewModel>();
        services.AddSingleton<IWorkspaceCommands>(p => p.GetRequiredService<WorkspaceViewModel>());
        services.AddSingleton<DeviceSwitcherViewModel>();
        services.AddSingleton<Account.AccountViewModel>();
        services.AddSingleton<Octopus.App.Plugins.Marketplace.PluginMarketplaceViewModel>();
        services.AddSingleton<ProjectRailViewModel>();
        services.AddSingleton<ProjectPanelViewModel>();
        services.AddSingleton<CodexSidebarViewModel>();
        services.AddSingleton<LauncherViewModel>();
        services.AddSingleton<RunConfigsViewModel>();
        services.AddSingleton<Octopus.App.StarPrompt.StarPromptOptions>();
        services.AddSingleton<Octopus.App.StarPrompt.StarPromptViewModel>();
        services.AddSingleton<Octopus.App.CoWorkPrompt.CoWorkPromptOptions>();
        services.AddSingleton<Octopus.App.CoWorkPrompt.CoWorkPromptViewModel>();
        services.AddSingleton<Octopus.App.Onboarding.OnboardingViewModel>();
        services.AddSingleton<Octopus.App.Onboarding.IOnboardingLauncher>(p => p.GetRequiredService<Octopus.App.Onboarding.OnboardingViewModel>());
        services.AddSingleton<QuickJump.QuickJumpViewModel>();
        services.AddSingleton<ShellViewModel>();
    }
}
