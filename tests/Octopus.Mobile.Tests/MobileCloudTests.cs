using System.Collections.ObjectModel;
using Avalonia.Headless.XUnit;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;
using Octopus.Remote.Tests;
using Octopus.Terminal;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// End-to-end tests proving a mobile-only user can operate entirely via Octopus Cloud:
/// one-tap free Cloud provisioning when no desktop exists, zero-config account trust connection to a
/// <c>kind=cloud</c> host, tap-to-wake on hibernated Cloud hosts, and full Cloud workspace access.
/// </summary>
public sealed class MobileCloudTests
{
    [AvaloniaFact]
    public async Task MobileOnlyUser_CanProvisionWakeAndOpenCloudWorkspaceWithoutDesktop()
    {
        var workspace = new FakeCloudWorkspace();
        var account = new FakeSignedInAccount();
        var navigator = new RecordingNavigator();

        using var vm = new HostsViewModel(workspace, account, navigator);

        // 1. Mobile-only user starts with 0 hosts and Cloud enabled -> sees the Free Cloud provision card.
        Assert.True(vm.IsEmpty);
        Assert.True(vm.ShowCloudProvisionCard);
        Assert.False(vm.HasCloudMachine);

        // 2. Tap "Start Free Cloud" -> provisions machine and transitions into hibernated/ready host row.
        await vm.ProvisionCloudCommand.ExecuteAsync(null);
        Assert.Equal(1, workspace.ProvisionCount);
        Assert.True(vm.HasCloudMachine);
        Assert.False(vm.ShowCloudProvisionCard);

        // 3. Simulate cloud machine hibernated -> appears in Offline list, NOT dimmed, tappable with Wake action!
        workspace.SetCloudHibernated();
        Assert.True(vm.HasOffline);
        var cloudRow = Assert.Single(vm.Offline);
        Assert.True(cloudRow.IsCloud);
        Assert.True(cloudRow.IsCloudHibernated);
        Assert.True(cloudRow.CanOpen);
        Assert.False(cloudRow.IsDimmed);
        Assert.True(cloudRow.IsPairAction);

        // 4. Tap the hibernated Cloud row -> triggers WakeCloudAsync and automatically navigates to HostPage!
        cloudRow.OpenCommand.Execute(null);
        Assert.True(Phone.Until(() => navigator.OpenedHost is not null), "tapping hibernated cloud host wakes and opens it");
        Assert.Equal(1, workspace.WakeCount);
        Assert.Equal("cloud-dev-1", navigator.OpenedHost!.Id);
        Assert.True(navigator.OpenedHost.IsOnline);
        Assert.True(navigator.OpenedHost.IsPaired);
        Assert.True(vm.HasOnline);
        Assert.Equal("Octopus Cloud", vm.ActiveWorkspaceHostName);

        // 5. Me tab Cloud card can hibernate the running Cloud computer cleanly.
        Assert.True(vm.CanStopCloud);
        await vm.StopCloudCommand.ExecuteAsync(null);
        Assert.Equal(1, workspace.StopCount);
        Assert.True(vm.IsCloudHibernated);
        Assert.True(vm.CanStartCloud);
    }

    [AvaloniaFact]
    public async Task RealPhone_AutoTrustsAndConnectsKindCloudHostOverRelayWithoutPairing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var relay = new FakeRelay();
        using var phone = new RealPhone(relay);

        // Sign in the phone to account "ada".
        var challenge = await phone.Remote.Account.BeginSignInAsync(relay.Url, ct);
        Assert.True(relay.Approve(challenge.UserCode, "ada"));
        Assert.Equal(SignInOutcome.SignedIn, await challenge.Completion);

        // Start a headless cloud host enrolled as kind="cloud" with AutoTrustPeer matching same-account devices.
        using var cloudId = DeviceIdentity.Create();
        var enrollToken = relay.IssueCloudEnrollToken("ada", "Ada Cloud");
        var cloudTokens = await RelayAccountClient.EnrollCloudAsync(new Uri(relay.Url), enrollToken, cloudId, "Ada Cloud", ct);

        var cloudEndpoint = new RelayEndpoint(new Uri(relay.Url), cloudTokens.AccessToken);
        var cloudWorkspace = new FakeHostWorkspace();
        cloudWorkspace.AddProject("workspace", "/home/octo/workspace");
        await using var cloudService = new RemoteHostService(
            cloudId,
            () => new DeviceDescription("Ada Cloud", DeviceKind.Desktop),
            new PairedPeerStore(null),
            cloudWorkspace,
            new HelloMessage
            {
                AppVersion = "1.0",
                Capabilities = [RemoteMethods.CapabilityWorkspace, RemoteMethods.CapabilityBrowse, RemoteMethods.CapabilityFiles, RemoteMethods.CapabilityGit],
            })
        {
            AutoTrustPeer = async (peerKey, _, token) =>
            {
                var devices = await RelayAccountClient.ListDevicesAsync(cloudEndpoint, token);
                return devices.Any(d => !d.Current && !string.IsNullOrWhiteSpace(d.PublicKey) && Convert.FromBase64String(d.PublicKey).SequenceEqual(peerKey.Bytes));
            },
        };
        await using var cloudLink = new RelayHostLink(
            cloudEndpoint,
            cloudId,
            () => "Ada Cloud",
            transport => cloudService.ServeAsync(transport));
        cloudLink.Start();
        Assert.True(Phone.Until(() => cloudLink.State == RelayLinkState.Online), "cloud host registers at relay");

        // Refresh the phone: kind="cloud" MUST appear in Hosts (NOT OtherDevices), auto-trust connect via PairedVia.Account,
        // and load its default "workspace" project without any password or 6-digit pairing!
        await phone.Remote.Workspace.RefreshAsync();
        Assert.True(
            Phone.Until(() => phone.Remote.Workspace.Hosts.Any(h => h.Id == cloudId.Id && h.IsCloud && h.IsPaired && h.IsOnline && h.Projects.Any(p => p.Name == "workspace")), 8000),
            "phone auto-discovers, zero-config trusts, connects, and loads workspace project from kind=cloud host");

        Assert.DoesNotContain(phone.Remote.Workspace.OtherDevices, d => d.Id == cloudId.Id);
        var remembered = phone.Remote.Connections.Hosts.Find(cloudId.Id);
        Assert.NotNull(remembered);
        Assert.Equal(PairedVia.Account, remembered!.Via);
    }

    [AvaloniaFact]
    public async Task CloudHost_NewSession_AllowsLaunchingWithoutCoWorkOrWithCoWorkToggledOff()
    {
        var workspace = new FakeCloudWorkspace();
        var cloudHost = new RemoteHost("cloud-dev-1", "Octopus Cloud", HostLink.Relay, isPaired: true)
        {
            IsCloud = true,
            CloudMachineId = "cm_1",
            CloudState = "running",
        };
        var claude = new AgentOption("claude", "Claude Code", "claude", "anthropic", ["host-sonnet"], ["high"]);
        cloudHost.Agents = [claude];
        var project = new RemoteProject(cloudHost, "p1", "workspace", "/home/octo/workspace");
        cloudHost.Projects.Add(project);

        // 1. When CoWork is not bound, CloudProviderRow is hidden and starting a session succeeds.
        workspace.CloudCoWorkProvider = null;
        using var vmWithoutCoWork = new NewSessionViewModel(cloudHost, workspace, _ => { });
        vmWithoutCoWork.Open(project);
        Assert.True(Phone.Until(() => vmWithoutCoWork.IsOpen), "new session sheet opens");
        Assert.False(vmWithoutCoWork.ShowCloudProvider);
        Assert.Equal(["host-sonnet"], vmWithoutCoWork.Models);

        await vmWithoutCoWork.CreateCommand.ExecuteAsync(null);
        Assert.Null(vmWithoutCoWork.ErrorText);
        Assert.NotNull(workspace.LastCreatedRequest);
        Assert.Equal("claude", workspace.LastCreatedRequest!.AgentId);

        // 2. When CoWork is available, user can toggle it off to fall back to the cloud host's own provider & models.
        workspace.CloudCoWorkProvider = new MobileCloudProviderOption(
            "cowork-anthropic",
            "CoWork (Anthropic)",
            "anthropic",
            "ANTHROPIC_AUTH_TOKEN",
            [new MobileCloudModelOption("cowork-opus", "CoWork Opus")]);
        using var vmWithCoWork = new NewSessionViewModel(cloudHost, workspace, _ => { });
        vmWithCoWork.Open(project);
        Assert.True(Phone.Until(() => vmWithCoWork.ShowCloudProvider), "CoWork option appears when bound");
        Assert.Equal(["CoWork Opus"], vmWithCoWork.Models);

        vmWithCoWork.UseCloudCoWork = false;
        Assert.Equal(["host-sonnet"], vmWithCoWork.Models);

        await vmWithCoWork.CreateCommand.ExecuteAsync(null);
        Assert.Null(vmWithCoWork.ErrorText);
        Assert.Equal(false, workspace.LastCreatedRequest?.UseCoWorkProvider);
    }

    private sealed class FakeSignedInAccount : IAccountSession
    {
        public bool IsSignedIn => true;
        public bool IsLocalOnly => false;
        public string? Name => "Ada";
        public string? OfficialServer => "https://octoterm.si";
        public string Server => "";
        public bool SignInEnded => false;
        public event EventHandler? Changed { add { } remove { } }
        public Task<SignInChallenge> BeginSignInAsync(string server, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void SignOut() { }
        public void UseLocalOnly() { }
        public void LeaveLocalOnly() { }
    }

    private sealed class FakeCloudWorkspace : IRemoteWorkspace
    {
        private MobileCloudMachine? _machine;
        private RemoteHost? _cloudHost;

        public ObservableCollection<RemoteHost> Hosts { get; } = [];
        public ObservableCollection<AccountDevice> OtherDevices { get; } = [];
        public bool MirrorsTerminals => true;
        public bool IsCloudEnabled => true;
        public MobileCloudMachine? CloudMachine => _machine;
        public event Action? CloudChanged;

        public int ProvisionCount { get; private set; }
        public int WakeCount { get; private set; }
        public int StopCount { get; private set; }
        public MobileCloudProviderOption? CloudCoWorkProvider { get; set; }
        public NewSessionRequest? LastCreatedRequest { get; private set; }

        public Task<MobileCloudMachine?> ProvisionCloudAsync(string? name = null, CancellationToken cancellationToken = default)
        {
            ProvisionCount++;
            _machine = MakeMachine("provisioning", "waiting_host", deviceId: null, online: false);
            CloudChanged?.Invoke();
            return Task.FromResult<MobileCloudMachine?>(_machine);
        }

        public void SetCloudHibernated()
        {
            _machine = MakeMachine("hibernated", "hibernated", deviceId: "cloud-dev-1", online: false);
            if (_cloudHost is null)
            {
                _cloudHost = new RemoteHost("cloud-dev-1", "Octopus Cloud", HostLink.Offline, isPaired: true)
                {
                    IsCloud = true,
                    CloudMachineId = "cm_1",
                    CloudState = "hibernated",
                    CloudStage = "hibernated",
                };
                Hosts.Add(_cloudHost);
            }
            else
            {
                _cloudHost.Link = HostLink.Offline;
                _cloudHost.CloudState = "hibernated";
                _cloudHost.CloudStage = "hibernated";
            }
            CloudChanged?.Invoke();
        }

        public Task<RemoteHost?> WakeCloudAsync(RemoteHost? host = null, CancellationToken cancellationToken = default)
        {
            WakeCount++;
            _machine = MakeMachine("running", "ready", deviceId: "cloud-dev-1", online: true);
            if (_cloudHost is null)
            {
                _cloudHost = new RemoteHost("cloud-dev-1", "Octopus Cloud", HostLink.Relay, isPaired: true);
                Hosts.Add(_cloudHost);
            }
            _cloudHost.IsCloud = true;
            _cloudHost.CloudMachineId = "cm_1";
            _cloudHost.CloudState = "running";
            _cloudHost.CloudStage = "ready";
            _cloudHost.IsPaired = true;
            _cloudHost.Link = HostLink.Relay;
            CloudChanged?.Invoke();
            return Task.FromResult<RemoteHost?>(_cloudHost);
        }

        public Task StopCloudAsync(string machineId, CancellationToken cancellationToken = default)
        {
            StopCount++;
            SetCloudHibernated();
            return Task.CompletedTask;
        }

        public Task<MobileCloudProviderOption?> GetCloudCoWorkProviderAsync(RemoteHost host, string agentId, CancellationToken cancellationToken = default) =>
            Task.FromResult(host.IsCloud ? CloudCoWorkProvider : null);
        public Task<RemoteHost?> ConnectCloudHostAsync(RemoteHost host, CancellationToken cancellationToken = default) => WakeCloudAsync(host, cancellationToken);
        public Task<AccessOutcome> AccessWithPasswordAsync(RemoteHost host, string password, CancellationToken cancellationToken = default) => Task.FromResult(AccessOutcome.Granted);
        public Task<RemoteSession> CreateSessionAsync(RemoteProject project, NewSessionRequest request, CancellationToken cancellationToken = default)
        {
            LastCreatedRequest = request;
            return Task.FromResult(new RemoteSession(project, "s1", request.AgentId is not null ? SessionKind.Agent : SessionKind.Terminal, "Claude Code")
            {
                AgentId = request.AgentId,
            });
        }
        public ITerminalConnectionFactory OpenTerminal(RemoteSession session) => throw new NotSupportedException();
        public Task ClaimSizeAsync(RemoteSession session, int columns, int rows) => Task.CompletedTask;
        public Task ReleaseSizeAsync(RemoteSession session) => Task.CompletedTask;
        public PairingAttempt BeginPairing(RemoteHost host) => throw new NotSupportedException();
        public PairingAttempt AddHost(string target) => throw new NotSupportedException();
        public Task RefreshAsync() => Task.CompletedTask;

        private static MobileCloudMachine MakeMachine(string state, string stage, string? deviceId, bool online) =>
            new("cm_1", "Octopus Cloud", deviceId, state, stage, online, false, 2000, 4096, 20, 100, 1024, 100L * 1024 * 1024 * 1024, 2048, 20L * 1024 * 1024 * 1024, null);
    }

    private sealed class RecordingNavigator : INavigator
    {
        public RemoteHost? OpenedHost { get; private set; }
        public void ShowHost(RemoteHost host) => OpenedHost = host;
        public void ShowSession(RemoteSession session) { }
        public void ShowConversation(RemoteSession session) { }
        public void ShowSessionDetails(RemoteSession session) { }
        public void ShowFolderPicker(RemoteHost host, Action<RemoteProject>? created = null) { }
        public void ShowFiles(RemoteProject project, string? folder = null) { }
        public void ShowFile(RemoteProject project, string path, string? location = null) { }
        public void ShowChanges(RemoteProject project, string? workspacePath = null) { }
        public void ShowDiff(RemoteProject project, string? workspacePath, RemoteChange change) { }
        public void ShowPairing(RemoteHost host) { }
        public void ShowAccessPassword(RemoteHost host) { }
        public void ShowPairing(string hostName, PairingAttempt attempt) { }
        public void ShowAddHost() { }
        public void ShowSignIn() { }
        public void ShowCustomServer() { }
        public void ShowFirst() { }
        public void Back() { }
    }
}
