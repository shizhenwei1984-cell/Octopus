using Octopus.Core.Projects;
using Xunit;

namespace Octopus.Storage.Tests;

/// <summary>Branch workspaces of a local project that live on another computer (design/27).</summary>
public class DeviceWorkspaceStorageTests
{
    private static ProjectWorkspace DeviceWorkspace(string id, string hostId, string remoteWorkspaceId) => new()
    {
        Id = id,
        Name = "feat",
        Branch = "feat",
        Path = "/Users/other/.octopus/workspaces/app/feat",
        Device = new WorkspaceDeviceBinding { HostId = hostId, HostName = "Mini", RemoteProjectId = "rp", RemoteWorkspaceId = remoteWorkspaceId },
    };

    [Fact]
    public async Task Device_workspaces_and_repo_bindings_round_trip()
    {
        using var paths = new TempPaths();
        var store = new JsonProjectStore(paths);
        var project = new Project { Name = "app", Path = "/code/app" };
        project.Workspaces.Add(DeviceWorkspace("w1", "host-1", "rw1"));
        project.DeviceRepos.Add(new DeviceRepoBinding { HostId = "host-1", RemoteProjectId = "rp", RemotePath = "/Users/other/code/app", MatchedBy = "origin" });
        await store.SaveAsync(new ProjectsDocument { Projects = [project] }, TestContext.Current.CancellationToken);

        var loaded = (await store.LoadAsync(TestContext.Current.CancellationToken)).Projects.Single();
        var ws = Assert.Single(loaded.Workspaces);
        Assert.Equal("host-1", ws.Device?.HostId);
        Assert.Equal("rw1", ws.Device?.RemoteWorkspaceId);
        Assert.True(ws.IsOnOtherDevice());
        var repo = Assert.Single(loaded.DeviceRepos);
        Assert.Equal("origin", repo.MatchedBy);
    }

    [Fact]
    public void Normalize_drops_unreachable_device_workspaces_and_duplicate_repo_bindings()
    {
        var project = new Project { Name = "app", Path = "/code/app" };
        project.Workspaces.Add(DeviceWorkspace("ok", "host-1", "rw1"));
        project.Workspaces.Add(DeviceWorkspace("no-host", "", "rw2"));
        project.Workspaces.Add(DeviceWorkspace("no-remote", "host-1", ""));
        project.DeviceRepos.Add(new DeviceRepoBinding { HostId = "host-1", RemoteProjectId = "a" });
        project.DeviceRepos.Add(new DeviceRepoBinding { HostId = "host-1", RemoteProjectId = "b" });
        project.DeviceRepos.Add(new DeviceRepoBinding { HostId = "host-2", RemoteProjectId = "" });

        var normalized = ProjectsDocumentNormalizer.Normalize(new ProjectsDocument { Projects = [project] }).Projects.Single();

        Assert.Equal(["ok"], normalized.Workspaces.Select(w => w.Id));
        var repo = Assert.Single(normalized.DeviceRepos);
        Assert.Equal("a", repo.RemoteProjectId);
    }

    [Fact]
    public void Execution_target_prefers_the_device_of_the_workspace_over_the_project()
    {
        var project = new Project { Name = "app", Path = "/code/app" };
        var onDevice = DeviceWorkspace("w1", "host-1", "rw1");
        var local = new ProjectWorkspace { Id = "w2", Path = "/home/me/.octopus/workspaces/app/x" };
        project.Workspaces.AddRange([onDevice, local]);

        var device = ExecutionTargets.For(project, "w1");
        Assert.True(device.IsDeviceWorkspace);
        Assert.Equal("host-1", device.HostId);
        Assert.Equal("rw1", device.RemoteWorkspaceId);
        Assert.True(ExecutionTargets.For(project, "w2").IsLocal);
        Assert.True(ExecutionTargets.For(project, (string?)null).IsLocal);
        Assert.Same(onDevice, ExecutionTargets.FindDeviceWorkspace(project, "host-1", "rw1"));

        var remoteProject = new Project { Name = "r", Path = "/x", RemoteHost = "host-9", RemoteId = "p9" };
        var target = ExecutionTargets.For(remoteProject, (string?)null);
        Assert.True(target.IsRemote);
        Assert.False(target.IsDeviceWorkspace);
        Assert.Equal("host-9", target.HostId);
    }
}
