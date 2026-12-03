using Octopus.Agents;
using Octopus.Agents.Accounts;
using Octopus.Agents.Providers;
using Octopus.Agents.Signals;
using Octopus.App.Collab;
using Octopus.App.Common;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Core.Sandboxes;
using Octopus.Core.Terminals;
using Octopus.Core.Usage;
using Octopus.Platform;
using Octopus.Sandbox;
using Octopus.Storage;
using Octopus.Terminal;

namespace Octopus.App.Services;

public sealed class ItemLaunchService(
    ISettingsStore settings,
    IAgentCatalog catalog,
    IAgentScanner scanner,
    IAgentCommandCompiler compiler,
    ITerminalLaunchPlanner planner,
    IProjectService projects,
    ISignalHub? signals = null,
    ISignalAttachPlanner? attach = null,
    ILoginEnvironment? login = null,
    RemoteFiles? remote = null,
    Octopus.Ssh.ISshHostCatalog? hosts = null,
    ISystemProxy? systemProxy = null,
    PathComparer? paths = null,
    IAgentAccountService? accounts = null,
    CollabCliMcpInjector? collabInjector = null,
    IAgentBackendResolver? backends = null,
    ProviderMaterializer? materializer = null,
    ISandboxManager? sandboxes = null,
    IUsageBudgetGuard? budgetGuard = null,
    Octopus.Agents.Mcp.McpConfigInjector? mcpInjector = null,
    IAppPaths? appPaths = null,
    Octopus.Agents.Memory.IProjectMemoryService? projectMemory = null,
    Octopus.App.Plugins.PluginMcpServer? pluginMcp = null) : IItemLaunchService
{
    /// <summary>Points at an <c>octopus-signal</c> build when it is not next to the app (development).</summary>
    public const string ForwarderVariable = "OCTOPUS_SIGNAL_FORWARDER";

    public bool Resumes(ProjectItem item)
    {
        if (item.Kind != ProjectItemKind.Agent || item.AgentId is null)
        {
            return false;
        }
        var project = projects.FindProjectOf(item.Id);
        // An agent on another computer was never stopped by this app's restart: there is nothing to resume.
        if (project is not null && ProjectLocation.IsOnRemoteHost(project))
        {
            return false;
        }
        var definition = catalog.Find(item.AgentId);
        if (definition is null)
        {
            return false;
        }
        var restored = projects.WasRestored(item.Id);
        if (restored && !settings.Current.Terminal.ResumeAgentsOnRestart)
        {
            return false;
        }
        if (HasUsableSessionId(item, definition))
        {
            return true;
        }
        if (definition.Capabilities.Resume?.ContinueLatest is not { Count: > 0 })
        {
            return false;
        }
        if (item.Launch?.Resume == true)
        {
            return true;
        }
        return restored && (project is null || IsContinueLatestOwner(project, item, definition));
    }

    /// <summary>What a tab of a project on another computer is started with: the program runs there, nothing is launched here.</summary>
    public static LaunchSpec RemoteSession { get; } = new("octopus-remote-session", [], null, new Dictionary<string, string>());

    public LaunchSpec Plan(Project project, ProjectItem item, bool allowResume = true) =>
        PlanCore(project, item, allowResume, useLease: false, leaseId: null).Spec;

    public TerminalLaunch PlanLaunch(Project project, ProjectItem item, bool allowResume = true, string? leaseId = null) =>
        PlanCore(project, item, allowResume, useLease: true, leaseId: leaseId);

    private TerminalLaunch PlanCore(Project project, ProjectItem item, bool allowResume, bool useLease, string? leaseId)
    {
        // The host plans and runs it (with its own agents, settings and hooks); this side only shows its terminal.
        if (ProjectLocation.IsOnRemoteHost(project)) return new TerminalLaunch(RemoteSession);
        var current = settings.Current;
        if (!AgentLaunchPaths.TryValidateWorkingDirectory(project, item, out var cwd, out var cwdError))
        {
            throw new InvalidOperationException(cwdError ?? "Workspace directory is unavailable.");
        }
        var workspace = !string.IsNullOrEmpty(item.WorkspaceId)
            ? project.Workspaces.FirstOrDefault(w => w.Id == item.WorkspaceId)
            : null;
        var sandboxProfile = sandboxes?.IsSandboxed(project, workspace) == true
            ? sandboxes.ResolveProfile(project, workspace)
            : null;
        if (item.Kind != ProjectItemKind.Agent)
        {
            if (!string.IsNullOrWhiteSpace(item.RunCommand))
            {
                if (sandboxProfile is not null)
                {
                    var shell = string.IsNullOrWhiteSpace(sandboxProfile.Shell) ? SandboxProfile.DefaultShell : sandboxProfile.Shell;
                    var hostBaseDir = workspace?.Path ?? project.Path;
                    var containerCwd = ResolveContainerWorkingDirectory(hostBaseDir, cwd, sandboxProfile.MountPolicy.ContainerWorkdir);
                    var containerEnv = new Dictionary<string, string>(StringComparer.Ordinal);
                    if (item.RunEnvironment is not null)
                    {
                        foreach (var (k, v) in item.RunEnvironment)
                        {
                            containerEnv[k] = v;
                        }
                    }
                    var containerCmd = $"cd -- {QuotePosix(containerCwd)}; {item.RunCommand}";
                    return new TerminalLaunch(new LaunchSpec(
                        shell,
                        ["-lc", containerCmd],
                        containerCwd,
                        containerEnv));
                }
                if (project.SshHost is null)
                {
                    var commandSpec = planner.PlanCommand(item.RunCommand, cwd, item.RunEnvironment, current.Terminal.Shell);
                    return new TerminalLaunch(UseSystemProxy(commandSpec, current.Agents.UseSystemProxy));
                }
            }
            if (sandboxProfile is not null)
            {
                var shell = string.IsNullOrWhiteSpace(sandboxProfile.Shell) ? SandboxProfile.DefaultShell : sandboxProfile.Shell;
                return new TerminalLaunch(new LaunchSpec(
                    shell,
                    ["-l"],
                    sandboxProfile.MountPolicy.ContainerWorkdir,
                    new Dictionary<string, string>(StringComparer.Ordinal)));
            }
            // The terminal shares its connection with the folder listing: a password given here serves both.
            // The debug log is what the terminal shows of the connection while it is made (see SshConnectProgress).
            if (project.SshHost is not { } host)
            {
                var integrationRoot = appPaths is not null ? Path.Combine(appPaths.CacheDirectory, "shell-integration") : null;
                var localShell = planner.PlanShell(cwd, current.Terminal.Shell, current.Terminal.EnableShellIntegration, integrationRoot);
                return new TerminalLaunch(UseSystemProxy(localShell, current.Agents.UseSystemProxy));
            }
            var known = hosts?.Current.Hosts.FirstOrDefault(h => h.Alias == host);
            var shellSpec = known?.Protocol switch
            {
                Octopus.Ssh.SshHostProtocol.Mosh => planner.PlanMoshShell(host, cwd),
                Octopus.Ssh.SshHostProtocol.Telnet => planner.PlanTelnet(known.HostName, known.Port),
                _ => WithAsciiAlias(planner.PlanRemoteShell(host, cwd, current.Terminal.Shell, remote is null ? null : [.. remote.TerminalOptions, .. remote.StartConnectLog(item.Id)])),
            };
            return new TerminalLaunch(shellSpec);
        }

        if (!ProjectLocation.CanRunAgents(project))
        {
            throw new InvalidOperationException("Agents do not run in a project on an SSH host.");
        }
        var definition = (item.AgentId is null ? null : catalog.Find(item.AgentId)) ?? throw new InvalidOperationException($"Unknown agent '{item.AgentId}'.");
        string? budgetModelOverride = null;
        if (budgetGuard is not null)
        {
            var decision = budgetGuard.CheckLaunch(definition.Id, project.Path, isBackground: false, consumeOneTimeBypass: true);
            if (!decision.Allowed)
            {
                throw new InvalidOperationException(decision.BlockedReason ?? "Usage budget limit reached.");
            }
            budgetModelOverride = decision.OverrideModelId;
        }
        // The prompt is for the first start only; a restored tab continues its session instead (when enabled).
        var restored = projects.WasRestored(item.Id);
        var canResume = allowResume && (!restored || current.Terminal.ResumeAgentsOnRestart);
        var sessionId = canResume && HasUsableSessionId(item, definition) ? item.Launch!.SessionId : null;
        var continueLatest = canResume
            && sessionId is null
            && definition.Capabilities.Resume?.ContinueLatest is { Count: > 0 }
            && (item.Launch?.Resume == true || (restored && IsContinueLatestOwner(project, item, definition)));
        var launch = new AgentLaunchOptions
        {
            Model = !string.IsNullOrWhiteSpace(budgetModelOverride) ? budgetModelOverride : item.Launch?.Model,
            Effort = item.Launch?.Effort,
            Fast = item.Launch?.Fast,
            Permission = item.Launch?.Permission,
            AccountId = item.Launch?.AccountId,
            BackendRef = item.Launch?.BackendRef,
            Prompt = restored ? null : item.Launch?.Prompt,
            Resume = continueLatest,
            SessionId = sessionId,
            Env = item.Launch?.Env,
        };
        var profile = current.Agents.ProfileOf(definition.Id);
        IReadOnlyDictionary<string, string>? backendEnv = null;
        IReadOnlyList<string>? unsetEnv = null;
        string? modelPrefix = null;
        string? resolvedAccountId = null;
        string? resolvedBackendRef = null;
        string? resolvedAccountDirectory = null;
        AgentAccountRecord? resolvedAccountRecord = null;
        IReadOnlyList<string>? backendArgs = null;
        if (item.Launch?.TunnelProvider is { } tunnelSpec
            && !string.IsNullOrWhiteSpace(item.Launch.TunnelLoopbackBaseUrl)
            && materializer is not null)
        {
            var chosenModel = Octopus.Agents.Providers.AgentBackendResolver.ChosenModel(launch, profile, current.Agents.DefaultModel);
            var materialized = materializer.MaterializeTunnel(definition, tunnelSpec, item.Launch.TunnelLoopbackBaseUrl!, chosenModel);
            backendEnv = materialized.Environment;
            unsetEnv = materialized.UnsetEnvironment;
            modelPrefix = materialized.ModelPrefix;
            resolvedBackendRef = AgentBackendRefs.Tunnel(tunnelSpec.GrantToken);
            backendArgs = materialized.ExtraArgs;
        }
        else if (backends is not null)
        {
            // Run on the thread pool so any inner await without ConfigureAwait(false) cannot deadlock on Avalonia's UI SynchronizationContext.
            var resolved = Task.Run(() => backends.ResolveAsync(definition, profile, project, launch, defaultModel: current.Agents.DefaultModel)).GetAwaiter().GetResult();
            backendEnv = resolved.Environment;
            unsetEnv = resolved.UnsetEnvironment;
            modelPrefix = resolved.ModelPrefix;
            resolvedAccountId = resolved.Account?.Id;
            resolvedBackendRef = resolved.BackendRef;
            resolvedAccountDirectory = resolved.Account?.Directory;
            resolvedAccountRecord = resolved.Account;
            backendArgs = resolved.ExtraArgs;
        }
        else if (accounts is not null)
        {
            var resolvedAccount = accounts.Resolve(definition, profile, project, launch);
            backendEnv = resolvedAccount.Environment;
            unsetEnv = resolvedAccount.UnsetEnvironment;
            resolvedAccountId = resolvedAccount.Account?.Id;
            resolvedAccountDirectory = resolvedAccount.Account?.Directory;
            resolvedAccountRecord = resolvedAccount.Account;
            if (resolvedAccount.Account is { } account)
            {
                resolvedBackendRef = AgentBackendRefs.Account(account.Id);
            }
        }
        IReadOnlyDictionary<string, string>? forceEnvironmentValues = null;
        string? defaultAccountEnvironment = null;
        string? defaultAccountDirectory = null;
        if (!string.IsNullOrWhiteSpace(launch.AccountId)
            && definition.Accounts is { Mode: AccountModes.EnvDir, Env: { Length: > 0 } accountEnvName }
            && !string.IsNullOrWhiteSpace(resolvedAccountDirectory)
            && !(backendEnv?.ContainsKey(accountEnvName) ?? false))
        {
            if (resolvedAccountRecord?.IsDefaultOrigin == true)
            {
                // Claude reads ~/.claude.json only while CLAUDE_CONFIG_DIR is unset. The terminal planner keeps it
                // unset after startup files run (or protects an inherited matching value) and records the directory
                // the process will actually use, so a warm retry can still verify the default account.
                defaultAccountEnvironment = accountEnvName;
                defaultAccountDirectory = resolvedAccountDirectory;
            }
            else if (!(unsetEnv?.Contains(accountEnvName, StringComparer.Ordinal) ?? false))
            {
                // The sole-default account service leaves the variable to the shell. An explicit managed account
                // still needs the intended directory after startup files run; keep it out of the process environment
                // and export it later.
                forceEnvironmentValues = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [accountEnvName] = resolvedAccountDirectory,
                };
            }
        }
        var request = new AgentCompileRequest(
            definition,
            profile,
            launch,
            current.Agents.DefaultPermission,
            sandboxProfile is not null ? null : scanner.Find(definition.Id)?.Path,
            AdditionalDirectories: sandboxProfile is not null ? null : ResolveAdditionalDirectories(project, cwd),
            AccountEnvironment: backendEnv,
            UnsetEnvironment: unsetEnv,
            ModelPrefix: modelPrefix,
            ForceEnvironmentValues: forceEnvironmentValues,
            BackendArgs: backendArgs,
            DefaultAccountEnvironment: defaultAccountEnvironment,
            DefaultAccountDirectory: defaultAccountDirectory,
            DefaultModel: current.Agents.DefaultModel);
        var command = compiler.Compile(request);
        if (sandboxProfile is not null)
        {
            var containerShell = string.IsNullOrWhiteSpace(sandboxProfile.Shell) ? SandboxProfile.DefaultShell : sandboxProfile.Shell;
            var containerEnv = new Dictionary<string, string>(command.Environment, StringComparer.Ordinal);
            var extraHookArgs = new List<string>();
            // Bridge container-side agent status hooks back to host SignalHub via authenticated HTTP loopback bridge.
            if (signals?.Endpoint is { Address.Length: > 0, Token.Length: > 0 } sigEndpoint
                && Composition.AppHost.Services.GetService(typeof(Octopus.Sandbox.Signals.SandboxSignalBridge))
                    is Octopus.Sandbox.Signals.SandboxSignalBridge bridge
                && (bridge.IsRunning || bridge.Start(sigEndpoint.Address, sigEndpoint.Token)))
            {
                containerEnv["OCTOPUS_SIGNAL_HTTP_URL"] = bridge.ContainerUrl;
                containerEnv["OCTOPUS_SIGNAL_TOKEN"] = bridge.Token;
                containerEnv["OCTOPUS_ITEM_ID"] = item.Id;
                AppendContainerSignalHookArgs(definition.Id, extraHookArgs);
            }
            var finalArgs = extraHookArgs.Count > 0 ? [.. command.Arguments, .. extraHookArgs] : command.Arguments;
            var containerArgs = new List<string> { "-lc", FormatPosixCommand(command.Executable, finalArgs) };
            return new TerminalLaunch(new LaunchSpec(
                containerShell,
                containerArgs,
                sandboxProfile.MountPolicy.ContainerWorkdir,
                containerEnv,
                resolvedAccountId,
                resolvedBackendRef));
        }
        // The signal channel (design/plugins/11-补充能力.md §1): status line, hooks and notify reach Octopus through
        // the forwarder. Nothing of the user's own configuration is changed; without a hub or forwarder the agent
        // simply starts as before.
        var signal = Attach(definition, item, cwd, command);
        CollabCliAttachment? collab = null;
        string? conditionalExpectedExecutable = null;
        if (collabInjector is not null && current.Agents.Collab is { Enabled: true, EnableTerminalBridge: true })
        {
            var installation = scanner.Find(definition.Id);
            if (!collabInjector.RequiresVersionEvidence(definition))
            {
                collab = useLease
                    ? collabInjector.PlanLease(definition, item, ResolveForwarderPath(), command.Executable, installedVersion: null, leaseId)
                    : collabInjector.Plan(definition, item, ResolveForwarderPath(), command.Executable, installedVersion: null);
            }
            else if (!AgentExecutables.IsBareName(command.Executable))
            {
                // An explicit absolute or child-cwd-relative path resolves without running shell startup.
                var launchExecutable = AgentExecutables.ResolveLaunchExecutable(command.Executable, cwd, command.Environment);
                var installedVersion = AgentExecutables.IsSameExecutable(installation?.Path, launchExecutable)
                    ? installation?.Version
                    : null;
                collab = useLease
                    ? collabInjector.PlanLease(definition, item, ResolveForwarderPath(), command.Executable, installedVersion, leaseId)
                    : collabInjector.Plan(definition, item, ResolveForwarderPath(), command.Executable, installedVersion);
            }
            else if (planner.SupportsConditionalAgentLaunch(current.Terminal.Shell)
                && AgentExecutables.ResolveLaunchExecutable(installation?.Path, cwd, null) is { } expectedScannedPath
                && !string.IsNullOrWhiteSpace(installation?.Version))
            {
                // A bare command goes through the user's interactive login shell, which may change PATH or define
                // aliases/functions during startup. Keep startup single-run and defer the attach/detach decision to
                // the final invocation point inside that same login shell, comparing the resolved external file by
                // inode/device against the scanned binary.
                collab = useLease
                    ? collabInjector.PlanLease(definition, item, ResolveForwarderPath(), command.Executable, installation.Version, leaseId)
                    : collabInjector.Plan(definition, item, ResolveForwarderPath(), command.Executable, installation.Version);
                if (collab is not null)
                {
                    conditionalExpectedExecutable = expectedScannedPath;
                }
            }
        }
        var userMcp = current.Agents.McpServers.Count > 0 && appPaths is not null
            ? (mcpInjector ?? new Octopus.Agents.Mcp.McpConfigInjector()).PlanCliAttachment(
                definition.Id,
                current.Agents.McpServers,
                cwd,
                appPaths.CacheDirectory)
            : null;
        var memoryAttachment = projectMemory is not null && appPaths is not null
            ? projectMemory.PlanCliAttachment(definition.Id, cwd, appPaths.CacheDirectory)
            : null;
        var pluginMcpAttachment = pluginMcp is not null && appPaths is not null
            ? pluginMcp.PlanCliAttachment(definition.Id, item.Id, cwd, appPaths.CacheDirectory, mcpInjector, useLease ? leaseId : null)
            : null;
        try
        {
            var baseArgs = new List<string>();
            var baseEnv = new Dictionary<string, string>(StringComparer.Ordinal);
            if (signal is not null)
            {
                baseArgs.AddRange(signal.Arguments);
                foreach (var (k, v) in signal.Environment) baseEnv[k] = v;
            }
            if (userMcp is not null)
            {
                baseArgs.AddRange(userMcp.Arguments);
                foreach (var (k, v) in userMcp.Environment)
                {
                    if (k == "OPENCODE_CONFIG_CONTENT" && baseEnv.TryGetValue(k, out var existing))
                    {
                        baseEnv[k] = ProviderMaterializer.MergeOpenCodeConfigJson(existing, v);
                    }
                    else
                    {
                        baseEnv[k] = v;
                    }
                }
            }
            if (pluginMcpAttachment is { Attachment: var pluginMcp })
            {
                baseArgs.AddRange(pluginMcp.Arguments);
                foreach (var (k, v) in pluginMcp.Environment)
                {
                    if (k == "OPENCODE_CONFIG_CONTENT" && baseEnv.TryGetValue(k, out var existing))
                    {
                        baseEnv[k] = ProviderMaterializer.MergeOpenCodeConfigJson(existing, v);
                    }
                    else
                    {
                        baseEnv[k] = v;
                    }
                }
            }
            if (memoryAttachment is not null)
            {
                baseArgs.AddRange(memoryAttachment.Arguments);
                foreach (var (k, v) in memoryAttachment.Environment)
                {
                    if (k == "OPENCODE_CONFIG_CONTENT" && baseEnv.TryGetValue(k, out var existing))
                    {
                        baseEnv[k] = ProviderMaterializer.MergeOpenCodeConfigJson(existing, v);
                    }
                    else
                    {
                        baseEnv[k] = v;
                    }
                }
            }

            if (conditionalExpectedExecutable is not null && collab is not null)
            {
                var detachedCommand = baseArgs.Count > 0 || baseEnv.Count > 0
                    ? compiler.Compile(request with { Signals = new SignalAttachment(baseArgs, baseEnv) })
                    : command;
                var attachedArgs = new List<string>(baseArgs.Count + collab.Arguments.Count);
                attachedArgs.AddRange(baseArgs);
                attachedArgs.AddRange(collab.Arguments);
                var attachedEnv = new Dictionary<string, string>(baseEnv, StringComparer.Ordinal);
                foreach (var (k, v) in collab.Environment) attachedEnv[k] = v;
                var attachedCommand = compiler.Compile(request with { Signals = new SignalAttachment(attachedArgs, attachedEnv) });

                // Preserve any environment key that the detached command itself requires (such as Signal's
                // OCTOPUS_ITEM_ID) while always removing collaboration-only credentials and URL on detach.
                var detachedUnsetVariables = collab.Environment.Keys
                    .Where(key => !detachedCommand.Environment.ContainsKey(key)
                        || string.Equals(key, CollabMcpServer.TokenEnvVariable, StringComparison.Ordinal)
                        || string.Equals(key, CollabMcpServer.UrlEnvVariable, StringComparison.Ordinal))
                    .ToList();

                var conditionalSpec = planner.PlanConditionalAgent(
                    UseSystemProxy(attachedCommand, current.Agents.UseSystemProxy),
                    UseSystemProxy(detachedCommand, current.Agents.UseSystemProxy),
                    conditionalExpectedExecutable,
                    detachedUnsetVariables,
                    cwd,
                    current.Terminal.Shell) with
                {
                    AccountId = resolvedAccountId,
                    BackendRef = resolvedBackendRef,
                };
                return new TerminalLaunch(conditionalSpec, CombineLeases(useLease ? collab.Lease : null, pluginMcpAttachment?.Lease));
            }

            if (signal is not null || collab is not null || userMcp is not null || memoryAttachment is not null || pluginMcpAttachment is not null)
            {
                if (collab is not null)
                {
                    baseArgs.AddRange(collab.Arguments);
                    foreach (var (k, v) in collab.Environment) baseEnv[k] = v;
                }
                command = compiler.Compile(request with { Signals = new SignalAttachment(baseArgs, baseEnv) });
            }
            // Some CLIs keep only a single --mcp-config (Claude Code): when the user MCP registry, the
            // collaboration bridge, or launch features each produced one, the referenced files are merged
            // into a single config so no side's servers are silently dropped (issue #112).
            if (appPaths is not null)
            {
                var mergedArguments = Octopus.Agents.Mcp.McpConfigInjector.MergeMcpConfigArguments(
                    definition.Id, command.Arguments, appPaths.CacheDirectory);
                if (!ReferenceEquals(mergedArguments, command.Arguments))
                {
                    command = command with { Arguments = mergedArguments };
                }
            }
            var spec = planner.PlanAgent(UseSystemProxy(command, current.Agents.UseSystemProxy), cwd, current.Terminal.Shell) with
            {
                AccountId = resolvedAccountId,
                BackendRef = resolvedBackendRef,
            };
            var combinedLease = CombineLeases(useLease ? collab?.Lease : null, pluginMcpAttachment?.Lease);
            return new TerminalLaunch(spec, combinedLease);
        }
        catch
        {
            if (useLease)
            {
                collab?.Lease?.Dispose();
            }
            pluginMcpAttachment?.Lease?.Dispose();
            throw;
        }
    }

    private static IDisposable? CombineLeases(IDisposable? a, IDisposable? b)
    {
        if (a is null) return b;
        if (b is null) return a;
        return new CompositeLease(a, b);
    }

    private sealed class CompositeLease(IDisposable first, IDisposable second) : IDisposable
    {
        public void Dispose()
        {
            try { first.Dispose(); } finally { second.Dispose(); }
        }
    }

    private static string EffectiveWorkingDirectory(Project project, ProjectItem item) =>
        AgentLaunchPaths.EffectiveWorkingDirectory(project, item);

    private static bool HasUsableSessionId(ProjectItem item, AgentDefinition definition) =>
        !string.IsNullOrWhiteSpace(item.Launch?.SessionId) && definition.Capabilities.Resume?.ById is { Count: > 0 };

    /// <summary>
    /// When several restored terminal tabs of the same agent share a working directory and none has an exact session id,
    /// only one of them (the active tab, else the last one) gets <c>continueLatest</c> so they do not all attach to
    /// the same conversation.
    /// </summary>
    private bool IsContinueLatestOwner(Project project, ProjectItem item, AgentDefinition definition)
    {
        var comparer = paths ?? new PathComparer(OperatingSystem.IsMacOS() || OperatingSystem.IsWindows());
        var targetCwd = EffectiveWorkingDirectory(project, item);
        var candidates = project.Items.Where(i =>
            i.Kind == ProjectItemKind.Agent
            && i.Surface != AgentSurface.Gui
            && string.Equals(i.AgentId, item.AgentId, StringComparison.Ordinal)
            && projects.WasRestored(i.Id)
            && !HasUsableSessionId(i, definition)
            && comparer.Equals(EffectiveWorkingDirectory(project, i), targetCwd)).ToList();
        if (candidates.Count <= 1)
        {
            return true;
        }
        var active = candidates.FirstOrDefault(i => i.Id == project.ActiveItemId);
        return (active ?? candidates[^1]).Id == item.Id;
    }

    /// <summary>
    /// Other existing local project directories in the same group when the group merges workspaces; null otherwise.
    /// Excludes <paramref name="cwd"/> and deduplicates by platform path rules.
    /// </summary>
    private IReadOnlyList<string>? ResolveAdditionalDirectories(Project project, string cwd)
    {
        if (!ProjectLocation.IsOnThisComputer(project) || project.GroupId is not { } groupId)
        {
            return null;
        }
        var group = projects.Groups.FirstOrDefault(g => g.Id == groupId);
        if (group is null || !group.MergeWorkspaces)
        {
            return null;
        }
        var comparer = paths ?? new PathComparer(OperatingSystem.IsMacOS() || OperatingSystem.IsWindows());
        var seen = new HashSet<string>(comparer);
        if (!string.IsNullOrWhiteSpace(cwd))
        {
            seen.Add(cwd);
        }
        var result = new List<string>();
        foreach (var member in projects.Projects)
        {
            if (member.GroupId != groupId || !ProjectLocation.IsOnThisComputer(member))
            {
                continue;
            }
            if (string.IsNullOrWhiteSpace(member.Path) || !seen.Add(member.Path) || !Directory.Exists(member.Path))
            {
                continue;
            }
            result.Add(member.Path);
        }
        return result.Count == 0 ? null : result;
    }

    /// <summary>ssh does not take an alias like <c>香港主服务器</c> on its command line; it is given an ASCII name for it (see <see cref="Octopus.Ssh.SshAlias"/>).</summary>
    private static LaunchSpec WithAsciiAlias(LaunchSpec spec) => spec with { Arguments = [.. Octopus.Ssh.SshAlias.Prepare(spec.Arguments)] };

    private static readonly IReadOnlyDictionary<string, string> EmptyEnvironment = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// Adds the system proxy as <c>HTTP_PROXY</c>, <c>HTTPS_PROXY</c> and <c>NO_PROXY</c> (command-line agents and
    /// local terminals read the environment, not the system settings). A proxy the user already set, in the profile,
    /// the login environment or the process environment, is left alone.
    /// </summary>
    private AgentCommand UseSystemProxy(AgentCommand command, bool enabled)
    {
        var added = ComputeSystemProxyEnvironment(command.Environment, enabled);
        if (added.Count == 0)
        {
            return command;
        }
        var merged = new Dictionary<string, string>(command.Environment, StringComparer.Ordinal);
        foreach (var (key, value) in added) merged[key] = value;
        return command with { Environment = merged };
    }

    private LaunchSpec UseSystemProxy(LaunchSpec spec, bool enabled)
    {
        var added = ComputeSystemProxyEnvironment(spec.Environment, enabled);
        if (added.Count == 0)
        {
            return spec;
        }
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var merged = new Dictionary<string, string>(comparer);
        foreach (var (key, value) in spec.Environment) merged[key] = value;
        foreach (var (key, value) in added) merged[key] = value;
        return spec with { Environment = merged };
    }

    private IReadOnlyDictionary<string, string> ComputeSystemProxyEnvironment(IReadOnlyDictionary<string, string> overrides, bool enabled)
    {
        if (!enabled || systemProxy?.Resolve() is not { } proxy)
        {
            return EmptyEnvironment;
        }
        var environment = BaseEnvironment();
        foreach (var (key, value) in overrides) environment[key] = value;
        return AgentProxyEnvironment.Compute(proxy, environment);
    }

    /// <summary>The login environment, read once at start-up; until then the process environment stands in.</summary>
    private Dictionary<string, string> BaseEnvironment()
    {
        var environment = new Dictionary<string, string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (login?.GetAsync() is { IsCompletedSuccessfully: true } ready)
        {
            foreach (var (key, value) in ready.Result) environment[key] = value;
        }
        else
        {
            foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
            {
                if (entry.Key is string key && entry.Value is string value) environment[key] = value;
            }
        }
        return environment;
    }

    private SignalAttachment? Attach(AgentDefinition definition, ProjectItem item, string cwd, AgentCommand command)
    {
        if (definition.Signals is null || signals?.Endpoint is not { } endpoint || attach is null || ForwarderPath() is not { } forwarder)
        {
            return null;
        }
        var environment = EffectiveAttachEnvironment(BaseEnvironment(), command);
        var plan = attach.Plan(new SignalAttachRequest(definition, item.Id, forwarder, endpoint, scanner.Find(definition.Id)?.Version, environment, cwd));
        return plan.Arguments.Count == 0 && plan.Environment.Count == 0 ? null : plan;
    }

    /// <summary>
    /// Builds the environment the launched agent will actually observe, mirroring <see cref="TerminalLaunchPlanner.PlanAgent"/>:
    /// applies command overrides, unsets requested variables and explicit default-account resets, applies forced
    /// account values when absent, and restores <c>HOME</c>/<c>USERPROFILE</c> to the default account's home.
    /// </summary>
    internal static Dictionary<string, string> EffectiveAttachEnvironment(
        IReadOnlyDictionary<string, string> baseEnvironment,
        AgentCommand command)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var environment = new Dictionary<string, string>(baseEnvironment, comparer);
        foreach (var (key, value) in command.Environment)
        {
            environment[key] = value;
        }

        var unsets = new List<string>(command.UnsetEnvironment ?? []);
        var defaultAccountUnset = false;
        string? defaultAccountHome = null;
        if (command.DefaultAccountEnvironment is { Length: > 0 } defaultEnv
            && command.DefaultAccountDirectory is { Length: > 0 } defaultDirectory)
        {
            if (!unsets.Contains(defaultEnv, comparer))
            {
                unsets.Add(defaultEnv);
            }
            defaultAccountUnset = true;
            var parent = Path.GetDirectoryName(defaultDirectory.TrimEnd('/', '\\'));
            defaultAccountHome = string.IsNullOrWhiteSpace(parent) ? null : parent;
        }

        foreach (var name in unsets)
        {
            var resetDefaultAccount = defaultAccountUnset && comparer.Equals(name, command.DefaultAccountEnvironment);
            if (!resetDefaultAccount && ContainsKey(command.Environment, name, comparer))
            {
                continue;
            }
            environment.Remove(name);
        }

        if (command.ForceEnvironment is { Count: > 0 } forced && command.ForceEnvironmentValues is { } forcedValues)
        {
            foreach (var name in forced)
            {
                if (defaultAccountUnset && comparer.Equals(name, command.DefaultAccountEnvironment))
                {
                    continue;
                }
                if (environment.TryGetValue(name, out var existing) && !string.IsNullOrWhiteSpace(existing))
                {
                    continue;
                }
                if (TryGetNonBlank(forcedValues, name, comparer, out var forcedValue))
                {
                    environment[name] = forcedValue;
                }
            }
        }

        if (defaultAccountHome is not null)
        {
            var homeNames = OperatingSystem.IsWindows()
                ? new[] { "USERPROFILE", "HOME" }
                : new[] { "HOME" };
            foreach (var name in homeNames)
            {
                environment[name] = defaultAccountHome;
            }
        }

        return environment;
    }

    private static bool ContainsKey(IReadOnlyDictionary<string, string> map, string name, StringComparer comparer)
    {
        if (map.ContainsKey(name))
        {
            return true;
        }
        if (!ReferenceEquals(comparer, StringComparer.Ordinal))
        {
            foreach (var key in map.Keys)
            {
                if (comparer.Equals(key, name))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool TryGetNonBlank(
        IReadOnlyDictionary<string, string> map,
        string name,
        StringComparer comparer,
        out string value)
    {
        if (map.TryGetValue(name, out value!) && !string.IsNullOrWhiteSpace(value))
        {
            return true;
        }
        if (!ReferenceEquals(comparer, StringComparer.Ordinal))
        {
            foreach (var (key, candidate) in map)
            {
                if (comparer.Equals(key, name))
                {
                    value = candidate;
                    return !string.IsNullOrWhiteSpace(candidate);
                }
            }
        }
        value = "";
        return false;
    }

    internal static string? ResolveForwarderPath() => ForwarderPath();

    private static string FormatPosixCommand(string executable, IReadOnlyList<string> arguments)
    {
        var parts = new List<string>(1 + arguments.Count) { QuotePosix(executable) };
        foreach (var arg in arguments)
        {
            parts.Add(QuotePosix(arg));
        }
        return string.Join(' ', parts);
    }

    private static string QuotePosix(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "''";
        }
        return "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }

    private static string ResolveContainerWorkingDirectory(string hostBaseDir, string hostCwd, string containerWorkdir)
    {
        if (string.IsNullOrWhiteSpace(hostBaseDir) || string.IsNullOrWhiteSpace(hostCwd))
        {
            return containerWorkdir;
        }
        try
        {
            var rel = Path.GetRelativePath(Path.GetFullPath(hostBaseDir), Path.GetFullPath(hostCwd));
            if (string.IsNullOrWhiteSpace(rel) || rel == "." || rel.StartsWith("..", StringComparison.Ordinal))
            {
                return containerWorkdir;
            }
            var posixRel = rel.Replace('\\', '/').Trim('/');
            return posixRel.Length == 0 ? containerWorkdir : containerWorkdir.TrimEnd('/') + "/" + posixRel;
        }
        catch
        {
            return containerWorkdir;
        }
    }

    /// <summary>
    /// Attaches zero-dependency container-safe hook CLI flags that call <c>/usr/local/bin/octopus-sandbox-signal</c>
    /// when present in the container (no-op on generic base images without the script).
    /// </summary>
    private static void AppendContainerSignalHookArgs(string agentId, List<string> args)
    {
        const string bin = "/usr/local/bin/octopus-sandbox-signal";
        if (string.Equals(agentId, "claude", StringComparison.OrdinalIgnoreCase))
        {
            var hookCmd = $"[ -x {bin} ] && {bin} --agent claude --channel hook || true";
            var settingsJson =
                $"{{\"hooks\":{{\"UserPromptSubmit\":[{{\"hooks\":[{{\"type\":\"command\",\"command\":\"{hookCmd}\"}}]}}]," +
                $"\"PreToolUse\":[{{\"hooks\":[{{\"type\":\"command\",\"command\":\"{hookCmd}\"}}]}}]," +
                $"\"Notification\":[{{\"hooks\":[{{\"type\":\"command\",\"command\":\"{hookCmd}\"}}]}}]," +
                $"\"Stop\":[{{\"hooks\":[{{\"type\":\"command\",\"command\":\"{hookCmd}\"}}]}}]}}}}";
            args.Add("--settings");
            args.Add(settingsJson);
        }
        else if (string.Equals(agentId, "codex", StringComparison.OrdinalIgnoreCase))
        {
            args.Add("-c");
            args.Add($"notify=[\"/bin/sh\",\"-c\",\"[ -x {bin} ] && {bin} --agent codex --channel notify || true\"]");
        }
    }

    private static string? ForwarderPath()
    {
        var name = OperatingSystem.IsWindows() ? "octopus-signal.exe" : "octopus-signal";
        var beside = Path.Combine(AppContext.BaseDirectory, name);
        if (File.Exists(beside)) return beside;
        return Environment.GetEnvironmentVariable(ForwarderVariable) is { Length: > 0 } configured && File.Exists(configured) ? configured : null;
    }
}
