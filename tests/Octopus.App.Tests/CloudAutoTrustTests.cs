using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.App.Composition;
using Octopus.App.Remote;
using Octopus.App.Sidebar;
using Octopus.Platform;
using Octopus.Remote.Client;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Octopus.Storage;
using TKCode.Arc.Icons.Lucide;
using Xunit;

namespace Octopus.App.Tests;

public sealed class CloudAutoTrustTests
{
    private static readonly HelloMessage ClientHello = new()
    {
        AppVersion = "test",
        Capabilities = [RemoteMethods.CapabilityWorkspace],
    };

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

    [AvaloniaFact]
    public async Task AutoTrustPeerAdmitsSameAccountDeviceAndRejectsUntrustedOnes()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-autotrust-");
        try
        {
            using var hostId = DeviceIdentity.Create();
            using var trustedClientId = DeviceIdentity.Create();
            using var strangerClientId = DeviceIdentity.Create();

            var paired = new PairedPeerStore(Path.Combine(tempDir.FullName, "devices.json"));
            await using var host = new RemoteHostService(
                hostId,
                () => new DeviceDescription("Cloud Box", DeviceKind.Desktop),
                paired,
                AppHost.Get<HostWorkspace>(),
                RemoteHostRuntime.Hello)
            {
                AutoTrustPeer = (key, _, _) => Task.FromResult(key.Equals(trustedClientId.PublicKey)),
            };

            // 1. Trusted same-account peer connects without pre-pairing or password.
            var (clientEnd, hostEnd) = InMemoryTransport.CreatePair();
            var serveTrusted = host.ServeAsync(hostEnd);
            await using (var client = await PumpUntilAsync(RemoteHostClient.ConnectAsync(
                clientEnd,
                trustedClientId,
                new DeviceDescription("My Mac", DeviceKind.Desktop),
                PeerExpectation.Paired(hostId.PublicKey),
                ClientHello)))
            {
                Assert.NotNull(client.HostHello);
                Assert.NotNull(client.Info);
            }
            await PumpUntilAsync(serveTrusted.ContinueWith(_ => true, TaskScheduler.Default));
            Assert.NotNull(paired.Find(trustedClientId.PublicKey));
            Assert.Equal(PairedVia.Account, paired.Find(trustedClientId.PublicKey)!.Via);

            // 2. Stranger peer is rejected by AutoTrustPeer.
            var (strangerEnd, hostEnd2) = InMemoryTransport.CreatePair();
            var serveStranger = host.ServeAsync(hostEnd2);
            await Assert.ThrowsAnyAsync<Exception>(() => PumpUntilAsync(RemoteHostClient.ConnectAsync(
                strangerEnd,
                strangerClientId,
                new DeviceDescription("Stranger", DeviceKind.Desktop),
                PeerExpectation.Paired(hostId.PublicKey),
                ClientHello)));
            await PumpUntilAsync(serveStranger.ContinueWith(_ => true, TaskScheduler.Default));
            Assert.Null(paired.Find(strangerClientId.PublicKey));
        }
        finally
        {
            try { Directory.Delete(tempDir.FullName, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task CloudAutoStart_ProvisionsOrWakesOnLoginByDefault_AndRespectsSetting()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-autostart-");
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        var createCount = 0;
        var startCount = 0;
        var mode = "empty"; // "empty" -> "hibernated"

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync().WaitAsync(cts.Token); }
                catch { break; }

                var path = ctx.Request.Url!.AbsolutePath;
                if (path == "/v1/auth/cloud-enroll" && ctx.Request.HttpMethod == "POST")
                {
                    await WriteJsonAsync(ctx.Response, """{"accessToken":"acc-1","refreshToken":"ref-1","expiresIn":3600,"account":{"id":"acc_u1","name":"Ada","email":"ada@example.com"}}""");
                }
                else if (path == "/v1/cloud/machines" && ctx.Request.HttpMethod == "GET")
                {
                    var body = mode == "empty"
                        ? """{"enabled":true,"machines":[]}"""
                        : """{"enabled":true,"machines":[{"id":"cm_1","name":"Cloud","planId":"free","previewSlug":"abc1234567","state":"hibernated","stage":"hibernated","online":false,"throttled":false,"agentBusy":false,"imageVersion":"img:1","plan":{"id":"free","name":"Free","cpuMilli":2000,"memoryMb":4096,"diskGb":20,"trafficGb":100,"idleMinutes":30,"publicPreview":false,"pool":"free","priceCents":0,"currency":"USD","period":"month","maxMachines":1,"available":true},"usage":{"period":"2026-11","rxBytes":0,"txBytes":0,"totalTrafficBytes":0,"trafficLimitBytes":107374182400,"cpuSeconds":0,"diskPeakBytes":0,"diskLimitBytes":21474836480,"updatedAt":"2026-11-27T00:00:00Z"},"createdAt":"2026-11-27T00:00:00Z","updatedAt":"2026-11-27T00:00:00Z"}]}""";
                    await WriteJsonAsync(ctx.Response, body);
                }
                else if (path == "/v1/cloud/machines" && ctx.Request.HttpMethod == "POST")
                {
                    Interlocked.Increment(ref createCount);
                    ctx.Response.StatusCode = 202;
                    await WriteJsonAsync(ctx.Response, """{"machine":{"id":"cm_1","name":"Cloud","planId":"free","previewSlug":"abc1234567","state":"provisioning","stage":"waiting_host","online":false,"throttled":false,"agentBusy":false,"imageVersion":"img:1","plan":{"id":"free","name":"Free","cpuMilli":2000,"memoryMb":4096,"diskGb":20,"trafficGb":100,"idleMinutes":30,"publicPreview":false,"pool":"free","priceCents":0,"currency":"USD","period":"month","maxMachines":1,"available":true},"usage":{"period":"2026-11","rxBytes":0,"txBytes":0,"totalTrafficBytes":0,"trafficLimitBytes":107374182400,"cpuSeconds":0,"diskPeakBytes":0,"diskLimitBytes":21474836480,"updatedAt":"2026-11-27T00:00:00Z"},"createdAt":"2026-11-27T00:00:00Z","updatedAt":"2026-11-27T00:00:00Z"}}""");
                }
                else if (path == "/v1/cloud/machines/cm_1/start" && ctx.Request.HttpMethod == "POST")
                {
                    Interlocked.Increment(ref startCount);
                    ctx.Response.StatusCode = 202;
                    await WriteJsonAsync(ctx.Response, """{"machine":{"id":"cm_1","name":"Cloud","planId":"free","previewSlug":"abc1234567","state":"starting","stage":"waiting_host","online":false,"throttled":false,"agentBusy":false,"imageVersion":"img:1","plan":{"id":"free","name":"Free","cpuMilli":2000,"memoryMb":4096,"diskGb":20,"trafficGb":100,"idleMinutes":30,"publicPreview":false,"pool":"free","priceCents":0,"currency":"USD","period":"month","maxMachines":1,"available":true},"usage":{"period":"2026-11","rxBytes":0,"txBytes":0,"totalTrafficBytes":0,"trafficLimitBytes":107374182400,"cpuSeconds":0,"diskPeakBytes":0,"diskLimitBytes":21474836480,"updatedAt":"2026-11-27T00:00:00Z"},"createdAt":"2026-11-27T00:00:00Z","updatedAt":"2026-11-27T00:00:00Z"}}""");
                }
                else
                {
                    ctx.Response.StatusCode = 404;
                    ctx.Response.Close();
                }
            }
        }, cts.Token);

        try
        {
            var settings = new InMemorySettingsStore();
            Assert.True(settings.Current.Remote.AutoStartCloud);

            var paths = new TempPaths(tempDir.FullName);
            var secrets = new NoSecretStore();
            var identity = new RemoteIdentityProvider(paths, secrets);
            var relay = new RelayAccess(settings, secrets, paths, identity, officialUrl: $"http://127.0.0.1:{port}");
            await relay.SetUrlAsync($"http://127.0.0.1:{port}");
            await relay.EnrollCloudAsync("oce1.fake-enroll-token", "Desktop", cts.Token);

            // 1. Default AutoStartCloud=true provisions when user has 0 cloud machines, then deduplicates.
            using (var autoStart = new CloudAutoStartService(settings, relay))
            {
                Assert.True(await autoStart.EnsureStartedAsync(cts.Token));
                Assert.Equal(1, createCount);
                Assert.False(await autoStart.EnsureStartedAsync(cts.Token));
                Assert.Equal(1, createCount);
            }

            // 2. When user already has a hibernated machine, a new launch wakes it automatically.
            mode = "hibernated";
            using (var autoStart = new CloudAutoStartService(settings, relay))
            {
                Assert.True(await autoStart.EnsureStartedAsync(cts.Token));
                Assert.Equal(1, startCount);
            }

            // 3. When AutoStartCloud is turned off, nothing is called.
            settings.Update(s => s.Remote.AutoStartCloud = false);
            using (var autoStart = new CloudAutoStartService(settings, relay))
            {
                Assert.False(await autoStart.EnsureStartedAsync(cts.Token));
                Assert.Equal(1, startCount);
            }
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
            try { Directory.Delete(tempDir.FullName, true); } catch (IOException) { }
        }
    }

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [AvaloniaFact, FreshApp]
    public void DeviceSwitcher_SurfacesHibernatedCloudComputerWithCloudIconAndWakeBanner()
    {
        var cloud = AppHost.Get<CloudAutoStartService>();
        var switcher = AppHost.Get<DeviceSwitcherViewModel>();

        var machine = JsonSerializer.Deserialize<CloudMachineInfo>(
            """{"id":"cm_1","name":"Octopus Cloud","deviceId":"cloud-dev-1","planId":"free","previewSlug":"abc1234567","state":"hibernated","stage":"hibernated","online":false,"throttled":false,"agentBusy":false,"imageVersion":"img:1","plan":{"id":"free","name":"Free","cpuMilli":2000,"memoryMb":4096,"diskGb":20,"trafficGb":100,"idleMinutes":30,"publicPreview":false,"pool":"free","priceCents":0,"currency":"USD","period":"month","maxMachines":1,"available":true},"usage":{"period":"2026-11","rxBytes":0,"txBytes":0,"totalTrafficBytes":0,"trafficLimitBytes":107374182400,"cpuSeconds":0,"diskPeakBytes":0,"diskLimitBytes":21474836480,"updatedAt":"2026-11-27T00:00:00Z"},"createdAt":"2026-11-27T00:00:00Z","updatedAt":"2026-11-27T00:00:00Z"}""",
            WebJson)!;

        cloud.AcceptSnapshot(enabled: true, machine);
        Dispatcher.UIThread.RunJobs();

        var cloudEntry = Assert.Single(switcher.RemoteDevices, d => d.IsCloud);
        Assert.Equal("cloud-dev-1", cloudEntry.TargetId);
        Assert.Equal("Octopus Cloud", cloudEntry.Name);
        Assert.Equal(LucideIconKind.Cloud, cloudEntry.DefaultIcon);
        Assert.Equal(LucideIconKind.Cloud, cloudEntry.IconKind);
        Assert.True(cloudEntry.IsOffline);
        Assert.True(switcher.HasRemoteDevices);

        cloudEntry.SelectCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(cloudEntry.Key, switcher.CurrentDevice.Key);
        Assert.True(switcher.CurrentDevice.IsCloud);
        Assert.True(switcher.ShowOfflineBanner);
    }

    [AvaloniaFact, FreshApp]
    public async Task CloudAutoStart_CleansUpRetiredCloudPeerAndProjectsWhenDeviceIdRotates()
    {
        var cloud = AppHost.Get<CloudAutoStartService>();
        var runtime = AppHost.Get<RemoteClientRuntime>();
        var projects = AppHost.Get<Octopus.App.Services.IProjectService>();
        var switcher = AppHost.Get<DeviceSwitcherViewModel>();

        using var oldCloudId = DeviceIdentity.Create();
        using var newCloudId = DeviceIdentity.Create();
        using var winId = DeviceIdentity.Create();

        // Seed an old Cloud peer (via=account) + a normal paired PC (via=password) + projects on both.
        runtime.Hosts.Add(oldCloudId.PublicKey, new DeviceDescription("Octopus Cloud", DeviceKind.Desktop), [], PairedVia.Account);
        runtime.Hosts.Add(winId.PublicKey, new DeviceDescription("Win", DeviceKind.Desktop), [], PairedVia.Password);
        projects.AddRemoteProject(oldCloudId.Id, "old-ws", "/home/octo/workspace", "workspace");
        projects.AddRemoteProject(winId.Id, "win-ws", @"D:\code\App", "App");

        var oldMachine = JsonSerializer.Deserialize<CloudMachineInfo>(
            $$"""{"id":"cm_1","name":"Octopus Cloud","deviceId":"{{oldCloudId.Id}}","planId":"free","previewSlug":"abc1234567","state":"running","stage":"ready","online":true,"throttled":false,"agentBusy":false,"imageVersion":"img:1","plan":{"id":"free","name":"Free","cpuMilli":2000,"memoryMb":4096,"diskGb":20,"trafficGb":100,"idleMinutes":30,"publicPreview":false,"pool":"free","priceCents":0,"currency":"USD","period":"month","maxMachines":1,"available":true},"usage":{"period":"2026-11","rxBytes":0,"txBytes":0,"totalTrafficBytes":0,"trafficLimitBytes":107374182400,"cpuSeconds":0,"diskPeakBytes":0,"diskLimitBytes":21474836480,"updatedAt":"2026-11-27T00:00:00Z"},"createdAt":"2026-11-27T00:00:00Z","updatedAt":"2026-11-27T00:00:00Z"}""",
            WebJson)!;
        cloud.AcceptSnapshot(enabled: true, oldMachine);
        Dispatcher.UIThread.RunJobs();
        Assert.NotNull(runtime.Hosts.Find(oldCloudId.Id));

        // After reset, the machine reports a fresh DeviceId: the old Cloud peer & its projects must be cleaned up,
        // while the normal paired PC ("Win") stays untouched.
        var newMachine = oldMachine with { DeviceId = newCloudId.Id };
        cloud.AcceptSnapshot(enabled: true, newMachine);

        var deadline = Environment.TickCount64 + 5000;
        while ((runtime.Hosts.Find(oldCloudId.Id) is not null || projects.Projects.Any(p => p.RemoteHost == oldCloudId.Id))
               && Environment.TickCount64 < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }

        Assert.Null(runtime.Hosts.Find(oldCloudId.Id));
        Assert.DoesNotContain(projects.Projects, p => p.RemoteHost == oldCloudId.Id);
        Assert.NotNull(runtime.Hosts.Find(winId.Id));
        Assert.Contains(projects.Projects, p => p.RemoteHost == winId.Id);
        Assert.DoesNotContain(switcher.RemoteDevices, d => d.TargetId == oldCloudId.Id);
        Assert.Contains(switcher.RemoteDevices, d => d.TargetId == newCloudId.Id && d.IsCloud);
        Assert.Contains(switcher.RemoteDevices, d => d.TargetId == winId.Id && d.IsPaired);
    }

    private static async Task WriteJsonAsync(HttpListenerResponse response, string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        response.ContentType = "application/json";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes);
        response.Close();
    }

    private sealed class TempPaths(string root) : IAppPaths
    {
        public string DataDirectory => root;
        public string CacheDirectory => Path.Combine(root, "cache");
    }
}
