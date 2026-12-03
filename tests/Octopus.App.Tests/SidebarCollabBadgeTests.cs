using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Sidebar;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// The sidebar's collab badges follow delegations between sessions, and the walk that refreshes them leaves the rows it
/// did not change alone: every collab event used to re-raise all child properties on every row of the sidebar.
/// </summary>
public sealed class SidebarCollabBadgeTests
{
    private sealed class Bridge(string itemId, string agentId, string title, string cwd) : ICollabSessionBridge
    {
        public string ItemId => itemId;
        public string AgentId => agentId;
        public string DisplayTitle => title;
        public string WorkingDirectory => cwd;
        public bool IsBusy { get; set; }
        public bool IsConnected { get; set; } = true;
        public string? CurrentStatusDetail { get; set; }

        public Task<bool> DeliverCollabPromptAsync(string promptText, string? threadId = null, string? taskId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public string ReadRecentSummary(int maxTurns = 5) => "";
    }

    [AvaloniaFact, FreshApp]
    public async Task A_delegation_reaches_the_peer_badges_and_leaves_uninvolved_rows_unnotified()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-sidebar-collab-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var lead = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Lead", Surface = AgentSurface.Gui };
        projects.AddItem(project, lead);
        var worker = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Worker", Surface = AgentSurface.Gui };
        projects.AddItem(project, worker, activate: false);
        var bystander = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Bystander", Surface = AgentSurface.Gui };
        projects.AddItem(project, bystander, activate: false);
        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        coordinator.Server.Start();
        coordinator.RegisterGuiSession(new Bridge(lead.Id, "claude", lead.Title, dir));
        coordinator.RegisterGuiSession(new Bridge(worker.Id, "codex", worker.Title, dir));
        var panel = AppHost.Get<ProjectPanelViewModel>();
        Dispatcher.UIThread.RunJobs();
        ItemRowViewModel Row(string id) => panel.Items.Select(r => r.FindRecursive(id)).Single(r => r is not null)!;
        var quiet = Row(bystander.Id);
        var notified = new List<string?>();
        quiet.PropertyChanged += (_, e) => notified.Add(e.PropertyName);

        var res = await coordinator.CallToolAsync(lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = worker.Id,
            ["title"] = "Review",
            ["goal"] = "Review the order pipeline and report concrete findings.",
        }, ct);
        Assert.Null(res["isError"]);
        for (var i = 0; i < 200 && (Row(lead.Id).ActivePeerThreadCount == 0 || Row(worker.Id).ActivePeerThreadCount == 0); i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10, ct);
        }
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(1, Row(lead.Id).ActivePeerThreadCount);
        Assert.Equal(1, Row(worker.Id).ActivePeerThreadCount);
        Assert.Same(quiet, Row(bystander.Id));
        Assert.Equal(0, quiet.ActivePeerThreadCount);
        Assert.Empty(notified);
    }
}
