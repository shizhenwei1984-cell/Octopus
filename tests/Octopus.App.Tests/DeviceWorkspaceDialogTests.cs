using Avalonia.Headless.XUnit;
using Octopus.App.Dialogs;
using Octopus.App.Services.Workspaces;
using Octopus.Core.Projects;
using Octopus.Git;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>The "run on" choice of the new branch workspace dialog (design/27 §6.1).</summary>
public class DeviceWorkspaceDialogTests
{
    private sealed class NoTasks : IGitHubTaskProvider
    {
        public Task<TaskProviderResult> ListIssuesAsync(string repositoryRoot, CancellationToken cancellationToken = default) => Task.FromResult(new TaskProviderResult(true, null, []));
        public Task<TaskProviderResult> ListPullRequestsAsync(string repositoryRoot, CancellationToken cancellationToken = default) => Task.FromResult(new TaskProviderResult(true, null, []));
    }

    private static CreateWorkspaceViewModel Dialog(Project project, IReadOnlyList<WorkspaceDeviceChoice> devices) => new(
        project,
        project.Path,
        [new GitBranch("main", IsRemote: false, IsCurrent: true, "abc1234", null, null)],
        [new GitWorktree(project.Path, "abc1234", "main", false, false, false, false, IsMain: true)],
        new NoTasks(),
        branch => "/home/u/.octopus/workspaces/app/" + branch,
        "/home/u",
        "Claude",
        pickFolder: () => Task.FromResult<string?>("/elsewhere"),
        devices: devices);

    [AvaloniaFact, FreshApp]
    public void Choosing_another_computer_puts_its_host_in_the_request_and_hides_local_only_options()
    {
        var project = new Project { Name = "app", Path = "/tmp/app" };
        var vm = Dialog(project, [new WorkspaceDeviceChoice("host-1", "Mini", true), new WorkspaceDeviceChoice("host-2", "Win", false)]);

        Assert.True(vm.HasDevices);
        Assert.Equal(3, vm.DeviceOptions.Count);
        Assert.False(vm.IsOnDevice);
        Assert.True(vm.CanChangeDirectory);

        vm.BranchName = "feat-x";
        vm.SelectedDevice = "host-1";
        Assert.True(vm.IsOnDevice);
        Assert.False(vm.CanChangeDirectory);
        Assert.False(vm.ShowSandboxSection);
        Assert.True(vm.HasDeviceHint);
        Assert.Contains("Mini", vm.PreviewPath);
        Assert.Contains("feat-x", vm.PreviewPath);

        var request = vm.BuildRequest();
        Assert.NotNull(request);
        Assert.Equal("host-1", request.DeviceHostId);
        Assert.Null(request.CustomBaseDirectory);

        vm.SelectedDevice = "";
        Assert.Null(vm.BuildRequest()!.DeviceHostId);
    }

    [AvaloniaFact, FreshApp]
    public void Projects_on_another_computer_offer_no_device_choice()
    {
        var project = new Project { Name = "app", Path = "/tmp/app", RemoteHost = "host-9", RemoteId = "p" };
        var vm = Dialog(project, [new WorkspaceDeviceChoice("host-1", "Mini", true)]);
        Assert.False(vm.HasDevices);
        Assert.Single(vm.DeviceOptions);
    }

    [Theory]
    [InlineData("Mac mini", "mac-mini")]
    [InlineData("李雷的 MacBook", "李雷的-macbook")]
    [InlineData("  ~~  ", "device")]
    public void A_fetched_back_branch_is_named_after_the_device(string name, string slug) =>
        Assert.Equal(slug, Octopus.App.Remote.DeviceWorkspaces.Slug(name));
}
