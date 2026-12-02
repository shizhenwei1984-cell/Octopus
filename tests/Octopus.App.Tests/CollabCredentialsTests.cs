using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.Bots;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Storage;
using Octopus.Terminal.Avalonia;
using TKCode.Terminal.Core;
using Xunit;

namespace Octopus.App.Tests;

public sealed class CollabCredentialsTests
{
    private static async Task<HttpStatusCode> PostPingStatusAsync(HttpClient http, string endpointUrl, string bearerToken, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, endpointUrl)
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        using var res = await http.SendAsync(req, ct);
        return res.StatusCode;
    }

    private static string ExtractBearerToken(AcpMcpServerConfig config)
    {
        Assert.True(config.Headers.TryGetValue("Authorization", out var header));
        Assert.StartsWith("Bearer ", header, StringComparison.Ordinal);
        return header["Bearer ".Length..];
    }

    [AvaloniaFact, FreshApp]
    public void Codex_cli_attachment_omits_bearer_token_from_arguments_and_uses_env_vars()
    {
        var server = AppHost.Get<CollabMcpServer>();
        Assert.True(server.Start());
        var injector = AppHost.Get<CollabCliMcpInjector>();
        var catalog = AppHost.Get<IAgentCatalog>();

        var tmpDir = Directory.CreateTempSubdirectory("octopus-cred-codex-").FullName;
        try
        {
            var fakeForwarder = Path.Combine(tmpDir, "octopus-signal");
            File.WriteAllText(fakeForwarder, "");

            var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Codex CLI" };
            var first = injector.Plan(catalog.Find("codex")!, item, fakeForwarder, "codex");
            Assert.NotNull(first);
            var firstToken = first!.Environment[CollabMcpServer.TokenEnvVariable];
            Assert.False(string.IsNullOrWhiteSpace(firstToken));

            Assert.DoesNotContain(first.Arguments, a => a.Contains(firstToken, StringComparison.Ordinal));
            Assert.DoesNotContain(first.Arguments, a => a.Contains("mcp_servers.octopus_collab.env=", StringComparison.Ordinal));
            Assert.Contains(first.Arguments, a => a.Contains("mcp_servers.octopus_collab.command=", StringComparison.Ordinal));
            Assert.Contains(first.Arguments, a => a == "mcp_servers.octopus_collab.args=[\"--mcp\"]");
            Assert.Contains(first.Arguments, a =>
                a.Contains("mcp_servers.octopus_collab.env_vars=", StringComparison.Ordinal)
                && a.Contains(CollabMcpServer.UrlEnvVariable, StringComparison.Ordinal)
                && a.Contains(CollabMcpServer.TokenEnvVariable, StringComparison.Ordinal)
                && a.Contains(CollabMcpServer.ItemIdEnvVariable, StringComparison.Ordinal));
            Assert.True(server.TryAuthenticateBearer($"Bearer {firstToken}", out var caller));
            Assert.Equal(item.Id, caller);

            var second = injector.Plan(catalog.Find("codex")!, item, fakeForwarder, "codex");
            Assert.NotNull(second);
            var secondToken = second!.Environment[CollabMcpServer.TokenEnvVariable];
            Assert.NotEqual(firstToken, secondToken);
            Assert.False(server.TryAuthenticateBearer($"Bearer {firstToken}", out _));
            Assert.True(server.TryAuthenticateBearer($"Bearer {secondToken}", out _));
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void Claude_cli_attachment_omits_secret_from_config_file_and_enforces_private_storage()
    {
        var server = AppHost.Get<CollabMcpServer>();
        Assert.True(server.Start());
        var injector = AppHost.Get<CollabCliMcpInjector>();
        var catalog = AppHost.Get<IAgentCatalog>();

        var tmpDir = Directory.CreateTempSubdirectory("octopus-cred-claude-").FullName;
        try
        {
            var fakeForwarder = Path.Combine(tmpDir, "octopus-signal");
            File.WriteAllText(fakeForwarder, "");

            var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Claude CLI" };
            var attach = injector.Plan(catalog.Find("claude")!, item, fakeForwarder, "claude");
            Assert.NotNull(attach);
            Assert.Equal(3, attach!.Arguments.Count);
            Assert.Equal("--mcp-config", attach.Arguments[0]);
            // The catalog pre-approves the first-party collaboration tools so they never wait on interactive approval.
            Assert.Contains(attach.Arguments, a => a.StartsWith("--allowedTools=mcp__octopus-collab", StringComparison.Ordinal));

            var configPath = attach.Arguments[1];
            Assert.True(File.Exists(configPath));
            var token = attach.Environment[CollabMcpServer.TokenEnvVariable];
            Assert.False(string.IsNullOrWhiteSpace(token));

            var jsonText = File.ReadAllText(configPath);
            Assert.DoesNotContain(token, jsonText, StringComparison.Ordinal);

            var doc = JsonNode.Parse(jsonText)!.AsObject();
            var serverEntry = doc["mcpServers"]![CollabMcpServer.ServerName]!.AsObject();
            var envObj = serverEntry["env"]!.AsObject();
            Assert.Equal($"${{{CollabMcpServer.UrlEnvVariable}}}", envObj[CollabMcpServer.UrlEnvVariable]!.GetValue<string>());
            Assert.Equal($"${{{CollabMcpServer.TokenEnvVariable}}}", envObj[CollabMcpServer.TokenEnvVariable]!.GetValue<string>());
            Assert.Equal($"${{{CollabMcpServer.ItemIdEnvVariable}}}", envObj[CollabMcpServer.ItemIdEnvVariable]!.GetValue<string>());

            if (!OperatingSystem.IsWindows())
            {
                var dirMode = File.GetUnixFileMode(Path.GetDirectoryName(configPath)!);
                var fileMode = File.GetUnixFileMode(configPath);
                const UnixFileMode groupOther = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
                Assert.Equal(UnixFileMode.None, dirMode & groupOther);
                Assert.Equal(UnixFileMode.None, fileMode & groupOther);
            }

            injector.CleanupItem(item.Id);
            Assert.False(File.Exists(configPath));
            Assert.False(server.TryAuthenticateBearer($"Bearer {token}", out _));
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void Cursor_cli_attachment_writes_private_plugin_without_secret_and_cleans_it_up()
    {
        var server = AppHost.Get<CollabMcpServer>();
        Assert.True(server.Start());
        var injector = AppHost.Get<CollabCliMcpInjector>();
        var catalog = AppHost.Get<IAgentCatalog>();

        var tmpDir = Directory.CreateTempSubdirectory("octopus-cred-cursor-").FullName;
        try
        {
            var fakeForwarder = Path.Combine(tmpDir, "octopus-signal");
            File.WriteAllText(fakeForwarder, "");
            var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "cursor", Title = "Cursor CLI" };

            var attach = injector.PlanLease(catalog.Find("cursor")!, item, fakeForwarder, "cursor-agent", "2026.11.30");
            Assert.NotNull(attach);
            Assert.Equal(2, attach!.Arguments.Count);
            Assert.Equal("--plugin-dir", attach.Arguments[0]);
            var pluginDir = attach.Arguments[1];
            var token = attach.Environment[CollabMcpServer.TokenEnvVariable];
            Assert.True(Directory.Exists(pluginDir));
            Assert.True(server.TryAuthenticateBearer($"Bearer {token}", out var caller));
            Assert.Equal(item.Id, caller);

            var manifestPath = Path.Combine(pluginDir, ".cursor-plugin", "plugin.json");
            var mcpPath = Path.Combine(pluginDir, "mcp.json");
            var manifest = File.ReadAllText(manifestPath);
            var mcp = File.ReadAllText(mcpPath);
            Assert.DoesNotContain(token, manifest + mcp, StringComparison.Ordinal);
            Assert.Contains(CollabMcpServer.ServerName, manifest, StringComparison.Ordinal);
            var serverEntry = JsonNode.Parse(mcp)!["mcpServers"]![CollabMcpServer.ServerName]!.AsObject();
            Assert.Equal("stdio", serverEntry["type"]!.GetValue<string>());
            Assert.Equal(fakeForwarder, serverEntry["command"]!.GetValue<string>());
            var env = serverEntry["env"]!.AsObject();
            Assert.Equal($"${{env:{CollabMcpServer.UrlEnvVariable}}}", env[CollabMcpServer.UrlEnvVariable]!.GetValue<string>());
            Assert.Equal($"${{env:{CollabMcpServer.TokenEnvVariable}}}", env[CollabMcpServer.TokenEnvVariable]!.GetValue<string>());
            Assert.Equal($"${{env:{CollabMcpServer.ItemIdEnvVariable}}}", env[CollabMcpServer.ItemIdEnvVariable]!.GetValue<string>());

            if (!OperatingSystem.IsWindows())
            {
                const UnixFileMode groupOther = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
                Assert.Equal(UnixFileMode.None, File.GetUnixFileMode(pluginDir) & groupOther);
                Assert.Equal(UnixFileMode.None, File.GetUnixFileMode(mcpPath) & groupOther);
            }

            attach.Lease!.Dispose();
            Assert.False(server.TryAuthenticateBearer($"Bearer {token}", out _));
            Assert.False(Directory.Exists(pluginDir));
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void Cursor_cli_restart_lease_rotation_preserves_successor_and_cleans_only_the_stale_plugin()
    {
        var server = AppHost.Get<CollabMcpServer>();
        Assert.True(server.Start());
        var injector = AppHost.Get<CollabCliMcpInjector>();
        var catalog = AppHost.Get<IAgentCatalog>();

        var tmpDir = Directory.CreateTempSubdirectory("octopus-cred-cursor-restart-").FullName;
        try
        {
            var fakeForwarder = Path.Combine(tmpDir, "octopus-signal");
            File.WriteAllText(fakeForwarder, "");
            var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "cursor", Title = "Cursor CLI" };

            var first = injector.PlanLease(catalog.Find("cursor")!, item, fakeForwarder, "cursor-agent", "2026.11.30", "first");
            var second = injector.PlanLease(catalog.Find("cursor")!, item, fakeForwarder, "cursor-agent", "2026.11.30", "second");
            Assert.NotNull(first);
            Assert.NotNull(second);
            var firstDir = first!.Arguments[1];
            var secondDir = second!.Arguments[1];
            Assert.NotEqual(firstDir, secondDir);
            var firstToken = first.Environment[CollabMcpServer.TokenEnvVariable];
            var secondToken = second.Environment[CollabMcpServer.TokenEnvVariable];

            first.Lease!.Dispose();
            Assert.False(server.TryAuthenticateBearer($"Bearer {firstToken}", out _));
            Assert.False(Directory.Exists(firstDir));
            Assert.True(server.TryAuthenticateBearer($"Bearer {secondToken}", out _));
            Assert.True(Directory.Exists(secondDir));

            injector.CleanupItem(item.Id);
            Assert.False(server.TryAuthenticateBearer($"Bearer {secondToken}", out _));
            Assert.False(Directory.Exists(secondDir));
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void Unsupported_cli_agents_missing_forwarder_and_symlinks_including_dangling_fail_closed()
    {
        var server = AppHost.Get<CollabMcpServer>();
        Assert.True(server.Start());
        var injector = AppHost.Get<CollabCliMcpInjector>();
        var catalog = AppHost.Get<IAgentCatalog>();
        var paths = AppHost.Get<IAppPaths>();

        var tmpDir = Directory.CreateTempSubdirectory("octopus-cred-failclosed-").FullName;
        try
        {
            var fakeForwarder = Path.Combine(tmpDir, "octopus-signal");
            File.WriteAllText(fakeForwarder, "");

            // Agents without a supported private CLI MCP attachment fail closed without issuing a token.
            var agyDef = catalog.Find("agy") ?? new AgentDefinition { Id = "agy", Name = "Antigravity" };
            var agyItem = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = agyDef.Id, Title = "Agy CLI" };
            Assert.Null(injector.Plan(agyDef, agyItem, fakeForwarder, "agy"));

            var geminiDef = catalog.Find("gemini") ?? new AgentDefinition { Id = "gemini", Name = "Gemini" };
            var geminiItem = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = geminiDef.Id, Title = "Gemini CLI" };
            Assert.Null(injector.Plan(geminiDef, geminiItem, fakeForwarder, "gemini"));

            // Cursor has a supported route, but without version evidence it still launches normally through the
            // no-MCP fallback rather than minting an unverified lease.
            var cursorDef = catalog.Find("cursor")!;
            var cursorItem = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "cursor", Title = "Cursor CLI" };
            Assert.Equal(AgentCliMcpModes.CursorPlugin, cursorDef.CliMcp?.Mode);
            Assert.Null(injector.Plan(cursorDef, cursorItem, fakeForwarder, "cursor-agent"));

            // Supported agents fail closed when the forwarder executable is missing.
            var codexItem = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Codex CLI" };
            Assert.Null(injector.Plan(catalog.Find("codex")!, codexItem, Path.Combine(tmpDir, "missing-forwarder"), "codex"));

            var claudeItem = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Claude CLI" };
            Assert.Null(injector.Plan(catalog.Find("claude")!, claudeItem, null, "claude"));

            if (!OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(paths.CacheDirectory);
                var collabDir = Path.Combine(paths.CacheDirectory, "collab-mcp");

                // 1. Existing symlink directory must be rejected fail-closed.
                var decoyTarget = Path.Combine(tmpDir, "decoy");
                Directory.CreateDirectory(decoyTarget);
                Directory.CreateSymbolicLink(collabDir, decoyTarget);
                Assert.Null(injector.Plan(catalog.Find("claude")!, claudeItem, fakeForwarder, "claude"));
                Assert.Empty(Directory.GetFiles(decoyTarget));
                Directory.Delete(collabDir);

                // 2. Dangling symlink directory (target does not exist) must also be rejected fail-closed.
                var missingTarget = Path.Combine(tmpDir, "nonexistent-dir-target");
                Directory.CreateSymbolicLink(collabDir, missingTarget);
                Assert.Null(injector.Plan(catalog.Find("claude")!, claudeItem, fakeForwarder, "claude"));
                Assert.False(Directory.Exists(missingTarget));
                File.Delete(collabDir);

                // 3. Dangling symlink config file inside a normal collab-mcp directory must be rejected fail-closed.
                Directory.CreateDirectory(collabDir);
                var danglingFileTarget = Path.Combine(tmpDir, "nonexistent-file-target.json");
                var configPath = Path.Combine(collabDir, $"{claudeItem.Id}.json");
                File.CreateSymbolicLink(configPath, danglingFileTarget);
                Assert.Null(injector.Plan(catalog.Find("claude")!, claudeItem, fakeForwarder, "claude"));
                Assert.False(File.Exists(danglingFileTarget));
                Assert.NotNull(new FileInfo(configPath).LinkTarget);

                // 4. A live symlink config file is also rejected without touching its target.
                var liveTarget = Path.Combine(tmpDir, "live-target.json");
                File.WriteAllText(liveTarget, "{}");
                File.Delete(configPath);
                File.CreateSymbolicLink(configPath, liveTarget);
                Assert.Null(injector.Plan(catalog.Find("claude")!, claudeItem, fakeForwarder, "claude"));
                Assert.True(File.Exists(liveTarget));
                Assert.NotNull(new FileInfo(configPath).LinkTarget);
                File.Delete(configPath);
            }
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void Cleanup_removes_a_legacy_plugin_directory_and_a_directory_symlink()
    {
        var paths = AppHost.Get<IAppPaths>();
        var injector = AppHost.Get<CollabCliMcpInjector>();
        var root = Directory.CreateDirectory(Path.Combine(paths.CacheDirectory, "collab-mcp")).FullName;

        var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "cursor", Title = "Legacy cursor" };
        var legacy = Path.Combine(root, $"{item.Id}-plugin");
        Directory.CreateDirectory(Path.Combine(legacy, ".cursor-plugin"));
        File.WriteAllText(Path.Combine(legacy, "mcp.json"), "{}");
        injector.CleanupItem(item.Id);
        Assert.False(Directory.Exists(legacy));

        if (!OperatingSystem.IsWindows())
        {
            var decoy = Path.Combine(root, "decoy-target");
            Directory.CreateDirectory(decoy);
            File.WriteAllText(Path.Combine(decoy, "keep.txt"), "keep");
            var symlinkItem = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "cursor", Title = "Legacy cursor link" };
            var link = Path.Combine(root, $"{symlinkItem.Id}-plugin");
            Directory.CreateSymbolicLink(link, decoy);

            injector.CleanupItem(symlinkItem.Id);

            Assert.False(Directory.Exists(link));
            Assert.False(File.Exists(link));
            Assert.True(File.Exists(Path.Combine(decoy, "keep.txt")));
        }
    }

    [AvaloniaFact, FreshApp]
    public void Cli_mcp_route_honors_the_minimum_installed_version()
    {
        var server = AppHost.Get<CollabMcpServer>();
        Assert.True(server.Start());
        var injector = AppHost.Get<CollabCliMcpInjector>();

        var tmpDir = Directory.CreateTempSubdirectory("octopus-cred-version-").FullName;
        try
        {
            var fakeForwarder = Path.Combine(tmpDir, "octopus-signal");
            File.WriteAllText(fakeForwarder, "");
            var definition = new AgentDefinition
            {
                Id = "versioned-claude",
                Name = "Versioned Claude",
                Detect = new AgentDetect { Executables = ["versioned-claude"] },
                CliMcp = new AgentCliMcpCapability { Mode = AgentCliMcpModes.ClaudeConfig, MinVersion = "2.0.0" },
            };
            var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = definition.Id, Title = "Versioned Claude" };

            Assert.Null(injector.Plan(definition, item, fakeForwarder, "versioned-claude", installedVersion: null));
            Assert.Null(injector.Plan(definition, item, fakeForwarder, "versioned-claude", installedVersion: "1.9.9"));
            var attach = injector.Plan(definition, item, fakeForwarder, "versioned-claude", installedVersion: "2.0.0");
            Assert.NotNull(attach);
            Assert.Equal("--mcp-config", attach!.Arguments[0]);
            injector.CleanupItem(item.Id);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void Explicit_cli_mcp_declaration_uses_the_overridden_detect_executable()
    {
        var server = AppHost.Get<CollabMcpServer>();
        Assert.True(server.Start());
        var injector = AppHost.Get<CollabCliMcpInjector>();

        var tmpDir = Directory.CreateTempSubdirectory("octopus-cred-override-").FullName;
        try
        {
            var fakeForwarder = Path.Combine(tmpDir, "octopus-signal");
            File.WriteAllText(fakeForwarder, "");
            var definition = new AgentDefinition
            {
                Id = "claude",
                Name = "Claude with a renamed executable",
                Detect = new AgentDetect { Executables = ["my-claude"] },
                CliMcp = new AgentCliMcpCapability { Mode = AgentCliMcpModes.ClaudeConfig },
            };
            var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Renamed Claude" };

            var attach = injector.Plan(definition, item, fakeForwarder, "my-claude");
            Assert.NotNull(attach);
            Assert.Equal("--mcp-config", attach!.Arguments[0]);
            injector.CleanupItem(item.Id);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void Cli_mcp_route_follows_the_catalog_capability_not_the_agent_id()
    {
        var server = AppHost.Get<CollabMcpServer>();
        Assert.True(server.Start());
        var injector = AppHost.Get<CollabCliMcpInjector>();

        var tmpDir = Directory.CreateTempSubdirectory("octopus-cred-route-").FullName;
        try
        {
            var fakeForwarder = Path.Combine(tmpDir, "octopus-signal");
            File.WriteAllText(fakeForwarder, "");

            // An id that used to select the Claude route, with a definition that declares the Codex route.
            var codexRoute = new AgentDefinition
            {
                Id = "claude",
                Name = "Claude id with a Codex route",
                Detect = new AgentDetect { Executables = ["claude"] },
                CliMcp = new AgentCliMcpCapability { Mode = AgentCliMcpModes.CodexConfig },
            };
            var codexItem = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Codex route" };
            var codex = injector.Plan(codexRoute, codexItem, fakeForwarder, "claude");
            Assert.NotNull(codex);
            Assert.Contains(codex!.Arguments, a => a == "mcp_servers.octopus_collab.args=[\"--mcp\"]");
            Assert.DoesNotContain("--mcp-config", codex.Arguments);
            injector.CleanupItem(codexItem.Id);

            // And the other way around: the definition, not the id, chooses the private file.
            var claudeRoute = new AgentDefinition
            {
                Id = "codex",
                Name = "Codex id with a Claude route",
                Detect = new AgentDetect { Executables = ["codex"] },
                CliMcp = new AgentCliMcpCapability { Mode = AgentCliMcpModes.ClaudeConfig },
            };
            var claudeItem = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Claude route" };
            var claude = injector.Plan(claudeRoute, claudeItem, fakeForwarder, "codex");
            Assert.NotNull(claude);
            Assert.Equal("--mcp-config", claude!.Arguments[0]);
            Assert.True(File.Exists(claude.Arguments[1]));
            injector.CleanupItem(claudeItem.Id);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void Unknown_cli_mcp_mode_fails_closed_without_issuing_a_credential()
    {
        var server = AppHost.Get<CollabMcpServer>();
        Assert.True(server.Start());
        var injector = AppHost.Get<CollabCliMcpInjector>();
        var paths = AppHost.Get<IAppPaths>();

        var tmpDir = Directory.CreateTempSubdirectory("octopus-cred-unknown-").FullName;
        try
        {
            var fakeForwarder = Path.Combine(tmpDir, "octopus-signal");
            File.WriteAllText(fakeForwarder, "");

            var definition = new AgentDefinition
            {
                Id = "claude",
                Name = "Unknown route",
                CliMcp = new AgentCliMcpCapability { Mode = "runArbitraryShell" },
            };
            var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Unknown route" };

            Assert.Equal(0, server.GetActiveLeaseCount(item.Id));
            Assert.Null(injector.Plan(definition, item, fakeForwarder, "claude"));

            // An unsupported mode must not mint a lease or leave a config file behind.
            Assert.Equal(0, server.GetActiveLeaseCount(item.Id));
            Assert.False(File.Exists(Path.Combine(paths.CacheDirectory, "collab-mcp", $"{item.Id}.json")));
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Gui_session_rotates_token_on_reconnect_keeps_while_detached_and_revokes_on_release()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-cred-gui-").FullName;
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(dir);
            var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "opencode", Title = "OpenCode GUI", Surface = AgentSurface.Gui };
            projects.AddItem(project, item);

            var coordinator = AppHost.Get<ICollabCoordinator>();
            Assert.True(coordinator.Server.Start());

            var tabs = AppHost.Get<ITabContentRegistry>();
            var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
            var control = tabs.GetOrCreate(project, item);
            var vm = Assert.IsType<AgentGuiTabViewModel>(control.DataContext);

            await vm.ConnectAsync();
            var session1 = Assert.Single(fakeFactory.Created);
            var collab1 = Assert.Single(session1.Callbacks.McpServers, s => s.Name == CollabMcpServer.ServerName);
            var token1 = ExtractBearerToken(collab1);

            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            Assert.Equal(HttpStatusCode.OK, await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, token1, ct));

            await vm.RestartAsync();
            Assert.Equal(2, fakeFactory.Created.Count);
            var collab2 = Assert.Single(fakeFactory.Created[1].Callbacks.McpServers, s => s.Name == CollabMcpServer.ServerName);
            var token2 = ExtractBearerToken(collab2);
            Assert.NotEqual(token1, token2);
            Assert.Equal(HttpStatusCode.Unauthorized, await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, token1, ct));
            Assert.Equal(HttpStatusCode.OK, await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, token2, ct));

            tabs.Detach(item.Id);
            Assert.Equal(HttpStatusCode.OK, await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, token2, ct));

            await tabs.ReleaseAsync(item.Id);
            Assert.Equal(HttpStatusCode.Unauthorized, await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, token2, ct));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Acp_start_failure_and_closed_event_revoke_credentials()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-cred-acp-fail-").FullName;
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(dir);
            var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "opencode", Title = "OpenCode GUI", Surface = AgentSurface.Gui };
            projects.AddItem(project, item);

            var coordinator = AppHost.Get<ICollabCoordinator>();
            Assert.True(coordinator.Server.Start());

            var tabs = AppHost.Get<ITabContentRegistry>();
            var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
            var control = tabs.GetOrCreate(project, item);
            var vm = Assert.IsType<AgentGuiTabViewModel>(control.DataContext);

            fakeFactory.ConfigureNext = session =>
            {
                session.StartHandler = (_, _) => throw new InvalidOperationException("synthetic start failure");
            };

            await vm.ConnectAsync();
            var failedSession = Assert.Single(fakeFactory.Created);
            var failedCollab = Assert.Single(failedSession.Callbacks.McpServers, s => s.Name == CollabMcpServer.ServerName);
            var failedToken = ExtractBearerToken(failedCollab);

            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            Assert.Equal(HttpStatusCode.Unauthorized, await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, failedToken, ct));

            fakeFactory.ConfigureNext = null;
            await vm.ConnectAsync();
            Assert.Equal(2, fakeFactory.Created.Count);
            var liveSession = fakeFactory.Created[1];
            var liveCollab = Assert.Single(liveSession.Callbacks.McpServers, s => s.Name == CollabMcpServer.ServerName);
            var liveToken = ExtractBearerToken(liveCollab);
            Assert.Equal(HttpStatusCode.OK, await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, liveToken, ct));

            liveSession.Emit(new AcpClosedEvent(new IOException("synthetic crash")));
            Assert.Equal(HttpStatusCode.Unauthorized, await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, liveToken, ct));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Project_removal_and_terminal_tab_release_revoke_tokens_and_clean_config_files()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-cred-proj-").FullName;
        var fwdDir = Directory.CreateTempSubdirectory("octopus-cred-fwd-").FullName;
        try
        {
            var fakeForwarder = Path.Combine(fwdDir, "octopus-signal");
            File.WriteAllText(fakeForwarder, "");

            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(dir);
            var claudeItem = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Claude CLI", Surface = AgentSurface.Terminal };
            projects.AddItem(project, claudeItem);

            var coordinator = AppHost.Get<ICollabCoordinator>();
            Assert.True(coordinator.Server.Start());
            var injector = AppHost.Get<CollabCliMcpInjector>();
            var catalog = AppHost.Get<IAgentCatalog>();

            var attach = injector.Plan(catalog.Find("claude")!, claudeItem, fakeForwarder, "claude");
            Assert.NotNull(attach);
            var configPath = attach!.Arguments[1];
            var token = attach.Environment[CollabMcpServer.TokenEnvVariable];

            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            Assert.Equal(HttpStatusCode.OK, await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, token, ct));
            Assert.True(File.Exists(configPath));

            projects.RemoveProject(project.Id);

            Assert.Equal(HttpStatusCode.Unauthorized, await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, token, ct));
            Assert.False(File.Exists(configPath));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
            try { Directory.Delete(fwdDir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Bot_schedule_mcp_token_rotates_on_reconnect_and_revokes_when_chat_closes()
    {
        var ct = TestContext.Current.CancellationToken;
        var bots = AppHost.Get<IBotService>();
        var botMcp = AppHost.Get<BotScheduleMcpServer>();
        Assert.True(botMcp.Start());

        var bot = bots.CreateBot(new NewBotRequest("SecBot", "opencode", "#2f9e63", null, null));
        var chat = bots.CreateChat(bot.Id, "opencode", "Task Chat")!;
        var cfg1 = botMcp.BuildAcpServerConfig(chat.Id);
        Assert.NotNull(cfg1);
        var token1 = ExtractBearerToken(cfg1!);

        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        Assert.Equal(HttpStatusCode.OK, await PostPingStatusAsync(http, cfg1!.Url!, token1, ct));

        var cfg2 = botMcp.BuildAcpServerConfig(chat.Id);
        Assert.NotNull(cfg2);
        var token2 = ExtractBearerToken(cfg2!);
        Assert.NotEqual(token1, token2);
        Assert.Equal(HttpStatusCode.Unauthorized, await PostPingStatusAsync(http, cfg1.Url!, token1, ct));
        Assert.Equal(HttpStatusCode.OK, await PostPingStatusAsync(http, cfg2!.Url!, token2, ct));

        bots.CloseChat(bot.Id, chat.Id);
        Assert.Equal(HttpStatusCode.Unauthorized, await PostPingStatusAsync(http, cfg2.Url!, token2, ct));
        Assert.Null(botMcp.BuildAcpServerConfig(chat.Id));
    }

    [AvaloniaFact, FreshApp]
    public void Shutdown_fences_late_credential_issuance_and_config_creation()
    {
        var server = AppHost.Get<CollabMcpServer>();
        Assert.True(server.Start());
        var injector = AppHost.Get<CollabCliMcpInjector>();
        var catalog = AppHost.Get<IAgentCatalog>();

        var tmpDir = Directory.CreateTempSubdirectory("octopus-cred-shutdown-").FullName;
        try
        {
            var fakeForwarder = Path.Combine(tmpDir, "octopus-signal");
            File.WriteAllText(fakeForwarder, "");

            var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Claude CLI" };
            var attach = injector.Plan(catalog.Find("claude")!, item, fakeForwarder, "claude");
            Assert.NotNull(attach);
            var token = attach!.Environment[CollabMcpServer.TokenEnvVariable];
            Assert.True(server.TryAuthenticateBearer($"Bearer {token}", out _));

            server.Dispose();

            Assert.False(server.IsRunning);
            Assert.False(server.TryAuthenticateBearer($"Bearer {token}", out _));
            Assert.Null(injector.Plan(catalog.Find("claude")!, item, fakeForwarder, "claude"));
            Assert.Null(server.BuildAcpServerConfig(item.Id, fakeForwarder));
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void Disposing_stale_lease_handle_does_not_revoke_newer_token_or_config_of_same_lease_id()
    {
        var server = AppHost.Get<CollabMcpServer>();
        Assert.True(server.Start());
        var injector = AppHost.Get<CollabCliMcpInjector>();
        var catalog = AppHost.Get<IAgentCatalog>();

        var tmpDir = Directory.CreateTempSubdirectory("octopus-cred-gen-").FullName;
        try
        {
            var fakeForwarder = Path.Combine(tmpDir, "octopus-signal");
            File.WriteAllText(fakeForwarder, "");

            // 1. CollabCliMcpInjector.Plan reuses DefaultCliLeaseId ("cli") and same config path.
            var claudeItem = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Claude CLI" };
            var firstCli = injector.Plan(catalog.Find("claude")!, claudeItem, fakeForwarder, "claude");
            Assert.NotNull(firstCli);
            var firstCliToken = firstCli!.Environment[CollabMcpServer.TokenEnvVariable];
            var firstCliConfig = firstCli.Arguments[1];

            var secondCli = injector.Plan(catalog.Find("claude")!, claudeItem, fakeForwarder, "claude");
            Assert.NotNull(secondCli);
            var secondCliToken = secondCli!.Environment[CollabMcpServer.TokenEnvVariable];
            var secondCliConfig = secondCli.Arguments[1];
            Assert.Equal(firstCliConfig, secondCliConfig);
            Assert.NotEqual(firstCliToken, secondCliToken);

            // Disposing the superseded handle must NOT revoke the newer token or delete its config file.
            firstCli.Lease!.Dispose();
            Assert.True(server.TryAuthenticateBearer($"Bearer {secondCliToken}", out var cliCaller));
            Assert.Equal(claudeItem.Id, cliCaller);
            Assert.True(File.Exists(secondCliConfig));

            // Disposing the current handle DOES revoke the newer token and delete its config file.
            secondCli.Lease!.Dispose();
            Assert.False(server.TryAuthenticateBearer($"Bearer {secondCliToken}", out _));
            Assert.False(File.Exists(secondCliConfig));

            // 2. CollabMcpServer.TryBuildAcpServerConfigLease with explicit reused leaseId.
            const string sharedLeaseId = "reused-acp-lease";
            var acp1 = server.TryBuildAcpServerConfigLease(claudeItem.Id, fakeForwarder, sharedLeaseId);
            Assert.NotNull(acp1);
            var acpToken1 = ExtractBearerToken(acp1!.Value.Config);

            var acp2 = server.TryBuildAcpServerConfigLease(claudeItem.Id, fakeForwarder, sharedLeaseId);
            Assert.NotNull(acp2);
            var acpToken2 = ExtractBearerToken(acp2!.Value.Config);
            Assert.NotEqual(acpToken1, acpToken2);
            Assert.False(server.TryAuthenticateBearer($"Bearer {acpToken1}", out _));

            // Disposing the old TokenLeaseHandle must NOT revoke the newer token of the same leaseId.
            acp1.Value.Lease.Dispose();
            Assert.True(server.TryAuthenticateBearer($"Bearer {acpToken2}", out var acpCaller));
            Assert.Equal(claudeItem.Id, acpCaller);

            acp2.Value.Lease.Dispose();
            Assert.False(server.TryAuthenticateBearer($"Bearer {acpToken2}", out _));
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Bot_schedule_mcp_server_lease_lookup_from_background_thread_is_safe_and_rejects_closed_chat()
    {
        var ct = TestContext.Current.CancellationToken;
        var bots = AppHost.Get<IBotService>();
        var botMcp = AppHost.Get<BotScheduleMcpServer>();
        Assert.True(botMcp.Start());

        var bot = bots.CreateBot(new NewBotRequest("BgBot", "opencode", "#2f9e63", null, null));
        var chat = bots.CreateChat(bot.Id, "opencode", "Background Lease Chat")!;

        // Call TryBuildAcpServerConfigLeaseAsync from a thread-pool thread while the Avalonia UI thread is alive.
        var leaseTask = Task.Run(() => botMcp.TryBuildAcpServerConfigLeaseAsync(chat.Id, ct), ct);
        var deadline = Environment.TickCount64 + 5000;
        while (!leaseTask.IsCompleted && Environment.TickCount64 < deadline)
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            await Task.Delay(10, ct);
        }

        var issued = await leaseTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.NotNull(issued);
        var token = ExtractBearerToken(issued!.Value.Config);

        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        Assert.Equal(HttpStatusCode.OK, await PostPingStatusAsync(http, issued.Value.Config.Url!, token, ct));

        issued.Value.Lease.Dispose();
        Assert.Equal(HttpStatusCode.Unauthorized, await PostPingStatusAsync(http, issued.Value.Config.Url!, token, ct));

        bots.CloseChat(bot.Id, chat.Id);
        var closedIssued = await botMcp.TryBuildAcpServerConfigLeaseAsync(chat.Id, ct);
        Assert.Null(closedIssued);
        var denied = await botMcp.CallOnUiAsync(chat.Id, "schedule_list", null);
        Assert.True(denied["isError"]?.GetValue<bool>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Terminal_registry_launch_preserves_credential_on_reattach_rotates_on_restart_and_revokes_on_close()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-cred-term-").FullName;
        var fwdDir = Directory.CreateTempSubdirectory("octopus-cred-term-fwd-").FullName;
        var prevForwarder = Environment.GetEnvironmentVariable(ItemLaunchService.ForwarderVariable);
        try
        {
            var fakeForwarder = Path.Combine(fwdDir, "octopus-signal");
            File.WriteAllText(fakeForwarder, "");
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, fakeForwarder);

            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(dir);
            var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Claude Term", Surface = AgentSurface.Terminal };
            projects.AddItem(project, item);

            var coordinator = AppHost.Get<ICollabCoordinator>();
            Assert.True(coordinator.Server.Start());

            var launcher = AppHost.Get<IItemLaunchService>();
            var factory = AppHost.Get<FakeTerminalConnectionFactory>();
            var sessions = AppHost.Get<TerminalSessionRegistry>();
            var size = new TerminalSize(80, 24, 8, 16);

            var s1 = sessions.GetOrStart(
                item.Id,
                leaseId => launcher.PlanLaunch(project, item, leaseId: leaseId),
                factory,
                size,
                TerminalPalettes.Dark,
                ColorScheme.Dark,
                1000,
                out var created1);
            Assert.True(created1);
            var token1 = s1.Spec.Environment[CollabMcpServer.TokenEnvVariable];

            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            Assert.Equal(HttpStatusCode.OK, await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, token1, ct));

            // Reattaching via the registry preserves the running process and its live credential.
            var s2 = sessions.GetOrStart(
                item.Id,
                leaseId => launcher.PlanLaunch(project, item, leaseId: leaseId),
                factory,
                size,
                TerminalPalettes.Dark,
                ColorScheme.Dark,
                1000,
                out var created2);
            Assert.False(created2);
            Assert.Same(s1, s2);
            Assert.Equal(HttpStatusCode.OK, await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, token1, ct));

            // Restarting rotates the credential and revokes the old process's token immediately.
            await s1.RestartAsync();
            var token2 = s1.Spec.Environment[CollabMcpServer.TokenEnvVariable];
            Assert.NotEqual(token1, token2);
            Assert.Equal(HttpStatusCode.Unauthorized, await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, token1, ct));
            Assert.Equal(HttpStatusCode.OK, await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, token2, ct));

            // Closing the session revokes the restarted process's credential.
            await sessions.CloseAsync(item.Id);
            Assert.Equal(HttpStatusCode.Unauthorized, await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, token2, ct));
        }
        finally
        {
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, prevForwarder);
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
            try { Directory.Delete(fwdDir, recursive: true); } catch (IOException) { }
        }
    }

    public class CountingBotServiceProxy : DispatchProxy
    {
        private IBotService _inner = null!;
        private int _findBotByChatIdCalls;

        public int FindBotByChatIdCalls => Volatile.Read(ref _findBotByChatIdCalls);

        public static (IBotService Service, CountingBotServiceProxy Proxy) Create(IBotService inner)
        {
            var service = DispatchProxy.Create<IBotService, CountingBotServiceProxy>();
            var proxy = (CountingBotServiceProxy)(object)service;
            proxy._inner = inner;
            return (service, proxy);
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IBotService.FindBotByChatId))
            {
                Interlocked.Increment(ref _findBotByChatIdCalls);
            }
            return targetMethod!.Invoke(_inner, args);
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Canceled_bot_schedule_lease_issuance_does_not_mint_orphaned_lease_and_preserves_successor()
    {
        var ct = TestContext.Current.CancellationToken;
        var bots = AppHost.Get<IBotService>();
        var scheduler = AppHost.Get<BotScheduler>();
        var (countingBots, proxy) = CountingBotServiceProxy.Create(bots);
        using var botMcp = new BotScheduleMcpServer(countingBots, scheduler);
        Assert.True(botMcp.Start());

        var bot = bots.CreateBot(new NewBotRequest("CancelBot", "opencode", "#2f9e63", null, null));
        var chat = bots.CreateChat(bot.Id, "opencode", "Cancel Race Chat")!;
        var baselineCalls = proxy.FindBotByChatIdCalls;

        using var cts = new CancellationTokenSource();
        var canceledTask = Task.Run(() => botMcp.TryBuildAcpServerConfigLeaseAsync(chat.Id, cts.Token), ct);

        // Hold the UI thread briefly so the background thread enqueues onto Dispatcher.UIThread before jobs pump.
        Thread.Sleep(75);
        Assert.False(canceledTask.IsCompleted);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledTask.WaitAsync(TimeSpan.FromSeconds(5), ct));

        // Pump any queued UI work; the canceled operation must NOT run issuance or mint an orphaned lease.
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.Equal(baselineCalls, proxy.FindBotByChatIdCalls);
        Assert.Equal(0, botMcp.GetActiveLeaseCount(chat.Id));

        // Already-canceled token on the UI thread also refuses issuance cleanly.
        using var preCanceled = new CancellationTokenSource();
        preCanceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => botMcp.TryBuildAcpServerConfigLeaseAsync(chat.Id, preCanceled.Token));
        Assert.Equal(0, botMcp.GetActiveLeaseCount(chat.Id));

        // A successor issuance for the same open chat still succeeds cleanly and can be revoked normally.
        var successor = await botMcp.TryBuildAcpServerConfigLeaseAsync(chat.Id, ct);
        Assert.NotNull(successor);
        Assert.Equal(1, botMcp.GetActiveLeaseCount(chat.Id));
        var successorToken = ExtractBearerToken(successor!.Value.Config);

        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        Assert.Equal(HttpStatusCode.OK, await PostPingStatusAsync(http, successor.Value.Config.Url!, successorToken, ct));

        successor.Value.Lease.Dispose();
        Assert.Equal(0, botMcp.GetActiveLeaseCount(chat.Id));
        Assert.Equal(HttpStatusCode.Unauthorized, await PostPingStatusAsync(http, successor.Value.Config.Url!, successorToken, ct));
    }

    [AvaloniaFact, FreshApp]
    public async Task Midflight_canceled_bot_schedule_issuance_disposes_unclaimed_lease_and_preserves_successor()
    {
        var ct = TestContext.Current.CancellationToken;
        var bots = AppHost.Get<IBotService>();
        var botMcp = AppHost.Get<BotScheduleMcpServer>();
        Assert.True(botMcp.Start());

        var bot = bots.CreateBot(new NewBotRequest("RaceBot", "opencode", "#2f9e63", null, null));
        var chat = bots.CreateChat(bot.Id, "opencode", "Midflight Race Chat")!;

        // Establish an active successor lease for the same chat to verify unclaimed disposal never revokes successors.
        var successor = await botMcp.TryBuildAcpServerConfigLeaseAsync(chat.Id, ct);
        Assert.NotNull(successor);
        var successorToken = ExtractBearerToken(successor!.Value.Config);
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        Assert.Equal(HttpStatusCode.OK, await PostPingStatusAsync(http, successor.Value.Config.Url!, successorToken, ct));
        Assert.Equal(1, botMcp.GetActiveLeaseCount(chat.Id));

        string? unclaimedToken = null;
        string? unclaimedUrl = null;
        using var cts = new CancellationTokenSource();

        // Simulate cancellation winning after the owner-thread delegate has already minted a unique lease,
        // before the caller accepts the result.
        var marshaledTask = BotScheduleMcpServer.MarshalLeaseIssuanceAsync(
            issueOnOwnerThread: _ =>
            {
                var minted = botMcp.TryBuildAcpServerConfigLeaseAsync(chat.Id, CancellationToken.None).GetAwaiter().GetResult();
                Assert.NotNull(minted);
                unclaimedToken = ExtractBearerToken(minted!.Value.Config);
                unclaimedUrl = minted.Value.Config.Url!;
                cts.Cancel();
                return minted;
            },
            scheduleOnOwnerThread: (work, _) =>
            {
                work();
                return Task.CompletedTask;
            },
            cts.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => marshaledTask);
        Assert.NotNull(unclaimedToken);
        Assert.Equal(HttpStatusCode.Unauthorized, await PostPingStatusAsync(http, unclaimedUrl!, unclaimedToken!, ct));

        // The successor lease remains intact and active until disposed.
        Assert.Equal(1, botMcp.GetActiveLeaseCount(chat.Id));
        Assert.Equal(HttpStatusCode.OK, await PostPingStatusAsync(http, successor.Value.Config.Url!, successorToken, ct));

        successor.Value.Lease.Dispose();
        Assert.Equal(0, botMcp.GetActiveLeaseCount(chat.Id));
        Assert.Equal(HttpStatusCode.Unauthorized, await PostPingStatusAsync(http, successor.Value.Config.Url!, successorToken, ct));
    }

    [AvaloniaFact, FreshApp]
    public async Task Stale_acp_process_exit_does_not_revoke_replacement_generation_credentials()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-cred-acp-gen-").FullName;
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(dir);
            var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "opencode", Title = "OpenCode Gen", Surface = AgentSurface.Gui };
            projects.AddItem(project, item);

            var coordinator = AppHost.Get<ICollabCoordinator>();
            Assert.True(coordinator.Server.Start());

            var tabs = AppHost.Get<ITabContentRegistry>();
            var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
            var control = tabs.GetOrCreate(project, item);
            var vm = Assert.IsType<AgentGuiTabViewModel>(control.DataContext);

            await vm.ConnectAsync();
            var session1 = Assert.Single(fakeFactory.Created);
            var token1 = ExtractBearerToken(Assert.Single(session1.Callbacks.McpServers, s => s.Name == CollabMcpServer.ServerName));

            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            Assert.Equal(HttpStatusCode.OK, await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, token1, ct));

            // Reconnect creates generation 2; late process exit from generation 1 must not revoke generation 2.
            await vm.RestartAsync();
            Assert.Equal(2, fakeFactory.Created.Count);
            var session2 = fakeFactory.Created[1];
            var token2 = ExtractBearerToken(Assert.Single(session2.Callbacks.McpServers, s => s.Name == CollabMcpServer.ServerName));
            Assert.Equal(HttpStatusCode.Unauthorized, await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, token1, ct));
            Assert.Equal(HttpStatusCode.OK, await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, token2, ct));

            session1.SignalProcessExited();
            await Task.Delay(30, ct);
            Assert.Equal(HttpStatusCode.OK, await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, token2, ct));

            // Generation 2 process exit revokes token2 even before AcpClosedEvent arrives.
            session2.SignalProcessExited();
            var status = HttpStatusCode.OK;
            var deadline = Environment.TickCount64 + 1500;
            while (Environment.TickCount64 < deadline)
            {
                status = await PostPingStatusAsync(http, coordinator.Server.EndpointUrl!, token2, ct);
                if (status == HttpStatusCode.Unauthorized) break;
                await Task.Delay(15, ct);
            }
            Assert.Equal(HttpStatusCode.Unauthorized, status);
            Assert.Equal(AgentGuiState.Ready, vm.State);

            // Subsequent AcpClosedEvent still transitions UI state cleanly.
            session2.Emit(new AcpClosedEvent(new IOException("synthetic pipe eof")));
            Assert.True(Frames.Until(() => vm.State == AgentGuiState.Disconnected, milliseconds: 2000));

            await tabs.ReleaseAsync(item.Id);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    private sealed class ScriptedAcpProcessSessionFactory(string scriptPath, AcpDialectRegistry dialects) : IAcpSessionFactory
    {
        public AcpProcessSession? LastSession { get; private set; }
        public AcpSessionCallbacks? LastCallbacks { get; private set; }

        public IAcpSession Create(AcpLaunchPlan plan, AcpSessionCallbacks callbacks)
        {
            var scriptPlan = plan with
            {
                Executable = "/bin/sh",
                Arguments = [scriptPath],
                Environment = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["PATH"] = "/usr/bin:/bin",
                },
                UnsetEnvironment = [],
                SourceLabel = "synthetic-local-acp-fixture",
            };
            var session = new AcpProcessSession(scriptPlan, dialects.Resolve(plan.DialectId), callbacks);
            LastSession = session;
            LastCallbacks = callbacks;
            return session;
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Gui_acp_process_exit_revokes_credentials_before_pipe_close_while_preserving_output_drain_and_events()
    {
        if (OperatingSystem.IsWindows()) return;

        var ct = TestContext.Current.CancellationToken;
        var tmpDir = Directory.CreateTempSubdirectory("octopus-cred-acp-exit-").FullName;
        var pidFile = Path.Combine(tmpDir, "adapter.pid");
        var exitTrigger = Path.Combine(tmpDir, "trigger-exit");
        var pipeRelease = Path.Combine(tmpDir, "release-pipe");
        var scriptPath = Path.Combine(tmpDir, "mock-acp-adapter.sh");

        var script = """
            #!/bin/sh
            printf '%s\n' "$$" > "__PID_FILE__"
            IFS= read -r _init || exit 1
            printf '{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":1,"agentInfo":{"name":"synthetic-acp","version":"1.0.0"},"agentCapabilities":{}}}\n'
            IFS= read -r _new || exit 1
            printf '{"jsonrpc":"2.0","id":2,"result":{"sessionId":"synthetic-acp-exit-session"}}\n'
            while [ ! -f "__EXIT_TRIGGER__" ]; do
                sleep 0.02
            done
            (
                while [ ! -f "__PIPE_RELEASE__" ]; do
                    sleep 0.02
                done
                printf '{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"synthetic-acp-exit-session","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"trailing-after-exit"}}}}\n'
            ) &
            exit 0
            """
            .Replace("__PID_FILE__", pidFile, StringComparison.Ordinal)
            .Replace("__EXIT_TRIGGER__", exitTrigger, StringComparison.Ordinal)
            .Replace("__PIPE_RELEASE__", pipeRelease, StringComparison.Ordinal);
        await File.WriteAllTextAsync(scriptPath, script, new UTF8Encoding(false), ct);

        AgentGuiTabViewModel? vm = null;
        try
        {
            var bots = AppHost.Get<IBotService>();
            var coordinator = AppHost.Get<ICollabCoordinator>();
            var botMcp = AppHost.Get<BotScheduleMcpServer>();
            Assert.True(coordinator.Server.Start());
            Assert.True(botMcp.Start());

            var bot = bots.CreateBot(new NewBotRequest("ExitBot", "opencode", "#2f9e63", null, null));
            var backing = bots.GetBackingProject(bots.Bots.First(b => b.Id == bot.Id));
            var item = Assert.Single(backing.Items, i => i.Id == bot.HomeChatId);

            var dialects = AppHost.Get<AcpDialectRegistry>();
            var factory = new ScriptedAcpProcessSessionFactory(scriptPath, dialects);
            var catalog = AppHost.Get<IAgentCatalog>();
            var def = catalog.Find("opencode")!;

            vm = new AgentGuiTabViewModel(
                backing,
                item,
                def,
                AppHost.Get<ISettingsStore>(),
                AppHost.Get<IAgentScanner>(),
                AppHost.Get<IAgentCommandCompiler>(),
                AppHost.Get<AcpLaunchResolver>(),
                factory,
                dialects,
                AppHost.Get<IProjectService>(),
                AppHost.Get<IItemOpener>(),
                bots: bots,
                collab: coordinator,
                botScheduleMcp: botMcp);

            var trailingTexts = new List<string>();
            var closedCount = 0;

            await vm.ConnectAsync();
            Assert.Equal(AgentGuiState.Ready, vm.State);
            var session = Assert.IsType<AcpProcessSession>(factory.LastSession);
            session.EventReceived += evt =>
            {
                if (evt is AcpTextDeltaEvent delta)
                {
                    lock (trailingTexts) trailingTexts.Add(delta.Text);
                }
                else if (evt is AcpClosedEvent)
                {
                    Interlocked.Increment(ref closedCount);
                }
            };

            var collabCfg = Assert.Single(factory.LastCallbacks!.McpServers, s => s.Name == CollabMcpServer.ServerName);
            var botCfg = Assert.Single(factory.LastCallbacks.McpServers, s => s.Name == BotScheduleMcpServer.ServerName);
            var collabToken = ExtractBearerToken(collabCfg);
            var botToken = ExtractBearerToken(botCfg);

            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            Assert.Equal(HttpStatusCode.OK, await PostPingStatusAsync(http, collabCfg.Url!, collabToken, ct));
            Assert.Equal(HttpStatusCode.OK, await PostPingStatusAsync(http, botCfg.Url!, botToken, ct));

            var pidText = (await File.ReadAllTextAsync(pidFile, ct)).Trim();
            var adapterPid = int.Parse(pidText);

            // Trigger adapter process exit while its background child keeps stdout open.
            await File.WriteAllTextAsync(exitTrigger, "go", ct);
            var exitDeadline = Environment.TickCount64 + 5000;
            while (Environment.TickCount64 < exitDeadline)
            {
                try
                {
                    using var p = Process.GetProcessById(adapterPid);
                    if (p.HasExited) break;
                }
                catch (ArgumentException)
                {
                    break;
                }
                await Task.Delay(20, ct);
            }

            // Wait briefly for ProcessExited cleanup to revoke both credentials while stdout is still open.
            var collabStatus = HttpStatusCode.OK;
            var botStatus = HttpStatusCode.OK;
            var revokeDeadline = Environment.TickCount64 + 1500;
            while (Environment.TickCount64 < revokeDeadline)
            {
                collabStatus = await PostPingStatusAsync(http, collabCfg.Url!, collabToken, ct);
                botStatus = await PostPingStatusAsync(http, botCfg.Url!, botToken, ct);
                if (collabStatus == HttpStatusCode.Unauthorized && botStatus == HttpStatusCode.Unauthorized)
                {
                    break;
                }
                await Task.Delay(25, ct);
            }

            Assert.Equal(HttpStatusCode.Unauthorized, collabStatus);
            Assert.Equal(HttpStatusCode.Unauthorized, botStatus);
            Assert.Equal(0, Volatile.Read(ref closedCount));

            // Now let the child flush trailing output and close stdout; output drain and AcpClosedEvent must still work.
            await File.WriteAllTextAsync(pipeRelease, "release", ct);
            var closeDeadline = Environment.TickCount64 + 5000;
            while (Volatile.Read(ref closedCount) == 0 && Environment.TickCount64 < closeDeadline)
            {
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                await Task.Delay(20, ct);
            }
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            Assert.Equal(1, Volatile.Read(ref closedCount));
            Assert.Contains("trailing-after-exit", trailingTexts);
            Assert.True(Frames.Until(() => vm.State == AgentGuiState.Disconnected, milliseconds: 2000));
        }
        finally
        {
            try { File.WriteAllText(exitTrigger, "stop"); } catch { }
            try { File.WriteAllText(pipeRelease, "stop"); } catch { }
            if (vm is not null)
            {
                await vm.CloseAsync();
                vm.Dispose();
            }
            try { Directory.Delete(tmpDir, recursive: true); } catch (IOException) { }
        }
    }
}
