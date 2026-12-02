using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Concurrency, ownership, cancellation, tail-retention, and callback-ordering regressions for keyed durable reports
/// ported from <c>cedcca1..a79120c</c> onto main's #83/#88 base.
/// </summary>
public sealed class CollabKeyedReportConcurrencyTests
{
    private static readonly AsyncLocal<ManualResetEventSlim?> CallbackExitSignal = new(args =>
    {
        if (args.ThreadContextChanged && args.PreviousValue is { } previous && args.CurrentValue is null)
        {
            previous.Set();
        }
    });

    private sealed class FakeBridge(string itemId, string agentId, string title, string cwd) : ICollabSessionBridge
    {
        public string ItemId => itemId;
        public string AgentId => agentId;
        public string DisplayTitle => title;
        public string WorkingDirectory => cwd;
        public bool IsBusy { get; set; }
        public bool IsConnected { get; set; } = true;
        public string? CurrentStatusDetail { get; set; }
        public List<string> DeliveredPrompts { get; } = [];
        public List<string?> Deliveries { get; } = [];
        public bool Reject { get; set; }
        public bool ThrowOnWake { get; set; }
        public ManualResetEventSlim ReadEntered { get; } = new(false);
        public ManualResetEventSlim FinishRead { get; } = new(false);
        public ManualResetEventSlim ProjectionReturned { get; } = new(false);
        public int DelayNextReport;

        public bool CanReportStructuredResult
        {
            get
            {
                if (Interlocked.Exchange(ref DelayNextReport, 0) != 0)
                {
                    CallbackExitSignal.Value = ProjectionReturned;
                    ReadEntered.Set();
                    if (!FinishRead.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException("bridge read barrier timed out");
                }
                return true;
            }
        }

        public Task<bool> DeliverCollabPromptAsync(CollabDeliveryRequest request, CancellationToken cancellationToken = default)
        {
            Deliveries.Add(request.DeliveryId);
            if (Reject) return Task.FromResult(false);
            if (ThrowOnWake) throw new IOException("fixture bridge failed");
            return DeliverCollabPromptAsync(request.PromptText, request.ThreadId, request.TaskId, cancellationToken);
        }

        public Task<bool> DeliverCollabPromptAsync(string promptText, string? threadId = null, string? taskId = null, CancellationToken cancellationToken = default)
        {
            lock (DeliveredPrompts) DeliveredPrompts.Add(promptText);
            return Task.FromResult(true);
        }

        public int CancelQueuedCollabPrompts(string? threadId = null, string? taskId = null) => 0;
        public string ReadRecentSummary(int maxTurns = 5) => "Recent summary from fake GUI bridge.";
    }

    private sealed class TempPaths(string root) : IAppPaths, IDisposable
    {
        private string _dataDirectory = Path.Combine(root, "data");
        private int _blockNext;
        private int _failOnRead;
        private int _reads;

        public bool ThrowFromBarrier { get; set; }
        public ManualResetEventSlim BlockEntered { get; } = new(false);
        public ManualResetEventSlim BlockRelease { get; } = new(false);

        public string DataDirectory
        {
            get
            {
                var read = Interlocked.Increment(ref _reads);
                if (Interlocked.CompareExchange(ref _failOnRead, 0, read) == read)
                {
                    throw new IOException("injected store failure");
                }
                if (Interlocked.CompareExchange(ref _blockNext, 0, read) == read)
                {
                    BlockEntered.Set();
                    BlockRelease.Wait(TimeSpan.FromSeconds(15));
                    if (ThrowFromBarrier) throw new IOException("barrier failure");
                }
                return _dataDirectory;
            }
            set => _dataDirectory = value;
        }

        public string CacheDirectory => Path.Combine(root, "cache");

        public void Arm() => Interlocked.Exchange(ref _reads, 0);

        public void BlockNextSave(int number = 1)
        {
            BlockEntered.Reset();
            BlockRelease.Reset();
            Arm();
            Interlocked.Exchange(ref _blockNext, number);
        }

        public void FailOnSave(int number) => Interlocked.Exchange(ref _failOnRead, number);

        public void Dispose()
        {
            BlockRelease.Set();
            BlockEntered.Dispose();
            BlockRelease.Dispose();
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false });

    private sealed class Fixture : IDisposable
    {
        public ProjectItem Parent { get; }
        public ProjectItem Worker { get; }
        public FakeBridge ParentBridge { get; }
        public FakeBridge WorkerBridge { get; }
        public TempPaths Paths { get; }
        public CollabStateStore Store { get; }
        public CollabCoordinator C { get; private set; }

        public Fixture()
        {
            var dir = Directory.CreateTempSubdirectory("octopus-keyed-conc-proj-").FullName;
            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(dir);
            Parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Parent", Surface = AgentSurface.Gui };
            Worker = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Worker", Surface = AgentSurface.Gui };
            projects.AddItem(project, Parent);
            projects.AddItem(project, Worker, activate: false);
            ParentBridge = new FakeBridge(Parent.Id, "claude", Parent.Title, dir);
            WorkerBridge = new FakeBridge(Worker.Id, "codex", Worker.Title, dir);
            Paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-keyed-conc-store-").FullName);
            Store = new CollabStateStore(Paths);
            C = Start();
        }

        private CollabCoordinator Start()
        {
            var c = new CollabCoordinator(
                AppHost.Get<IProjectService>(),
                AppHost.Get<IAgentCatalog>(),
                AppHost.Get<IAgentScanner>(),
                AppHost.Get<ISettingsStore>(),
                new CollabMcpServer(),
                store: Store);
            c.RegisterGuiSession(ParentBridge);
            c.RegisterGuiSession(WorkerBridge);
            Assert.True(c.Server.Start());
            return c;
        }

        public void Restart()
        {
            C.Dispose();
            C = Start();
        }

        public async Task<JsonObject> Call(string actor, string tool, JsonObject args, CancellationToken? ct = null)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, C.Server.EndpointUrl);
            req.Headers.Authorization = new("Bearer", C.Server.IssueToken(actor));
            req.Content = new StringContent(
                new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = 1,
                    ["method"] = "tools/call",
                    ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = args },
                }.ToJsonString(),
                Encoding.UTF8,
                "application/json");
            using var res = await Http.SendAsync(req, ct ?? TestContext.Current.CancellationToken);
            res.EnsureSuccessStatusCode();
            var envelope = JsonNode.Parse(await res.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!.AsObject();
            var toolResult = envelope["result"]!.AsObject();
            if (toolResult["isError"]?.GetValue<bool>() == true)
            {
                return new JsonObject { ["error"] = toolResult["content"]![0]!["text"]!.GetValue<string>() };
            }
            return JsonNode.Parse(toolResult["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
        }

        public Task<JsonObject> Delegate() =>
            Call(Parent.Id, "delegate_task", new JsonObject { ["target"] = Worker.Id, ["goal"] = "Inspect fixture." });

        public Task<JsonObject> Send(string thread, string text) =>
            Call(Parent.Id, "send_message", new JsonObject { ["target_session_id"] = Worker.Id, ["thread_id"] = thread, ["message"] = text });

        public Task<JsonObject> Report(string thread, string message, string outcome, string? key, string? delivery = null, string? actor = null, string? summary = null)
        {
            var args = new JsonObject
            {
                ["thread_id"] = thread,
                ["message"] = message,
                ["status"] = outcome == "needs_input" ? "continue" : outcome,
                ["outcome"] = outcome,
                ["summary"] = summary ?? message,
                ["artifacts"] = new JsonArray("  r é  ", "  r é  "),
                ["modified_files"] = new JsonArray("src/∆"),
            };
            if (key is not null) args["idempotency_key"] = key;
            if (delivery is not null) args["delivery_id"] = delivery;
            return Call(actor ?? Worker.Id, "reply_thread", args);
        }

        public Task<JsonObject> View(string actor, string taskId, string threadId) =>
            Call(actor, "await_events", new JsonObject { ["ids"] = new JsonArray(taskId, threadId), ["timeout_seconds"] = 1 });

        public void Dispose()
        {
            C.Dispose();
            Paths.Dispose();
        }
    }

    private static string Str(JsonNode node, string key) => node[key]!.GetValue<string>();

    private static async Task WaitForStoreFileAsync(Fixture fixture, CancellationToken ct)
    {
        var path = fixture.Store.FilePath;
        for (var i = 0; i < 200 && !File.Exists(path); i++)
        {
            await Task.Delay(25, ct);
        }
        Assert.True(File.Exists(path), $"Timed out waiting for the initial collaboration ledger save: {path}");
    }

    private static JsonNode Named(JsonObject view, string listKey, string idKey, string id) =>
        view[listKey]!.AsArray().Single(item => item![idKey]!.GetValue<string>() == id)!;

    private static async Task<(ProjectItem Peer, FakeBridge Bridge)> AddPeerAsync(Fixture f, string threadId)
    {
        var projects = AppHost.Get<IProjectService>();
        var peer = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Peer", Surface = AgentSurface.Gui };
        projects.AddItem(projects.Current!, peer, activate: false);
        var bridge = new FakeBridge(peer.Id, "claude", peer.Title, f.WorkerBridge.WorkingDirectory);
        f.C.RegisterGuiSession(bridge);
        await f.Call(f.Parent.Id, "send_message", new JsonObject
        {
            ["target_session_id"] = peer.Id,
            ["thread_id"] = threadId,
            ["message"] = "Join this thread.",
            ["expect_reply"] = false,
        });
        return (peer, bridge);
    }

    [AvaloniaFact, FreshApp]
    public async Task One_delivery_is_settled_only_once_across_overlapping_keyed_and_unkeyed_reports()
    {
        var ct = TestContext.Current.CancellationToken;
        using var f = new Fixture();
        var delegated = await f.Delegate();
        var taskId = Str(delegated, "task_id");
        var threadId = Str(delegated, "thread_id");
        var delivery = Str(delegated, "delivery_id");
        await Task.Delay(550, ct);

        f.Paths.BlockNextSave();
        var saving = f.Report(threadId, "reserved final A", "blocked", "overlap", delivery);
        Assert.True(await Task.Run(() => f.Paths.BlockEntered.Wait(TimeSpan.FromSeconds(5))));
        JsonObject sameKey, otherKey, unkeyed;
        try
        {
            sameKey = await f.Report(threadId, "same key while saving", "blocked", "overlap", delivery);
            otherKey = await f.Report(threadId, "other key while saving", "agreed", "second-key", delivery);
            unkeyed = await f.Report(threadId, "interleaving final B", "agreed", null, delivery);
        }
        finally
        {
            f.Paths.BlockRelease.Set();
        }
        var first = await saving;
        var later = await f.Report(threadId, "sequential stale delivery", "agreed", "different", delivery);
        var view = await f.View(f.Parent.Id, taskId, threadId);
        var wakes = f.ParentBridge.DeliveredPrompts.Count;

        Assert.True(sameKey.ContainsKey("error"));
        Assert.True(otherKey.ContainsKey("error"));
        Assert.True(unkeyed.ContainsKey("error"));
        Assert.False(first.ContainsKey("error"));
        Assert.True(later.ContainsKey("error"));
        Assert.Equal(delivery, Str(first, "delivery_id"));
        Assert.Equal(1, wakes);
        Assert.Equal("blocked", Str(Named(view, "tasks", "task_id", taskId), "outcome"));

        f.Restart();
        var replay = await f.Report(threadId, "retry after restart", "agreed", "overlap", delivery);
        Assert.True(replay["deduplicated"]!.GetValue<bool>());
        Assert.Equal("blocked", Str(replay["structured_result"]!, "outcome"));
        Assert.Equal(wakes, f.ParentBridge.DeliveredPrompts.Count);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_reservation_without_a_later_delivery_does_not_steal_a_concurrent_request()
    {
        var ct = TestContext.Current.CancellationToken;
        using var f = new Fixture();
        var delegated = await f.Delegate();
        var taskId = Str(delegated, "task_id");
        var threadId = Str(delegated, "thread_id");
        var initialDelivery = Str(delegated, "delivery_id");

        // Part 1: after continue(D1), an omitted keyed final anchors to D1 (#88) and does NOT steal D2 arriving during save.
        Assert.False((await f.Report(threadId, "initial progress", "continue", "progress", initialDelivery)).ContainsKey("error"));
        await Task.Delay(550, ct);

        f.Paths.BlockNextSave();
        var anchoredFinal = f.Report(threadId, "pre-follow-up final", "agreed", "anchored-at-save");
        Assert.True(await Task.Run(() => f.Paths.BlockEntered.Wait(TimeSpan.FromSeconds(5))));
        JsonObject sentDuringAnchored;
        try
        {
            sentDuringAnchored = await f.Send(threadId, "New independent request during anchored save.");
        }
        finally
        {
            f.Paths.BlockRelease.Set();
        }
        var firstFinal = await anchoredFinal;
        Assert.False(sentDuringAnchored.ContainsKey("error"));
        var secondDelivery = f.WorkerBridge.Deliveries[1]!;
        Assert.Equal(initialDelivery, Str(firstFinal, "delivery_id"));

        // D2 is still open and settled cleanly by its own report; task keeps D1.
        var answerD2 = await f.Report(threadId, "answer D2", "blocked", "next-d2", secondDelivery);
        Assert.Equal(secondDelivery, Str(answerD2, "delivery_id"));
        Assert.Equal(initialDelivery, Str(Named(await f.View(f.Parent.Id, taskId, threadId), "tasks", "task_id", taskId), "result_delivery_id"));

        // Part 2: with NO running task and NO open pending, a supplemental keyed report resolves null delivery and
        // still does not steal D3 arriving during its save.
        await Task.Delay(550, ct);
        f.Paths.BlockNextSave();
        var unbound = f.Report(threadId, "unbound supplement", "agreed", "empty-at-save");
        Assert.True(await Task.Run(() => f.Paths.BlockEntered.Wait(TimeSpan.FromSeconds(5))));
        try
        {
            Assert.False((await f.Send(threadId, "Request D3 during unbound save.")).ContainsKey("error"));
        }
        finally
        {
            f.Paths.BlockRelease.Set();
        }
        var unboundAck = await unbound;
        var thirdDelivery = f.WorkerBridge.Deliveries[2]!;
        Assert.Null(unboundAck["delivery_id"]);
        Assert.Equal(thirdDelivery, Str(await f.Report(threadId, "answer D3", "agreed", "next-d3", thirdDelivery), "delivery_id"));

        f.Restart();
        var replayUnbound = await f.Report(threadId, "changed", "blocked", "empty-at-save");
        Assert.True(replayUnbound["deduplicated"]!.GetValue<bool>());
        Assert.Null(replayUnbound["delivery_id"]);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_bound_keyed_report_reaches_the_delivery_owner_and_leaves_foreign_tasks_running()
    {
        using var f = new Fixture();
        var delegated = await f.Delegate();
        var taskId = Str(delegated, "task_id");
        var threadId = Str(delegated, "thread_id");
        var (peer, peerBridge) = await AddPeerAsync(f, threadId);
        var peerPromptsBefore = peerBridge.DeliveredPrompts.Count;

        await f.Call(peer.Id, "send_message", new JsonObject
        {
            ["target_session_id"] = f.Worker.Id,
            ["thread_id"] = threadId,
            ["message"] = "Independent follow-up from peer.",
        });
        var d1 = f.WorkerBridge.Deliveries[0]!;
        var d2 = f.WorkerBridge.Deliveries[1]!;

        // Settling peer's D2 first must wake peer, leave parent's task Running, and record inbox owner as peer.
        var secondResponse = await f.Report(threadId, "Result for peer", "blocked", "D2", d2);
        Assert.Equal(peer.Id, Str(secondResponse, "delivered_to"));
        var during = await f.View(f.Parent.Id, taskId, threadId);
        Assert.Equal("running", Str(Named(during, "tasks", "task_id", taskId), "status"));
        Assert.Null(Named(during, "tasks", "task_id", taskId)["result_delivery_id"]);

        // Settling parent's D1 wakes parent and finishes parent's task; reusing D1 with a new key is rejected.
        var firstResponse = await f.Report(threadId, "Result for lead", "agreed", "D1", d1);
        Assert.Equal(f.Parent.Id, Str(firstResponse, "delivered_to"));
        Assert.True((await f.Report(threadId, "stale D1", "agreed", "stale", d1)).ContainsKey("error"));
        Assert.Equal("completed", Str(Named(await f.View(f.Parent.Id, taskId, threadId), "tasks", "task_id", taskId), "status"));
        Assert.Single(f.ParentBridge.DeliveredPrompts);
        Assert.Equal(peerPromptsBefore + 1, peerBridge.DeliveredPrompts.Count);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_competing_keyed_report_cannot_finish_a_claimed_task_across_retries_and_restart()
    {
        var ct = TestContext.Current.CancellationToken;
        using var f = new Fixture();
        var delegated = await f.Delegate();
        var taskId = Str(delegated, "task_id");
        var threadId = Str(delegated, "thread_id");
        var d1 = Str(delegated, "delivery_id");
        var (peer, _) = await AddPeerAsync(f, threadId);
        await f.Call(peer.Id, "send_message", new JsonObject
        {
            ["target_session_id"] = f.Worker.Id,
            ["thread_id"] = threadId,
            ["message"] = "Separate request.",
        });
        var d2 = f.WorkerBridge.Deliveries.Last()!;

        await Task.Delay(550, ct);
        f.Paths.BlockNextSave();
        var ownerTask = f.Report(threadId, "Still working for owner", "continue", "owner", d1);
        Assert.True(await Task.Run(() => f.Paths.BlockEntered.Wait(TimeSpan.FromSeconds(5))));
        Task<JsonObject> competingTask;
        JsonObject whileSaving;
        try
        {
            competingTask = f.Report(threadId, "Other writer says blocked", "blocked", "other");
            await Task.Delay(100, ct);
            whileSaving = await f.Report(threadId, "foreign duplicate", "blocked", "other").WaitAsync(TimeSpan.FromSeconds(2), ct);
        }
        finally
        {
            f.Paths.BlockRelease.Set();
        }
        var owner = await ownerTask;
        var other = await competingTask;
        Assert.False(owner.ContainsKey("error"));
        Assert.False(other.ContainsKey("error"));
        Assert.Contains("being saved", Str(whileSaving, "error"), StringComparison.Ordinal);

        var view = await f.View(f.Parent.Id, taskId, threadId);
        Assert.Equal("running", Str(Named(view, "tasks", "task_id", taskId), "status"));
        Assert.Equal("continue", Str(Named(view, "tasks", "task_id", taskId), "outcome"));
        Assert.Equal(d1, Str(Named(view, "tasks", "task_id", taskId), "result_delivery_id"));

        // Peer's D2 still finishes independently.
        var peerDone = await f.Report(threadId, "Finish D2", "agreed", "peer-d2", d2);
        Assert.Equal(d2, Str(peerDone, "delivery_id"));

        var leadWakes = f.ParentBridge.Deliveries.Count;
        f.Restart();
        var otherReplay = await f.Report(threadId, "mutated after restart", "agreed", "other");
        var ownerReplay = await f.Report(threadId, "mutated owner", "blocked", "owner");
        Assert.True(otherReplay["deduplicated"]!.GetValue<bool>());
        Assert.Null(otherReplay["delivery_id"]);
        Assert.Equal(peer.Id, Str(otherReplay, "recipient_session_id"));
        Assert.Equal(d1, Str(ownerReplay, "delivery_id"));
        Assert.Equal(leadWakes, f.ParentBridge.Deliveries.Count);
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("automatic")]
    [InlineData("inferred")]
    [InlineData("cancel-task")]
    public async Task A_claimed_delivery_survives_automatic_fallback_omitted_report_and_cancellation(string mode)
    {
        var ct = TestContext.Current.CancellationToken;
        using var f = new Fixture();
        var delegated = await f.Delegate();
        var taskId = Str(delegated, "task_id");
        var threadId = Str(delegated, "thread_id");
        var d1 = Str(delegated, "delivery_id");
        await Task.Delay(550, ct);

        f.Paths.BlockNextSave();
        var waiting = f.Report(threadId, "Explicit terminal result", "agreed", "claim", d1);
        Assert.True(await Task.Run(() => f.Paths.BlockEntered.Wait(TimeSpan.FromSeconds(5))));
        try
        {
            if (mode == "automatic")
            {
                f.C.NotifyTurnCompleted(f.Worker.Id, "Premature fallback", new CollabTurnRef(threadId, taskId, d1));
                var until = DateTimeOffset.UtcNow.AddMilliseconds(350);
                while (f.C.FindThread(threadId)!.Messages.Last().Text != "Premature fallback" && DateTimeOffset.UtcNow < until)
                {
                    await Task.Delay(15, ct);
                }
            }
            else if (mode == "inferred")
            {
                Assert.False((await f.Report(threadId, "Unkeyed terminal result", "blocked", null)).ContainsKey("error"));
            }
            else
            {
                Assert.False((await f.Call(f.Parent.Id, "cancel_task", new JsonObject { ["task_id"] = taskId, ["reason"] = "No longer needed" })).ContainsKey("error"));
            }
        }
        finally
        {
            f.Paths.BlockRelease.Set();
        }
        var ack = await waiting;
        Assert.False(ack.ContainsKey("error"));
        var view = await f.View(f.Parent.Id, taskId, threadId);
        if (mode == "cancel-task")
        {
            Assert.Equal("cancelled", Str(Named(view, "tasks", "task_id", taskId), "status"));
            Assert.Equal("cancelled", Str(Named(view, "threads", "thread_id", threadId), "status"));
        }
        else
        {
            Assert.Equal("agreed", Str(Named(view, "tasks", "task_id", taskId), "outcome"));
        }
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("owner")]
    [InlineData("other")]
    [InlineData("failure")]
    public async Task A_late_claimed_automatic_fallback_preserves_acknowledged_state_across_callback_and_restart(string mode)
    {
        var ct = TestContext.Current.CancellationToken;
        using var f = new Fixture();
        var delegated = await f.Delegate();
        var threadId = Str(delegated, "thread_id");
        var taskId = Str(delegated, "task_id");
        var d1 = Str(delegated, "delivery_id");
        var (peer, peerBridge) = await AddPeerAsync(f, threadId);
        await f.Call(peer.Id, "send_message", new JsonObject
        {
            ["target_session_id"] = f.Worker.Id,
            ["thread_id"] = threadId,
            ["message"] = "Separate D2.",
        });
        var d2 = f.WorkerBridge.Deliveries.Last()!;
        var lead0 = f.ParentBridge.Deliveries.Count;
        var peer0 = peerBridge.Deliveries.Count;

        await Task.Delay(550, ct);
        await WaitForStoreFileAsync(f, ct);
        var initialBytes = File.ReadAllBytes(f.Store.FilePath);
        f.Paths.BlockNextSave();
        f.Paths.ThrowFromBarrier = mode == "failure";
        var request = f.Report(threadId, "Explicit message", "blocked", "settle", d1, summary: "Independent owner summary");
        Assert.True(await Task.Run(() => f.Paths.BlockEntered.Wait(TimeSpan.FromSeconds(5))));

        JsonObject ack;
        try
        {
            Interlocked.Exchange(ref f.WorkerBridge.DelayNextReport, 1);
            f.C.NotifyTurnCompleted(f.Worker.Id, "Late D1 text", new CollabTurnRef(threadId, taskId, d1));
            Assert.True(await Task.Run(() => f.WorkerBridge.ReadEntered.Wait(TimeSpan.FromSeconds(5))));
            f.Paths.BlockRelease.Set();
            ack = await request;
            if (mode == "other")
            {
                Assert.False((await f.Report(threadId, "D2 answer", "agreed", "finish-D2", d2, summary: "D2 summary")).ContainsKey("error"));
            }
        }
        finally
        {
            f.Paths.BlockRelease.Set();
            f.WorkerBridge.FinishRead.Set();
        }
        Assert.True(await Task.Run(() => f.WorkerBridge.ProjectionReturned.Wait(TimeSpan.FromSeconds(5))));

        if (mode == "failure")
        {
            Assert.True(ack.ContainsKey("error"));
            Assert.Equal("Late D1 text", f.C.FindThread(threadId)!.Messages.Last().Text);
            Assert.Null(f.C.FindThread(threadId)!.Messages.Last().DeliveryId);
            Assert.Equal(CollabTaskStatus.Running, f.C.GetTasksForItem(f.Parent.Id).Single().Status);
            Assert.Equal(0, f.ParentBridge.Deliveries.Count - lead0);

            ack = await f.Report(threadId, "Explicit message", "blocked", "settle", d1, summary: "Independent owner summary");
            Assert.False(ack["deduplicated"]!.GetValue<bool>());
        }
        else
        {
            Assert.NotEqual(initialBytes, File.ReadAllBytes(f.Store.FilePath));
        }

        var messageCountAfterSettle = f.C.FindThread(threadId)!.Messages.Count;
        var liveReplay = await f.Report(threadId, "Mutated live", "agreed", "settle", d2);
        f.Restart();
        f.C.RegisterGuiSession(peerBridge);
        var restoredReplay = await f.Report(threadId, "Mutated after restart", "agreed", "settle", d2);

        foreach (var receipt in new[] { ack, liveReplay, restoredReplay })
        {
            Assert.Equal(Str(ack, "event_id"), Str(receipt, "event_id"));
            Assert.Equal(Str(ack, "reply_id"), Str(receipt, "reply_id"));
            Assert.Equal(d1, Str(receipt, "delivery_id"));
            Assert.Equal(f.Parent.Id, Str(receipt, "recipient_session_id"));
            Assert.Equal("blocked", Str(receipt, "outcome"));
            Assert.Equal("Independent owner summary", Str(receipt, "summary"));
        }
        Assert.True(liveReplay["deduplicated"]!.GetValue<bool>());
        Assert.True(restoredReplay["deduplicated"]!.GetValue<bool>());

        var finalView = await f.View(f.Parent.Id, taskId, threadId);
        var th = Named(finalView, "threads", "thread_id", threadId);
        var owner = Named(finalView, "tasks", "task_id", taskId);
        Assert.Equal(mode == "other" ? "agreed" : "blocked", Str(th, "status"));
        Assert.Equal(mode == "other" ? "D2 answer" : "Explicit message", Str(th, "latest_message"));
        Assert.Equal(mode == "other" ? d2 : d1, Str(th, "delivery_id"));
        Assert.Equal("failed", Str(owner, "status"));
        Assert.Equal("blocked", Str(owner, "outcome"));
        Assert.Equal(d1, Str(owner, "result_delivery_id"));
        Assert.Equal("Independent owner summary", Str(owner["structured_result"]!, "summary"));
        Assert.Equal(messageCountAfterSettle, f.C.FindThread(threadId)!.Messages.Count);
        Assert.Equal(1, f.ParentBridge.Deliveries.Count - lead0);
        Assert.Equal(mode == "other" ? 1 : 0, peerBridge.Deliveries.Count - peer0);
    }

    [AvaloniaFact, FreshApp]
    public async Task Retrying_an_aged_out_key_outside_the_40_message_tail_returns_receipt_without_mutating_thread()
    {
        using var f = new Fixture();
        var delegated = await f.Delegate();
        var taskId = Str(delegated, "task_id");
        var threadId = Str(delegated, "thread_id");

        var early = await f.Report(threadId, "early progress", "continue", "early");
        for (var i = 0; i < 40; i++)
        {
            Assert.False((await f.Report(threadId, "round " + i, "continue", null)).ContainsKey("error"));
        }
        var final = await f.Report(threadId, "finished", "agreed", "final");
        var hopsBefore = f.C.FindThread(threadId)!.Hops;
        var wakesBefore = f.ParentBridge.DeliveredPrompts.Count;

        f.Restart();
        var retry = await f.Report(threadId, "after trimming", "blocked", "early");
        var after = await f.View(f.Parent.Id, taskId, threadId);
        var th = Named(after, "threads", "thread_id", threadId);

        Assert.True(retry["deduplicated"]!.GetValue<bool>());
        Assert.Equal(Str(early, "event_id"), Str(retry, "event_id"));
        Assert.Equal("early progress", Str(retry, "summary"));
        Assert.Equal("agreed", Str(th, "status"));
        Assert.Equal("finished", Str(th, "latest_message"));
        Assert.Equal(hopsBefore, th["hops"]!.GetValue<int>());
        Assert.Equal(Str(final, "delivery_id"), Str(th, "delivery_id"));
        Assert.Equal(wakesBefore, f.ParentBridge.DeliveredPrompts.Count);
    }

    [AvaloniaFact, FreshApp]
    public async Task Client_disconnect_during_save_commits_and_retry_deduplicates_with_single_wake()
    {
        var ct = TestContext.Current.CancellationToken;
        using var f = new Fixture();
        var delegated = await f.Delegate();
        var threadId = Str(delegated, "thread_id");
        var d1 = Str(delegated, "delivery_id");
        await Task.Delay(550, ct);

        f.Paths.BlockNextSave();
        using var cancelled = new CancellationTokenSource();
        var first = f.Call(
            f.Worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Committed despite disconnect",
                ["outcome"] = "agreed",
                ["delivery_id"] = d1,
                ["idempotency_key"] = "lost-ack",
            },
            cancelled.Token);
        Assert.True(await Task.Run(() => f.Paths.BlockEntered.Wait(TimeSpan.FromSeconds(5))));

        var observedCancel = false;
        try
        {
            cancelled.Cancel();
            try { await first; }
            catch (OperationCanceledException) { observedCancel = true; }
        }
        finally
        {
            f.Paths.BlockRelease.Set();
        }

        var until = DateTimeOffset.UtcNow.AddSeconds(5);
        while (f.ParentBridge.Deliveries.Count == 0 && DateTimeOffset.UtcNow < until) await Task.Delay(20, ct);
        Assert.True(observedCancel);

        var retry = await f.Report(threadId, "after disconnect", "blocked", "lost-ack", d1);
        f.Restart();
        var afterRestart = await f.Report(threadId, "after restart", "blocked", "lost-ack", d1);

        Assert.True(retry["deduplicated"]!.GetValue<bool>());
        Assert.Equal(d1, Str(retry, "delivery_id"));
        Assert.Equal(Str(retry, "event_id"), Str(afterRestart, "event_id"));
        Assert.Single(f.ParentBridge.Deliveries);
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("rejected", "failed")]
    [InlineData("threw", "ambiguous")]
    public async Task Failed_and_throwing_wake_bridges_record_honest_states_and_never_resend(string mode, string expectedRetryDelivery)
    {
        var ct = TestContext.Current.CancellationToken;
        using var f = new Fixture();
        var delegated = await f.Delegate();
        var threadId = Str(delegated, "thread_id");
        var d1 = Str(delegated, "delivery_id");
        await Task.Delay(550, ct);

        f.ParentBridge.Reject = mode == "rejected";
        f.ParentBridge.ThrowOnWake = mode == "threw";

        var first = await f.Report(threadId, "wake status", "agreed", "wake-key", d1);
        if (mode == "rejected") Assert.Equal("failed", Str(first, "delivery"));
        else Assert.True(first.ContainsKey("error"));

        var liveRetry = await f.Report(threadId, "different", "blocked", "wake-key");
        f.Restart();
        var restartRetry = await f.Report(threadId, "restart", "blocked", "wake-key");

        Assert.True(liveRetry["deduplicated"]!.GetValue<bool>());
        Assert.Equal(expectedRetryDelivery, Str(liveRetry, "delivery"));
        Assert.True(restartRetry["deduplicated"]!.GetValue<bool>());
        Assert.Equal(expectedRetryDelivery, Str(restartRetry, "delivery"));
        Assert.Equal(Str(liveRetry, "event_id"), Str(restartRetry, "event_id"));
        Assert.Single(f.ParentBridge.Deliveries);
    }

    private static void AssertSameSettledReceipt(JsonObject first, JsonObject replay)
    {
        Assert.False(first["deduplicated"]!.GetValue<bool>());
        Assert.True(replay["deduplicated"]!.GetValue<bool>());
        foreach (var field in new[]
        {
            "thread_id", "round", "status", "recorded", "event_id", "seq", "delivery",
            "delivered_to", "recipient_session_id", "wakeup_delivered", "reply_id",
            "delivery_id", "outcome", "summary", "artifacts", "modified_files",
            "exit_reason", "structured_result",
        })
        {
            Assert.True(JsonNode.DeepEquals(first[field], replay[field]),
                $"Mismatch on '{field}': first={first[field]?.ToJsonString()} replay={replay[field]?.ToJsonString()}");
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Concurrent_send_during_save_keeps_settled_receipt_round_across_live_and_restarted_replays()
    {
        var ct = TestContext.Current.CancellationToken;
        using var f = new Fixture();
        var delegated = await f.Delegate();
        var thread = Str(delegated, "thread_id");
        var delivery = Str(delegated, "delivery_id");
        await Task.Delay(550, ct);

        f.Paths.BlockNextSave();
        var writing = f.Report(thread, "final report", "agreed", "round-key", delivery);
        Assert.True(await Task.Run(() => f.Paths.BlockEntered.Wait(TimeSpan.FromSeconds(5))));
        try
        {
            Assert.False((await f.Send(thread, "a concurrent follow-up")).ContainsKey("error"));
        }
        finally
        {
            f.Paths.BlockRelease.Set();
        }

        var first = await writing;
        Assert.Equal(3, first["round"]!.GetValue<int>());
        var liveReplay = await f.Report(thread, "mutated retry", "blocked", "round-key", delivery);
        AssertSameSettledReceipt(first, liveReplay);

        // Even after later messages age the original message past the 40-message persisted tail, restart replay keeps round 3.
        for (var i = 0; i < 41; i++)
        {
            Assert.False((await f.Report(thread, "tail " + i, "continue", null)).ContainsKey("error"));
        }
        var wakesBeforeRestart = f.ParentBridge.DeliveredPrompts.Count;
        f.Restart();
        var restored = await f.Report(thread, "mutated after restart", "blocked", "round-key", delivery);
        AssertSameSettledReceipt(first, restored);
        Assert.Equal(wakesBeforeRestart, f.ParentBridge.DeliveredPrompts.Count);
    }

    [AvaloniaFact, FreshApp]
    public async Task Inline_await_delivery_replays_delivered_via_await_live_and_after_restart()
    {
        var ct = TestContext.Current.CancellationToken;
        using var f = new Fixture();
        var delegated = await f.Delegate();
        var thread = Str(delegated, "thread_id");
        var task = Str(delegated, "task_id");
        var delivery = Str(delegated, "delivery_id");
        await f.View(f.Parent.Id, task, thread);

        var watching = f.Call(f.Parent.Id, "await_events", new JsonObject
        {
            ["ids"] = new JsonArray(task, thread),
            ["timeout_seconds"] = 5,
        });
        for (var i = 0; i < 80 && f.C.PendingAwaitCount == 0; i++) await Task.Delay(25, ct);
        Assert.True(f.C.PendingAwaitCount > 0);
        Assert.False(watching.IsCompleted);

        var first = await f.Report(thread, "inline", "agreed", "inline-key", delivery);
        await watching;
        Assert.Equal("delivered_via_await", Str(first, "delivery"));
        Assert.Equal(f.Parent.Id, Str(first, "delivered_to"));
        Assert.True(first["wakeup_delivered"]!.GetValue<bool>());
        Assert.Empty(f.ParentBridge.DeliveredPrompts);

        var liveReplay = await f.Report(thread, "mutated inline", "blocked", "inline-key", delivery);
        AssertSameSettledReceipt(first, liveReplay);

        // Disk keeps canonical ledger event state "delivered" while preserving delivery="delivered_via_await" in payload.
        var disk = JsonNode.Parse(File.ReadAllText(f.Store.FilePath))!;
        var row = disk["inbox"]!.AsArray().Single(e => Str(e!, "event_id") == Str(first, "event_id"))!;
        Assert.Equal("delivered", Str(row, "state"));

        f.Restart();
        var restored = await f.Report(thread, "mutated after restart", "blocked", "inline-key", delivery);
        AssertSameSettledReceipt(first, restored);
        Assert.Empty(f.ParentBridge.DeliveredPrompts);
    }

    [AvaloniaFact, FreshApp]
    public async Task Concurrent_send_and_inline_await_delivery_both_persist_across_replay_and_restart()
    {
        var ct = TestContext.Current.CancellationToken;
        using var f = new Fixture();
        var delegated = await f.Delegate();
        var thread = Str(delegated, "thread_id");
        var task = Str(delegated, "task_id");
        var delivery = Str(delegated, "delivery_id");
        await f.View(f.Parent.Id, task, thread);
        await Task.Delay(550, ct);

        f.Paths.BlockNextSave();
        var writing = f.Report(thread, "inline after concurrent send", "agreed", "both-key", delivery);
        Assert.True(await Task.Run(() => f.Paths.BlockEntered.Wait(TimeSpan.FromSeconds(5))));
        Task<JsonObject> watching;
        try
        {
            Assert.False((await f.Send(thread, "concurrent send before inline wait")).ContainsKey("error"));
            watching = f.Call(f.Parent.Id, "await_events", new JsonObject
            {
                ["ids"] = new JsonArray(task, thread),
                ["timeout_seconds"] = 5,
            });
            for (var i = 0; i < 80 && f.C.PendingAwaitCount == 0; i++) await Task.Delay(25, ct);
            Assert.True(f.C.PendingAwaitCount > 0);
        }
        finally
        {
            f.Paths.BlockRelease.Set();
        }

        var first = await writing;
        await watching;
        Assert.Equal(3, first["round"]!.GetValue<int>());
        Assert.Equal("delivered_via_await", Str(first, "delivery"));
        Assert.Empty(f.ParentBridge.DeliveredPrompts);

        var liveReplay = await f.Report(thread, "changed", "blocked", "both-key", delivery);
        AssertSameSettledReceipt(first, liveReplay);

        f.Restart();
        var restored = await f.Report(thread, "changed after restart", "blocked", "both-key", delivery);
        AssertSameSettledReceipt(first, restored);
        Assert.Empty(f.ParentBridge.DeliveredPrompts);
    }
}
