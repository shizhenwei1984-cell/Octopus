using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.App.Collab;
using Octopus.App.Collab.Tools;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Remote.Protocol;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>@ another computer's agent and delegate_task(device=…) (design/27 §7).</summary>
public class CollabDeviceDelegationTests
{
    private sealed class TestPaths(string root) : Octopus.Platform.IAppPaths
    {
        public string DataDirectory { get; } = root;
        public string CacheDirectory { get; } = root;
    }

    private sealed class FakeDeviceHost : ICollabRemoteHost
    {
        public List<CreateItemMessage> Created { get; } = [];
        public bool SupportsAcpGui => true;
        public Task Completion { get; } = new TaskCompletionSource().Task;
        public event Action<AcpUpdateMessage>? AcpUpdated { add { } remove { } }

        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request, CancellationToken ct)
        {
            Created.Add(request);
            return Task.FromResult(new ItemMessage { Id = "host-item-1", Kind = ItemKinds.Agent, AgentId = request.AgentId, Title = request.Title ?? "", Surface = ItemSurfaces.Gui });
        }

        public Task<AcpSnapshotMessage> AttachConversationAsync(string itemId, CancellationToken ct) => Task.FromResult(new AcpSnapshotMessage());
        public Task DetachConversationAsync(string itemId, CancellationToken ct) => Task.CompletedTask;
        public Task SendPromptAsync(string itemId, string text, CancellationToken ct) => Task.CompletedTask;
        public Task CancelTurnAsync(string itemId, CancellationToken ct) => Task.CompletedTask;
        public Task CancelTurnAsync(string itemId, string? collabThreadId, string? collabTaskId, string? collabDeliveryId, CancellationToken ct) => Task.CompletedTask;
        public Task RespondAsync(AcpRespondMessage answer, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FakeDevices(FakeDeviceHost host, bool online) : ICollabRemoteHosts
    {
        public List<(string Branch, string BaseDirectory)> Prepared { get; } = [];

        public Task<ICollabRemoteHost> ConnectAsync(string hostId, CancellationToken ct) => Task.FromResult<ICollabRemoteHost>(host);
        public string HostName(string hostId) => "Mini";
        public void RequestSync(string hostId) { }

        public IReadOnlyList<CollabDeviceInfo> ListDevices() =>
            [new CollabDeviceInfo("host-1", "Mini", online, [new CollabDeviceAgentInfo("codex", "Codex", true), new CollabDeviceAgentInfo("claude", "Claude Code", false)])];

        public Task<CollabDeviceWorkspace> PrepareDeviceWorkspaceAsync(Project project, string hostId, string agentId, string branch, string baseDirectory, CancellationToken ct)
        {
            Prepared.Add((branch, baseDirectory));
            var workspace = new ProjectWorkspace
            {
                Name = branch,
                Branch = branch,
                Path = "/Users/mini/.octopus/workspaces/app/" + branch.Replace('/', '-'),
                InitialHead = "abcdef1234567890",
                Device = new WorkspaceDeviceBinding { HostId = hostId, HostName = "Mini", RemoteProjectId = "rp-1", RemoteWorkspaceId = "rw-1" },
            };
            project.Workspaces.Add(workspace);
            return Task.FromResult(new CollabDeviceWorkspace(workspace, "abcdef1234567890", null, null));
        }
    }

    private static JsonObject Body(JsonObject result) => JsonNode.Parse((string)result["content"]![0]!["text"]!)!.AsObject();

    private static (CollabCoordinator Coordinator, IProjectService Projects, Project Project, ProjectItem Caller) Setup(ICollabRemoteHosts devices)
    {
        var projects = new ProjectService(new InMemoryProjectStore(), AppHost.Get<PathComparer>());
        var project = projects.AddProject(Directory.CreateTempSubdirectory("octopus-device-collab-").FullName);
        var caller = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Lead", Surface = AgentSurface.Gui };
        projects.AddItem(project, caller);
        projects.SetCurrent(project.Id);
        var coordinator = new CollabCoordinator(
            projects,
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            remoteHostsFactory: () => devices,
            store: new CollabStateStore(new TestPaths(Directory.CreateTempSubdirectory("octopus-device-collab-state-").FullName)));
        return (coordinator, projects, project, caller);
    }

    private static void SetMentionable(bool on) => AppHost.Get<ISettingsStore>().Update(s =>
    {
        s.Agents.Collab.Enabled = true;
        s.Agents.Collab.Devices ??= [];
        if (on) s.Agents.Collab.Devices["host-1"] = new CollabDeviceOptions { Mentionable = true };
        else s.Agents.Collab.Devices.Remove("host-1");
    });

    [AvaloniaFact, FreshApp]
    public async Task A_device_is_offered_only_when_its_switch_is_on()
    {
        var ct = TestContext.Current.CancellationToken;
        var (coordinator, _, _, caller) = Setup(new FakeDevices(new FakeDeviceHost(), online: true));
        using var _ = coordinator;
        try
        {
            SetMentionable(false);
            Assert.Empty(coordinator.ListDevices());
            Assert.Null(Body(await coordinator.CallToolAsync(caller.Id, "list_peers", new JsonObject(), ct))["devices"]);
            var refused = await coordinator.CallToolAsync(caller.Id, "delegate_task", new JsonObject
            {
                ["target"] = "codex",
                ["goal"] = "Fix it.",
                ["device"] = "host-1",
            }, ct);
            Assert.True(refused["isError"]?.GetValue<bool>());

            SetMentionable(true);
            var device = Assert.Single(coordinator.ListDevices());
            Assert.Equal("host-1", device.DeviceId);
            var listed = Body(await coordinator.CallToolAsync(caller.Id, "list_peers", new JsonObject(), ct))["devices"]!.AsArray();
            Assert.Equal("host-1", listed[0]!["device_id"]!.GetValue<string>());
            Assert.Equal(2, listed[0]!["agents"]!.AsArray().Count);

            // The mention tells the caller exactly how to delegate.
            var block = coordinator.FormatMentionContextBlock(caller.Id,
                [new CollabMentionReference(CollabMentionKinds.DeviceAgent, CollabMentionKinds.DeviceAgentTarget("host-1", "codex"), "@Mini/Codex", "codex")]);
            Assert.Contains("<device-agent", block, StringComparison.Ordinal);
            Assert.Contains("device_id=\"host-1\"", block, StringComparison.Ordinal);
            Assert.Contains("delegate_task(target=<agent>, device=<device_id>", block, StringComparison.Ordinal);
        }
        finally
        {
            SetMentionable(false);
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Delegating_to_a_device_starts_its_agent_in_a_new_branch_workspace_there()
    {
        var ct = TestContext.Current.CancellationToken;
        var host = new FakeDeviceHost();
        var devices = new FakeDevices(host, online: true);
        var (coordinator, projects, project, caller) = Setup(devices);
        using var _ = coordinator;
        try
        {
            SetMentionable(true);
            var unknown = await coordinator.CallToolAsync(caller.Id, "delegate_task", new JsonObject
            {
                ["target"] = "gemini",
                ["goal"] = "Fix it.",
                ["device"] = "host-1",
            }, ct);
            Assert.True(unknown["isError"]?.GetValue<bool>());
            var readOnly = await coordinator.CallToolAsync(caller.Id, "delegate_task", new JsonObject
            {
                ["target"] = "codex",
                ["goal"] = "Fix it.",
                ["device"] = "host-1",
                ["isolation"] = "read_only",
            }, ct);
            Assert.True(readOnly["isError"]?.GetValue<bool>());
            Assert.Empty(devices.Prepared);

            var result = Body(await coordinator.CallToolAsync(caller.Id, "delegate_task", new JsonObject
            {
                ["target"] = "codex",
                ["goal"] = "Fix the flaky test.",
                ["device"] = "host-1",
            }, ct));

            var (branch, baseDirectory) = Assert.Single(devices.Prepared);
            Assert.StartsWith("collab/codex-", branch, StringComparison.Ordinal);
            Assert.Equal(project.Path, baseDirectory);
            var request = Assert.Single(host.Created);
            Assert.Equal("rp-1", request.ProjectId);
            Assert.Equal("rw-1", request.WorkspaceId);
            Assert.Equal("codex", request.AgentId);
            Assert.Contains(branch, request.Prompt, StringComparison.Ordinal);

            Assert.Equal("worktree", result["isolation"]!.GetValue<string>());
            Assert.Equal(branch, result["worktree_branch"]!.GetValue<string>());
            Assert.Equal("host-1", result["device_id"]!.GetValue<string>());

            var mirror = projects.FindItem("host-item-1");
            Assert.NotNull(mirror);
            Assert.Equal(caller.Id, mirror.ParentItemId);
            var workspace = project.Workspaces.Single(w => w.IsOnOtherDevice());
            Assert.Equal(workspace.Id, mirror.WorkspaceId);
            var task = Assert.Single(coordinator.GetTasksForItem(caller.Id));
            Assert.Equal(CollabIsolationMode.Worktree, task.Isolation);
            Assert.Equal(branch, task.WorktreeBranch);
            Assert.Null(task.WorktreePath);
        }
        finally
        {
            SetMentionable(false);
        }
    }
}
