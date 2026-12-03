using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.Activity;
using Octopus.App.Composition;
using Octopus.App.Launcher;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.App.Shell.Keymap;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class CloudProviderSelectionTests
{
    private sealed class InMemoryProviderStore : IProviderStore
    {
        public ProvidersDocument Current { get; private set; } = new();
        public Exception? LastError => null;
        public event EventHandler? Changed;
        public void Load() { }
        public void Update(Action<ProvidersDocument> mutate)
        {
            mutate(Current);
            Current = JsonProviderStore.Normalize(Current);
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private sealed class MemorySecretStore : ISecretStore
    {
        private readonly Dictionary<string, string> _map = new(StringComparer.Ordinal);
        public bool IsAvailable => true;
        public Task<string?> GetAsync(string service, string account, CancellationToken cancellationToken = default) =>
            Task.FromResult(_map.TryGetValue($"{service}:{account}", out var v) ? v : null);
        public Task SetAsync(string service, string account, string secret, CancellationToken cancellationToken = default)
        {
            _map[$"{service}:{account}"] = secret;
            return Task.CompletedTask;
        }
        public Task DeleteAsync(string service, string account, CancellationToken cancellationToken = default)
        {
            _map.Remove($"{service}:{account}");
            return Task.CompletedTask;
        }
    }

    private sealed class NoSecretStore : ISecretStore
    {
        public bool IsAvailable => false;
        public Task<string?> GetAsync(string service, string account, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task SetAsync(string service, string account, string secret, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteAsync(string service, string account, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class TestPaths(string root) : IAppPaths
    {
        public string DataDirectory => Path.Combine(root, "data");
        public string CacheDirectory => Path.Combine(root, "cache");
    }

    private sealed class RecordingWorkspace : IHostWorkspace
    {
        public readonly List<CreateItemMessage> CreatedItems = [];
        private readonly List<ItemMessage> _items = [];

        public HostInfoMessage Info => new();
        public event Action? Changed { add { } remove { } }
        public event Action<ItemMessage>? ItemChanged { add { } remove { } }

        public Task<IReadOnlyList<ProjectMessage>> ListProjectsAsync() =>
            Task.FromResult<IReadOnlyList<ProjectMessage>>(
            [
                new ProjectMessage { Id = "p1", Name = "workspace", Path = "/home/octo/workspace" },
            ]);

        public Task<ProjectMessage> CreateProjectAsync(CreateProjectMessage request) => throw new NotSupportedException();
        public Task<IReadOnlyList<ItemMessage>> ListItemsAsync(string projectId) => Task.FromResult<IReadOnlyList<ItemMessage>>([.. _items]);

        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request)
        {
            CreatedItems.Add(request);
            var item = new ItemMessage
            {
                Id = "item-" + CreatedItems.Count,
                ProjectId = request.ProjectId,
                Kind = request.Kind,
                Title = "Claude Code",
                AgentId = request.AgentId,
            };
            _items.Add(item);
            return Task.FromResult(item);
        }

        public Task RemoveItemAsync(string itemId) => Task.CompletedTask;
        public Task RenameItemAsync(string itemId, string? title) => Task.CompletedTask;

        public Task<IReadOnlyList<AgentMessage>> ListAgentsAsync() =>
            Task.FromResult<IReadOnlyList<AgentMessage>>(
            [
                new AgentMessage { Id = "claude", Name = "Claude Code", IsDefault = true, SupportsAcp = true, DefaultSurface = ItemSurfaces.Gui },
            ]);

        public Task<ISessionAttachment> AttachAsync(string itemId, int columns, int rows, bool nativeSnapshot, bool claimSize, ISessionSink sink) => throw new NotSupportedException();
        public Task RestartAsync(string itemId) => Task.CompletedTask;
        public Task<string> ResolveAsync(string path) => Task.FromResult(path);
        public Task<IReadOnlyList<FileEntryMessage>> ListAsync(string directory) => Task.FromResult<IReadOnlyList<FileEntryMessage>>([]);
        public Task<bool> ExistsAsync(string path) => Task.FromResult(false);
        public Task<(byte[] Data, long Size)> ReadAsync(string path, long offset, int length) => throw new NotSupportedException();
        public Task WriteAsync(string path, string upload, byte[] data, bool last) => throw new NotSupportedException();
        public Task CreateFileAsync(string path) => throw new NotSupportedException();
        public Task CreateDirectoryAsync(string path) => throw new NotSupportedException();
        public Task RenameAsync(string path, string newPath) => throw new NotSupportedException();
        public Task DeleteAsync(string path, bool isDirectory) => throw new NotSupportedException();
        public Task<IDisposable> WatchAsync(string folder, Action changed) => throw new NotSupportedException();
        public Task<BrowseFolderResultMessage> BrowseFolderAsync(BrowseFolderMessage request) => throw new NotSupportedException();
        public Task<string> BrowseCreateDirectoryAsync(CreateBrowseFolderMessage request) => throw new NotSupportedException();
        public Task<string> GitAsync(string method, string arguments) => throw new NotSupportedException();
    }

    private static async Task<T> PumpUntilAsync<T>(Task<T> task, int timeoutMs = 8000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!task.IsCompleted && Environment.TickCount64 < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Assert.True(task.IsCompleted, "The operation did not finish in time.");
        return await task;
    }

    private static async Task UntilAsync(Func<bool> condition, string what, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition() && Environment.TickCount64 < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
        Assert.True(condition(), $"Timed out waiting for: {what}");
    }

    [AvaloniaFact]
    public async Task CloudHost_LauncherAndRemoteProjects_AllowCustomProvidersAndHostDefault()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "octopus-cloud-provider-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var providerService = new ModelProviderService(new InMemoryProviderStore(), new MemorySecretStore());
            await providerService.SaveAsync(new ModelProviderRecord
            {
                Id = "custom-anthropic",
                Name = "My Custom Claude",
                Protocol = ProviderProtocol.Anthropic,
                BaseUrl = "https://api.example.com",
                Enabled = true,
                AllowRemoteTunnel = true,
                Models = [new ManagedModelSpec { Id = "claude-sonnet-4-5", DisplayName = "Claude Sonnet 4.5", Enabled = true }],
            }, "sk-custom");
            await providerService.SaveAsync(new ModelProviderRecord
            {
                Id = CoWorkProviderIds.Anthropic,
                Name = "CoWork (Anthropic)",
                Protocol = ProviderProtocol.Anthropic,
                BaseUrl = "http://127.0.0.1:59493",
                Enabled = true,
                AllowRemoteTunnel = true,
                Models = [new ManagedModelSpec { Id = "claude-opus-4-5", DisplayName = "Claude Opus 4.5", Enabled = true }],
            });

            using var hostId = DeviceIdentity.Create();
            var hostWorkspace = new RecordingWorkspace();
            var hostPeers = new PairedPeerStore(Path.Combine(tempDir, "host-peers.json"));
            await using var hostService = new RemoteHostService(
                hostId,
                () => new DeviceDescription("Octopus Cloud", DeviceKind.Desktop),
                hostPeers,
                hostWorkspace,
                new HelloMessage
                {
                    AppVersion = "1.0",
                    Capabilities = [RemoteMethods.CapabilityWorkspace, RemoteMethods.CapabilityLlmTunnel],
                });

            var clientIdentityProvider = new RemoteIdentityProvider(new TestPaths(tempDir), new NoSecretStore());
            var clientIdentity = await PumpUntilAsync(clientIdentityProvider.GetAsync());
            hostPeers.Add(clientIdentity.PublicKey, new DeviceDescription("Laptop", DeviceKind.Desktop));

            using var runtime = new RemoteClientRuntime(
                clientIdentityProvider,
                AppHost.Get<ISettingsStore>(),
                providers: providerService)
            {
                Dial = (_, _) =>
                {
                    var (a, b) = InMemoryTransport.CreatePair();
                    _ = hostService.ServeAsync(b);
                    return Task.FromResult<IMessageTransport>(a);
                },
            };
            runtime.Hosts.Add(hostId.PublicKey, new DeviceDescription("Octopus Cloud", DeviceKind.Desktop), ["ws://cloud.test"]);
            await PumpUntilAsync(runtime.ConnectAsync(hostId.Id));
            await UntilAsync(() => runtime.AgentsOf(hostId.Id).Any(a => a.Id == "claude"), "cloud agent list arrives");

            var projects = AppHost.Get<IProjectService>();
            var cloudProject = projects.AddRemoteProject(hostId.Id, "p1", "/home/octo/workspace", "workspace");
            projects.SetCurrent(cloudProject.Id);

            // 1. Launcher offers host default ("") + custom tunnel provider + CoWork provider for the cloud host.
            var launcher = new LauncherViewModel(
                AppHost.Get<IAgentScanner>(),
                AppHost.Get<IAgentCatalog>(),
                AppHost.Get<ISettingsStore>(),
                AppHost.Get<IAgentCommandCompiler>(),
                AppHost.Get<IModelDiscovery>(),
                AppHost.Get<IItemOpener>(),
                AppHost.Get<ISettingsNavigator>(),
                AppHost.Get<IAppKeymap>(),
                projects,
                providers: providerService,
                remoteRuntime: runtime);

            await UntilAsync(() => launcher.Agents.Any(a => a.Id == "claude"), "launcher lists claude on cloud host");
            var claudeRow = Assert.Single(launcher.Agents, a => a.Id == "claude");
            claudeRow.ExpandCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            Assert.NotNull(launcher.Panel);
            var optionValues = launcher.Panel!.BackendOptions.Select(o => o.Value).ToList();
            Assert.Contains("", optionValues);
            Assert.Contains(AgentBackendRefs.Tunnel("custom-anthropic"), optionValues);
            Assert.Contains(AgentBackendRefs.Tunnel(CoWorkProviderIds.Anthropic), optionValues);

            // 2. DeviceBackendDefaults resolves custom non-CoWork providers too.
            var resolvedDefault = DeviceBackendDefaults.Resolve(
                "claude",
                cloudProject,
                providerService,
                AppHost.Get<IAgentCatalog>(),
                new AgentProfile(),
                hostSupportsTunnel: true);
            Assert.Equal(AgentBackendRefs.Tunnel("custom-anthropic"), resolvedDefault);

            // 3. RemoteProjects marks this host as a cloud host, yet allows launching with a custom provider
            //    as well as with no tunnel provider (host default).
            using var remoteProjects = new RemoteProjects(
                projects,
                runtime,
                AppHost.Get<IItemActivityService>(),
                providers: providerService,
                catalog: AppHost.Get<IAgentCatalog>(),
                settings: AppHost.Get<ISettingsStore>())
            {
                IsCloudHostCheck = id => string.Equals(id, hostId.Id, StringComparison.Ordinal),
            };

            await PumpUntilAsync(remoteProjects.CreateItemAsync(
                cloudProject,
                agentId: "claude",
                launch: new AgentLaunchOptions { BackendRef = AgentBackendRefs.Tunnel("custom-anthropic") }));
            Assert.Equal("My Custom Claude", hostWorkspace.CreatedItems[^1].TunnelProvider?.DisplayName);

            await PumpUntilAsync(remoteProjects.CreateItemAsync(
                cloudProject,
                agentId: "claude",
                launch: new AgentLaunchOptions { BackendRef = null }));
            Assert.Null(hostWorkspace.CreatedItems[^1].TunnelProvider);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch (IOException) { }
        }
    }
}
