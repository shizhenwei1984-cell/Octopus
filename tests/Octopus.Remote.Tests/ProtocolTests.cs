using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Xunit;

namespace Octopus.Remote.Tests;

public sealed class EchoMessage
{
    public string Text { get; set; } = "";
    public int Times { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(EchoMessage))]
internal sealed partial class TestJsonContext : JsonSerializerContext;

public class ProtocolTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private static readonly DeviceDescription Laptop = new("Laptop", DeviceKind.Desktop);
    private static readonly DeviceDescription Station = new("Station", DeviceKind.Desktop);

    /// <summary>A device and a host with a secure channel between them, over the given transports.</summary>
    private static async Task<(RemoteConnection Device, RemoteConnection Host)> Pair(IMessageTransport deviceSide, IMessageTransport hostSide)
    {
        using var device = DeviceIdentity.Create();
        using var host = DeviceIdentity.Create();
        var accepting = SecureChannel.AcceptAsync(hostSide, host, Station, new Door { Paired = { device.PublicKey } });
        var channel = await SecureChannel.ConnectAsync(deviceSide, device, Laptop, PeerExpectation.Paired(host.PublicKey)).WaitAsync(Limit);
        return (new RemoteConnection(channel), new RemoteConnection(await accepting.WaitAsync(Limit)));
    }

    private static Task<(RemoteConnection Device, RemoteConnection Host)> Pair()
    {
        var (a, b) = InMemoryTransport.CreatePair();
        return Pair(a, b);
    }

    private static Task<EchoMessage> Echo(RemoteConnection connection, string method, EchoMessage message) =>
        connection.RequestAsync(method, message, TestJsonContext.Default.EchoMessage, TestJsonContext.Default.EchoMessage).WaitAsync(Limit);

    [Fact]
    public async Task A_request_gets_its_answer_and_both_sides_can_ask()
    {
        var (device, host) = await Pair();
        await using var _ = device;
        await using var __ = host;
        host.Handle("echo", TestJsonContext.Default.EchoMessage, TestJsonContext.Default.EchoMessage,
            (message, _) => Task.FromResult(new EchoMessage { Text = string.Concat(Enumerable.Repeat(message.Text, message.Times)), Times = 1 }));
        device.Handle("whoami", TestJsonContext.Default.EchoMessage, TestJsonContext.Default.EchoMessage,
            (_, _) => Task.FromResult(new EchoMessage { Text = "the device" }));
        device.Start();
        host.Start();

        Assert.Equal("终端终端终端", (await Echo(device, "echo", new EchoMessage { Text = "终端", Times = 3 })).Text);
        Assert.Equal("the device", (await Echo(host, "whoami", new EchoMessage())).Text);

        // Many at once come back each to its own caller.
        var answers = await Task.WhenAll(Enumerable.Range(0, 50).Select(i => Echo(device, "echo", new EchoMessage { Text = i.ToString(), Times = 1 })));
        Assert.Equal(Enumerable.Range(0, 50).Select(i => i.ToString()), answers.Select(a => a.Text));
        Assert.Equal("Station", device.PeerDescription.Name);
    }

    [Fact]
    public async Task Errors_come_back_as_errors_with_their_code()
    {
        var (device, host) = await Pair();
        await using var _ = device;
        await using var __ = host;
        host.Handle("refuse", TestJsonContext.Default.EchoMessage, TestJsonContext.Default.EchoMessage,
            (_, _) => throw new RemoteException(-33010, "No such session."));
        host.Handle("crash", TestJsonContext.Default.EchoMessage, TestJsonContext.Default.EchoMessage,
            (_, _) => throw new InvalidOperationException("boom"));
        device.Start();
        host.Start();

        var refused = await Assert.ThrowsAsync<RemoteException>(() => Echo(device, "refuse", new EchoMessage()));
        Assert.Equal((-33010, "No such session."), (refused.Code, refused.Message));
        Assert.Equal(RemoteProtocol.InternalError, (await Assert.ThrowsAsync<RemoteException>(() => Echo(device, "crash", new EchoMessage()))).Code);
        Assert.Equal(RemoteProtocol.MethodNotFound, (await Assert.ThrowsAsync<RemoteException>(() => Echo(device, "nothing", new EchoMessage()))).Code);
        // The connection survives all of them.
        host.Handle("echo", TestJsonContext.Default.EchoMessage, TestJsonContext.Default.EchoMessage, (message, _) => Task.FromResult(message));
        Assert.Equal("still here", (await Echo(device, "echo", new EchoMessage { Text = "still here" })).Text);
    }

    [Fact]
    public async Task Events_and_terminal_frames_arrive_in_the_order_they_were_sent()
    {
        var (device, host) = await Pair();
        await using var _ = device;
        await using var __ = host;
        var seen = new List<string>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        device.On("session/title", TestJsonContext.Default.EchoMessage, message => { lock (seen) seen.Add("title:" + message.Text); });
        device.DataReceived = (header, payload) =>
        {
            lock (seen) seen.Add($"{header.Type}@{header.Channel}:{Encoding.UTF8.GetString(payload.Span)}");
            if (header.Type == FrameType.Record) done.TrySetResult();
        };
        device.Start();
        host.Start();

        await host.SendDataAsync(FrameType.Output, 7, "abc"u8);
        await host.NotifyAsync("session/title", new EchoMessage { Text = "vim" }, TestJsonContext.Default.EchoMessage);
        await host.NotifyAsync("unknown/event", new EchoMessage { Text = "ignored" }, TestJsonContext.Default.EchoMessage);
        await host.SendDataAsync(FrameType.Output, 7, "def"u8);
        await host.SendDataAsync(FrameType.Record, 9, "r"u8);
        await done.Task.WaitAsync(Limit);

        Assert.Equal(["Output@7:abc", "title:vim", "Output@7:def", "Record@9:r"], seen);
    }

    [Fact]
    public async Task When_the_connection_ends_waiting_callers_are_told()
    {
        var (device, host) = await Pair();
        var never = new TaskCompletionSource<EchoMessage>();
        host.Handle("slow", TestJsonContext.Default.EchoMessage, TestJsonContext.Default.EchoMessage, (_, _) => never.Task);
        device.Start();
        host.Start();
        var waiting = Echo(device, "slow", new EchoMessage());

        await host.DisposeAsync();

        await Assert.ThrowsAsync<IOException>(() => waiting);
        await device.Completion.WaitAsync(Limit);
        await Assert.ThrowsAnyAsync<IOException>(() => Echo(device, "slow", new EchoMessage()));
        await device.DisposeAsync();
    }

    [Fact]
    public void An_acp_entry_carries_an_optional_typed_stop_kind_and_ignores_an_absent_one()
    {
        const string newer = """{"id":"a1","kind":"assistant","text":"partial","stopReason":"cancelled","stopKind":"manual_stop"}""";
        var entry = JsonSerializer.Deserialize(newer, RemoteJsonContext.Default.AcpEntryMessage)!;
        Assert.Contains("\"stopKind\":\"manual_stop\"", JsonSerializer.Serialize(entry, RemoteJsonContext.Default.AcpEntryMessage));

        // An older host sends no stopKind: it stays absent, so the mirror keeps its conservative fallback.
        const string older = """{"id":"a1","kind":"assistant","text":"partial","stopReason":"cancelled"}""";
        var legacy = JsonSerializer.Deserialize(older, RemoteJsonContext.Default.AcpEntryMessage)!;
        Assert.DoesNotContain("stopKind", JsonSerializer.Serialize(legacy, RemoteJsonContext.Default.AcpEntryMessage));
    }

    [Fact]
    public void A_structured_result_crosses_the_wire_with_its_delivery_and_stays_absent_for_old_peers()
    {
        const string newer = """
            {"id":"a1","kind":"assistant","text":"built","collab":{"deliveryId":"dlv-1","expectsReply":true},
             "structuredResult":{"outcome":"agreed","summary":"built","artifacts":["opaque://artifact-1"],
             "modifiedFiles":["src/App.cs"],"deliveryId":"dlv-1","exitReason":"agreed"}}
            """;
        var entry = JsonSerializer.Deserialize(newer, RemoteJsonContext.Default.AcpEntryMessage)!;
        var round = JsonSerializer.Serialize(entry, RemoteJsonContext.Default.AcpEntryMessage);
        Assert.Contains("\"structuredResult\":{", round);
        Assert.Contains("\"artifacts\":[\"opaque://artifact-1\"]", round);
        Assert.Contains("\"deliveryId\":\"dlv-1\"", round);
        Assert.Contains("\"exitReason\":\"agreed\"", round);

        const string older = """{"id":"a1","kind":"assistant","text":"built","collab":{"deliveryId":"dlv-1","expectsReply":true}}""";
        var legacy = JsonSerializer.Deserialize(older, RemoteJsonContext.Default.AcpEntryMessage)!;
        Assert.DoesNotContain("structuredResult", JsonSerializer.Serialize(legacy, RemoteJsonContext.Default.AcpEntryMessage));
    }

    [Fact]
    public async Task Hello_tells_each_side_what_the_other_can_do_and_refuses_another_version()
    {
        var (device, host) = await Pair();
        await using var _ = device;
        await using var __ = host;
        HelloMessage? fromDevice = null;
        var hostHello = new HelloMessage { AppVersion = "1.0.1200", Capabilities = ["terminal", "files", "git"], TerminalBuild = "ghostty-abc" };
        RemoteHello.Answer(host, hostHello, message => fromDevice = message);
        device.Start();
        host.Start();

        var deviceHello = new HelloMessage { AppVersion = "1.0.1100", Capabilities = ["terminal", "files", "push"], TerminalBuild = "ghostty-abc" };
        var fromHost = await RemoteHello.SendAsync(device, deviceHello).WaitAsync(Limit);

        Assert.Equal("1.0.1200", fromHost.AppVersion);
        Assert.Equal("1.0.1100", fromDevice!.AppVersion);
        Assert.Equal(["files", "terminal"], RemoteHello.Shared(deviceHello, fromHost).Order());
        Assert.Equal(fromHost.TerminalBuild, deviceHello.TerminalBuild);

        var old = await Assert.ThrowsAsync<RemoteException>(() => RemoteHello.SendAsync(device, new HelloMessage { Protocol = 0 }).WaitAsync(Limit));
        Assert.Equal(RemoteProtocol.VersionMismatch, old.Code);
        Assert.Contains("update Octopus on the device", old.Message);
        var newer = await Assert.ThrowsAsync<RemoteException>(() => RemoteHello.SendAsync(device, new HelloMessage { Protocol = 2 }).WaitAsync(Limit));
        Assert.Contains("update Octopus on the host", newer.Message);
    }

    [Fact]
    public void A_frame_header_keeps_its_type_flags_and_channel()
    {
        var message = new FrameHeader(FrameType.Output, FrameFlags.Droppable, 0xA1B2C3D4).Wrap("xyz"u8);

        Assert.Equal(FrameHeader.Length + 3, message.Length);
        Assert.Equal(new byte[] { 0x10, 0x01, 0xD4, 0xC3, 0xB2, 0xA1 }, message[..6]);
        Assert.True(FrameHeader.TryRead(message, out var header));
        Assert.Equal(new FrameHeader(FrameType.Output, FrameFlags.Droppable, 0xA1B2C3D4), header);
        Assert.False(FrameHeader.TryRead(new byte[5], out _));
        Assert.True(FrameHeader.IsKnown(FrameType.Ack));
        Assert.False(FrameHeader.IsKnown((FrameType)0x7F));
    }

    [Fact]
    public void A_pairing_link_survives_its_text_and_bad_text_is_not_a_link()
    {
        using var host = DeviceIdentity.Create();
        var link = new PairingLink(host.Id, host.PublicKey.Fingerprint(), [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16], "书房 Mac & PC", ["ws://192.168.1.5:47600", "relay:" + host.Id]);

        var text = link.ToString();
        Assert.StartsWith("octopus://pair?v=1&id=" + host.Id, text);
        var parsed = PairingLink.TryParse("  " + text + "\n")!;
        Assert.Equal(link.DeviceId, parsed.DeviceId);
        Assert.Equal(link.Fingerprint, parsed.Fingerprint);
        Assert.Equal(link.Token, parsed.Token);
        Assert.Equal("书房 Mac & PC", parsed.Name);
        Assert.Equal(link.Addresses, parsed.Addresses);

        Assert.Null(PairingLink.TryParse(null));
        Assert.Null(PairingLink.TryParse("https://example.com/pair?v=1"));
        Assert.Null(PairingLink.TryParse(text.Replace("v=1", "v=2")));
        Assert.Null(PairingLink.TryParse(text.Replace("&fp=", "&fp=!!")));
        Assert.Null(PairingLink.TryParse("octopus://pair?v=1&id=abc"));
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.254", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.168.1.20", true)]
    [InlineData("169.254.10.10", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("100.63.255.254", false)]
    [InlineData("100.64.0.1", true)]
    [InlineData("100.127.255.254", true)]
    [InlineData("100.128.0.1", false)]
    [InlineData("::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fd12:3456::1", true)]
    [InlineData("2001:db8::1", false)]
    [InlineData("::ffff:192.168.1.20", true)]
    [InlineData("::ffff:100.64.0.1", true)]
    [InlineData("::ffff:8.8.8.8", false)]
    public void Only_this_computer_and_private_networks_count_as_local(string address, bool local) =>
        Assert.Equal(local, LocalNetwork.IsLocal(IPAddress.Parse(address)));

    [Fact]
    public async Task Over_a_real_websocket_a_device_reaches_the_host_and_they_talk()
    {
        await using var listener = new WebSocketListener(IPAddress.Loopback, 0);
        listener.Start();
        var accepting = listener.AcceptAsync();
        var deviceSide = await WebSocketTransport.ConnectAsync(new Uri($"ws://127.0.0.1:{listener.Port}")).WaitAsync(Limit);
        var accepted = await accepting.WaitAsync(Limit);
        Assert.True(IPAddress.IsLoopback(accepted.Remote!.Address));

        var (device, host) = await Pair(deviceSide, accepted.Transport);
        await using var _ = device;
        await using var __ = host;
        host.Handle("echo", TestJsonContext.Default.EchoMessage, TestJsonContext.Default.EchoMessage, (message, _) => Task.FromResult(message));
        var output = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        device.DataReceived = (_, payload) => output.TrySetResult(payload.Length);
        device.Start();
        host.Start();

        Assert.Equal("over tcp", (await Echo(device, "echo", new EchoMessage { Text = "over tcp" })).Text);
        // A frame much larger than one read of the socket arrives whole.
        await host.SendDataAsync(FrameType.Output, 1, new byte[300_000]);
        Assert.Equal(300_000, await output.Task.WaitAsync(Limit));

        await device.DisposeAsync();
        await host.Completion.WaitAsync(Limit);
    }

    [Fact]
    public async Task The_listener_turns_away_what_is_not_an_upgrade_for_its_path()
    {
        await using var listener = new WebSocketListener(IPAddress.Loopback, 0);
        listener.Start();

        async Task<string> Raw(string request)
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, listener.Port);
            await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(request));
            var buffer = new byte[256];
            var read = await client.GetStream().ReadAsync(buffer).AsTask().WaitAsync(Limit);
            return Encoding.ASCII.GetString(buffer, 0, read);
        }

        Assert.StartsWith("HTTP/1.1 400", await Raw("GET / HTTP/1.1\r\nHost: x\r\n\r\n"));
        Assert.StartsWith("HTTP/1.1 400", await Raw("GET /octopus/v1 HTTP/1.1\r\nHost: x\r\n\r\n"));
        Assert.StartsWith("HTTP/1.1 400", await Raw("POST /octopus/v1 HTTP/1.1\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: abc\r\n\r\n"));
        // Another path, with everything else right.
        await Assert.ThrowsAnyAsync<Exception>(() => new ClientProbe().ConnectAsync(new Uri($"ws://127.0.0.1:{listener.Port}/other")));

        // None of them became a connection; a proper one still does.
        var accepting = listener.AcceptAsync();
        await using var good = await WebSocketTransport.ConnectAsync(new Uri($"ws://127.0.0.1:{listener.Port}")).WaitAsync(Limit);
        await (await accepting.WaitAsync(Limit)).Transport.DisposeAsync();
    }

    [Fact]
    public async Task A_listener_that_allows_no_address_accepts_nobody()
    {
        await using var listener = new WebSocketListener(IPAddress.Loopback, 0) { AllowRemote = _ => false };
        listener.Start();

        await Assert.ThrowsAnyAsync<Exception>(() => WebSocketTransport.ConnectAsync(new Uri($"ws://127.0.0.1:{listener.Port}")).WaitAsync(Limit));
    }

    [Fact]
    public async Task Workspace_messages_round_trip_with_source_generated_json_and_stay_compatible_with_older_payloads()
    {
        var (device, host) = await Pair();
        await using var _ = device;
        await using var __ = host;
        var json = RemoteJsonContext.Default;

        host.Handle(RemoteMethods.WorkspaceOptions, json.ProjectRefMessage, json.WorkspaceOptionsMessage,
            (req, _) => Task.FromResult(new WorkspaceOptionsMessage
            {
                IsGitRepository = true,
                DefaultBranch = "main",
                GhAvailable = true,
                Branches =
                [
                    new WorkspaceBranchMessage { Name = "main", IsCurrent = true, OccupiedBy = "Octopus" },
                    new WorkspaceBranchMessage { Name = "feat/mobile", IsRemote = false },
                ],
                Issues =
                [
                    new WorkspaceTaskOptionMessage
                    {
                        Kind = "issue", Key = "#142", Title = "Worktree support",
                        Url = "https://github.com/org/repo/issues/142", SuggestedBranch = "feat/142-worktree-support",
                    },
                ],
            }));
        host.Handle(RemoteMethods.WorkspaceCreate, json.CreateWorkspaceMessage, json.WorkspaceMessage,
            (req, _) => Task.FromResult(new WorkspaceMessage
            {
                Id = "ws-1",
                Name = req.BranchName,
                Branch = req.BranchName,
                Path = "/home/ada/.octopus/workspaces/Octopus/feat-142",
                TaskKind = req.TaskKind,
                TaskKey = req.TaskKey,
                TaskTitle = req.TaskTitle,
                TaskUrl = req.TaskUrl,
            }));
        device.Start();
        host.Start();

        var options = await device.RequestAsync(RemoteMethods.WorkspaceOptions, new ProjectRefMessage { ProjectId = "p1" },
            json.ProjectRefMessage, json.WorkspaceOptionsMessage).WaitAsync(Limit);
        Assert.True(options.IsGitRepository);
        Assert.Equal("main", options.DefaultBranch);
        Assert.True(options.GhAvailable);
        Assert.Equal(2, options.Branches.Count);
        Assert.Equal("#142", Assert.Single(options.Issues).Key);

        var created = await device.RequestAsync(RemoteMethods.WorkspaceCreate, new CreateWorkspaceMessage
        {
            ProjectId = "p1",
            CreateBranch = true,
            BranchName = "feat/142",
            BaseRef = "main",
            TaskKind = "issue",
            TaskKey = "#142",
            TaskTitle = "Worktree support",
            TaskUrl = "https://github.com/org/repo/issues/142",
        }, json.CreateWorkspaceMessage, json.WorkspaceMessage).WaitAsync(Limit);
        Assert.Equal(("ws-1", "feat/142", "#142"), (created.Id, created.Branch, created.TaskKey));

        // Older host payloads lacking workspace fields deserialize cleanly to defaults.
        var legacyProject = System.Text.Json.JsonSerializer.Deserialize("""{"id":"p1","name":"App","path":"/app"}""", json.ProjectMessage)!;
        Assert.False(legacyProject.IsGitRepository);
        Assert.Null(legacyProject.Workspaces);
        var legacyItem = System.Text.Json.JsonSerializer.Deserialize("""{"id":"i1","projectId":"p1","kind":"terminal","title":"zsh","activity":"idle","isRunning":false}""", json.ItemMessage)!;
        Assert.Null(legacyItem.WorkspaceId);
        Assert.Null(legacyItem.WorkspaceBranch);
    }

    private sealed class ClientProbe
    {
        public async Task ConnectAsync(Uri address)
        {
            using var client = new System.Net.WebSockets.ClientWebSocket();
            await client.ConnectAsync(address, CancellationToken.None).WaitAsync(Limit);
        }
    }

    [Fact]
    public async Task Protocol_v2_negotiates_version_compression_and_inlined_host_info_while_staying_compatible_with_v1()
    {
        // 1. v2 device <-> v2 host: negotiates version 2, Brotli compression, and inlined HostInfo.
        {
            var (device, host) = await Pair();
            await using var _ = device;
            await using var __ = host;
            var hostHello = new HelloMessage
            {
                Protocol = 1,
                MinProtocol = 1,
                MaxProtocol = 2,
                AppVersion = "1.0.1200",
                Capabilities = [RemoteMethods.CapabilityWorkspace, RemoteMethods.CapabilityProtocolV2, RemoteMethods.CapabilityCompression],
                Transport = TransportNegotiation.CreateDefault([new TransportOffer { Kind = TransportKinds.Quic, Address = "quic://127.0.0.1:47601", Priority = 100 }]),
                HostInfo = new HostInfoMessage { Name = "Studio", Os = "macos", AppVersion = "1.0.1200", Home = "/Users/ada" },
            };
            RemoteHello.Answer(host, hostHello);
            device.Start();
            host.Start();

            var deviceHello = new HelloMessage
            {
                Protocol = 1,
                MinProtocol = 1,
                MaxProtocol = 2,
                AppVersion = "1.0.1200",
                Capabilities = [RemoteMethods.CapabilityWorkspace, RemoteMethods.CapabilityProtocolV2, RemoteMethods.CapabilityCompression],
                Transport = TransportNegotiation.CreateDefault(),
            };
            var answer = await RemoteHello.SendAsync(device, deviceHello).WaitAsync(Limit);
            Assert.Equal(2, device.NegotiatedVersion);
            Assert.Equal(2, host.NegotiatedVersion);
            Assert.Equal(FrameCompressionKind.Brotli, device.Compression);
            Assert.Equal(FrameCompressionKind.Brotli, host.Compression);
            Assert.NotNull(answer.HostInfo);
            Assert.Equal("Studio", answer.HostInfo!.Name);
            Assert.Single(answer.Transport!.Transports!);
        }

        // 2. v2 device <-> v1 legacy host: seamlessly falls back to version 1 without error.
        {
            var (device, host) = await Pair();
            await using var _ = device;
            await using var __ = host;
            var v1HostHello = new HelloMessage { Protocol = 1, AppVersion = "1.0.1000", Capabilities = [RemoteMethods.CapabilityWorkspace] };
            RemoteHello.Answer(host, v1HostHello);
            device.Start();
            host.Start();

            var v2DeviceHello = new HelloMessage
            {
                Protocol = 1,
                MinProtocol = 1,
                MaxProtocol = 2,
                AppVersion = "1.0.1200",
                Transport = TransportNegotiation.CreateDefault(),
            };
            var answer = await RemoteHello.SendAsync(device, v2DeviceHello).WaitAsync(Limit);
            Assert.Equal(1, device.NegotiatedVersion);
            Assert.Equal(FrameCompressionKind.None, device.Compression);
            Assert.Null(answer.Transport);
        }
    }

    [Theory]
    [InlineData(FrameCompressionKind.Brotli)]
    [InlineData(FrameCompressionKind.Deflate)]
    public async Task Adaptive_frame_compression_shrinks_large_payloads_on_the_wire_and_leaves_small_ones_alone(FrameCompressionKind algorithm)
    {
        var (a, b) = InMemoryTransport.CreatePair();
        var wireLengths = new List<int>();
        a.Outgoing = bytes => { lock (wireLengths) wireLengths.Add(bytes.Length); return bytes; };
        var (device, host) = await Pair(a, b);
        await using var _ = device;
        await using var __ = host;

        device.ConfigureNegotiatedProtocol(2, algorithm, compressThreshold: 512);
        host.ConfigureNegotiatedProtocol(2, algorithm, compressThreshold: 512);

        host.Handle("echo", TestJsonContext.Default.EchoMessage, TestJsonContext.Default.EchoMessage, (msg, _) => Task.FromResult(msg));
        var receivedData = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.DataReceived = (_, payload) => receivedData.TrySetResult(payload.ToArray());
        device.Start();
        host.Start();

        // Small message below threshold: not compressed.
        var small = await Echo(device, "echo", new EchoMessage { Text = "short", Times = 1 });
        Assert.Equal("short", small.Text);

        // Large repetitive payload: compressed significantly on the wire and restored bit-for-bit.
        var largeText = string.Concat(Enumerable.Repeat("Octopus terminal snapshot line with ANSI \u001b[32mgreen\u001b[0m text!\n", 400));
        var rawBytes = Encoding.UTF8.GetBytes(largeText);
        lock (wireLengths) wireLengths.Clear();
        await device.SendDataAsync(FrameType.Snapshot, 3, rawBytes);
        var arrived = await receivedData.Task.WaitAsync(Limit);
        Assert.Equal(rawBytes, arrived);
        int sentOnWire;
        lock (wireLengths) sentOnWire = wireLengths.Single();
        Assert.True(sentOnWire < rawBytes.Length / 4, $"Expected compressed wire size ({sentOnWire}) to be < 25% of raw ({rawBytes.Length}).");
    }

    private static HelloMessage V2Hello() => new()
    {
        Protocol = 1,
        MinProtocol = 1,
        MaxProtocol = 2,
        AppVersion = "1.0.3012",
        Capabilities = [RemoteMethods.CapabilityProtocolV2, RemoteMethods.CapabilityCompression],
        Transport = TransportNegotiation.CreateDefault(),
    };

    // About 2.6 MB of file paths: compresses far below one secure-channel message, like a big folder listing or diff.
    private static readonly string Listing = string.Concat(Enumerable.Range(0, 60_000).Select(i => $"src/Octopus.App/Feature{i % 40}/File{i}.cs\n"));

    [Fact]
    public async Task An_answer_too_large_for_the_link_fails_that_call_and_the_connection_stays_up()
    {
        var (device, host) = await Pair();
        await using var _ = device;
        await using var __ = host;
        var big = new string('x', SecureChannel.MaxMessageLength);
        host.Handle("big", TestJsonContext.Default.EchoMessage, TestJsonContext.Default.EchoMessage,
            (_, _) => Task.FromResult(new EchoMessage { Text = big }));
        host.Handle("echo", TestJsonContext.Default.EchoMessage, TestJsonContext.Default.EchoMessage,
            (message, _) => Task.FromResult(new EchoMessage { Text = message.Text }));
        device.Start();
        host.Start();

        // Without compression nothing past one secure-channel message travels: the caller hears so instead of waiting forever.
        var answer = await Assert.ThrowsAsync<RemoteException>(() => Echo(device, "big", new EchoMessage()));
        Assert.Equal(RemoteProtocol.MessageTooLarge, answer.Code);
        Assert.Contains("'big'", answer.Message);

        // A request that big fails at once on the sending side.
        var request = await Assert.ThrowsAsync<RemoteException>(() => Echo(device, "echo", new EchoMessage { Text = big }));
        Assert.Equal(RemoteProtocol.MessageTooLarge, request.Code);

        Assert.Equal("still here", (await Echo(device, "echo", new EchoMessage { Text = "still here" })).Text);
    }

    [Fact]
    public async Task Compressible_answers_past_a_megabyte_travel_once_both_sides_accept_larger_payloads()
    {
        var (device, host) = await Pair();
        await using var _ = device;
        await using var __ = host;
        RemoteHello.Answer(host, V2Hello());
        var noise = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(SecureChannel.MaxMessageLength));
        host.Handle("listing", TestJsonContext.Default.EchoMessage, TestJsonContext.Default.EchoMessage,
            (_, _) => Task.FromResult(new EchoMessage { Text = Listing }));
        host.Handle("noise", TestJsonContext.Default.EchoMessage, TestJsonContext.Default.EchoMessage,
            (_, _) => Task.FromResult(new EchoMessage { Text = noise }));
        device.Start();
        host.Start();

        var hello = await RemoteHello.SendAsync(device, V2Hello()).WaitAsync(Limit);
        Assert.Equal(FrameCodec.MaxDecompressedLength, hello.Transport!.MaxPayloadBytes);
        Assert.Equal(FrameCodec.MaxDecompressedLength, device.MaxPayloadBytes);
        Assert.Equal(FrameCodec.MaxDecompressedLength, host.MaxPayloadBytes);

        Assert.Equal(Listing, (await Echo(device, "listing", new EchoMessage())).Text);
        // What does not compress into one message still cannot travel, and only that call fails.
        Assert.Equal(RemoteProtocol.MessageTooLarge, (await Assert.ThrowsAsync<RemoteException>(() => Echo(device, "noise", new EchoMessage()))).Code);
        Assert.Equal(Listing, (await Echo(device, "listing", new EchoMessage())).Text);
    }

    [Fact]
    public async Task A_peer_that_does_not_offer_larger_payloads_is_never_sent_one()
    {
        var (device, host) = await Pair();
        await using var _ = device;
        await using var __ = host;
        RemoteHello.Answer(host, V2Hello());
        host.Handle("listing", TestJsonContext.Default.EchoMessage, TestJsonContext.Default.EchoMessage,
            (_, _) => Task.FromResult(new EchoMessage { Text = Listing }));
        host.Handle("echo", TestJsonContext.Default.EchoMessage, TestJsonContext.Default.EchoMessage,
            (message, _) => Task.FromResult(new EchoMessage { Text = message.Text }));
        device.Start();
        host.Start();

        // Earlier builds say nothing about payload size and drop the connection on a frame that decompresses past a megabyte.
        var earlier = V2Hello();
        earlier.Transport!.MaxPayloadBytes = null;
        var hello = await RemoteHello.SendAsync(device, earlier).WaitAsync(Limit);
        Assert.Null(hello.Transport!.MaxPayloadBytes);
        Assert.Equal(FrameCompressionKind.Brotli, host.Compression);
        Assert.Equal(SecureChannel.MaxMessageLength, host.MaxPayloadBytes);
        Assert.Equal(SecureChannel.MaxMessageLength, device.MaxPayloadBytes);

        Assert.Equal(RemoteProtocol.MessageTooLarge, (await Assert.ThrowsAsync<RemoteException>(() => Echo(device, "listing", new EchoMessage()))).Code);
        Assert.Equal("still here", (await Echo(device, "echo", new EchoMessage { Text = "still here" })).Text);
    }

    [Fact]
    public void Compressed_frames_from_earlier_builds_that_decompress_past_a_megabyte_are_read_up_to_the_cap()
    {
        // Earlier builds compressed any payload whose result fit in one message, whatever its size once decompressed.
        var payload = Encoding.UTF8.GetBytes(Listing);
        Assert.True(payload.Length > SecureChannel.MaxMessageLength);
        var compressed = new byte[payload.Length];
        Assert.True(System.IO.Compression.BrotliEncoder.TryCompress(payload, compressed, out var written, quality: 4, window: 20));
        var frame = new byte[5 + written];
        frame[0] = (byte)FrameCompressionKind.Brotli;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(1), (uint)payload.Length);
        compressed.AsSpan(0, written).CopyTo(frame.AsSpan(5));
        Assert.Equal(payload, FrameCodec.Decompress(frame));

        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(1), FrameCodec.MaxDecompressedLength + 1u);
        Assert.Throws<IOException>(() => FrameCodec.Decompress(frame));

        // This build never sends such a frame to a peer that did not offer it.
        var header = new FrameHeader(FrameType.Response, FrameFlags.None, 0);
        Assert.True(FrameCodec.TryPackPooled(header, payload, FrameCompressionKind.Brotli, FrameCodec.DefaultThreshold, FrameCodec.MaxDecompressedLength, out var packed, out _));
        System.Buffers.ArrayPool<byte>.Shared.Return(packed);
        Assert.False(FrameCodec.TryPackPooled(header, payload, FrameCompressionKind.Brotli, FrameCodec.DefaultThreshold, SecureChannel.MaxMessageLength, out _, out _));
    }

    [Fact]
    public async Task Stun_client_and_webrtc_p2p_transport_punch_udp_recover_lost_packets_and_migrate_live_connections()
    {
        // 1. RFC 5389 STUN Binding request/response round-trip for IPv4 and IPv6.
        var txId = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 };
        var req = StunClient.BuildBindingRequest(txId);
        var mappedV4 = new IPEndPoint(IPAddress.Parse("203.0.113.42"), 54321);
        var respV4 = StunClient.TryBuildBindingResponse(req, mappedV4)!;
        Assert.Equal(mappedV4, StunClient.TryParseBindingResponse(respV4, txId));

        var mappedV6 = new IPEndPoint(IPAddress.Parse("2001:db8::1234"), 61000);
        var respV6 = StunClient.TryBuildBindingResponse(req, mappedV6)!;
        Assert.Equal(mappedV6, StunClient.TryParseBindingResponse(respV6, txId));

        // 2. WebRTC P2P ICE hole punching + multi-fragment message reassembly + SACK packet loss recovery.
        var (p2pA, p2pB) = await WebRtcP2pTransport.CreateLoopbackPairAsync().WaitAsync(Limit);
        await using var _ = p2pA;
        await using var __ = p2pB;

        // Drop every 7th outgoing packet from p2pA to force SACK and retransmission.
        var packetCounter = 0;
        p2pA.OutgoingFilter = _ => Interlocked.Increment(ref packetCounter) % 7 != 0;

        // Establish a SecureChannel over the lossy UDP P2P transport and send a 100 KB multi-fragment message.
        var (device, host) = await Pair(p2pA, p2pB);
        await using var ___ = device;
        await using var ____ = host;
        host.Handle("echo", TestJsonContext.Default.EchoMessage, TestJsonContext.Default.EchoMessage, (msg, _) => Task.FromResult(msg));
        device.Start();
        host.Start();

        var payload100K = new string('P', 100_000);
        var echoed = await Echo(device, "echo", new EchoMessage { Text = payload100K, Times = 1 });
        Assert.Equal(payload100K, echoed.Text);

        // 3. Live transport migration: start a connection over InMemoryTransport (e.g. Relay), then migrate live to a new SecureChannel!
        using var clientKey = DeviceIdentity.Create();
        using var hostKey = DeviceIdentity.Create();
        var (relayA, relayB) = InMemoryTransport.CreatePair();
        var accepting1 = SecureChannel.AcceptAsync(relayB, hostKey, Station, new Door { Paired = { clientKey.PublicKey } });
        var chClient1 = await SecureChannel.ConnectAsync(relayA, clientKey, Laptop, PeerExpectation.Paired(hostKey.PublicKey)).WaitAsync(Limit);
        var chHost1 = await accepting1.WaitAsync(Limit);

        await using var connClient = new RemoteConnection(chClient1);
        await using var connHost = new RemoteConnection(chHost1);
        connHost.Handle("echo", TestJsonContext.Default.EchoMessage, TestJsonContext.Default.EchoMessage, (msg, _) => Task.FromResult(msg));
        connClient.Start();
        connHost.Start();

        Assert.Equal("before-migrate", (await Echo(connClient, "echo", new EchoMessage { Text = "before-migrate", Times = 1 })).Text);

        // Open a second transport pair (e.g. direct P2P or QUIC), authenticate with the same device keys, and migrate both ends live.
        var (directA, directB) = InMemoryTransport.CreatePair();
        var accepting2 = SecureChannel.AcceptAsync(directB, hostKey, Station, new Door { Paired = { clientKey.PublicKey } });
        var chClient2 = await SecureChannel.ConnectAsync(directA, clientKey, Laptop, PeerExpectation.Paired(hostKey.PublicKey)).WaitAsync(Limit);
        var chHost2 = await accepting2.WaitAsync(Limit);

        await connHost.MigrateTransportAsync(chHost2).WaitAsync(Limit);
        await connClient.MigrateTransportAsync(chClient2).WaitAsync(Limit);
        Assert.Equal(1, connClient.MigrationCount);
        Assert.Equal(1, connHost.MigrationCount);

        Assert.Equal("after-migrate", (await Echo(connClient, "echo", new EchoMessage { Text = "after-migrate", Times = 1 })).Text);
    }

    [Fact]
    public async Task Framed_stream_transport_and_transport_registry_support_custom_and_quic_schemes()
    {
        // 1. TransportRegistry resolves built-in and custom schemes.
        var registry = TransportRegistry.CreateDefault();
        Assert.True(registry.IsSupported("ws"));
        Assert.True(registry.IsSupported("wss"));
        Assert.NotNull(registry.Find("quic"));

        var (memA, memB) = InMemoryTransport.CreatePair();
        registry.Register(new CustomProvider("custom-p2p", memA));
        Assert.True(registry.IsSupported("custom-p2p"));
        var dialed = await registry.ConnectAsync(new Uri("custom-p2p://host-1"));
        Assert.Same(memA, dialed);
        await memB.DisposeAsync();

        // 2. FramedStreamTransport over full-duplex TCP socket streams (the framing layer used by QUIC / IPC / SSH stdio).
        using var tcpListener = new TcpListener(IPAddress.Loopback, 0);
        tcpListener.Start();
        var port = ((IPEndPoint)tcpListener.LocalEndpoint).Port;
        var acceptTask = tcpListener.AcceptTcpClientAsync();
        using var tcpClient = new TcpClient();
        await tcpClient.ConnectAsync(IPAddress.Loopback, port).WaitAsync(Limit);
        using var tcpServer = await acceptTask.WaitAsync(Limit);

        await using var framedClient = new FramedStreamTransport(tcpClient.GetStream(), owner: tcpClient);
        await using var framedServer = new FramedStreamTransport(tcpServer.GetStream(), owner: tcpServer);
        var (device, host) = await Pair(framedClient, framedServer);
        await using var _ = device;
        await using var __ = host;
        host.Handle("echo", TestJsonContext.Default.EchoMessage, TestJsonContext.Default.EchoMessage, (msg, _) => Task.FromResult(msg));
        device.Start();
        host.Start();

        var bigText = new string('Q', 200_000);
        Assert.Equal(bigText, (await Echo(device, "echo", new EchoMessage { Text = bigText, Times = 1 })).Text);

        // 3. If libmsquic is installed on this runner, also run a real QUIC listener + client exchange.
        if (QuicMessageTransport.IsSupported && QuicTransportListener.IsSupported)
        {
            await using var quicListener = new QuicTransportListener(IPAddress.Loopback, 0);
            await quicListener.StartAsync().WaitAsync(Limit);
            var quicAccepting = quicListener.AcceptAsync();
            await using var quicClientTransport = await QuicMessageTransport.ConnectAsync(new Uri($"quic://127.0.0.1:{quicListener.Port}")).WaitAsync(Limit);
            using var quicDeviceIdentity = DeviceIdentity.Create();
            using var quicHostIdentity = DeviceIdentity.Create();
            // The peer cannot accept a QUIC stream until its first bytes are sent.
            var quicConnecting = SecureChannel.ConnectAsync(quicClientTransport, quicDeviceIdentity, Laptop,
                PeerExpectation.Paired(quicHostIdentity.PublicKey));
            var quicAccepted = await quicAccepting.WaitAsync(Limit);
            await using var quicServerTransport = quicAccepted.Transport;
            var quicHostChannel = SecureChannel.AcceptAsync(quicServerTransport, quicHostIdentity, Station,
                new Door { Paired = { quicDeviceIdentity.PublicKey } });
            await using var qDevice = new RemoteConnection(await quicConnecting.WaitAsync(Limit));
            await using var qHost = new RemoteConnection(await quicHostChannel.WaitAsync(Limit));
            qHost.Handle("echo", TestJsonContext.Default.EchoMessage, TestJsonContext.Default.EchoMessage, (msg, _) => Task.FromResult(msg));
            qDevice.Start();
            qHost.Start();
            Assert.Equal("over-quic", (await Echo(qDevice, "echo", new EchoMessage { Text = "over-quic", Times = 1 })).Text);
        }
    }

    [Fact]
    public async Task WebRtc_p2p_ignores_unauthenticated_close_and_third_party_endpoints_while_honoring_peer_close()
    {
        var (p2pA, p2pB) = await WebRtcP2pTransport.CreateLoopbackPairAsync().WaitAsync(Limit);
        await using var _ = p2pA;

        var originalRemoteA = p2pA.RemoteEndPoint;
        var listeningEndPointA = p2pB.RemoteEndPoint;

        using var rogue = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        rogue.Bind(new IPEndPoint(IPAddress.Loopback, 0));

        // Send unauthenticated close and data packets from a third-party UDP socket.
        var forgedClose = new byte[] { (byte)'O', (byte)'P', (byte)'2', (byte)'P', IceP2pEndpoint.KindClose };
        var forgedData = new byte[32];
        IceP2pEndpoint.Magic.CopyTo(forgedData, 0);
        forgedData[4] = IceP2pEndpoint.KindData;
        await rogue.SendToAsync(forgedClose, SocketFlags.None, listeningEndPointA).WaitAsync(Limit);
        await rogue.SendToAsync(forgedData, SocketFlags.None, listeningEndPointA).WaitAsync(Limit);

        // Give the receive loop a chance to process the rogue datagrams, then verify traffic still flows cleanly.
        await p2pB.SendAsync("hello-after-rogue"u8.ToArray()).AsTask().WaitAsync(Limit);
        var received = await p2pA.ReceiveAsync(1024).AsTask().WaitAsync(Limit);
        Assert.Equal("hello-after-rogue"u8.ToArray(), received);
        Assert.Equal(originalRemoteA, p2pA.RemoteEndPoint);

        await p2pA.SendAsync("reply-to-peer"u8.ToArray()).AsTask().WaitAsync(Limit);
        var reply = await p2pB.ReceiveAsync(1024).AsTask().WaitAsync(Limit);
        Assert.Equal("reply-to-peer"u8.ToArray(), reply);

        // Legitimate authenticated close from peer still terminates the transport cleanly.
        await p2pB.DisposeAsync().AsTask().WaitAsync(Limit);
        Assert.Null(await p2pA.ReceiveAsync(1024).AsTask().WaitAsync(Limit));
    }

    [Fact]
    public async Task WebRtc_p2p_bounds_fragment_count_reassemblers_and_receive_window_while_allowing_max_message()
    {
        var (p2pA, p2pB) = await WebRtcP2pTransport.CreateLoopbackPairAsync().WaitAsync(Limit);
        await using (p2pA)
        await using (p2pB)
        {
            var smallPayload = new byte[32];

            // 1. Out-of-range fragCount values (including 65535 and 0) are rejected before buffering or allocating.
            Assert.Null(p2pA.ProcessIncomingPacket(p2pB.BuildDataDatagramForTest(1, 0, ushort.MaxValue, 1, smallPayload)));
            Assert.Null(p2pA.ProcessIncomingPacket(p2pB.BuildDataDatagramForTest(1, 0, WebRtcP2pTransport.MaxFragmentCount + 1, 1, smallPayload)));
            Assert.Null(p2pA.ProcessIncomingPacket(p2pB.BuildDataDatagramForTest(1, 0, 0, 1, smallPayload)));
            Assert.Equal(0, p2pA.OutOfOrderCount);
            Assert.Equal(0, p2pA.ReassemblerCount);
            Assert.Equal(0, p2pA.ReassemblyBytes);

            // 2. Arbitrary far-future seq numbers are outside the receive window and are not buffered.
            for (uint i = 0; i < 500; i++)
            {
                p2pA.ProcessIncomingPacket(p2pB.BuildDataDatagramForTest((ushort)(i + 1), 0, 2, 1_000_000u + i, smallPayload));
            }
            Assert.Equal(0, p2pA.OutOfOrderCount);

            // Even contiguous out-of-order seqs (while seq=1 is missing) are capped at MaxReceiveWindowPackets.
            for (uint i = 0; i < WebRtcP2pTransport.MaxReceiveWindowPackets + 100; i++)
            {
                p2pA.ProcessIncomingPacket(p2pB.BuildDataDatagramForTest((ushort)(i + 1), 0, 2, 2u + i, smallPayload));
            }
            Assert.Equal(WebRtcP2pTransport.MaxReceiveWindowPackets - 1, p2pA.OutOfOrderCount);

            // 3. Many distinct incomplete msgIds in-order are bounded by MaxIncompleteReassemblers and MaxTotalReassemblyBytes.
            var (boundA, boundB) = await WebRtcP2pTransport.CreateLoopbackPairAsync().WaitAsync(Limit);
            await using (boundA)
            await using (boundB)
            {
                for (uint i = 0; i < 200; i++)
                {
                    boundA.ProcessIncomingPacket(boundB.BuildDataDatagramForTest((ushort)(i + 1), 0, 2, 1u + i, smallPayload));
                }
                Assert.True(boundA.ReassemblerCount <= WebRtcP2pTransport.MaxIncompleteReassemblers);
                Assert.True(boundA.ReassemblyBytes <= WebRtcP2pTransport.MaxTotalReassemblyBytes);
            }
        }

        // 4. Maximum valid fragmented message transfers cleanly end-to-end; oversized SendAsync is rejected.
        var (maxA, maxB) = await WebRtcP2pTransport.CreateLoopbackPairAsync().WaitAsync(Limit);
        await using var ___ = maxA;
        await using var ____ = maxB;

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await maxA.SendAsync(new byte[WebRtcP2pTransport.MaxMessageBytes + 1]).AsTask().WaitAsync(Limit));

        var maxPayload = new byte[WebRtcP2pTransport.MaxMessageBytes];
        Random.Shared.NextBytes(maxPayload);
        await maxA.SendAsync(maxPayload).AsTask().WaitAsync(Limit);
        var receivedMax = await maxB.ReceiveAsync(WebRtcP2pTransport.MaxMessageBytes).AsTask().WaitAsync(Limit);
        Assert.Equal(maxPayload, receivedMax);
    }

    [Fact]
    public void Agent_catalog_request_is_wire_compatible_with_empty_nothing_both_ways()
    {
        // Older host decoding a newer client's {"rescan":true} as Nothing succeeds cleanly.
        var encodedRequest = JsonSerializer.SerializeToUtf8Bytes(
            new AgentCatalogRequestMessage { Rescan = true },
            RemoteJsonContext.Default.AgentCatalogRequestMessage);
        Assert.NotNull(JsonSerializer.Deserialize(encodedRequest, RemoteJsonContext.Default.Nothing));

        // Newer host decoding an older client's {} (Nothing) gets Rescan == false.
        var encodedNothing = JsonSerializer.SerializeToUtf8Bytes(new Nothing(), RemoteJsonContext.Default.Nothing);
        var decoded = JsonSerializer.Deserialize(encodedNothing, RemoteJsonContext.Default.AgentCatalogRequestMessage);
        Assert.NotNull(decoded);
        Assert.False(decoded!.Rescan);
    }

    private sealed class CustomProvider(string scheme, IMessageTransport transport) : ITransportProvider
    {
        public string Scheme { get; } = scheme;
        public bool IsSupported => true;
        public Task<IMessageTransport> ConnectAsync(Uri address, CancellationToken cancellationToken = default) => Task.FromResult(transport);
    }
}
