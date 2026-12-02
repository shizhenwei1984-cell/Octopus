using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Agents;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// A stopped tab is started again from its saved launch options, where the per-tab environment is applied after the
/// account and profile environments. Waking it must not report an account whose configuration directory the process
/// will not use.
/// </summary>
public sealed class CollabAccountColdLaunchTests
{
    private sealed class Run : IDisposable
    {
        private readonly Action<IServiceCollection>? _original = AppHost.ConfigureOverrides;

        public IProjectService Projects => AppHost.Get<IProjectService>();
        public CollabCoordinator Coordinator => AppHost.Get<CollabCoordinator>();
        public AgentProfile Profile => AppHost.Get<ISettingsStore>().Current.Agents.Profiles["claude"];
        public Project Project { get; }
        public ProjectItem Parent { get; }
        public string Root { get; }
        public string Work { get; }
        public string Personal { get; }

        public Run(IReadOnlyDictionary<string, string>? terminalEnvironment = null, bool withAgy = false)
        {
            AppHost.ConfigureOverrides = services =>
            {
                _original?.Invoke(services);
                services.Replace(ServiceDescriptor.Singleton<IProviderStore>(new InMemoryProviderStore()));
                services.Replace(ServiceDescriptor.Singleton<IAgentCatalog>(provider =>
                    new RunAgentCatalog(ActivatorUtilities.CreateInstance<AgentCatalog>(provider))));
                if (terminalEnvironment is not null)
                {
                    services.Replace(ServiceDescriptor.Singleton<ITerminalEnvironment>(
                        new FixedTerminalEnvironment(terminalEnvironment)));
                }
            };
            TestApp.Fresh();
            Assert.IsType<InMemoryAccountStore>(AppHost.Get<IAccountStore>());
            Assert.IsType<MemorySecretStore>(AppHost.Get<ISecretStore>());

            Root = Directory.CreateDirectory(AppHost.Get<IAppPaths>().CacheDirectory).FullName;
            Work = Directory.CreateDirectory(Path.Combine(Root, "account-work")).FullName;
            Personal = Directory.CreateDirectory(Path.Combine(Root, "account-personal")).FullName;
            var defaultDirectory = Directory.CreateDirectory(Path.Combine(Root, ".claude")).FullName;
            AppHost.Get<IAccountStore>().Update(doc =>
            {
                foreach (var (id, directory, origin) in new[]
                         {
                             ("default", defaultDirectory, AccountOrigin.Default),
                             ("work", Work, AccountOrigin.External),
                             ("personal", Personal, AccountOrigin.External),
                         })
                {
                    doc.Accounts.Add(new()
                    {
                        AgentId = "claude",
                        Id = id,
                        Label = id,
                        Directory = directory,
                        Identity = id + "@example.invalid",
                        Origin = origin,
                    });
                }
                if (withAgy)
                {
                    doc.Accounts.Add(new()
                    {
                        AgentId = "agy",
                        Id = "personal",
                        Label = "Personal",
                        Identity = "personal@example.invalid",
                        Origin = AccountOrigin.Managed,
                        CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                    });
                    doc.Accounts.Add(new()
                    {
                        AgentId = "agy",
                        Id = "work",
                        Label = "Work",
                        Identity = "work@example.invalid",
                        Origin = AccountOrigin.Managed,
                        CreatedAt = DateTimeOffset.UtcNow,
                    });
                    doc.ActiveGlobalAccounts["agy"] = "personal";
                }
            });
            AppHost.Get<IProviderStore>().Update(doc => doc.Providers.Add(new()
            {
                Id = "offline",
                Name = "Offline",
                BaseUrl = "http://127.0.0.1:1/unused",
                Protocol = ProviderProtocol.Anthropic,
            }));
            AppHost.Get<ISettingsStore>().Update(s =>
            {
                s.Agents.Profiles["claude"] = new AgentProfile
                {
                    DefaultAccountId = "personal",
                    // The default account's auth file lives in this home; the fixture models ~/.claude under it.
                    Env = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["HOME"] = Root,
                        ["USERPROFILE"] = Root,
                    },
                };
                s.Agents.UseSystemProxy = false;
                s.Agents.Collab.DefaultIsolation = CollabIsolationMode.Shared;
            });
            Project = Projects.AddProject(Directory.CreateDirectory(Path.Combine(Root, "project")).FullName);
            Parent = new() { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Owner", Surface = AgentSurface.Gui };
            Projects.AddItem(Project, Parent);
            // The calling tab is already running while it delegates and receives replies.
            Coordinator.RegisterGuiSession(new CollabReportsFixture.RecordingBridge(
                Parent.Id, Parent.AgentId!, Parent.DisplayTitle, Project.Path));
        }

        public Task<JsonObject> Call(string surface, string target, string isolation = "shared", string? account = "work")
        {
            var arguments = new JsonObject
            {
                ["target"] = target,
                ["goal"] = "Review the existing tab.",
                ["surface"] = surface,
                ["isolation"] = isolation,
            };
            if (account is not null) arguments["account"] = account;
            var rpc = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "delegate_task",
                    ["arguments"] = arguments,
                },
            };
            return CallRpc(rpc);
        }

        private async Task<JsonObject> CallRpc(JsonObject rpc)
        {
            var reply = await Coordinator.Server.HandleRpcPayloadAsync(Parent.Id, rpc.ToJsonString(), TestContext.Current.CancellationToken);
            return JsonNode.Parse(reply!)!["result"]!.AsObject();
        }

        public void Dispose()
        {
            TestApp.Dispose();
            AppHost.ConfigureOverrides = _original;
        }
    }

    private sealed class RunAgentCatalog(AgentCatalog catalog) : IAgentCatalog
    {
        private readonly AgentDefinition _claude = LoadClaude();

        public IReadOnlyList<AgentDefinition> Definitions =>
            [.. catalog.Definitions.Select(definition => definition.Id == _claude.Id ? _claude : definition)];

        public AgentDefinition? Find(string agentId) =>
            string.Equals(agentId, _claude.Id, StringComparison.OrdinalIgnoreCase) ? _claude : catalog.Find(agentId);

        public AgentDefinition? FindBuiltIn(string agentId) =>
            string.Equals(agentId, _claude.Id, StringComparison.OrdinalIgnoreCase) ? _claude : catalog.FindBuiltIn(agentId);

        public void Reload() => catalog.Reload();

        public event EventHandler? Changed
        {
            add => catalog.Changed += value;
            remove => catalog.Changed -= value;
        }

        private static AgentDefinition LoadClaude()
        {
            // The production catalog shares cached definitions across app resets. These tests edit Claude's definition.
            var assembly = typeof(AgentCatalog).Assembly;
            var name = assembly.GetManifestResourceNames().Single(value => value.EndsWith(".Catalog.claude.json", StringComparison.Ordinal));
            using var stream = assembly.GetManifestResourceStream(name)!;
            return JsonSerializer.Deserialize(stream, AgentJsonContext.Default.AgentDefinition)!;
        }
    }

    private sealed class FixedTerminalEnvironment(IReadOnlyDictionary<string, string> values) : ITerminalEnvironment
    {
        public IReadOnlyDictionary<string, string> Build(IReadOnlyDictionary<string, string>? extra = null)
        {
            var environment = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, value) in values)
            {
                environment[key] = value;
            }
            if (extra is not null)
            {
                foreach (var (key, value) in extra)
                {
                    environment[key] = value;
                }
            }
            return environment;
        }
    }

    private static bool Error(JsonObject result) => (bool?)result["isError"] == true;

    private static JsonObject Body(JsonObject result)
    {
        var text = (string)result["content"]![0]!["text"]!;
        Assert.False(Error(result), text);
        return JsonNode.Parse(text)!.AsObject();
    }

    private static IReadOnlyDictionary<string, string> LaunchEnvironment(string surface)
    {
        if (surface == "gui")
        {
            var recorder = AppHost.Get<FakeAcpSessionFactory>();
            Assert.True(Frames.Until(() => recorder.Created.Count > 0, milliseconds: 5000), "ACP launch was not recorded");
            return recorder.Created.Last().Plan.Environment;
        }
        var factory = AppHost.Get<FakeTerminalConnectionFactory>();
        Assert.True(Frames.Until(() => factory.Started.Count > 0, milliseconds: 5000), "PTY launch was not recorded");
        return factory.Started.Last().Environment;
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("gui", false)]
    [InlineData("terminal", false)]
    [InlineData("gui", true)]
    [InlineData("terminal", true)]
    public async Task Stopped_tab_config_directory_must_match_the_receipted_account(string surface, bool conflicting)
    {
        using var run = new Run();
        var item = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Existing",
            Surface = surface == "gui" ? AgentSurface.Gui : AgentSurface.Terminal,
            Launch = new AgentLaunchOptions
            {
                AccountId = "work",
                Env = new() { ["CLAUDE_CONFIG_DIR"] = conflicting ? run.Personal : run.Work },
            },
        };
        run.Projects.AddItem(run.Project, item, activate: false);

        var result = await run.Call(surface, item.Id);
        if (Error(result))
        {
            Assert.True(conflicting);
            Assert.Contains("configuration directory", (string)result["content"]![0]!["text"]!, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(run.Coordinator.GetTasksForItem(run.Parent.Id));
            Assert.Empty(run.Coordinator.GetThreadsForItem(run.Parent.Id));
            return;
        }

        var body = Body(result);
        Assert.False(conflicting);
        Assert.Equal("work", (string?)body["account_id"]);
        Assert.Equal(run.Work, LaunchEnvironment(surface).GetValueOrDefault("CLAUDE_CONFIG_DIR"));
        Assert.Single(run.Coordinator.GetTasksForItem(run.Parent.Id));
    }

    [AvaloniaFact, FreshApp]
    public async Task Gui_definition_environment_is_checked_after_a_matched_tab_override()
    {
        using var run = new Run();
        // The GUI launch resolver applies the definition's ACP environment after the per-tab override.
        AppHost.Get<IAgentCatalog>().Find("claude")!.Acp!.Env["CLAUDE_CONFIG_DIR"] = run.Personal;
        var item = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Existing",
            Surface = AgentSurface.Gui,
            Launch = new AgentLaunchOptions
            {
                AccountId = "work",
                Env = new() { ["CLAUDE_CONFIG_DIR"] = run.Work },
            },
        };
        run.Projects.AddItem(run.Project, item, activate: false);

        var result = await run.Call("gui", item.Id);

        Assert.True(Error(result));
        Assert.Contains("configuration directory", (string)result["content"]![0]!["text"]!, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(run.Coordinator.GetTasksForItem(run.Parent.Id));
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("gui")]
    [InlineData("terminal")]
    public async Task Cold_tab_relative_directory_is_resolved_from_the_child_working_directory(string surface)
    {
        using var run = new Run();
        var previous = Environment.CurrentDirectory;
        try
        {
            // The old process-relative comparison would resolve this against the app root and accept the work account.
            // The child launches in the project folder, where the same relative name is a different directory.
            Environment.CurrentDirectory = run.Root;
            var item = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = "claude",
                Title = "Existing",
                Surface = surface == "gui" ? AgentSurface.Gui : AgentSurface.Terminal,
                Launch = new AgentLaunchOptions
                {
                    AccountId = "work",
                    Env = new() { ["CLAUDE_CONFIG_DIR"] = Path.GetFileName(run.Work) },
                },
            };
            run.Projects.AddItem(run.Project, item, activate: false);

            var result = await run.Call(surface, item.Id);

            Assert.True(Error(result));
            Assert.Contains("configuration directory", (string)result["content"]![0]!["text"]!, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(run.Coordinator.GetTasksForItem(run.Parent.Id));
        }
        finally
        {
            Environment.CurrentDirectory = previous;
        }
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("gui")]
    [InlineData("terminal")]
    public async Task Cold_tab_trailing_space_selects_a_different_directory(string surface)
    {
        using var run = new Run();
        var spaced = run.Work + " ";
        var physicalSpaced = OperatingSystem.IsWindows() ? @"\\?\" + spaced : spaced;
        Directory.CreateDirectory(physicalSpaced);
        try
        {
            File.WriteAllText(Path.Combine(run.Work, "marker"), "work");
            File.WriteAllText(Path.Combine(physicalSpaced, "marker"), "literal-space");
            Assert.Equal("work", File.ReadAllText(Path.Combine(run.Work, "marker")));
            Assert.Equal("literal-space", File.ReadAllText(Path.Combine(spaced, "marker")));

            var item = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = "claude",
                Title = "Existing",
                Surface = surface == "gui" ? AgentSurface.Gui : AgentSurface.Terminal,
                Launch = new AgentLaunchOptions
                {
                    AccountId = "work",
                    Env = new() { ["CLAUDE_CONFIG_DIR"] = spaced },
                },
            };
            run.Projects.AddItem(run.Project, item, activate: false);

            var result = await run.Call(surface, item.Id);

            Assert.True(Error(result));
            Assert.Contains("configuration directory", (string)result["content"]![0]!["text"]!, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(run.Coordinator.GetTasksForItem(run.Parent.Id));
        }
        finally
        {
            if (Directory.Exists(physicalSpaced))
            {
                Directory.Delete(physicalSpaced, recursive: true);
            }
        }
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("gui")]
    [InlineData("terminal")]
    public async Task Warm_tab_trailing_space_selects_a_different_directory(string surface)
    {
        using var run = new Run();
        var spaced = run.Work + " ";
        var physicalSpaced = OperatingSystem.IsWindows() ? @"\\?\" + spaced : spaced;
        Directory.CreateDirectory(physicalSpaced);
        try
        {
            File.WriteAllText(Path.Combine(run.Work, "marker"), "work");
            File.WriteAllText(Path.Combine(physicalSpaced, "marker"), "literal-space");
            Assert.Equal("literal-space", File.ReadAllText(Path.Combine(spaced, "marker")));

            var item = Item(run, surface, run.Project.Path, spaced);
            run.Projects.AddItem(run.Project, item, activate: false);
            await StartTab(run, item, surface);

            var result = await run.Call(surface, item.Id);

            Assert.True(Error(result));
            Assert.Contains("configuration directory", (string)result["content"]![0]!["text"]!, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(run.Coordinator.GetTasksForItem(run.Parent.Id));
        }
        finally
        {
            if (Directory.Exists(physicalSpaced))
            {
                Directory.Delete(physicalSpaced, recursive: true);
            }
        }
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("terminal")]
    public async Task Cold_tab_stronger_tab_value_overrides_a_different_profile_value(string surface)
    {
        using var run = new Run();
        run.Profile.Env["CLAUDE_CONFIG_DIR"] = run.Personal;
        var item = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Existing",
            Surface = surface == "gui" ? AgentSurface.Gui : AgentSurface.Terminal,
            Launch = new AgentLaunchOptions
            {
                AccountId = "work",
                Env = new() { ["CLAUDE_CONFIG_DIR"] = run.Work },
            },
        };
        run.Projects.AddItem(run.Project, item, activate: false);

        var body = Body(await run.Call(surface, item.Id));

        Assert.Equal("work", (string?)body["account_id"]);
        Assert.Equal(run.Work, LaunchEnvironment(surface).GetValueOrDefault("CLAUDE_CONFIG_DIR"));
    }

    [AvaloniaFact, FreshApp]
    public async Task Gui_stronger_acp_value_overrides_a_different_tab_value()
    {
        using var run = new Run();
        AppHost.Get<IAgentCatalog>().Find("claude")!.Acp!.Env["CLAUDE_CONFIG_DIR"] = run.Work;
        var item = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Existing",
            Surface = AgentSurface.Gui,
            Launch = new AgentLaunchOptions
            {
                AccountId = "work",
                Env = new() { ["CLAUDE_CONFIG_DIR"] = run.Personal },
            },
        };
        run.Projects.AddItem(run.Project, item, activate: false);

        var body = Body(await run.Call("gui", item.Id));

        Assert.Equal("work", (string?)body["account_id"]);
        Assert.Equal(run.Work, LaunchEnvironment("gui").GetValueOrDefault("CLAUDE_CONFIG_DIR"));
    }

    [AvaloniaFact, FreshApp]
    public async Task Terminal_has_no_acp_overlay_and_refuses_the_weaker_tab_value()
    {
        using var run = new Run();
        AppHost.Get<IAgentCatalog>().Find("claude")!.Acp!.Env["CLAUDE_CONFIG_DIR"] = run.Work;
        var item = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Existing",
            Surface = AgentSurface.Terminal,
            Launch = new AgentLaunchOptions
            {
                AccountId = "work",
                Env = new() { ["CLAUDE_CONFIG_DIR"] = run.Personal },
            },
        };
        run.Projects.AddItem(run.Project, item, activate: false);

        var result = await run.Call("terminal", item.Id);

        Assert.True(Error(result));
        Assert.Contains("configuration directory", (string)result["content"]![0]!["text"]!, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(run.Coordinator.GetTasksForItem(run.Parent.Id));
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("gui", true)]
    [InlineData("terminal", false)]
    public async Task Fresh_named_target_respects_the_resolved_surface_environment(string surface, bool refused)
    {
        using var run = new Run();
        AppHost.Get<IAgentCatalog>().Find("claude")!.Acp!.Env["CLAUDE_CONFIG_DIR"] = run.Personal;

        var result = await run.Call(surface, "claude");

        if (refused)
        {
            Assert.True(Error(result));
            Assert.Contains("configuration directory", (string)result["content"]![0]!["text"]!, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(run.Coordinator.GetTasksForItem(run.Parent.Id));
            return;
        }
        var body = Body(result);
        Assert.Equal("work", (string?)body["account_id"]);
        Assert.Equal(run.Work, LaunchEnvironment(surface).GetValueOrDefault("CLAUDE_CONFIG_DIR"));
    }

    private static ProjectItem Item(Run run, string surface, string? workingDirectory, string directory, string? backendRef = null) => new()
    {
        Kind = ProjectItemKind.Agent,
        AgentId = "claude",
        Title = "Existing",
        WorkingDirectory = workingDirectory,
        Surface = surface == "gui" ? AgentSurface.Gui : AgentSurface.Terminal,
        Launch = new AgentLaunchOptions
        {
            AccountId = "work",
            BackendRef = backendRef,
            Env = new() { ["CLAUDE_CONFIG_DIR"] = directory },
        },
    };

    private static void SetAccountDirectory(string accountId, string directory) =>
        AppHost.Get<IAccountStore>().Update(doc =>
            doc.Accounts.Single(a => a.AgentId == "claude" && a.Id == accountId).Directory = directory);

    private static async Task StartTab(Run run, ProjectItem item, string surface)
    {
        var view = AppHost.Get<ITabContentRegistry>().GetOrCreate(run.Project, item);
        if (surface == "gui")
        {
            var model = Assert.IsType<Octopus.App.AgentGui.AgentGuiTabViewModel>(view.DataContext);
            await model.ConnectAsync();
            var acp = AppHost.Get<FakeAcpSessionFactory>();
            Assert.True(Frames.Until(() => acp.Created.Count > 0 && acp.Created.Last().IsConnected, milliseconds: 5000));
        }
        else
        {
            Assert.IsType<Octopus.App.Terminals.TerminalTabView>(view).EnsureStarted(startWhenHidden: true);
            var registry = AppHost.Get<Octopus.Terminal.Avalonia.TerminalSessionRegistry>();
            Assert.True(Frames.Until(() => registry.Find(item.Id)?.IsRunning == true, milliseconds: 5000));
        }
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("gui")]
    [InlineData("terminal")]
    public async Task Missing_saved_working_directory_uses_the_project_for_relative_paths(string surface)
    {
        using var run = new Run();
        var missing = Path.Combine(run.Project.Path, "old-worktree");
        var account = Directory.CreateDirectory(Path.Combine(run.Project.Path, "saved-account")).FullName;
        Directory.CreateDirectory(Path.Combine(run.Root, "saved-account"));
        SetAccountDirectory("work", account);
        var item = Item(run, surface, missing, "../saved-account");
        run.Projects.AddItem(run.Project, item, activate: false);

        var result = await run.Call(surface, item.Id);

        Assert.True(Error(result));
        Assert.Contains("configuration directory", (string)result["content"]![0]!["text"]!, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(run.Coordinator.GetTasksForItem(run.Parent.Id));
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("terminal")]
    public async Task Relative_directory_matching_the_existing_child_directory_is_accepted(string surface)
    {
        using var run = new Run();
        var account = Directory.CreateDirectory(Path.Combine(run.Project.Path, "account")).FullName;
        SetAccountDirectory("work", account);
        var item = Item(run, surface, run.Project.Path, "account");
        run.Projects.AddItem(run.Project, item, activate: false);

        var body = Body(await run.Call(surface, item.Id));

        Assert.Equal("work", (string?)body["account_id"]);
        Assert.Equal("account", LaunchEnvironment(surface).GetValueOrDefault("CLAUDE_CONFIG_DIR"));
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("gui")]
    [InlineData("terminal")]
    public async Task Literal_tilde_is_not_expanded(string surface)
    {
        using var run = new Run();
        Directory.CreateDirectory(Path.Combine(run.Project.Path, "~"));
        SetAccountDirectory("work", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var item = Item(run, surface, run.Project.Path, "~");
        run.Projects.AddItem(run.Project, item, activate: false);

        var result = await run.Call(surface, item.Id);

        Assert.True(Error(result));
        Assert.Contains("configuration directory", (string)result["content"]![0]!["text"]!, StringComparison.OrdinalIgnoreCase);
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("gui")]
    [InlineData("terminal")]
    public async Task Literal_tilde_matching_the_account_directory_is_accepted(string surface)
    {
        using var run = new Run();
        var account = Directory.CreateDirectory(Path.Combine(run.Project.Path, "~")).FullName;
        SetAccountDirectory("work", account);
        var item = Item(run, surface, run.Project.Path, "~");
        run.Projects.AddItem(run.Project, item, activate: false);

        var body = Body(await run.Call(surface, item.Id));

        Assert.Equal("work", (string?)body["account_id"]);
        Assert.Equal("~", LaunchEnvironment(surface).GetValueOrDefault("CLAUDE_CONFIG_DIR"));
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("gui")]
    [InlineData("terminal")]
    public async Task Symlink_parent_traversal_is_resolved_by_the_child(string surface)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        using var run = new Run();
        var account = Directory.CreateDirectory(Path.Combine(run.Project.Path, "keys")).FullName;
        SetAccountDirectory("work", account);
        var other = Directory.CreateDirectory(Path.Combine(run.Project.Path, "other")).FullName;
        var sub = Directory.CreateDirectory(Path.Combine(other, "sub")).FullName;
        Directory.CreateSymbolicLink(Path.Combine(run.Project.Path, "moved"), sub);
        Directory.CreateDirectory(Path.Combine(other, "keys"));
        var item = Item(run, surface, run.Project.Path, "moved/../keys");
        run.Projects.AddItem(run.Project, item, activate: false);

        var result = await run.Call(surface, item.Id);

        Assert.True(Error(result));
        Assert.Contains("configuration directory", (string)result["content"]![0]!["text"]!, StringComparison.OrdinalIgnoreCase);
    }

    [AvaloniaFact, FreshApp]
    public async Task Saved_null_surface_uses_the_terminal_tab_selection()
    {
        using var run = new Run();
        run.Profile.Surface = AgentSurface.Gui;
        AppHost.Get<IAgentCatalog>().Find("claude")!.Acp!.Env["CLAUDE_CONFIG_DIR"] = run.Work;
        var item = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "No saved surface",
            Surface = null,
            Launch = new AgentLaunchOptions
            {
                AccountId = "work",
                Env = new() { ["CLAUDE_CONFIG_DIR"] = run.Personal },
            },
        };
        run.Projects.AddItem(run.Project, item, activate: false);

        var result = await run.Call("terminal", item.Id);

        Assert.True(Error(result));
        Assert.Contains("configuration directory", (string)result["content"]![0]!["text"]!, StringComparison.OrdinalIgnoreCase);
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("gui", "account:personal", true)]
    [InlineData("terminal", "account:personal", true)]
    [InlineData("gui", "account:work", false)]
    [InlineData("terminal", "account:work", false)]
    public async Task Saved_backend_overrides_the_requested_account(string surface, string backendRef, bool refused)
    {
        using var run = new Run();
        var item = Item(run, surface, run.Project.Path, run.Work, backendRef);
        run.Projects.AddItem(run.Project, item, activate: false);

        var result = await run.Call(surface, item.Id);

        Assert.Equal(refused, Error(result));
        if (refused)
        {
            Assert.Contains("account", (string)result["content"]![0]!["text"]!, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(run.Coordinator.GetTasksForItem(run.Parent.Id));
        }
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("gui", true)]
    [InlineData("terminal", true)]
    [InlineData("gui", false)]
    [InlineData("terminal", false)]
    public async Task Single_default_account_ignores_the_base_config_directory(string surface, bool different)
    {
        using var run = new Run();
        var chosen = Directory.CreateDirectory(run.Work).FullName;
        var other = Directory.CreateDirectory(run.Personal).FullName;
        AppHost.Get<IAccountStore>().Update(doc =>
        {
            doc.Accounts.RemoveAll(a => a.AgentId == "claude");
            doc.Accounts.Add(new()
            {
                Id = "default",
                AgentId = "claude",
                Label = "Implicit",
                Directory = chosen,
                Origin = AccountOrigin.Default,
                Identity = "fixture@example.invalid",
            });
        });
        AppHost.Get<IAgentCatalog>().Find("claude")!.Capabilities.BaseEnv["CLAUDE_CONFIG_DIR"] =
            different ? other : chosen;

        var result = await run.Call(surface, "claude", account: "default");

        // An explicit default selection keeps Claude's default auth file in use; a base/profile value that points at
        // any directory (even the usual one) must not survive into the child.
        Assert.False(Error(result), (string)result["content"]![0]!["text"]!);
        Assert.False(LaunchEnvironment(surface).ContainsKey("CLAUDE_CONFIG_DIR"));
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("terminal")]
    public async Task Worktree_with_a_relative_account_directory_is_refused_before_creation(string surface)
    {
        using var run = new Run();
        run.Profile.Env["CLAUDE_CONFIG_DIR"] = Path.GetFileName(run.Work);
        var result = await run.Call(surface, "claude", isolation: "worktree");

        Assert.True(Error(result));
        Assert.Contains("worktree", (string)result["content"]![0]!["text"]!, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(run.Project.Workspaces);
        Assert.Empty(run.Coordinator.GetTasksForItem(run.Parent.Id));
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("terminal")]
    public async Task Warm_relative_directory_uses_the_actual_process_working_directory(string surface)
    {
        using var run = new Run();
        var account = Directory.CreateDirectory(Path.Combine(run.Project.Path, "account")).FullName;
        SetAccountDirectory("work", account);
        var item = Item(run, surface, run.Project.Path, "account");
        run.Projects.AddItem(run.Project, item, activate: false);
        await StartTab(run, item, surface);

        var body = Body(await run.Call(surface, item.Id));

        Assert.Equal("work", (string?)body["account_id"]);
        Assert.True((bool?)body["reused_existing_session"]);
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("gui")]
    [InlineData("terminal")]
    public async Task Warm_missing_working_directory_uses_the_project_fallback(string surface)
    {
        using var run = new Run();
        var missing = Path.Combine(run.Project.Path, "old-worktree");
        var account = Directory.CreateDirectory(Path.Combine(run.Project.Path, "saved-account")).FullName;
        Directory.CreateDirectory(Path.Combine(run.Root, "saved-account"));
        SetAccountDirectory("work", account);
        var item = Item(run, surface, missing, "../saved-account");
        run.Projects.AddItem(run.Project, item, activate: false);
        await StartTab(run, item, surface);

        var result = await run.Call(surface, item.Id);

        Assert.True(Error(result));
        Assert.Contains("configuration directory", (string)result["content"]![0]!["text"]!, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(run.Coordinator.GetTasksForItem(run.Parent.Id));
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("gui")]
    [InlineData("terminal")]
    public async Task Cold_runtime_tunnel_backend_cannot_claim_the_saved_account(string surface)
    {
        using var run = new Run();
        var item = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Existing",
            WorkingDirectory = run.Project.Path,
            Surface = surface == "gui" ? AgentSurface.Gui : AgentSurface.Terminal,
            Launch = new AgentLaunchOptions
            {
                AccountId = "work",
                BackendRef = "account:work",
                Env = new() { ["CLAUDE_CONFIG_DIR"] = run.Work },
                TunnelProvider = new RemoteTunnelProviderSpec
                {
                    GrantToken = "fixture",
                    DisplayName = "offline tunnel",
                    Protocol = ProviderProtocol.Anthropic,
                },
                TunnelLoopbackBaseUrl = "http://127.0.0.1:1/inert-tunnel",
            },
        };
        run.Projects.AddItem(run.Project, item, activate: false);

        var result = await run.Call(surface, item.Id);

        Assert.True(Error(result));
        Assert.Empty(run.Coordinator.GetTasksForItem(run.Parent.Id));
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("gui", "provider:offline")]
    [InlineData("terminal", "provider:offline")]
    [InlineData("gui", "tunnel:fixture")]
    [InlineData("terminal", "tunnel:fixture")]
    public async Task Warm_non_account_backend_cannot_claim_an_account(string surface, string backendRef)
    {
        using var run = new Run();
        var options = new AgentLaunchOptions
        {
            AccountId = "work",
            BackendRef = backendRef,
            Env = new() { ["CLAUDE_CONFIG_DIR"] = run.Work },
        };
        if (backendRef.StartsWith("tunnel:", StringComparison.Ordinal))
        {
            options.TunnelProvider = new RemoteTunnelProviderSpec
            {
                GrantToken = "fixture",
                DisplayName = "offline tunnel",
                Protocol = ProviderProtocol.Anthropic,
            };
            options.TunnelLoopbackBaseUrl = "http://127.0.0.1:1/inert-tunnel";
        }
        var item = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Existing",
            WorkingDirectory = run.Project.Path,
            Surface = surface == "gui" ? AgentSurface.Gui : AgentSurface.Terminal,
            Launch = options,
        };
        run.Projects.AddItem(run.Project, item, activate: false);
        await StartTab(run, item, surface);

        var result = await run.Call(surface, item.Id);

        Assert.True(Error(result));
        Assert.Empty(run.Coordinator.GetTasksForItem(run.Parent.Id));
    }

    [AvaloniaFact, FreshApp]
    public async Task Cached_gui_working_directory_is_used_after_the_saved_directory_returns()
    {
        using var run = new Run();
        var saved = Path.Combine(run.Project.Path, "returning-worktree");
        var account = Path.Combine(saved, "keys");
        var item = Item(run, "gui", saved, "keys");
        run.Projects.AddItem(run.Project, item, activate: false);
        AppHost.Get<ITabContentRegistry>().GetOrCreate(run.Project, item);
        Directory.CreateDirectory(account);
        Directory.CreateDirectory(Path.Combine(run.Project.Path, "keys"));
        SetAccountDirectory("work", account);

        var result = await run.Call("gui", item.Id);

        Assert.True(Error(result));
        Assert.Contains("configuration directory", (string)result["content"]![0]!["text"]!, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(run.Coordinator.GetTasksForItem(run.Parent.Id));
    }

    [AvaloniaTheory, FreshApp]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stopped_named_retry_revalidates_the_reused_child(bool matching)
    {
        using var run = new Run();
        var first = Body(await run.Call("terminal", "claude"));
        var child = run.Projects.FindItem((string)first["session_id"]!)!;
        Assert.Equal("work", (string?)first["account_id"]);
        await AppHost.Get<ITabContentRegistry>().ReleaseAsync(child.Id);
        var registry = AppHost.Get<Octopus.Terminal.Avalonia.TerminalSessionRegistry>();
        Assert.True(Frames.Until(() => registry.Find(child.Id)?.IsRunning != true));
        if (!matching)
        {
            run.Profile.Env["CLAUDE_CONFIG_DIR"] = run.Personal;
        }

        var repeat = await run.Call("terminal", "claude");

        if (matching)
        {
            var body = Body(repeat);
            Assert.True((bool?)body["deduplicated"]);
            Assert.Equal(child.Id, (string?)body["session_id"]);
            Assert.Equal("work", (string?)body["account_id"]);
        }
        else
        {
            Assert.True(Error(repeat));
        }
    }

    [AvaloniaTheory, FreshApp]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stopped_named_retry_respects_the_disabled_terminal_bridge(bool omit)
    {
        using var run = new Run();
        var first = Body(await run.Call("terminal", "claude"));
        var child = run.Projects.FindItem((string)first["session_id"]!)!;
        await AppHost.Get<ITabContentRegistry>().ReleaseAsync(child.Id);
        var registry = AppHost.Get<Octopus.Terminal.Avalonia.TerminalSessionRegistry>();
        Assert.True(Frames.Until(() => registry.Find(child.Id)?.IsRunning != true));
        AppHost.Get<ISettingsStore>().Update(s => s.Agents.Collab.EnableTerminalBridge = false);
        var pty = AppHost.Get<FakeTerminalConnectionFactory>();
        var starts = pty.Started.Count;
        var tasks = run.Coordinator.GetTasksForItem(run.Parent.Id).Count;
        var threads = run.Coordinator.GetThreadsForItem(run.Parent.Id).Count;

        var repeat = await run.Call("terminal", "claude", account: omit ? null : "work");

        Assert.True(Error(repeat));
        Assert.Equal(starts, pty.Started.Count);
        Assert.Equal(tasks, run.Coordinator.GetTasksForItem(run.Parent.Id).Count);
        Assert.Equal(threads, run.Coordinator.GetThreadsForItem(run.Parent.Id).Count);
    }

    [AvaloniaFact, FreshApp]
    public async Task Stopped_named_retry_uses_the_actual_terminal_over_the_requested_gui()
    {
        using var run = new Run();
        var first = Body(await run.Call("terminal", "claude"));
        var child = run.Projects.FindItem((string)first["session_id"]!)!;
        Assert.Equal("work", (string?)first["account_id"]);
        await AppHost.Get<ITabContentRegistry>().ReleaseAsync(child.Id);
        var registry = AppHost.Get<Octopus.Terminal.Avalonia.TerminalSessionRegistry>();
        Assert.True(Frames.Until(() => registry.Find(child.Id)?.IsRunning != true));
        run.Profile.Env["CLAUDE_CONFIG_DIR"] = run.Work;
        AppHost.Get<IAgentCatalog>().Find("claude")!.Acp!.Env["CLAUDE_CONFIG_DIR"] = run.Personal;
        var pty = AppHost.Get<FakeTerminalConnectionFactory>();
        var starts = pty.Started.Count;

        var repeat = await run.Call("gui", "claude");

        var body = Body(repeat);
        Assert.True((bool?)body["deduplicated"]);
        Assert.Equal(child.Id, (string?)body["session_id"]);
        Assert.Equal("work", (string?)body["account_id"]);
        Assert.True(Frames.Until(() => pty.Started.Count == starts + 1));
    }

    [AvaloniaFact, FreshApp]
    public async Task Live_named_retry_uses_the_actual_terminal_over_the_prospective_profile()
    {
        using var run = new Run();
        var first = Body(await run.Call("terminal", "claude"));
        var child = run.Projects.FindItem((string)first["session_id"]!)!;
        Assert.Equal("work", (string?)first["account_id"]);
        run.Profile.Env["CLAUDE_CONFIG_DIR"] = run.Personal;
        var pty = AppHost.Get<FakeTerminalConnectionFactory>();
        var starts = pty.Started.Count;

        var repeat = await run.Call("terminal", "claude");

        var body = Body(repeat);
        Assert.True((bool?)body["deduplicated"]);
        Assert.Equal(child.Id, (string?)body["session_id"]);
        Assert.Equal("work", (string?)body["account_id"]);
        Assert.Equal(starts, pty.Started.Count);
    }

    [AvaloniaFact, FreshApp]
    public async Task Explicit_sole_default_with_an_initially_unset_shell_variable()
    {
        if (!File.Exists("/bin/zsh"))
        {
            return;
        }
        var fixture = Directory.CreateTempSubdirectory("octopus-shell-absent-").FullName;
        var chosen = Directory.CreateDirectory(Path.Combine(fixture, "default team's dir")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(fixture, "other")).FullName;
        File.WriteAllText(Path.Combine(chosen, "account.marker"), "work");
        File.WriteAllText(Path.Combine(other, "account.marker"), "personal");
        var zdot = Directory.CreateDirectory(Path.Combine(fixture, "zsh")).FullName;
        File.WriteAllText(
            Path.Combine(zdot, ".zshrc"),
            "export CLAUDE_CONFIG_DIR='" + other.Replace("'", "'\"'\"'") + "'\n");
        var previousConfig = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        var previousZdot = Environment.GetEnvironmentVariable("ZDOTDIR");
        try
        {
            Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", null);
            Environment.SetEnvironmentVariable("ZDOTDIR", zdot);
            using var run = new Run();
            AppHost.Get<ISettingsStore>().Update(s => s.Terminal.Shell = "/bin/zsh");
            AppHost.Get<IAccountStore>().Update(doc => doc.Accounts.RemoveAll(a => a.AgentId == "claude"));
            var definition = AppHost.Get<IAgentCatalog>().Find("claude")!;
            definition.Accounts!.DefaultDir = chosen;
            run.Profile.Env["HOME"] = Path.GetDirectoryName(chosen)!;
            run.Profile.Env["USERPROFILE"] = Path.GetDirectoryName(chosen)!;
            var receiver = Path.Combine(run.Root, "review-receive");
            File.WriteAllText(
                receiver,
                "#!/bin/sh\nvalue=\"${CLAUDE_CONFIG_DIR-}\"\nstate=unset\nif [ -n \"$value\" ]; then state=set; else value='" + chosen.Replace("'", "'\"'\"'") + "'; fi\nprintf '%s:' \"$state\"\n/bin/cat \"$value/account.marker\"\n");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(receiver, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            run.Profile.Command = receiver;

            var result = await run.Call("terminal", "claude", account: "default");

            Assert.False(Error(result));
            Assert.Equal("default", (string?)Body(result)["account_id"]);
            var spec = AppHost.Get<FakeTerminalConnectionFactory>().Started.Last();
            Assert.False(spec.Environment.ContainsKey("CLAUDE_CONFIG_DIR"));
            Assert.Contains(spec.Arguments, argument =>
                argument.Contains("unset", StringComparison.Ordinal)
                && argument.Contains("CLAUDE_CONFIG_DIR", StringComparison.Ordinal));
            Assert.DoesNotContain(spec.Arguments, argument =>
                argument.Contains("export CLAUDE_CONFIG_DIR=", StringComparison.Ordinal));
            // ~/.zshrc exports another directory; the shell wrapper unsets the variable after startup files run, so
            // Claude keeps reading its unredirected ~/.claude.json authentication state and the process reports the
            // default directory as its effective account location.
            var marker = await RunCommand(spec.FileName, spec.WorkingDirectory!, spec.Arguments, spec.Environment);
            Assert.Equal("unset:work", marker);

            // The live process got its directory after startup; retrying must reuse that evidence, not the absent spec env.
            var starts = AppHost.Get<FakeTerminalConnectionFactory>().Started.Count;
            var retry = await run.Call("terminal", "claude", account: "default");
            var retryBody = Body(retry);
            Assert.True((bool?)retryBody["deduplicated"]);
            Assert.Equal((string?)Body(result)["session_id"], (string?)retryBody["session_id"]);
            Assert.Equal("default", (string?)retryBody["account_id"]);
            Assert.Equal(starts, AppHost.Get<FakeTerminalConnectionFactory>().Started.Count);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", previousConfig);
            Environment.SetEnvironmentVariable("ZDOTDIR", previousZdot);
            Directory.Delete(fixture, recursive: true);
        }
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("")]
    [InlineData("  ")]
    public async Task Ordinary_restart_with_a_blank_profile_keeps_the_post_login_evidence(string nextValue)
    {
        if (!File.Exists("/bin/zsh"))
        {
            return;
        }
        var fixture = Directory.CreateTempSubdirectory("octopus-shell-generation-").FullName;
        var chosen = Directory.CreateDirectory(Path.Combine(fixture, "default team's dir")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(fixture, "other")).FullName;
        File.WriteAllText(Path.Combine(chosen, "account.marker"), "work");
        File.WriteAllText(Path.Combine(other, "account.marker"), "personal");
        var zdot = Directory.CreateDirectory(Path.Combine(fixture, "zsh")).FullName;
        File.WriteAllText(
            Path.Combine(zdot, ".zshrc"),
            "export CLAUDE_CONFIG_DIR='" + other.Replace("'", "'\"'\"'") + "'\n");
        var previousConfig = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        var previousZdot = Environment.GetEnvironmentVariable("ZDOTDIR");
        try
        {
            Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", null);
            Environment.SetEnvironmentVariable("ZDOTDIR", zdot);
            using var run = new Run();
            AppHost.Get<ISettingsStore>().Update(s => s.Terminal.Shell = "/bin/zsh");
            AppHost.Get<IAccountStore>().Update(doc => doc.Accounts.RemoveAll(a => a.AgentId == "claude"));
            var definition = AppHost.Get<IAgentCatalog>().Find("claude")!;
            definition.Accounts!.DefaultDir = chosen;
            run.Profile.Env["HOME"] = Path.GetDirectoryName(chosen)!;
            run.Profile.Env["USERPROFILE"] = Path.GetDirectoryName(chosen)!;
            var receiver = Path.Combine(run.Root, "review-receive");
            File.WriteAllText(
                receiver,
                "#!/bin/sh\nvalue=\"${CLAUDE_CONFIG_DIR-}\"\nif [ -z \"$value\" ]; then value='" + chosen.Replace("'", "'\"'\"'") + "'; fi\n/bin/cat \"$value/account.marker\"\n");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(receiver, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            run.Profile.Command = receiver;

            var first = await run.Call("terminal", "claude", account: "default");
            Assert.False(Error(first));
            var child = run.Projects.FindItem((string)Body(first)["session_id"]!)!;
            Assert.Equal("default", (string?)Body(first)["account_id"]);
            run.Profile.Env["CLAUDE_CONFIG_DIR"] = nextValue;
            var tab = AppHost.Get<ITabContentRegistry>().GetOrCreate(run.Project, child);
            await Assert.IsType<Octopus.App.Terminals.TerminalTabView>(tab).RestartAsync();
            var pty = AppHost.Get<FakeTerminalConnectionFactory>();
            var registry = AppHost.Get<Octopus.Terminal.Avalonia.TerminalSessionRegistry>();
            Assert.True(Frames.Until(() => pty.Started.Count == 2 && registry.Find(child.Id)?.IsRunning == true));
            var second = pty.Started.Last();
            Assert.Equal("work", await RunCommand(second.FileName, second.WorkingDirectory!, second.Arguments, second.Environment));
            run.Profile.Env.Remove("CLAUDE_CONFIG_DIR");
            var starts = pty.Started.Count;

            var retry = await run.Call("terminal", "claude", account: "default");

            var body = Body(retry);
            Assert.True((bool?)body["deduplicated"]);
            Assert.Equal(child.Id, (string?)body["session_id"]);
            Assert.Equal("default", (string?)body["account_id"]);
            Assert.Equal(starts, pty.Started.Count);
            Assert.Single(run.Coordinator.GetTasksForItem(run.Parent.Id));
            Assert.Single(run.Coordinator.GetThreadsForItem(run.Parent.Id));
        }
        finally
        {
            Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", previousConfig);
            Environment.SetEnvironmentVariable("ZDOTDIR", previousZdot);
            Directory.Delete(fixture, recursive: true);
        }
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("gui")]
    [InlineData("terminal")]
    public async Task Multi_account_default_named_retry_reuses_the_running_child(string surface)
    {
        using var run = new Run(new Dictionary<string, string>());
        var acp = AppHost.Get<FakeAcpSessionFactory>();
        acp.ConfigureNext = session => session.PromptHandler = async (_, _, _, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return new Octopus.Acp.Protocol.AcpPromptResult { StopReason = "cancelled" };
        };
        var first = Body(await run.Call(surface, "claude", account: "default"));
        Assert.Equal("default", (string?)first["account_id"]);
        var child = run.Projects.FindItem((string)first["session_id"]!)!;
        if (surface == "terminal")
        {
            var registry = AppHost.Get<Octopus.Terminal.Avalonia.TerminalSessionRegistry>();
            Assert.True(Frames.Until(() => registry.Find(child.Id)?.IsRunning == true, milliseconds: 5000));
        }
        else
        {
            Assert.True(Frames.Until(() => acp.Created.Count > 0 && acp.Created.Last().IsConnected, milliseconds: 5000));
        }

        var retryResult = await run.Call(surface, "claude", account: "default");
        var retryText = (string)retryResult["content"]![0]!["text"]!;
        Assert.True(retryResult["isError"] is null, retryText);
        var retry = JsonNode.Parse(retryText)!.AsObject();

        Assert.True((bool?)retry["deduplicated"], retryText);
        Assert.Equal(child.Id, (string?)retry["session_id"]);
        Assert.Equal("default", (string?)retry["account_id"]);
        Assert.Equal("default", (string?)retry["account_label"]);
        Assert.Single(run.Coordinator.GetTasksForItem(run.Parent.Id));
    }

    [AvaloniaFact, FreshApp]
    public async Task Gui_default_named_retry_during_startup_reads_published_evidence()
    {
        using var run = new Run();
        var acp = AppHost.Get<FakeAcpSessionFactory>();
        var entered = new ManualResetEventSlim();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        acp.ConfigureNext = session =>
        {
            session.StartEntered = entered;
            session.StartGate = gate;
        };

        var first = Body(await run.Call("gui", "claude", account: "default"));
        var child = run.Projects.FindItem((string)first["session_id"]!)!;
        Assert.True(Frames.Until(() => entered.IsSet, milliseconds: 5000), "GUI startup did not reach StartAsync");

        // The session is published and connected while start is still suspended. A named retry must see the same
        // immutable evidence, not a connected session with null account fields.
        var beforeRetry = run.Coordinator.GetTasksForItem(run.Parent.Id);
        Assert.True(
            beforeRetry.Count == 1 && !beforeRetry[0].IsFinished,
            $"tasks={beforeRetry.Count} status={(beforeRetry.Count > 0 ? beforeRetry[0].Status.ToString() : "none")} finished={(beforeRetry.Count > 0 && beforeRetry[0].IsFinished)}");
        var duringStartup = Body(await run.Call("gui", "claude", account: "default"));
        Assert.True((bool?)duringStartup["deduplicated"]);
        Assert.Equal(child.Id, (string?)duringStartup["session_id"]);

        gate.SetResult();
        Assert.True(Frames.Until(
            () => !string.IsNullOrEmpty(run.Projects.FindItem(child.Id)?.AcpSessionId),
            milliseconds: 5000));

        var reused = Body(await run.Call("gui", child.Id, account: "default"));
        Assert.True((bool?)reused["reused_existing_session"]);
        Assert.Equal("default", (string?)reused["account_id"]);
        // The direct reuse is its own task; the earlier named retry deduplicated instead of spawning one.
        Assert.Equal(2, run.Coordinator.GetTasksForItem(run.Parent.Id).Count);
    }

    [AvaloniaFact, FreshApp]
    public async Task Gui_reconnect_publishes_its_own_generation_evidence_for_a_pending_retry()
    {
        using var run = new Run();
        var acp = AppHost.Get<FakeAcpSessionFactory>();
        acp.ConfigureNext = session => session.PromptHandler = async (_, _, _, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return new Octopus.Acp.Protocol.AcpPromptResult { StopReason = "cancelled" };
        };
        var first = Body(await run.Call("gui", "claude", account: "default"));
        var child = run.Projects.FindItem((string)first["session_id"]!)!;
        Assert.True(Frames.Until(
            () => !string.IsNullOrEmpty(run.Projects.FindItem(child.Id)?.AcpSessionId),
            milliseconds: 5000));
        var model = Assert.IsType<Octopus.App.AgentGui.AgentGuiTabViewModel>(
            AppHost.Get<ITabContentRegistry>().GetOrCreate(run.Project, child).DataContext);

        var entered = new ManualResetEventSlim();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        acp.ConfigureNext = session =>
        {
            session.StartEntered = entered;
            session.StartGate = gate;
        };
        var reconnect = model.ConnectAsync();
        Assert.True(Frames.Until(() => entered.IsSet, milliseconds: 5000), "reconnect did not reach StartAsync");

        // Evidence was cleared and republished with the reconnect generation before start; a retry during the
        // pending reconnect must not observe the previous generation's account facts.
        var duringReconnect = Body(await run.Call("gui", "claude", account: "default"));
        Assert.True((bool?)duringReconnect["deduplicated"]);
        Assert.Equal(child.Id, (string?)duringReconnect["session_id"]);

        gate.SetResult();
        await reconnect;
        Assert.True(Frames.Until(
            () => acp.Created.Count >= 2 && !string.IsNullOrEmpty(run.Projects.FindItem(child.Id)?.AcpSessionId),
            milliseconds: 5000));
    }

    [AvaloniaFact, FreshApp]
    public async Task Global_keyring_named_retry_after_a_keychain_switch_reuses_the_child()
    {
        using var run = new Run(withAgy: true);
        var acp = AppHost.Get<FakeAcpSessionFactory>();
        acp.ConfigureNext = session => session.PromptHandler = async (_, _, _, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return new Octopus.Acp.Protocol.AcpPromptResult { StopReason = "cancelled" };
        };
        var first = Body(await run.Call("gui", "agy", account: "personal"));
        Assert.Equal("personal", (string?)first["account_id"]);
        var child = run.Projects.FindItem((string)first["session_id"]!)!;
        Assert.True(Frames.Until(() => acp.Created.Count > 0, milliseconds: 5000));
        Assert.True(Frames.Until(
            () => !string.IsNullOrEmpty(run.Projects.FindItem(child.Id)?.AcpSessionId),
            milliseconds: 5000));

        // Another tab switched the machine-wide keychain after this child started. The running child still holds the
        // credential it launched with, so a named retry must dedup against it instead of failing the active-keychain
        // check that applies only to a prospective new launch.
        AppHost.Get<IAccountStore>().Update(doc => doc.ActiveGlobalAccounts["agy"] = "work");

        var retryResult = await run.Call("gui", "agy", account: "personal");
        var retryText = (string)retryResult["content"]![0]!["text"]!;
        Assert.True(retryResult["isError"] is null, retryText);
        var retry = JsonNode.Parse(retryText)!.AsObject();

        Assert.True((bool?)retry["deduplicated"], retryText);
        Assert.Equal(child.Id, (string?)retry["session_id"]);
        Assert.Equal("personal", (string?)retry["account_id"]);
        Assert.Equal("Personal", (string?)retry["account_label"]);
        Assert.Single(run.Coordinator.GetTasksForItem(run.Parent.Id));
    }

    [AvaloniaFact, FreshApp]
    public async Task Explicit_terminal_default_restores_home_after_real_startup()
    {
        if (!File.Exists("/bin/zsh"))
        {
            return;
        }
        var fixture = Directory.CreateTempSubdirectory("pr90-startup-home-").FullName;
        var previousZdot = Environment.GetEnvironmentVariable("ZDOTDIR");
        try
        {
            string Dir(string parent, string name) => Directory.CreateDirectory(Path.Combine(parent, name)).FullName;
            var selectedHome = Dir(fixture, "selected-home");
            var otherHome = Dir(fixture, "other-home");
            var selectedConfig = Dir(selectedHome, ".claude");
            var otherConfig = Dir(otherHome, ".claude");
            var zdot = Dir(fixture, "zsh");
            File.WriteAllText(Path.Combine(selectedHome, ".claude.json"), "base-A");
            File.WriteAllText(Path.Combine(otherHome, ".claude.json"), "base-B");
            File.WriteAllText(Path.Combine(selectedConfig, ".claude.json"), "nested-A");
            File.WriteAllText(Path.Combine(otherConfig, ".claude.json"), "nested-B");
            File.WriteAllText(
                Path.Combine(zdot, ".zshrc"),
                "cd '" + otherHome + "'\nexport HOME='" + otherHome + "'\nexport CLAUDE_CONFIG_DIR='" + otherConfig + "'\n");

            using var run = new Run();
            AppHost.Get<ISettingsStore>().Update(s => s.Terminal.Shell = "/bin/zsh");
            AppHost.Get<IAccountStore>().Update(doc =>
            {
                doc.Accounts.RemoveAll(a => a.AgentId == "claude" && !a.IsDefaultOrigin);
                doc.Accounts.Single(a => a.AgentId == "claude" && a.IsDefaultOrigin).Directory = selectedConfig;
            });
            var definition = AppHost.Get<IAgentCatalog>().Find("claude")!;
            definition.Accounts!.DefaultDir = selectedConfig;
            run.Profile.DefaultAccountId = "default";
            run.Profile.Env["HOME"] = selectedHome;
            run.Profile.Env["USERPROFILE"] = selectedHome;
            run.Profile.Env["ZDOTDIR"] = zdot;
            var receiver = Path.Combine(run.Root, "startup-receiver");
            File.WriteAllText(
                receiver,
                "#!/bin/sh\nif test \"${CLAUDE_CONFIG_DIR+x}\" = x; then presence=set; f=\"$CLAUDE_CONFIG_DIR/.claude.json\"; else presence=unset; f=\"$HOME/.claude.json\"; fi\nprintf '%s|' \"$presence\"; /bin/cat \"$f\"; printf '|%s' \"$PWD\"\n");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(receiver, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            run.Profile.Command = receiver;

            var first = Body(await run.Call("terminal", "claude", account: "default"));
            Assert.Equal("default", (string?)first["account_id"]);
            var spec = AppHost.Get<FakeTerminalConnectionFactory>().Started.Last();
            Assert.Equal(selectedHome, spec.Environment.GetValueOrDefault("HOME"));
            Assert.False(spec.Environment.ContainsKey("CLAUDE_CONFIG_DIR"));
            var marker = await RunCommand(spec.FileName, spec.WorkingDirectory!, spec.Arguments, spec.Environment);
            Assert.Equal($"unset|base-A|{run.Project.Path}", marker);

            var starts = AppHost.Get<FakeTerminalConnectionFactory>().Started.Count;
            var retry = Body(await run.Call("terminal", "claude", account: "default"));
            Assert.True((bool?)retry["deduplicated"]);
            Assert.Equal(starts, AppHost.Get<FakeTerminalConnectionFactory>().Started.Count);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ZDOTDIR", previousZdot);
            Directory.Delete(fixture, recursive: true);
        }
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("gui")]
    [InlineData("terminal")]
    public async Task Ordinary_sole_default_keeps_the_configured_auth_directory(string surface)
    {
        using var run = new Run();
        AppHost.Get<IAccountStore>().Update(doc => doc.Accounts.RemoveAll(a => a.AgentId == "claude" && !a.IsDefaultOrigin));
        var selectedHome = Directory.CreateDirectory(Path.Combine(run.Root, "ordinary-home")).FullName;
        var otherHome = Directory.CreateDirectory(Path.Combine(run.Root, "ordinary-other-home")).FullName;
        var configured = Directory.CreateDirectory(Path.Combine(run.Root, "ordinary-config")).FullName;
        File.WriteAllText(Path.Combine(selectedHome, "marker"), "home");
        File.WriteAllText(Path.Combine(otherHome, "marker"), "other-home");
        File.WriteAllText(Path.Combine(configured, "marker"), "configured");
        run.Profile.DefaultAccountId = "default";
        // Give HOME and USERPROFILE conflicting marker directories alongside CLAUDE_CONFIG_DIR; the ordinary tab must
        // preserve CLAUDE_CONFIG_DIR and the real launched child must read it from its actual environment.
        run.Profile.Env["HOME"] = selectedHome;
        run.Profile.Env["USERPROFILE"] = otherHome;
        run.Profile.Env["CLAUDE_CONFIG_DIR"] = configured;

        var definition = AppHost.Get<IAgentCatalog>().Find("claude")!;
        definition.Acp!.Mode = "native";
        var receiver = WriteAuthEnvironmentReader(run.Root, "ordinary-reader");
        run.Profile.Command = new ShellCommandBuilder().Quote(receiver, ShellKind.Posix);

        var item = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Ordinary tab",
            Surface = surface == "gui" ? AgentSurface.Gui : AgentSurface.Terminal,
        };
        run.Projects.AddItem(run.Project, item, activate: false);
        var tab = AppHost.Get<ITabContentRegistry>().GetOrCreate(run.Project, item);
        string marker;
        if (surface == "gui")
        {
            await Assert.IsType<Octopus.App.AgentGui.AgentGuiTabViewModel>(tab.DataContext).ConnectAsync();
            var plan = Assert.Single(AppHost.Get<FakeAcpSessionFactory>().Created).Plan;
            Assert.Equal(receiver, plan.Executable);
            marker = await RunCommand(plan.Executable, plan.WorkingDirectory, plan.Arguments, plan.Environment);
        }
        else
        {
            Assert.IsType<Octopus.App.Terminals.TerminalTabView>(tab).EnsureStarted(startWhenHidden: true);
            var spec = Assert.Single(AppHost.Get<FakeTerminalConnectionFactory>().Started);
            marker = await RunCommand(spec.FileName, spec.WorkingDirectory!, spec.Arguments, spec.Environment);
        }
        Assert.Equal("configured", marker);
        Assert.Empty(run.Coordinator.GetTasksForItem(run.Parent.Id));
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("gui", false)]
    [InlineData("terminal", false)]
    [InlineData("gui", true)]
    [InlineData("terminal", true)]
    public async Task Explicit_sole_default_reads_auth_from_account_home(string surface, bool conflictingSecondaryHome)
    {
        using var run = new Run();
        var selectedHome = Directory.CreateDirectory(Path.Combine(run.Root, "default-home")).FullName;
        var otherHome = Directory.CreateDirectory(Path.Combine(run.Root, "other-home")).FullName;
        var selectedConfig = Directory.CreateDirectory(Path.Combine(selectedHome, ".claude")).FullName;
        var configured = Directory.CreateDirectory(Path.Combine(run.Root, "other-config")).FullName;
        File.WriteAllText(Path.Combine(selectedHome, "marker"), "home");
        File.WriteAllText(Path.Combine(otherHome, "marker"), "other-home");
        File.WriteAllText(Path.Combine(configured, "marker"), "configured");
        AppHost.Get<IAccountStore>().Update(doc =>
        {
            doc.Accounts.RemoveAll(a => a.AgentId == "claude" && !a.IsDefaultOrigin);
            doc.Accounts.Single(a => a.AgentId == "claude" && a.IsDefaultOrigin).Directory = selectedConfig;
        });
        var definition = AppHost.Get<IAgentCatalog>().Find("claude")!;
        definition.Accounts!.DefaultDir = selectedConfig;
        definition.Acp!.Mode = "native";
        run.Profile.DefaultAccountId = "default";
        if (conflictingSecondaryHome)
        {
            // Isolate primary-key precedence positively: align the platform's primary home key (USERPROFILE on Windows,
            // HOME on Unix) with the default account home while pointing the secondary key at another marker directory.
            var primary = OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME";
            var secondary = OperatingSystem.IsWindows() ? "HOME" : "USERPROFILE";
            run.Profile.Env[primary] = selectedHome;
            run.Profile.Env[secondary] = otherHome;
        }
        else
        {
            run.Profile.Env["HOME"] = selectedHome;
            run.Profile.Env["USERPROFILE"] = selectedHome;
        }
        run.Profile.Env["CLAUDE_CONFIG_DIR"] = configured;

        var receiver = WriteAuthEnvironmentReader(run.Root, "default-reader");
        var shellBuilder = new ShellCommandBuilder();
        if (OperatingSystem.IsWindows() && surface == "terminal")
        {
            // Delegation passes a multi-line prompt argument; run PowerShell directly rather than a .cmd batch shim.
            var psReader = Path.Combine(run.Root, "default-reader.ps1");
            File.WriteAllText(
                psReader,
                "$dir = if ($env:CLAUDE_CONFIG_DIR) { $env:CLAUDE_CONFIG_DIR } elseif ($env:USERPROFILE) { $env:USERPROFILE } else { $env:HOME }\n" +
                "[Console]::Out.Write([IO.File]::ReadAllText((Join-Path $dir 'marker')))\n");
            var powershell = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "WindowsPowerShell",
                "v1.0",
                "powershell.exe");
            run.Profile.Command =
                $"{shellBuilder.Quote(powershell, ShellKind.Posix)} -NoProfile -NonInteractive -ExecutionPolicy Bypass -File {shellBuilder.Quote(psReader, ShellKind.Posix)}";
        }
        else
        {
            run.Profile.Command = shellBuilder.Quote(receiver, ShellKind.Posix);
        }

        var acp = AppHost.Get<FakeAcpSessionFactory>();
        acp.ConfigureNext = session => session.PromptHandler = async (_, _, _, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return new Octopus.Acp.Protocol.AcpPromptResult { StopReason = "cancelled" };
        };
        var result = await run.Call(surface, "claude", account: "default");
        Assert.False(Error(result), (string)result["content"]![0]!["text"]!);
        var body = Body(result);
        Assert.Equal("default", (string?)body["account_id"]);

        string marker;
        var pty = AppHost.Get<FakeTerminalConnectionFactory>();
        if (surface == "gui")
        {
            Assert.True(Frames.Until(() => acp.Created.Count > 0 && acp.Created.Last().IsConnected, milliseconds: 5000), "ACP launch was not recorded");
            var plan = acp.Created.Last().Plan;
            Assert.Equal(receiver, plan.Executable);
            Assert.False(plan.Environment.ContainsKey("CLAUDE_CONFIG_DIR"));
            marker = await RunCommand(plan.Executable, plan.WorkingDirectory, plan.Arguments, plan.Environment);
        }
        else
        {
            Assert.True(Frames.Until(() => pty.Started.Count > 0, milliseconds: 5000), "PTY launch was not recorded");
            var spec = pty.Started.Last();
            Assert.False(spec.Environment.ContainsKey("CLAUDE_CONFIG_DIR"));
            marker = await RunCommand(spec.FileName, spec.WorkingDirectory!, spec.Arguments, spec.Environment);
        }
        Assert.Equal("home", marker);

        // Warm retry against the running session must deduplicate cleanly with no extra launch.
        var acpBefore = acp.Created.Count;
        var ptyBefore = pty.Started.Count;
        var retry = await run.Call(surface, "claude", account: "default");
        Assert.False(Error(retry), (string)retry["content"]![0]!["text"]!);
        var retryBody = Body(retry);
        Assert.True((bool?)retryBody["deduplicated"]);
        Assert.Equal((string?)body["session_id"], (string?)retryBody["session_id"]);
        Assert.Equal("default", (string?)retryBody["account_id"]);
        Assert.Equal(acpBefore, acp.Created.Count);
        Assert.Equal(ptyBefore, pty.Started.Count);
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("gui")]
    [InlineData("terminal")]
    public async Task Warm_default_tab_with_conflicting_primary_home_is_refused(string surface)
    {
        using var run = new Run();
        var selectedHome = Directory.CreateDirectory(Path.Combine(run.Root, "warm-default-home")).FullName;
        var otherHome = Directory.CreateDirectory(Path.Combine(run.Root, "warm-other-home")).FullName;
        var selectedConfig = Directory.CreateDirectory(Path.Combine(selectedHome, ".claude")).FullName;
        var otherConfig = Directory.CreateDirectory(Path.Combine(otherHome, ".claude")).FullName;
        File.WriteAllText(Path.Combine(selectedHome, "marker"), "home");
        File.WriteAllText(Path.Combine(otherHome, "marker"), "other-home");
        AppHost.Get<IAccountStore>().Update(doc =>
        {
            doc.Accounts.RemoveAll(a => a.AgentId == "claude" && !a.IsDefaultOrigin);
            doc.Accounts.Single(a => a.AgentId == "claude" && a.IsDefaultOrigin).Directory = otherConfig;
        });
        var definition = AppHost.Get<IAgentCatalog>().Find("claude")!;
        definition.Accounts!.DefaultDir = otherConfig;
        definition.Acp!.Mode = "native";
        var primary = OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME";
        var secondary = OperatingSystem.IsWindows() ? "HOME" : "USERPROFILE";
        run.Profile.DefaultAccountId = "default";
        run.Profile.Env[primary] = otherHome;
        run.Profile.Env[secondary] = selectedHome;

        var receiver = WriteAuthEnvironmentReader(run.Root, "warm-default-reader");
        run.Profile.Command = new ShellCommandBuilder().Quote(receiver, ShellKind.Posix);

        var item = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Warm default mismatch",
            WorkingDirectory = run.Project.Path,
            Surface = surface == "gui" ? AgentSurface.Gui : AgentSurface.Terminal,
            Launch = new AgentLaunchOptions { AccountId = "default" },
        };
        run.Projects.AddItem(run.Project, item, activate: false);
        await StartTab(run, item, surface);

        string marker;
        if (surface == "gui")
        {
            var plan = Assert.Single(AppHost.Get<FakeAcpSessionFactory>().Created).Plan;
            marker = await RunCommand(plan.Executable, plan.WorkingDirectory, plan.Arguments, plan.Environment);
        }
        else
        {
            var spec = Assert.Single(AppHost.Get<FakeTerminalConnectionFactory>().Started);
            marker = await RunCommand(spec.FileName, spec.WorkingDirectory!, spec.Arguments, spec.Environment);
        }
        Assert.Equal("other-home", marker);

        // Now point the default account at selectedHome; the running child still belongs to otherHome and must be refused.
        AppHost.Get<IAccountStore>().Update(doc =>
            doc.Accounts.Single(a => a.AgentId == "claude" && a.IsDefaultOrigin).Directory = selectedConfig);
        definition.Accounts!.DefaultDir = selectedConfig;

        var acpCount = AppHost.Get<FakeAcpSessionFactory>().Created.Count;
        var ptyCount = AppHost.Get<FakeTerminalConnectionFactory>().Started.Count;
        var result = await run.Call(surface, item.Id, account: "default");

        Assert.True(Error(result));
        var text = (string)result["content"]![0]!["text"]!;
        Assert.Contains("home directory", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(selectedHome, text, StringComparison.Ordinal);
        Assert.DoesNotContain(otherHome, text, StringComparison.Ordinal);
        Assert.Empty(run.Coordinator.GetTasksForItem(run.Parent.Id));
        Assert.Empty(run.Coordinator.GetThreadsForItem(run.Parent.Id));
        Assert.Equal(acpCount, AppHost.Get<FakeAcpSessionFactory>().Created.Count);
        Assert.Equal(ptyCount, AppHost.Get<FakeTerminalConnectionFactory>().Started.Count);
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("gui", false)]
    [InlineData("terminal", false)]
    [InlineData("gui", true)]
    [InlineData("terminal", true)]
    public async Task Explicit_default_home_refusal_redacts_paths_and_has_no_side_effects(string surface, bool primaryKeyOnly)
    {
        var fixture = Directory.CreateTempSubdirectory("pr90-home-error-").FullName;
        try
        {
            var selectedHome = Directory.CreateDirectory(Path.Combine(fixture, "selected-home")).FullName;
            var selectedConfig = Directory.CreateDirectory(Path.Combine(selectedHome, ".claude")).FullName;
            var otherHome = Directory.CreateDirectory(Path.Combine(fixture, "other-home")).FullName;
            using var run = new Run();
            AppHost.Get<IAccountStore>().Update(doc =>
            {
                doc.Accounts.RemoveAll(a => a.AgentId == "claude" && !a.IsDefaultOrigin);
                doc.Accounts.Single(a => a.AgentId == "claude" && a.IsDefaultOrigin).Directory = selectedConfig;
            });
            AppHost.Get<IAgentCatalog>().Find("claude")!.Accounts!.DefaultDir = selectedConfig;
            run.Profile.DefaultAccountId = "default";
            if (primaryKeyOnly)
            {
                // Mismatch only the platform's primary home key (USERPROFILE on Windows, HOME on Unix) while keeping
                // the secondary key aligned with the selected home.
                var primary = OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME";
                var secondary = OperatingSystem.IsWindows() ? "HOME" : "USERPROFILE";
                run.Profile.Env[primary] = otherHome;
                run.Profile.Env[secondary] = selectedHome;
            }
            else
            {
                run.Profile.Env["HOME"] = otherHome;
                run.Profile.Env["USERPROFILE"] = otherHome;
            }

            var result = await run.Call(surface, "claude", account: "default");

            Assert.True(Error(result));
            var text = (string)result["content"]![0]!["text"]!;
            Assert.Contains("home directory", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(selectedHome, text, StringComparison.Ordinal);
            Assert.DoesNotContain(otherHome, text, StringComparison.Ordinal);
            Assert.Empty(run.Coordinator.GetTasksForItem(run.Parent.Id));
            Assert.Empty(run.Coordinator.GetThreadsForItem(run.Parent.Id));
            Assert.Empty(AppHost.Get<FakeAcpSessionFactory>().Created);
            Assert.Empty(AppHost.Get<FakeTerminalConnectionFactory>().Started);
        }
        finally
        {
            Directory.Delete(fixture, recursive: true);
        }
    }

    private static string WriteAuthEnvironmentReader(string root, string baseName)
    {
        if (OperatingSystem.IsWindows())
        {
            var script = Path.Combine(root, baseName + ".cmd");
            File.WriteAllText(
                script,
                "@echo off\r\n" +
                "if defined CLAUDE_CONFIG_DIR goto :cfg\r\n" +
                "if defined USERPROFILE goto :up\r\n" +
                "type \"%HOME%\\marker\"\r\n" +
                "exit /b %ERRORLEVEL%\r\n" +
                ":cfg\r\n" +
                "type \"%CLAUDE_CONFIG_DIR%\\marker\"\r\n" +
                "exit /b %ERRORLEVEL%\r\n" +
                ":up\r\n" +
                "type \"%USERPROFILE%\\marker\"\r\n" +
                "exit /b %ERRORLEVEL%\r\n");
            return script;
        }
        var path = Path.Combine(root, baseName);
        File.WriteAllText(
            path,
            "#!/bin/sh\nif test \"${CLAUDE_CONFIG_DIR+x}\" = x && test -n \"$CLAUDE_CONFIG_DIR\"; then /bin/cat \"$CLAUDE_CONFIG_DIR/marker\"; else /bin/cat \"$HOME/marker\"; fi\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private static async Task<string> RunCommand(string file, string dir, IEnumerable<string> argv, IReadOnlyDictionary<string, string>? env = null)
    {
        var psi = ProcessCommand.Create(file, argv);
        psi.WorkingDirectory = dir;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.UseShellExecute = false;
        if (env is not null)
        {
            psi.Environment.Clear();
            foreach (var (key, value) in env)
            {
                psi.Environment[key] = value;
            }
        }
        using var process = System.Diagnostics.Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        var error = await stderr;
        Assert.True(process.ExitCode == 0, $"inert process exit={process.ExitCode} error={error}");
        return (await stdout).Trim();
    }

    [AvaloniaTheory, FreshApp]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Explicit_terminal_account_survives_interactive_shell_startup(bool omit)
    {
        if (!File.Exists("/bin/zsh"))
        {
            return;
        }
        var fixture = Directory.CreateTempSubdirectory("octopus-shell-account-").FullName;
        var chosen = Directory.CreateDirectory(Path.Combine(fixture, "default")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(fixture, "other")).FullName;
        File.WriteAllText(Path.Combine(chosen, "account.marker"), "work");
        File.WriteAllText(Path.Combine(other, "account.marker"), "personal");
        var zdot = Directory.CreateDirectory(Path.Combine(fixture, "zsh")).FullName;
        File.WriteAllText(
            Path.Combine(zdot, ".zshrc"),
            "export CLAUDE_CONFIG_DIR='" + other + "'\n");
        var previousConfig = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        var previousZdot = Environment.GetEnvironmentVariable("ZDOTDIR");
        try
        {
            Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", chosen);
            Environment.SetEnvironmentVariable("ZDOTDIR", zdot);
            using var run = new Run();
            AppHost.Get<ISettingsStore>().Update(s => s.Terminal.Shell = "/bin/zsh");
            AppHost.Get<IAccountStore>().Update(doc => doc.Accounts.RemoveAll(a => a.AgentId == "claude"));
            var definition = AppHost.Get<IAgentCatalog>().Find("claude")!;
            definition.Accounts!.DefaultDir = chosen;
            run.Profile.Env["HOME"] = Path.GetDirectoryName(chosen)!;
            run.Profile.Env["USERPROFILE"] = Path.GetDirectoryName(chosen)!;
            var receiver = Path.Combine(run.Root, "review-receive");
            File.WriteAllText(
                receiver,
                "#!/bin/sh\nif test \"${CLAUDE_CONFIG_DIR+x}\" = x; then printf 'set|'; /bin/cat \"$CLAUDE_CONFIG_DIR/account.marker\"; else printf 'unset|'; /bin/cat '" + chosen.Replace("'", "'\"'\"'") + "/account.marker'; fi\n");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(receiver, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            run.Profile.Command = receiver;

            var result = await run.Call("terminal", "claude", account: omit ? null : "default");

            Assert.False(Error(result));
            var body = Body(result);
            Assert.Equal(omit ? null : "default", (string?)body["account_id"]);
            var spec = AppHost.Get<FakeTerminalConnectionFactory>().Started.Last();
            Assert.Equal("/bin/zsh", spec.FileName);
            if (omit)
            {
                Assert.True(spec.Environment.ContainsKey("CLAUDE_CONFIG_DIR"));
            }
            else
            {
                // The explicit default selection removes the inherited value and the startup export, so Claude reads
                // its unredirected ~/.claude.json rather than a nested file.
                Assert.False(spec.Environment.ContainsKey("CLAUDE_CONFIG_DIR"));
                Assert.Contains(spec.Arguments, argument =>
                    argument.Contains("unset", StringComparison.Ordinal)
                    && argument.Contains("CLAUDE_CONFIG_DIR", StringComparison.Ordinal));
            }
            var marker = await RunCommand(spec.FileName, spec.WorkingDirectory!, spec.Arguments, spec.Environment);
            Assert.Equal(omit ? "set|personal" : "unset|work", marker);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", previousConfig);
            Environment.SetEnvironmentVariable("ZDOTDIR", previousZdot);
            Directory.Delete(fixture, recursive: true);
        }
    }

    [AvaloniaTheory, FreshApp]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sole_default_terminal_ignores_the_inherited_config_directory(bool different)
    {
        var fixture = Directory.CreateTempSubdirectory("octopus-sole-default-").FullName;
        var chosen = Directory.CreateDirectory(Path.Combine(fixture, "chosen")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(fixture, "other")).FullName;
        try
        {
            using var run = new Run(new Dictionary<string, string>
            {
                ["CLAUDE_CONFIG_DIR"] = different ? other : chosen,
            });
            AppHost.Get<IAccountStore>().Update(doc =>
            {
                doc.Accounts.RemoveAll(a => a.AgentId == "claude");
                doc.Accounts.Add(new()
                {
                    Id = "default",
                    AgentId = "claude",
                    Label = "Implicit",
                    Directory = chosen,
                    Origin = AccountOrigin.Default,
                    Identity = "fixture@example.invalid",
                });
            });
            var definition = AppHost.Get<IAgentCatalog>().Find("claude")!;
            definition.Accounts!.DefaultDir = chosen;
            run.Profile.Env["HOME"] = Path.GetDirectoryName(chosen)!;
            run.Profile.Env["USERPROFILE"] = Path.GetDirectoryName(chosen)!;

            var result = await run.Call("terminal", "claude", account: "default");

            // The inherited value is removed whether it names the account directory or another one: exporting it would
            // redirect Claude's default authentication file.
            Assert.False(Error(result), (string)result["content"]![0]!["text"]!);
            Assert.False(LaunchEnvironment("terminal").ContainsKey("CLAUDE_CONFIG_DIR"));
        }
        finally
        {
            Directory.Delete(fixture, recursive: true);
        }
    }
}
