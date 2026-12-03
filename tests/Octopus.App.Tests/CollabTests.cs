using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.Agents.Signals;
using Octopus.App.Collab;
using Octopus.App.Collab.Ledger;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Settings.Agents;
using Octopus.App.Shell;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class CollabTests
{
    private sealed class FakeGuiBridge(string itemId, string agentId, string title, string cwd) : ICollabSessionBridge
    {
        public string ItemId => itemId;
        public string AgentId => agentId;
        public string DisplayTitle => title;
        public string WorkingDirectory => cwd;
        public bool IsBusy { get; set; }
        public bool IsConnected { get; set; } = true;
        public string? CurrentStatusDetail { get; set; }
        private readonly object _promptGate = new();
        public List<string> DeliveredPrompts { get; } = [];
        public List<(string? ThreadId, string? TaskId)> CancelledLookups { get; } = [];
        public List<string> CancelledDeliveryIds { get; } = [];
        public string Summary { get; set; } = "Recent summary from fake GUI bridge.";
        public bool SupportsExactDeliveryWithdrawal => true;
        public bool TracksActiveDelivery { get; set; }
        public string? ActiveTurnDeliveryId { get; set; }

        public Task<bool> DeliverCollabPromptAsync(string promptText, string? threadId = null, string? taskId = null, CancellationToken cancellationToken = default)
        {
            lock (_promptGate)
            {
                DeliveredPrompts.Add(promptText);
            }
            return Task.FromResult(true);
        }

        public bool HasPromptContaining(string value)
        {
            lock (_promptGate)
            {
                return DeliveredPrompts.Any(p => p.Contains(value, StringComparison.Ordinal));
            }
        }

        public int CancelQueuedCollabPrompts(string? threadId = null, string? taskId = null)
        {
            CancelledLookups.Add((threadId, taskId));
            return 1;
        }

        public int CancelQueuedCollabPrompts(CollabTurnRef target)
        {
            CancelledLookups.Add((target.ThreadId, target.TaskId));
            if (!string.IsNullOrWhiteSpace(target.DeliveryId))
            {
                CancelledDeliveryIds.Add(target.DeliveryId);
            }
            return 1;
        }

        public string ReadRecentSummary(int maxTurns = 5) => Summary;

        public int TurnCancellations;

        public Task CancelActiveTurnAsync()
        {
            Interlocked.Increment(ref TurnCancellations);
            return Task.CompletedTask;
        }
    }

    private static JsonObject Body(JsonObject toolResult) =>
        JsonNode.Parse(toolResult["content"]![0]!["text"]!.GetValue<string>())!.AsObject();

    private static string MessageText(JsonObject toolResult) =>
        toolResult["content"]![0]!["text"]!.GetValue<string>();

    private static async Task<(ProjectItem Parent, FakeGuiBridge Bridge, CollabCoordinator Coordinator, string Dir)> SetUpParentAsync(string prefix)
    {
        await Task.Yield();
        var dir = Directory.CreateTempSubdirectory(prefix).FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Main", Surface = AgentSurface.Gui };
        projects.AddItem(project, parent);
        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        coordinator.Server.Start();
        var bridge = new FakeGuiBridge(parent.Id, "claude", parent.Title, dir);
        coordinator.RegisterGuiSession(bridge);
        return (parent, bridge, coordinator, dir);
    }

    private static void HoldDelegatedGuiTurnsInFlight()
    {
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        fakeFactory.ConfigureNext = session =>
        {
            session.PromptHandler = async (_, _, _, token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return new Octopus.Acp.Protocol.AcpPromptResult { StopReason = "cancelled" };
            };
        };
    }

    private static async Task<JsonObject> DelegateAsync(CollabCoordinator coordinator, string callerId, string title, CancellationToken ct)
    {
        HoldDelegatedGuiTurnsInFlight();
        var res = await coordinator.CallToolAsync(
            callerId,
            "delegate_task",
            new JsonObject { ["target"] = "codex", ["title"] = title, ["goal"] = title, ["surface"] = "gui" },
            ct);
        Assert.Null(res["isError"]);
        return Body(res);
    }

    private static Task<JsonObject> AwaitEventsAsync(CollabCoordinator coordinator, string callerId, int timeoutSeconds, CancellationToken ct, params string[] ids)
    {
        var args = new JsonObject { ["timeout_seconds"] = timeoutSeconds };
        if (ids.Length > 0) args["ids"] = new JsonArray(ids.Select(i => (JsonNode)JsonValue.Create(i)!).ToArray());
        return coordinator.CallToolAsync(callerId, "await_events", args, ct);
    }

    private static string PendingDelivery(CollabCoordinator coordinator, string target, string caller, string threadId)
    {
        var ledger = (CollabLedger)typeof(CollabCoordinator)
            .GetField("_ledger", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(coordinator)!;
        lock (ledger.Gate)
        {
            return ledger.Pending[target]
                .Single(p => p.CallerItemId == caller && p.ThreadId == threadId && !p.SettledExplicitly)
                .DeliveryId!;
        }
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("agreed")]
    [InlineData("blocked")]
    public async Task Omitted_final_after_completion_does_not_consume_another_callers_queued_delivery(string repeatOutcome)
    {
        var ct = TestContext.Current.CancellationToken;
        var (parent, _, coordinator, dir) = await SetUpParentAsync("octopus-pr88-omitted-");
        var delegated = await DelegateAsync(coordinator, parent.Id, "First active request", ct);
        var childId = delegated["session_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var original = delegated["delivery_id"]!.GetValue<string>();
        var childBridge = new FakeGuiBridge(childId, "codex", "Worker", dir)
        {
            TracksActiveDelivery = true,
            ActiveTurnDeliveryId = original,
        };
        coordinator.RegisterGuiSession(childBridge);

        var contributor = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "agy", Title = "Contributor", Surface = AgentSurface.Gui };
        AppHost.Get<IProjectService>().AddItem(AppHost.Get<IProjectService>().FindProjectOf(parent.Id)!, contributor, activate: false);
        var contributorBridge = new FakeGuiBridge(contributor.Id, "agy", contributor.Title, dir);
        coordinator.RegisterGuiSession(contributorBridge);
        var sent = await coordinator.CallToolAsync(
            contributor.Id,
            "send_message",
            new JsonObject
            {
                ["target_session_id"] = childId,
                ["thread_id"] = threadId,
                ["message"] = "future request",
                ["expect_reply"] = true,
            },
            ct);
        Assert.Null(sent["isError"]);
        var other = PendingDelivery(coordinator, childId, contributor.Id, threadId);
        Assert.NotEqual(original, other);

        var final = await coordinator.CallToolAsync(
            childId,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["delivery_id"] = original,
                ["message"] = "first report",
                ["outcome"] = "agreed",
            },
            ct);
        Assert.Null(final["isError"]);
        var threadBefore = coordinator.FindThread(threadId)!;
        var messagesBefore = threadBefore.Messages.Count;
        var hopsBefore = threadBefore.Hops;
        var statusBefore = threadBefore.StatusKey;
        var contributorPromptsBefore = contributorBridge.DeliveredPrompts.Count;

        var omitted = await coordinator.CallToolAsync(
            childId,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "first report",
                ["outcome"] = repeatOutcome,
            },
            ct);
        // A typed repeat of the closed turn is refused without appending, advancing hops, changing status or waking.
        Assert.True(omitted["isError"]?.GetValue<bool>());
        Assert.Null(omitted["delivery_id"]);
        var threadAfter = coordinator.FindThread(threadId)!;
        Assert.Equal(messagesBefore, threadAfter.Messages.Count);
        Assert.Equal(hopsBefore, threadAfter.Hops);
        Assert.Equal(statusBefore, threadAfter.StatusKey);
        Assert.Equal(contributorPromptsBefore, contributorBridge.DeliveredPrompts.Count);
        Assert.Equal(other, PendingDelivery(coordinator, childId, contributor.Id, threadId));
        // The contributor's prompt becomes the admitted turn before it reports.
        childBridge.ActiveTurnDeliveryId = other;

        var contributorReport = await coordinator.CallToolAsync(
            childId,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["delivery_id"] = other,
                ["message"] = "future result",
                ["outcome"] = "blocked",
            },
            ct);
        Assert.Null(contributorReport["isError"]);
        var task = coordinator.GetTasksForItem(parent.Id).Single();
        Assert.Equal(CollabTaskStatus.Completed, task.Status);
        Assert.Equal(original, task.ResultDeliveryId);
    }

    [AvaloniaFact, FreshApp]
    public async Task Deduplicated_delegate_receipt_includes_the_creation_delivery_id()
    {
        var ct = TestContext.Current.CancellationToken;
        var (parent, _, coordinator, _) = await SetUpParentAsync("octopus-pr88-dedup-receipt-");
        var first = await DelegateAsync(coordinator, parent.Id, "Dedup receipt", ct);
        var duplicate = await DelegateAsync(coordinator, parent.Id, "Dedup receipt", ct);

        Assert.True(duplicate["deduplicated"]!.GetValue<bool>());
        Assert.Equal(first["task_id"]!.GetValue<string>(), duplicate["task_id"]!.GetValue<string>());
        Assert.Equal(first["delivery_id"]!.GetValue<string>(), duplicate["delivery_id"]!.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Thread_only_same_turn_progress_and_final_use_the_admitted_delivery()
    {
        var ct = TestContext.Current.CancellationToken;
        var (parent, _, coordinator, dir) = await SetUpParentAsync("octopus-pr88-thread-only-");
        var projects = AppHost.Get<IProjectService>();
        var worker = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Responder", Surface = AgentSurface.Gui };
        projects.AddItem(projects.FindProjectOf(parent.Id)!, worker, activate: false);
        var workerBridge = new FakeGuiBridge(worker.Id, "codex", worker.Title, dir) { TracksActiveDelivery = true };
        coordinator.RegisterGuiSession(workerBridge);

        var sent = Body(await coordinator.CallToolAsync(
            parent.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = worker.Id, ["message"] = "original thread request", ["expect_reply"] = true },
            ct));
        var threadId = sent["thread_id"]!.GetValue<string>();
        var original = PendingDelivery(coordinator, worker.Id, parent.Id, threadId);
        workerBridge.ActiveTurnDeliveryId = original;

        var progress = Body(await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["delivery_id"] = original, ["message"] = "partial", ["outcome"] = "continue" },
            ct));
        Assert.Equal(original, progress["delivery_id"]!.GetValue<string>());

        var final = Body(await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "final", ["outcome"] = "agreed" },
            ct));
        Assert.Equal(original, final["delivery_id"]!.GetValue<string>());
        Assert.Equal(parent.Id, final["delivered_to"]!.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Stale_creation_delivery_is_refused_after_a_follow_up_reopens_the_task()
    {
        var ct = TestContext.Current.CancellationToken;
        var (parent, _, coordinator, dir) = await SetUpParentAsync("octopus-pr88-reopen-old-");
        var delegated = await DelegateAsync(coordinator, parent.Id, "First turn", ct);
        var childId = delegated["session_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var original = delegated["delivery_id"]!.GetValue<string>();
        var childBridge = new FakeGuiBridge(childId, "codex", "Worker", dir)
        {
            TracksActiveDelivery = true,
            ActiveTurnDeliveryId = original,
        };
        coordinator.RegisterGuiSession(childBridge);

        var first = await coordinator.CallToolAsync(
            childId,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["delivery_id"] = original, ["message"] = "first final", ["outcome"] = "agreed" },
            ct);
        Assert.Null(first["isError"]);

        var follow = await coordinator.CallToolAsync(
            parent.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = childId, ["thread_id"] = threadId, ["message"] = "follow-up", ["expect_reply"] = true },
            ct);
        Assert.Null(follow["isError"]);
        var next = PendingDelivery(coordinator, childId, parent.Id, threadId);
        Assert.NotEqual(original, next);
        childBridge.ActiveTurnDeliveryId = next;

        var stale = await coordinator.CallToolAsync(
            childId,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["delivery_id"] = original, ["message"] = "stale", ["outcome"] = "blocked" },
            ct);
        Assert.True(stale["isError"]?.GetValue<bool>());
        Assert.Equal(CollabTaskStatus.Running, coordinator.GetTasksForItem(parent.Id).Single().Status);

        var current = await coordinator.CallToolAsync(
            childId,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["delivery_id"] = next, ["message"] = "new turn", ["outcome"] = "blocked" },
            ct);
        Assert.Null(current["isError"]);
        var task = coordinator.GetTasksForItem(parent.Id).Single();
        Assert.Equal(CollabTaskStatus.Failed, task.Status);
        Assert.Equal(next, task.ResultDeliveryId);
    }

    [AvaloniaFact, FreshApp]
    public async Task Omitted_final_follows_the_active_contributor_turn_not_the_running_owner_task()
    {
        var ct = TestContext.Current.CancellationToken;
        var (parent, _, coordinator, dir) = await SetUpParentAsync("octopus-pr88-contributor-active-");
        var projects = AppHost.Get<IProjectService>();
        var project = projects.FindProjectOf(parent.Id)!;
        var delegated = await DelegateAsync(coordinator, parent.Id, "Owner turn", ct);
        var childId = delegated["session_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var original = delegated["delivery_id"]!.GetValue<string>();
        var childBridge = new FakeGuiBridge(childId, "codex", "Worker", dir)
        {
            TracksActiveDelivery = true,
            ActiveTurnDeliveryId = original,
        };
        coordinator.RegisterGuiSession(childBridge);

        var progress = await coordinator.CallToolAsync(
            childId,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["delivery_id"] = original, ["message"] = "owner continuing", ["outcome"] = "continue" },
            ct);
        Assert.Null(progress["isError"]);

        var contributor = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "agy", Title = "Contributor", Surface = AgentSurface.Gui };
        projects.AddItem(project, contributor, activate: false);
        coordinator.RegisterGuiSession(new FakeGuiBridge(contributor.Id, "agy", contributor.Title, dir));
        var sent = await coordinator.CallToolAsync(
            contributor.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = childId, ["thread_id"] = threadId, ["message"] = "contributor request", ["expect_reply"] = true },
            ct);
        Assert.Null(sent["isError"]);
        var next = PendingDelivery(coordinator, childId, contributor.Id, threadId);
        childBridge.ActiveTurnDeliveryId = next;

        var final = Body(await coordinator.CallToolAsync(
            childId,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "contributor final", ["outcome"] = "blocked" },
            ct));
        Assert.Equal(next, final["delivery_id"]!.GetValue<string>());
        Assert.Equal(contributor.Id, final["delivered_to"]!.GetValue<string>());
        var ownerTask = coordinator.GetTasksForItem(parent.Id).Single();
        Assert.Equal(CollabTaskStatus.Running, ownerTask.Status);
    }

    [AvaloniaFact, FreshApp]
    public async Task Await_events_reports_a_finished_task_once_and_returns_at_once_when_nothing_is_pending()
    {
        var ct = TestContext.Current.CancellationToken;
        var (parent, _, coordinator, _) = await SetUpParentAsync("octopus-collab-once-");
        var delegated = await DelegateAsync(coordinator, parent.Id, "计算 1+1", ct);
        var taskId = delegated["task_id"]!.GetValue<string>();
        var childId = delegated["session_id"]!.GetValue<string>();

        // Tool results keep CJK and '+' readable instead of \uXXXX escapes.
        var raw = (await AwaitEventsAsync(coordinator, parent.Id, 1, ct))["content"]![0]!["text"]!.GetValue<string>();
        Assert.Contains("计算 1+1", raw, StringComparison.Ordinal);

        coordinator.NotifyTurnCompleted(childId, "1 + 1 = 2");
        var first = Body(await AwaitEventsAsync(coordinator, parent.Id, 5, ct));
        var reported = Assert.Single(first["tasks"]!.AsArray());
        Assert.Equal(taskId, reported!["task_id"]!.GetValue<string>());
        Assert.Equal("completed", reported["status"]!.GetValue<string>());
        Assert.True(reported["new"]!.GetValue<bool>());

        // The same completion is not reported again, and with nothing pending the call does not sit out its timeout.
        var started = DateTimeOffset.UtcNow;
        var second = Body(await AwaitEventsAsync(coordinator, parent.Id, 20, ct));
        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(5));
        Assert.Empty(second["tasks"]!.AsArray());
        Assert.NotNull(second["note"]);

        // Naming the task explicitly still shows it (as already seen), and an unknown id is called out.
        var named = Body(await AwaitEventsAsync(coordinator, parent.Id, 20, ct, taskId, "task_404_dead"));
        Assert.False(Assert.Single(named["tasks"]!.AsArray())!["new"]!.GetValue<bool>());
        Assert.Equal("task_404_dead", Assert.Single(named["unknown_ids"]!.AsArray())!.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Cancel_task_stops_the_delegate_and_cascades_to_what_it_delegated()
    {
        var ct = TestContext.Current.CancellationToken;
        var (parent, _, coordinator, dir) = await SetUpParentAsync("octopus-collab-cancel-");
        var child = await DelegateAsync(coordinator, parent.Id, "Refactor login", ct);
        var childId = child["session_id"]!.GetValue<string>();
        var childBridge = new FakeGuiBridge(childId, "codex", "Refactor login", dir);
        coordinator.RegisterGuiSession(childBridge);
        var grandchild = await DelegateAsync(coordinator, childId, "Write tests", ct);
        var grandchildId = grandchild["session_id"]!.GetValue<string>();
        var grandchildBridge = new FakeGuiBridge(grandchildId, "codex", "Write tests", dir);
        coordinator.RegisterGuiSession(grandchildBridge);

        // Only the delegator may cancel.
        var denied = await coordinator.CallToolAsync(grandchildId, "cancel_task", new JsonObject { ["task_id"] = child["task_id"]!.GetValue<string>() }, ct);
        Assert.True(denied["isError"]?.GetValue<bool>());

        var res = Body(await coordinator.CallToolAsync(
            parent.Id,
            "cancel_task",
            new JsonObject { ["task_id"] = child["task_id"]!.GetValue<string>(), ["reason"] = "User changed plans" },
            ct));
        Assert.Equal("cancelled", res["status"]!.GetValue<string>());
        Assert.Equal(2, res["cancelled_count"]!.GetValue<int>());

        var childTask = coordinator.GetTasksForItem(parent.Id).Single();
        Assert.Equal(CollabTaskStatus.Cancelled, childTask.Status);
        Assert.Equal("User changed plans", childTask.ResultSummary);
        Assert.Equal(CollabTaskStatus.Cancelled, coordinator.GetTasksForItem(grandchildId).Single().Status);
        Assert.Equal(CollabThreadStatus.Cancelled, coordinator.FindThread(child["thread_id"]!.GetValue<string>())!.Status);

        for (var i = 0; i < 40 && (Volatile.Read(ref childBridge.TurnCancellations) == 0 || Volatile.Read(ref grandchildBridge.TurnCancellations) == 0); i++)
        {
            await Task.Delay(25, ct);
        }
        Assert.Equal(1, childBridge.TurnCancellations);
        Assert.Equal(1, grandchildBridge.TurnCancellations);

        // A late answer from the stopped child does not resurrect the task.
        coordinator.NotifyTurnCompleted(childId, "done anyway");
        Assert.Equal(CollabTaskStatus.Cancelled, coordinator.GetTasksForItem(parent.Id).Single().Status);
    }

    [AvaloniaFact, FreshApp]
    public async Task Stopping_a_delegate_settles_its_task_and_tells_the_delegator()
    {
        var ct = TestContext.Current.CancellationToken;
        var (parent, parentBridge, coordinator, _) = await SetUpParentAsync("octopus-collab-stop-");
        var child = await DelegateAsync(coordinator, parent.Id, "Long audit", ct);
        var childId = child["session_id"]!.GetValue<string>();
        coordinator.RegisterGuiSession(parentBridge);

        coordinator.NotifyTurnAborted(childId, "The user stopped this session before it finished.", failed: false);

        var task = coordinator.GetTasksForItem(parent.Id).Single();
        Assert.Equal(CollabTaskStatus.Cancelled, task.Status);
        for (var i = 0; i < 40 && parentBridge.DeliveredPrompts.Count == 0; i++)
        {
            await Task.Delay(25, ct);
        }
        Assert.Contains(parentBridge.DeliveredPrompts, p => p.Contains("Status: cancelled", StringComparison.Ordinal));

        // Stopping the parent's turn cancels what it delegated during that turn, but not older delegations.
        var older = await DelegateAsync(coordinator, parent.Id, "Older task", ct);
        var since = DateTimeOffset.UtcNow;
        await Task.Delay(5, ct);
        var newer = await DelegateAsync(coordinator, parent.Id, "Newer task", ct);
        coordinator.NotifyTurnAborted(parent.Id, "stopped", failed: false, cancelDelegationsSince: since);
        for (var i = 0; i < 40 && coordinator.GetTasksForItem(parent.Id).First(t => t.TaskId == newer["task_id"]!.GetValue<string>()).Status != CollabTaskStatus.Cancelled; i++)
        {
            await Task.Delay(25, ct);
        }
        var tasks = coordinator.GetTasksForItem(parent.Id);
        Assert.Equal(CollabTaskStatus.Cancelled, tasks.First(t => t.TaskId == newer["task_id"]!.GetValue<string>()).Status);
        Assert.Equal(CollabTaskStatus.Running, tasks.First(t => t.TaskId == older["task_id"]!.GetValue<string>()).Status);
    }

    [AvaloniaFact, FreshApp]
    public async Task Replies_in_a_three_way_thread_go_to_whoever_asked_and_outsiders_cannot_reply()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-collab-route-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var a = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "A", Surface = AgentSurface.Gui };
        var b = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "B", Surface = AgentSurface.Gui };
        var c = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "agy", Title = "C", Surface = AgentSurface.Gui };
        var outsider = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "gemini", Title = "D", Surface = AgentSurface.Gui };
        foreach (var item in new[] { a, b, c, outsider }) projects.AddItem(project, item, activate: false);
        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        coordinator.Server.Start();
        var bridges = new[] { a, b, c, outsider }.ToDictionary(i => i.Id, i => new FakeGuiBridge(i.Id, i.AgentId!, i.Title, dir));
        foreach (var bridge in bridges.Values) coordinator.RegisterGuiSession(bridge);

        var first = Body(await coordinator.CallToolAsync(a.Id, "send_message", new JsonObject { ["target_session_id"] = b.Id, ["message"] = "B, check the API" }, ct));
        var threadId = first["thread_id"]!.GetValue<string>();
        await coordinator.CallToolAsync(b.Id, "send_message", new JsonObject { ["target_session_id"] = c.Id, ["thread_id"] = threadId, ["message"] = "C, what does the client send?" }, ct);

        // C answers B (who asked it), not A (the first other participant).
        var reply = Body(await coordinator.CallToolAsync(c.Id, "reply_thread", new JsonObject { ["thread_id"] = threadId, ["message"] = "camelCase" }, ct));
        Assert.Equal(b.Id, reply["delivered_to"]!.GetValue<string>());
        Assert.Contains(bridges[b.Id].DeliveredPrompts, p => p.Contains("camelCase", StringComparison.Ordinal));
        Assert.DoesNotContain(bridges[a.Id].DeliveredPrompts, p => p.Contains("camelCase", StringComparison.Ordinal));

        // Like replying to an email: B's reply answers the latest message B received (C's), not the thread's first.
        var back = Body(await coordinator.CallToolAsync(b.Id, "reply_thread", new JsonObject { ["thread_id"] = threadId, ["message"] = "Thanks C" }, ct));
        Assert.Equal(c.Id, back["delivered_to"]!.GetValue<string>());

        // A participant nobody has written to yet answers the thread's initiator.
        var thread = coordinator.FindThread(threadId)!;
        thread.ParticipantItemIds.Add(outsider.Id);
        var fromNewcomer = Body(await coordinator.CallToolAsync(outsider.Id, "reply_thread", new JsonObject { ["thread_id"] = threadId, ["message"] = "FYI" }, ct));
        Assert.Equal(a.Id, fromNewcomer["delivered_to"]!.GetValue<string>());
        thread.ParticipantItemIds.Remove(outsider.Id);

        var denied = await coordinator.CallToolAsync(outsider.Id, "reply_thread", new JsonObject { ["thread_id"] = threadId, ["message"] = "hijack" }, ct);
        Assert.True(denied["isError"]?.GetValue<bool>());
    }

    [AvaloniaFact, FreshApp]
    public async Task An_automatic_end_of_turn_report_says_how_to_answer_and_a_follow_up_reopens_the_task()
    {
        var ct = TestContext.Current.CancellationToken;
        var (parent, parentBridge, coordinator, dir) = await SetUpParentAsync("octopus-collab-reopen-");
        var child = await DelegateAsync(coordinator, parent.Id, "Add persistence", ct);
        var childId = child["session_id"]!.GetValue<string>();
        var threadId = child["thread_id"]!.GetValue<string>();
        coordinator.RegisterGuiSession(parentBridge);
        var childBridge = new FakeGuiBridge(childId, "codex", "Add persistence", dir);
        coordinator.RegisterGuiSession(childBridge);

        // The child ends its turn with a question instead of calling reply_thread.
        coordinator.NotifyTurnCompleted(childId, "Should I use SQLite or Postgres?");
        for (var i = 0; i < 40 && parentBridge.DeliveredPrompts.Count == 0; i++) await Task.Delay(25, ct);
        var wakeup = Assert.Single(parentBridge.DeliveredPrompts);
        Assert.Contains($"send_message(target_session_id=\"{childId}\", thread_id=\"{threadId}\"", wakeup, StringComparison.Ordinal);
        Assert.Equal(CollabTaskStatus.Completed, coordinator.GetTasksForItem(parent.Id).Single().Status);

        // The timeline still shows only the reply text, not the instruction footer.
        Assert.Equal("Should I use SQLite or Postgres?", new Octopus.App.AgentGui.UserTurnItem(wakeup, onReuse: _ => { }).DisplayText);

        // Answering on the same thread reopens the task; the child's next turn completes it with the real result.
        await coordinator.CallToolAsync(parent.Id, "send_message", new JsonObject { ["target_session_id"] = childId, ["thread_id"] = threadId, ["message"] = "SQLite" }, ct);
        var reopened = coordinator.GetTasksForItem(parent.Id).Single();
        Assert.Equal(CollabTaskStatus.Running, reopened.Status);
        Assert.Contains(childBridge.DeliveredPrompts, p => p.Contains("SQLite", StringComparison.Ordinal));

        coordinator.NotifyTurnCompleted(childId, "Done with SQLite.");
        for (var i = 0; i < 40 && coordinator.GetTasksForItem(parent.Id).Single().Status != CollabTaskStatus.Completed; i++) await Task.Delay(25, ct);
        var done = coordinator.GetTasksForItem(parent.Id).Single();
        Assert.Equal(CollabTaskStatus.Completed, done.Status);
        Assert.Equal("Done with SQLite.", done.ResultSummary);
    }

    [AvaloniaFact, FreshApp]
    public async Task Await_events_stops_waiting_when_the_mcp_client_hangs_up()
    {
        var ct = TestContext.Current.CancellationToken;
        var (parent, _, coordinator, _) = await SetUpParentAsync("octopus-collab-hangup-");
        await DelegateAsync(coordinator, parent.Id, "Slow work", ct);
        var token = coordinator.Server.IssueToken(parent.Id);
        var uri = new Uri(coordinator.Server.EndpointUrl!);

        using (var client = new System.Net.Sockets.TcpClient())
        {
            await client.ConnectAsync(uri.Host, uri.Port, ct);
            var body = """{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"await_events","arguments":{"timeout_seconds":40}}}""";
            var request = $"POST /mcp HTTP/1.1\r\nHost: {uri.Host}\r\nAuthorization: Bearer {token}\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n{body}";
            await client.GetStream().WriteAsync(Encoding.UTF8.GetBytes(request), ct);
            for (var i = 0; i < 80 && coordinator.PendingAwaitCount == 0; i++) await Task.Delay(25, ct);
            Assert.Equal(1, coordinator.PendingAwaitCount);
        }

        for (var i = 0; i < 120 && coordinator.PendingAwaitCount > 0; i++) await Task.Delay(25, ct);
        Assert.Equal(0, coordinator.PendingAwaitCount);
    }

    private sealed class FakeRemoteHosts : ICollabRemoteHosts
    {
        public Dictionary<string, FakeRemoteHost> Hosts { get; } = new(StringComparer.Ordinal);
        public List<string> Syncs { get; } = [];

        public FakeRemoteHost Add(string hostId, string name) => Hosts[hostId] = new FakeRemoteHost(name);

        public Task<ICollabRemoteHost> ConnectAsync(string hostId, CancellationToken ct) =>
            Hosts.TryGetValue(hostId, out var host)
                ? Task.FromResult<ICollabRemoteHost>(host)
                : Task.FromException<ICollabRemoteHost>(new IOException("offline"));

        public string HostName(string hostId) => Hosts.TryGetValue(hostId, out var host) ? host.Name : hostId;

        public void RequestSync(string hostId) => Syncs.Add(hostId);
    }

    private sealed class FakeRemoteHost(string name) : ICollabRemoteHost
    {
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Dictionary<string, long> _sequences = new(StringComparer.Ordinal);
        private int _items;

        public string Name => name;
        public bool SupportsAcpGui { get; set; } = true;
        public bool SupportsScopedCancel { get; set; } = true;
        public bool SupportsCollabRemote { get; set; }
        public bool SupportsCollabStopReasons { get; set; }
        public Task Completion => _closed.Task;
        public event Action<Octopus.Remote.Protocol.AcpUpdateMessage>? AcpUpdated;
        public List<Octopus.Remote.Protocol.CreateItemMessage> Created { get; } = [];
        public List<string> Attached { get; } = [];
        public List<(string ItemId, string Text)> Prompts { get; } = [];
        public List<(string ItemId, string Text, string? DeliveryId)> DeliveredPrompts { get; } = [];
        public System.Collections.Concurrent.ConcurrentQueue<string> Cancels { get; } = new();
        public System.Collections.Concurrent.ConcurrentQueue<Octopus.Remote.Protocol.AcpRespondMessage> Responses { get; } = new();
        public Dictionary<string, Octopus.Remote.Protocol.AcpSnapshotMessage> Snapshots { get; } = new(StringComparer.Ordinal);

        public Task<Octopus.Remote.Protocol.ItemMessage> CreateItemAsync(Octopus.Remote.Protocol.CreateItemMessage request, CancellationToken ct)
        {
            Created.Add(request);
            var id = $"remote-item-{++_items}";
            return Task.FromResult(new Octopus.Remote.Protocol.ItemMessage { Id = id, ProjectId = request.ProjectId, Kind = request.Kind, AgentId = request.AgentId, Title = request.AgentId ?? "" });
        }

        public Task<Octopus.Remote.Protocol.AcpSnapshotMessage> AttachConversationAsync(string itemId, CancellationToken ct)
        {
            Attached.Add(itemId);
            var snapshot = Snapshots.TryGetValue(itemId, out var configured)
                ? configured
                : new Octopus.Remote.Protocol.AcpSnapshotMessage { ItemId = itemId, State = Octopus.Remote.Protocol.AcpStates.Connecting };
            _sequences[itemId] = snapshot.Sequence;
            return Task.FromResult(snapshot);
        }

        public Task DetachConversationAsync(string itemId, CancellationToken ct) => Task.CompletedTask;

        public Task SendPromptAsync(string itemId, string text, CancellationToken ct) =>
            SendPromptAsync(itemId, text, collabDeliveryId: null, ct);

        public Task SendPromptAsync(string itemId, string text, string? collabDeliveryId, CancellationToken ct)
        {
            Prompts.Add((itemId, text));
            DeliveredPrompts.Add((itemId, text, collabDeliveryId));
            return Task.CompletedTask;
        }

        public Task CancelTurnAsync(string itemId, CancellationToken ct)
        {
            Cancels.Enqueue(itemId);
            return Task.CompletedTask;
        }

        public Task CancelTurnAsync(string itemId, string? collabThreadId, string? collabTaskId, string? collabDeliveryId, CancellationToken ct) =>
            CancelTurnAsync(itemId, ct);

        public Task RespondAsync(Octopus.Remote.Protocol.AcpRespondMessage answer, CancellationToken ct)
        {
            Responses.Enqueue(answer);
            return Task.CompletedTask;
        }

        /// <summary>Sends the next update of <paramref name="itemId"/> (its sequence is filled in).</summary>
        public void Push(string itemId, string? state, params Octopus.Remote.Protocol.AcpEntryMessage[] upserts)
        {
            var seq = _sequences[itemId] = _sequences.GetValueOrDefault(itemId) + 1;
            AcpUpdated?.Invoke(new Octopus.Remote.Protocol.AcpUpdateMessage { ItemId = itemId, Sequence = seq, State = state, Upserts = [.. upserts] });
        }

        public void Disconnect() => _closed.TrySetResult();
    }

    private static Octopus.Remote.Protocol.AcpEntryMessage UserEntry(string id, string text) =>
        new() { Id = id, Kind = Octopus.Remote.Protocol.AcpEntryKinds.User, Text = text };

    private static Octopus.Remote.Protocol.AcpEntryMessage AnswerEntry(string id, string text, bool streaming = false) =>
        new() { Id = id, Kind = Octopus.Remote.Protocol.AcpEntryKinds.Assistant, Text = text, IsStreaming = streaming };

    /// <summary>An assistant entry as a host wire payload: parsed so an older client and the typed field stay honest.</summary>
    private static Octopus.Remote.Protocol.AcpEntryMessage AnswerEntryWithStopKind(string id, string text, string stopKind)
    {
        var json = new JsonObject
        {
            ["id"] = id,
            ["kind"] = Octopus.Remote.Protocol.AcpEntryKinds.Assistant,
            ["text"] = text,
            ["stopKind"] = stopKind,
        }.ToJsonString();
        return System.Text.Json.JsonSerializer.Deserialize(json, Octopus.Remote.Protocol.RemoteJsonContext.Default.AcpEntryMessage)!;
    }

    /// <summary>A correlated assistant entry carrying the optional structured result as a host would send it.</summary>
    private static Octopus.Remote.Protocol.AcpEntryMessage AnswerEntryWithStructuredResult(
        string id,
        string text,
        string threadId,
        string taskId,
        string deliveryId,
        string? resultDeliveryId,
        string? outcome,
        string? summary,
        string[]? artifacts = null,
        string[]? modifiedFiles = null,
        string? exitReason = null)
    {
        var result = new JsonObject
        {
            ["outcome"] = outcome,
            ["summary"] = summary,
            ["deliveryId"] = resultDeliveryId,
            ["exitReason"] = exitReason,
        };
        if (artifacts is not null) result["artifacts"] = new JsonArray([.. artifacts.Select(a => (JsonNode)JsonValue.Create(a))]);
        if (modifiedFiles is not null) result["modifiedFiles"] = new JsonArray([.. modifiedFiles.Select(f => (JsonNode)JsonValue.Create(f))]);
        var json = new JsonObject
        {
            ["id"] = id,
            ["kind"] = Octopus.Remote.Protocol.AcpEntryKinds.Assistant,
            ["text"] = text,
            ["isStreaming"] = false,
            ["collab"] = new JsonObject
            {
                ["threadId"] = threadId,
                ["taskId"] = taskId,
                ["deliveryId"] = deliveryId,
                ["expectsReply"] = true,
            },
            ["structuredResult"] = result,
        }.ToJsonString();
        return System.Text.Json.JsonSerializer.Deserialize(json, Octopus.Remote.Protocol.RemoteJsonContext.Default.AcpEntryMessage)!;
    }

    private static async Task<JsonObject> AwaitTaskAsync(CollabCoordinator coordinator, string callerId, string taskId, CancellationToken ct)
    {
        var events = Body(await coordinator.CallToolAsync(callerId, "await_events",
            new JsonObject { ["ids"] = new JsonArray(taskId), ["timeout_seconds"] = 1 }, ct));
        return Assert.Single(events["tasks"]!.AsArray())!.AsObject();
    }

    private static async Task<(CollabCoordinator Coordinator, ProjectItem Parent, FakeGuiBridge ParentBridge, Project Remote, FakeRemoteHost Host)> SetUpRemoteAsync(string prefix)
    {
        await Task.Yield();
        var dir = Directory.CreateTempSubdirectory(prefix).FullName;
        var projects = AppHost.Get<IProjectService>();
        var local = projects.AddProject(dir);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Lead", Surface = AgentSurface.Gui };
        projects.AddItem(local, parent);
        // A project of a paired host, made without AddRemoteProject: that one makes it current, and the app's real
        // RemoteProjects then keeps reconnecting to the made-up host in the background, past the end of the test.
        var remote = projects.AddProject(Directory.CreateTempSubdirectory(prefix + "remote-").FullName);
        remote.RemoteHost = "host-1";
        remote.RemoteId = "rp-1";
        remote.Name = "App on server";
        projects.SetCurrent(local.Id);
        var fakes = new FakeRemoteHosts();
        var host = fakes.Add("host-1", "Build Server");
        var coordinator = new CollabCoordinator(
            projects,
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            remoteHostsFactory: () => fakes);
        var bridge = new FakeGuiBridge(parent.Id, "claude", parent.Title, dir);
        coordinator.RegisterGuiSession(bridge);
        return (coordinator, parent, bridge, remote, host);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        for (var i = 0; i < 80 && !condition(); i++) await Task.Delay(25, ct);
        Assert.True(condition());
    }

    [AvaloniaFact, FreshApp]
    public async Task An_agent_delegates_to_a_paired_host_and_gets_the_answer_from_its_timeline()
    {
        var ct = TestContext.Current.CancellationToken;
        var (coordinator, parent, parentBridge, remote, host) = await SetUpRemoteAsync("octopus-collab-remote-");
        using var _ = coordinator;

        var peers = Body(await coordinator.CallToolAsync(parent.Id, "list_peers", null, ct));
        var listed = Assert.Single(peers["remote_projects"]!.AsArray())!;
        Assert.Equal(remote.Id, listed["project_id"]!.GetValue<string>());
        Assert.Equal("Build Server", listed["host"]!.GetValue<string>());

        // Worktree / read-only cannot be enforced over the wire yet: refused, not silently widened.
        var refused = await coordinator.CallToolAsync(parent.Id, "delegate_task",
            new JsonObject { ["target"] = "codex", ["goal"] = "x", ["project_id"] = remote.Id, ["isolation"] = "read_only" }, ct);
        Assert.True(refused["isError"]?.GetValue<bool>());

        var res = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task",
            new JsonObject { ["target"] = "codex", ["title"] = "Integration suite", ["goal"] = "Run the integration suite and report failures.", ["project_id"] = remote.Id }, ct));
        Assert.Equal("Build Server", res["host"]!.GetValue<string>());
        Assert.Equal("running", res["status"]!.GetValue<string>());
        var childId = res["session_id"]!.GetValue<string>();

        var created = Assert.Single(host.Created);
        Assert.Equal("rp-1", created.ProjectId);
        Assert.Equal("codex", created.AgentId);
        Assert.Equal(Octopus.Remote.Protocol.ItemSurfaces.Gui, created.Surface);
        Assert.Contains("Run the integration suite", created.Prompt, StringComparison.Ordinal);
        Assert.Contains("Do not call reply_thread", created.Prompt, StringComparison.Ordinal);
        // The other computer learns what this is and where it came from: title, this device, the delegating session.
        Assert.Equal("Integration suite", created.Title);
        Assert.False(string.IsNullOrWhiteSpace(created.OriginDevice));
        Assert.Contains("Lead", created.OriginSession, StringComparison.Ordinal);
        Assert.Contains("From device " + created.OriginDevice, created.Prompt, StringComparison.Ordinal);
        Assert.Contains(childId, host.Attached);

        // Mirrored here, nested under the delegating session, and listed as a remote peer.
        var mirrored = AppHost.Get<IProjectService>().FindItem(childId)!;
        Assert.Equal(parent.Id, mirrored.ParentItemId);
        Assert.Same(remote, AppHost.Get<IProjectService>().FindProjectOf(childId));
        peers = Body(await coordinator.CallToolAsync(parent.Id, "list_peers", null, ct));
        Assert.Contains(peers["active_sessions"]!.AsArray(), p => p!["session_id"]!.GetValue<string>() == childId && p["host"]!.GetValue<string>() == "Build Server");

        // Labels name the computer a remote session runs on, so threads and wake-ups say where the answer came from.
        Assert.Equal("Build Server", coordinator.HostNameOf(childId));
        Assert.Contains(coordinator.GetSpawnedChildren(parent.Id), c => c.Id == childId);

        // A streaming answer is not the end of the turn; ready with a finished answer is.
        host.Push(childId, Octopus.Remote.Protocol.AcpStates.Working, UserEntry("u1", created.Prompt!));
        host.Push(childId, null, AnswerEntry("a1", "Running…", streaming: true));
        Assert.Equal(CollabTaskStatus.Running, coordinator.GetTasksForItem(parent.Id).Single().Status);
        host.Push(childId, Octopus.Remote.Protocol.AcpStates.Ready, AnswerEntry("a1", "All 212 tests passed."));

        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single().Status == CollabTaskStatus.Completed, ct);
        Assert.Equal("All 212 tests passed.", coordinator.GetTasksForItem(parent.Id).Single().ResultSummary);
        await WaitUntilAsync(() => parentBridge.DeliveredPrompts.Any(p => p.Contains("All 212 tests passed.", StringComparison.Ordinal)), ct);
        Assert.Contains(parentBridge.DeliveredPrompts, p => p.Contains("@ Build Server", StringComparison.Ordinal));
    }

    [AvaloniaFact, FreshApp]
    public async Task A_remote_manual_stop_reports_cancelled_by_user_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var (coordinator, parent, _, remote, host) = await SetUpRemoteAsync("octopus-collab-remote-manual-");
        using var _ = coordinator;
        var res = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task",
            new JsonObject { ["target"] = "codex", ["goal"] = "Long job", ["project_id"] = remote.Id }, ct));
        var childId = res["session_id"]!.GetValue<string>();
        var taskId = res["task_id"]!.GetValue<string>();

        host.Push(childId, Octopus.Remote.Protocol.AcpStates.Working, UserEntry("u1", host.Created[^1].Prompt!));
        host.Push(childId, Octopus.Remote.Protocol.AcpStates.Ready, AnswerEntryWithStopKind("a1", "partial output", "manual_stop"));

        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single().Status == CollabTaskStatus.Cancelled, ct);
        var task = await AwaitTaskAsync(coordinator, parent.Id, taskId, ct);
        Assert.Equal("cancelled", task["status"]!.GetValue<string>());
        Assert.Equal("cancelled_by_user", task["exit_reason"]?.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task A_remote_ordinary_end_turn_reports_agreed_and_an_old_payload_keeps_the_conservative_fallback()
    {
        var ct = TestContext.Current.CancellationToken;
        var (coordinator, parent, _, remote, host) = await SetUpRemoteAsync("octopus-collab-remote-end-");
        using var _ = coordinator;

        async Task<(string ChildId, string TaskId)> StartAsync(string goal)
        {
            var res = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task",
                new JsonObject { ["target"] = "codex", ["goal"] = goal, ["project_id"] = remote.Id }, ct));
            var childId = res["session_id"]!.GetValue<string>();
            host.Push(childId, Octopus.Remote.Protocol.AcpStates.Working, UserEntry("u-" + childId, host.Created[^1].Prompt!));
            return (childId, res["task_id"]!.GetValue<string>());
        }

        var normal = await StartAsync("Ordinary job");
        host.Push(normal.ChildId, Octopus.Remote.Protocol.AcpStates.Ready, AnswerEntryWithStopKind("a-" + normal.ChildId, "done", "end_turn"));
        for (var i = 0; i < 60 && coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == normal.TaskId).Status != CollabTaskStatus.Completed; i++)
        {
            await Task.Delay(50, ct);
        }
        var normalRecord = coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == normal.TaskId);
        Assert.True(normalRecord.Status == CollabTaskStatus.Completed,
            $"status={normalRecord.Status} outcome={normalRecord.Outcome} exit={normalRecord.ExitReason} activity={normalRecord.LatestActivity}");
        var normalTask = await AwaitTaskAsync(coordinator, parent.Id, normal.TaskId, ct);
        Assert.Equal("completed", normalTask["status"]!.GetValue<string>());
        Assert.Equal("agreed", normalTask["exit_reason"]?.GetValue<string>());

        // An older host only has the raw stop reason: the task is still stopped, but no typed reason is invented.
        var legacy = await StartAsync("Legacy job");
        host.Push(legacy.ChildId, Octopus.Remote.Protocol.AcpStates.Ready,
            new Octopus.Remote.Protocol.AcpEntryMessage
            {
                Id = "a-" + legacy.ChildId,
                Kind = Octopus.Remote.Protocol.AcpEntryKinds.Assistant,
                Text = "partial",
                StopReason = "cancelled",
            });
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == legacy.TaskId).Status == CollabTaskStatus.Cancelled, ct);
        var legacyTask = await AwaitTaskAsync(coordinator, parent.Id, legacy.TaskId, ct);
        Assert.Equal("cancelled", legacyTask["status"]!.GetValue<string>());
        Assert.Null(legacyTask["exit_reason"]);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_fresh_remote_terminal_with_required_guarantees_is_refused_before_create()
    {
        var ct = TestContext.Current.CancellationToken;
        var (coordinator, parent, _, remote, host) = await SetUpRemoteAsync("octopus-collab-remote-terminal-");
        using var _ = coordinator;
        var refused = await coordinator.CallToolAsync(parent.Id, "delegate_task",
            new JsonObject
            {
                ["target"] = "codex",
                ["goal"] = "Check the build",
                ["project_id"] = remote.Id,
                ["surface"] = "terminal",
                ["remote_guarantees"] = new JsonArray("reply_correlation"),
            }, ct);
        Assert.True(refused["isError"]?.GetValue<bool>());
        var text = refused["content"]![0]!["text"]!.GetValue<string>();
        Assert.Contains("terminal", text, StringComparison.Ordinal);
        Assert.Contains("reply_correlation", text, StringComparison.Ordinal);
        Assert.Empty(host.Created);
    }

    [AvaloniaFact, FreshApp]
    public async Task Known_unsuccessful_remote_stops_fail_with_their_typed_reason()
    {
        var ct = TestContext.Current.CancellationToken;
        var (coordinator, parent, _, remote, host) = await SetUpRemoteAsync("octopus-collab-remote-stopfail-");
        using var _ = coordinator;
        foreach (var kind in new[] { "refusal", "max_tokens", "max_turn_requests" })
        {
            var res = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task",
                new JsonObject { ["target"] = "codex", ["goal"] = kind, ["project_id"] = remote.Id }, ct));
            var childId = res["session_id"]!.GetValue<string>();
            var taskId = res["task_id"]!.GetValue<string>();
            host.Push(childId, Octopus.Remote.Protocol.AcpStates.Working, UserEntry("u-" + kind, host.Created[^1].Prompt!));
            host.Push(childId, Octopus.Remote.Protocol.AcpStates.Ready, AnswerEntryWithStopKind("a-" + kind, "partial", kind));
            await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == taskId).Status == CollabTaskStatus.Failed, ct);
            var task = coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == taskId);
            Assert.Equal(kind, task.ExitReason);
            Assert.Equal(CollabTaskStatus.Failed, task.Status);
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task A_structured_result_without_a_delivery_claim_cannot_override_correlated_work()
    {
        var ct = TestContext.Current.CancellationToken;
        var (coordinator, parent, _, remote, host) = await SetUpRemoteAsync("octopus-collab-remote-unclaimed-");
        using var _ = coordinator;
        var res = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task",
            new JsonObject { ["target"] = "codex", ["goal"] = "Build the app", ["project_id"] = remote.Id }, ct));
        var childId = res["session_id"]!.GetValue<string>();
        var taskId = res["task_id"]!.GetValue<string>();
        var threadId = res["thread_id"]!.GetValue<string>();
        var deliveryId = host.Created[^1].CollabDeliveryId!;

        host.Push(childId, Octopus.Remote.Protocol.AcpStates.Working, UserEntry("u1", host.Created[^1].Prompt!));
        host.Push(childId, Octopus.Remote.Protocol.AcpStates.Ready,
            AnswerEntryWithStructuredResult("a1", "display fallback", threadId, taskId, deliveryId, "",
                outcome: "blocked", summary: "unclaimed failure", artifacts: ["opaque://unclaimed"]));

        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == taskId).Status == CollabTaskStatus.Completed, ct);
        var task = coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == taskId);
        Assert.Equal("display fallback", task.ResultSummary);
        Assert.Null(task.Outcome);
        Assert.Empty(task.Artifacts);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_host_turn_unknown_to_this_ledger_is_not_mistaken_for_a_cancelled_initial_delivery()
    {
        var ct = TestContext.Current.CancellationToken;
        var (parent, _, coordinator, _) = await SetUpParentAsync("octopus-collab-remote-unknown-");
        var child = await DelegateAsync(coordinator, parent.Id, "Check the build", ct);
        var childId = child["session_id"]!.GetValue<string>();
        var threadId = child["thread_id"]!.GetValue<string>();
        var taskId = child["task_id"]!.GetValue<string>();

        // A delivery created only in the caller's ledger is unknown here, not cancelled.
        Assert.False(coordinator.IsInitialLaunchDeliveryCancelled(childId, new CollabTurnRef("t_foreign", "task_foreign", "dlv_foreign")));

        // A local taskless steering thread keeps the local cancellation rule: an unknown delivery on an owned thread
        // is cancelled, unlike a wholly foreign thread.
        Assert.True(coordinator.IsInitialLaunchDeliveryCancelled(childId, new CollabTurnRef(threadId, null, "dlv_withdrawn")));

        // A task this ledger knows to be cancelled keeps the local cancellation guard.
        Assert.True(await coordinator.CancelTaskAsync(taskId, "test"));
        Assert.True(coordinator.IsInitialLaunchDeliveryCancelled(childId, new CollabTurnRef(threadId, taskId, null)));
    }

    [AvaloniaFact, FreshApp]
    public async Task A_late_reply_writer_cannot_reopen_a_cancelled_thread()
    {
        var ct = TestContext.Current.CancellationToken;
        var (parent, _, coordinator, _) = await SetUpParentAsync("octopus-collab-remote-cancel-writer-");
        var child = await DelegateAsync(coordinator, parent.Id, "Cancelled task", ct);
        var taskId = child["task_id"]!.GetValue<string>();
        var threadId = child["thread_id"]!.GetValue<string>();
        var target = coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == taskId).TargetItemId;
        Assert.True(await coordinator.CancelTaskAsync(taskId, "stop"));
        var threadBefore = coordinator.FindThread(threadId)!;
        var messagesBefore = threadBefore.Messages.Count;
        var statusBefore = threadBefore.Status;

        var late = await coordinator.RecordReplyAndWakeAsync(
            target,
            threadId,
            "late agreed",
            "agreed",
            isImplicitFallback: false,
            structuredResult: new Octopus.Remote.Protocol.AcpStructuredResultMessage
            {
                Outcome = "agreed",
                Summary = "late agreed",
            },
            fromTurnCompletion: true,
            ct: ct);

        Assert.False(late.Succeeded);
        var threadAfter = coordinator.FindThread(threadId)!;
        Assert.Equal(messagesBefore, threadAfter.Messages.Count);
        Assert.Equal(statusBefore, threadAfter.Status);
        var task = coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == taskId);
        Assert.Equal(CollabTaskStatus.Cancelled, task.Status);
        Assert.Null(task.Outcome);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_remote_explicit_structured_result_keeps_its_delivery_summary_and_opaque_references()
    {
        var ct = TestContext.Current.CancellationToken;
        var (coordinator, parent, _, remote, host) = await SetUpRemoteAsync("octopus-collab-remote-result-");
        using var _ = coordinator;
        var res = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task",
            new JsonObject { ["target"] = "codex", ["goal"] = "Build the app", ["project_id"] = remote.Id }, ct));
        var childId = res["session_id"]!.GetValue<string>();
        var taskId = res["task_id"]!.GetValue<string>();
        var threadId = res["thread_id"]!.GetValue<string>();
        var deliveryId = host.Created[^1].CollabDeliveryId!;
        Assert.Equal(deliveryId, res["delivery_id"]!.GetValue<string>());
        Assert.Equal(deliveryId, coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == taskId).DeliveryId);

        host.Push(childId, Octopus.Remote.Protocol.AcpStates.Working, UserEntry("u1", host.Created[^1].Prompt!));
        host.Push(childId, Octopus.Remote.Protocol.AcpStates.Ready,
            AnswerEntryWithStructuredResult("a1", "display fallback", threadId, taskId, deliveryId, deliveryId,
                outcome: "agreed", summary: "built and checked", artifacts: ["opaque://artifact-1"], modifiedFiles: ["src/App.cs"], exitReason: "agreed"));

        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == taskId).Status == CollabTaskStatus.Completed, ct);
        var task = coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == taskId);
        Assert.Equal("built and checked", task.ResultSummary);
        Assert.Equal(CollabResults.Agreed, task.Outcome);
        Assert.Equal(CollabExitReasons.Agreed, task.ExitReason);
        Assert.Equal(["opaque://artifact-1"], task.Artifacts);
        Assert.Equal(["src/App.cs"], task.ModifiedFiles);

        var awaited = await AwaitTaskAsync(coordinator, parent.Id, taskId, ct);
        Assert.Equal("built and checked", awaited["structured_result"]!["summary"]!.GetValue<string>());
        Assert.Equal("opaque://artifact-1", awaited["structured_result"]!["artifacts"]![0]!.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task A_remote_structured_result_with_an_ambiguous_outcome_does_not_complete_the_task()
    {
        var ct = TestContext.Current.CancellationToken;
        var (coordinator, parent, _, remote, host) = await SetUpRemoteAsync("octopus-collab-remote-ambiguous-");
        using var _ = coordinator;
        var res = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task",
            new JsonObject { ["target"] = "codex", ["goal"] = "Run the PTY job", ["project_id"] = remote.Id }, ct));
        var childId = res["session_id"]!.GetValue<string>();
        var taskId = res["task_id"]!.GetValue<string>();
        var threadId = res["thread_id"]!.GetValue<string>();
        var deliveryId = host.Created[^1].CollabDeliveryId!;

        host.Push(childId, Octopus.Remote.Protocol.AcpStates.Working, UserEntry("u1", host.Created[^1].Prompt!));
        host.Push(childId, Octopus.Remote.Protocol.AcpStates.Ready,
            AnswerEntryWithStructuredResult("a1", "no typed result", threadId, taskId, deliveryId, deliveryId,
                outcome: CollabResults.AmbiguousTerminalOutput, summary: "the terminal finished without a confirmed result", exitReason: null));

        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == taskId).Status == CollabTaskStatus.Failed, ct);
        var task = coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == taskId);
        Assert.Equal(CollabResults.AmbiguousTerminalOutput, task.Outcome);
        Assert.Equal(CollabExitReasons.Ambiguous, task.ExitReason);
        Assert.NotEqual(CollabTaskStatus.Completed, task.Status);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_structured_result_for_a_different_delivery_falls_back_to_display_text()
    {
        var ct = TestContext.Current.CancellationToken;
        var (coordinator, parent, _, remote, host) = await SetUpRemoteAsync("octopus-collab-remote-mismatch-");
        using var _ = coordinator;
        var res = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task",
            new JsonObject { ["target"] = "codex", ["goal"] = "Build the app", ["project_id"] = remote.Id }, ct));
        var childId = res["session_id"]!.GetValue<string>();
        var taskId = res["task_id"]!.GetValue<string>();
        var threadId = res["thread_id"]!.GetValue<string>();
        var deliveryId = host.Created[^1].CollabDeliveryId!;

        host.Push(childId, Octopus.Remote.Protocol.AcpStates.Working, UserEntry("u1", host.Created[^1].Prompt!));
        host.Push(childId, Octopus.Remote.Protocol.AcpStates.Ready,
            AnswerEntryWithStructuredResult("a1", "display fallback", threadId, taskId, deliveryId, "dlv-other",
                outcome: "agreed", summary: "wrong result", artifacts: ["opaque://wrong"]));

        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == taskId).Status == CollabTaskStatus.Completed, ct);
        var task = coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == taskId);
        Assert.Equal("display fallback", task.ResultSummary);
        Assert.Null(task.Outcome);
        Assert.Empty(task.Artifacts);
    }

    [AvaloniaFact, FreshApp]
    public async Task Remote_structured_and_stop_facts_are_consumed_conservatively()
    {
        var ct = TestContext.Current.CancellationToken;
        var (coordinator, parent, _, remote, host) = await SetUpRemoteAsync("octopus-collab-remote-conservative-");
        using var _ = coordinator;

        async Task<(string ChildId, string TaskId, string ThreadId, string DeliveryId)> StartAsync(string goal)
        {
            var res = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task",
                new JsonObject { ["target"] = "codex", ["goal"] = goal, ["project_id"] = remote.Id }, ct));
            var childId = res["session_id"]!.GetValue<string>();
            var delivery = host.Created[^1].CollabDeliveryId!;
            host.Push(childId, Octopus.Remote.Protocol.AcpStates.Working, UserEntry("u-" + childId, host.Created[^1].Prompt!));
            return (childId, res["task_id"]!.GetValue<string>(), res["thread_id"]!.GetValue<string>(), delivery);
        }

        // continue/needs_input cannot be settled by the wire-only PR; they stay open.
        var continuing = await StartAsync("Continue");
        host.Push(continuing.ChildId, Octopus.Remote.Protocol.AcpStates.Ready,
            AnswerEntryWithStructuredResult("a-" + continuing.ChildId, "more", continuing.ThreadId, continuing.TaskId, continuing.DeliveryId,
                continuing.DeliveryId, outcome: "continue", summary: "More."));
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == continuing.TaskId).Outcome == CollabResults.Continue, ct);
        var continued = coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == continuing.TaskId);
        Assert.Equal(CollabTaskStatus.Running, continued.Status);
        Assert.Equal("Continuing", continued.LatestActivity);
        Assert.Null(continued.ExitReason);

        var needsInput = await StartAsync("Needs input");
        host.Push(needsInput.ChildId, Octopus.Remote.Protocol.AcpStates.Ready,
            AnswerEntryWithStructuredResult("a-" + needsInput.ChildId, "which?", needsInput.ThreadId, needsInput.TaskId, needsInput.DeliveryId,
                needsInput.DeliveryId, outcome: "needs_input", summary: "Which one?"));
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == needsInput.TaskId).Outcome == CollabResults.NeedsInput, ct);
        var waitingTask = coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == needsInput.TaskId);
        Assert.Equal(CollabTaskStatus.Running, waitingTask.Status);
        Assert.Equal("Waiting for caller input", waitingTask.LatestActivity);
        Assert.Equal(CollabResults.NeedsInput, waitingTask.ExitReason);

        // Answering the question and a stale echo of the same turn must not settle it or invent a second report.
        var answer = await coordinator.CallToolAsync(parent.Id, "send_message", new JsonObject
        {
            ["target_session_id"] = needsInput.ChildId,
            ["thread_id"] = needsInput.ThreadId,
            ["message"] = "Use staging.",
        }, ct);
        Assert.Null(answer["isError"]);
        host.Push(needsInput.ChildId, Octopus.Remote.Protocol.AcpStates.Ready,
            AnswerEntryWithStructuredResult("a-" + needsInput.ChildId, "which?", needsInput.ThreadId, needsInput.TaskId, needsInput.DeliveryId,
                needsInput.DeliveryId, outcome: "needs_input", summary: "Which one?"));
        await Task.Delay(300, ct);
        var answered = coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == needsInput.TaskId);
        Assert.Equal(CollabTaskStatus.Running, answered.Status);
        Assert.Null(answered.Outcome);

        // The same assistant entry and delivery can later become the final report; it must settle the open task.
        host.Push(needsInput.ChildId, Octopus.Remote.Protocol.AcpStates.Ready,
            AnswerEntryWithStructuredResult("a-" + needsInput.ChildId, "final", needsInput.ThreadId, needsInput.TaskId, needsInput.DeliveryId,
                needsInput.DeliveryId, outcome: "agreed", summary: "Staging chosen.", artifacts: ["opaque://final"], modifiedFiles: ["src/Final.cs"]));
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == needsInput.TaskId).Status == CollabTaskStatus.Completed, ct);
        var final = coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == needsInput.TaskId);
        Assert.Equal(CollabResults.Agreed, final.Outcome);
        Assert.Equal(CollabExitReasons.Agreed, final.ExitReason);
        Assert.Equal(["opaque://final"], final.Artifacts);

        var unknownOutcome = await StartAsync("Unknown outcome");
        host.Push(unknownOutcome.ChildId, Octopus.Remote.Protocol.AcpStates.Ready,
            AnswerEntryWithStructuredResult("a-" + unknownOutcome.ChildId, "?", unknownOutcome.ThreadId, unknownOutcome.TaskId, unknownOutcome.DeliveryId,
                unknownOutcome.DeliveryId, outcome: "mystery", summary: "Unconfirmed."));
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == unknownOutcome.TaskId).Status == CollabTaskStatus.Failed, ct);
        Assert.Equal(CollabExitReasons.Ambiguous,
            coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == unknownOutcome.TaskId).ExitReason);

        var mixedAmbiguous = await StartAsync("Mixed ambiguous");
        host.Push(mixedAmbiguous.ChildId, Octopus.Remote.Protocol.AcpStates.Ready,
            AnswerEntryWithStructuredResult("a-" + mixedAmbiguous.ChildId, "?", mixedAmbiguous.ThreadId, mixedAmbiguous.TaskId, mixedAmbiguous.DeliveryId,
                mixedAmbiguous.DeliveryId, outcome: "AMBIGUOUS_TERMINAL_OUTPUT", summary: "Ambiguous."));
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == mixedAmbiguous.TaskId).Status == CollabTaskStatus.Failed, ct);
        Assert.Equal(CollabResults.AmbiguousTerminalOutput,
            coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == mixedAmbiguous.TaskId).Outcome);

        var mixedTentative = await StartAsync("Mixed tentative");
        host.Push(mixedTentative.ChildId, Octopus.Remote.Protocol.AcpStates.Ready,
            AnswerEntryWithStructuredResult("a-" + mixedTentative.ChildId, "text", mixedTentative.ThreadId, mixedTentative.TaskId, mixedTentative.DeliveryId,
                mixedTentative.DeliveryId, outcome: "TENTATIVE_IMPLICIT_REPORT", summary: "Tentative."));
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == mixedTentative.TaskId).Status == CollabTaskStatus.Completed, ct);
        Assert.Equal(CollabResults.TentativeImplicitReport,
            coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == mixedTentative.TaskId).Outcome);

        // Owner cancellation retires the observable progress report atomically.
        var ownerCancelled = await StartAsync("Owner cancelled");
        host.Push(ownerCancelled.ChildId, Octopus.Remote.Protocol.AcpStates.Ready,
            AnswerEntryWithStructuredResult("a-" + ownerCancelled.ChildId, "progress", ownerCancelled.ThreadId, ownerCancelled.TaskId,
                ownerCancelled.DeliveryId, ownerCancelled.DeliveryId, outcome: "needs_input", summary: "Which file?",
                artifacts: ["opaque://cancelled"], modifiedFiles: ["src/Cancelled.cs"]));
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == ownerCancelled.TaskId).Outcome == CollabResults.NeedsInput, ct);
        Assert.True(await coordinator.CancelTaskAsync(ownerCancelled.TaskId, "owner stopped waiting"));
        var cancelledTask = coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == ownerCancelled.TaskId);
        Assert.Equal(CollabTaskStatus.Cancelled, cancelledTask.Status);
        Assert.Null(cancelledTask.Outcome);
        Assert.Null(cancelledTask.ExitReason);
        Assert.Empty(cancelledTask.Artifacts);

        // A generic ACP cancellation after progress clears the prior typed state and exit reason.
        var genericCancelled = await StartAsync("Generic cancelled");
        host.Push(genericCancelled.ChildId, Octopus.Remote.Protocol.AcpStates.Ready,
            AnswerEntryWithStructuredResult("a-" + genericCancelled.ChildId, "progress", genericCancelled.ThreadId, genericCancelled.TaskId,
                genericCancelled.DeliveryId, genericCancelled.DeliveryId, outcome: "continue", summary: "Continuing.",
                artifacts: ["opaque://continue"], modifiedFiles: ["src/Continue.cs"]));
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == genericCancelled.TaskId).Outcome == CollabResults.Continue, ct);
        var cancelledEntry = AnswerEntryWithStructuredResult("a-" + genericCancelled.ChildId, "progress", genericCancelled.ThreadId, genericCancelled.TaskId,
            genericCancelled.DeliveryId, genericCancelled.DeliveryId, outcome: "continue", summary: "Continuing.");
        cancelledEntry.StopKind = Octopus.Remote.Protocol.AcpStopKinds.Cancelled;
        host.Push(genericCancelled.ChildId, Octopus.Remote.Protocol.AcpStates.Ready, cancelledEntry);
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == genericCancelled.TaskId).Status == CollabTaskStatus.Cancelled, ct);
        var generic = coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == genericCancelled.TaskId);
        Assert.Null(generic.Outcome);
        Assert.Null(generic.ExitReason);
        Assert.Empty(generic.Artifacts);

        var unknownStop = await StartAsync("Unknown stop");
        host.Push(unknownStop.ChildId, Octopus.Remote.Protocol.AcpStates.Ready, AnswerEntryWithStopKind("a-" + unknownStop.ChildId, "?", "mystery_stop"));
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == unknownStop.TaskId).Status == CollabTaskStatus.Failed, ct);
        Assert.Null(coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == unknownStop.TaskId).ExitReason);

        // Concrete stop evidence outranks a report composed before it arrived.
        var maskedContinue = await StartAsync("Masked continue");
        var maskedEntry = AnswerEntryWithStructuredResult("a-" + maskedContinue.ChildId, "more", maskedContinue.ThreadId,
            maskedContinue.TaskId, maskedContinue.DeliveryId, maskedContinue.DeliveryId, outcome: "continue", summary: "More.");
        maskedEntry.StopKind = Octopus.Remote.Protocol.AcpStopKinds.MaxTokens;
        host.Push(maskedContinue.ChildId, Octopus.Remote.Protocol.AcpStates.Ready, maskedEntry);
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == maskedContinue.TaskId).Status == CollabTaskStatus.Failed, ct);
        Assert.Equal(Octopus.Remote.Protocol.AcpStopKinds.MaxTokens,
            coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == maskedContinue.TaskId).ExitReason);

        var maskedAgreed = await StartAsync("Masked agreed");
        var manualEntry = AnswerEntryWithStructuredResult("a-" + maskedAgreed.ChildId, "done", maskedAgreed.ThreadId,
            maskedAgreed.TaskId, maskedAgreed.DeliveryId, maskedAgreed.DeliveryId, outcome: "agreed", summary: "Done.");
        manualEntry.StopKind = Octopus.Remote.Protocol.AcpStopKinds.ManualStop;
        host.Push(maskedAgreed.ChildId, Octopus.Remote.Protocol.AcpStates.Ready, manualEntry);
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == maskedAgreed.TaskId).Status == CollabTaskStatus.Cancelled, ct);
        Assert.Equal(CollabExitReasons.CancelledByUser,
            coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == maskedAgreed.TaskId).ExitReason);
        var maskedAfter = coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == maskedContinue.TaskId);
        Assert.Null(maskedAfter.Outcome);
        Assert.Empty(maskedAfter.Artifacts);
        var manualAfter = coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == maskedAgreed.TaskId);
        Assert.Null(manualAfter.Outcome);
        Assert.Empty(manualAfter.Artifacts);

        // A changed typed stop on the same entry/delivery overrides already-visible progress and clears its report.
        var stoppedProgress = await StartAsync("Stopped progress");
        host.Push(stoppedProgress.ChildId, Octopus.Remote.Protocol.AcpStates.Ready,
            AnswerEntryWithStructuredResult("a-" + stoppedProgress.ChildId, "progress", stoppedProgress.ThreadId, stoppedProgress.TaskId,
                stoppedProgress.DeliveryId, stoppedProgress.DeliveryId, outcome: "continue", summary: "Progress.",
                artifacts: ["opaque://progress"], modifiedFiles: ["src/Progress.cs"]));
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == stoppedProgress.TaskId).Outcome == CollabResults.Continue, ct);
        var stoppedEntry = AnswerEntryWithStructuredResult("a-" + stoppedProgress.ChildId, "progress", stoppedProgress.ThreadId, stoppedProgress.TaskId,
            stoppedProgress.DeliveryId, stoppedProgress.DeliveryId, outcome: "continue", summary: "Progress.",
            artifacts: ["opaque://progress"], modifiedFiles: ["src/Progress.cs"]);
        stoppedEntry.StopKind = Octopus.Remote.Protocol.AcpStopKinds.MaxTokens;
        host.Push(stoppedProgress.ChildId, Octopus.Remote.Protocol.AcpStates.Ready, stoppedEntry);
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == stoppedProgress.TaskId).Status == CollabTaskStatus.Failed, ct);
        var stopped = coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == stoppedProgress.TaskId);
        Assert.Equal(Octopus.Remote.Protocol.AcpStopKinds.MaxTokens, stopped.ExitReason);
        Assert.Null(stopped.Outcome);
        Assert.Empty(stopped.Artifacts);
        Assert.Empty(stopped.ModifiedFiles);

        // An explicit empty final clears references carried by progress.
        var cleared = await StartAsync("Cleared refs");
        host.Push(cleared.ChildId, Octopus.Remote.Protocol.AcpStates.Ready,
            AnswerEntryWithStructuredResult("a-" + cleared.ChildId, "progress", cleared.ThreadId, cleared.TaskId, cleared.DeliveryId, cleared.DeliveryId,
                outcome: "needs_input", summary: "Which?", artifacts: ["opaque://old"], modifiedFiles: ["src/Old.cs"]));
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == cleared.TaskId).Outcome == CollabResults.NeedsInput, ct);
        host.Push(cleared.ChildId, Octopus.Remote.Protocol.AcpStates.Ready,
            AnswerEntryWithStructuredResult("a-" + cleared.ChildId, "done", cleared.ThreadId, cleared.TaskId, cleared.DeliveryId, cleared.DeliveryId,
                outcome: "agreed", summary: "Done.", artifacts: [], modifiedFiles: []));
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == cleared.TaskId).Status == CollabTaskStatus.Completed, ct);
        var clearedTask = coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == cleared.TaskId);
        Assert.Empty(clearedTask.Artifacts);
        Assert.Empty(clearedTask.ModifiedFiles);

        var legacyRaw = await StartAsync("Legacy raw end");
        host.Push(legacyRaw.ChildId, Octopus.Remote.Protocol.AcpStates.Ready, new Octopus.Remote.Protocol.AcpEntryMessage
        {
            Id = "a-" + legacyRaw.ChildId,
            Kind = Octopus.Remote.Protocol.AcpEntryKinds.Assistant,
            Text = "legacy done",
            StopReason = "end_turn",
        });
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == legacyRaw.TaskId).Status == CollabTaskStatus.Completed, ct);
        // A raw legacy end_turn is not typed proof of agreement; it stays tentative.
        Assert.Equal(CollabResults.TentativeImplicitReport,
            coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == legacyRaw.TaskId).ExitReason);

        // Historical transport loss must not change the failure of a newer active turn.
        var historical = await StartAsync("Historical loss");
        host.Push(historical.ChildId, Octopus.Remote.Protocol.AcpStates.Working,
            UserEntry("old-" + historical.ChildId, host.Created[^1].Prompt!),
            AnswerEntryWithStopKind("old-a-" + historical.ChildId, "old", "transport_lost"));
        host.Push(historical.ChildId, Octopus.Remote.Protocol.AcpStates.Error,
            UserEntry("new-" + historical.ChildId, "newer turn"));
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == historical.TaskId).Status == CollabTaskStatus.Failed, ct);
        Assert.Equal(CollabExitReasons.ProcessExited,
            coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == historical.TaskId).ExitReason);

        var lost = await StartAsync("Lost");
        var lostEntry = AnswerEntryWithStopKind("a-" + lost.ChildId, "partial", "transport_lost");
        lostEntry.ErrorText = "socket closed";
        host.Push(lost.ChildId, Octopus.Remote.Protocol.AcpStates.Ready, lostEntry);
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == lost.TaskId).Status == CollabTaskStatus.Failed, ct);
        Assert.Equal(CollabExitReasons.ConnectFailed,
            coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == lost.TaskId).ExitReason);

        // Peer loss after progress keeps connect_failed but retires the report fields.
        var peerLost = await StartAsync("Peer lost");
        host.Push(peerLost.ChildId, Octopus.Remote.Protocol.AcpStates.Ready,
            AnswerEntryWithStructuredResult("a-" + peerLost.ChildId, "progress", peerLost.ThreadId, peerLost.TaskId, peerLost.DeliveryId,
                peerLost.DeliveryId, outcome: "needs_input", summary: "Which?", artifacts: ["opaque://lost"], modifiedFiles: ["src/Lost.cs"]));
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == peerLost.TaskId).Outcome == CollabResults.NeedsInput, ct);
        host.Disconnect();
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == peerLost.TaskId).Status == CollabTaskStatus.Failed, ct);
        var lostTask = coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == peerLost.TaskId);
        Assert.Equal(CollabExitReasons.ConnectFailed, lostTask.ExitReason);
        Assert.Null(lostTask.Outcome);
        Assert.Empty(lostTask.Artifacts);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_lost_remote_host_reports_connect_failed()
    {
        var ct = TestContext.Current.CancellationToken;
        var (coordinator, parent, _, remote, host) = await SetUpRemoteAsync("octopus-collab-remote-lost-");
        using var _ = coordinator;

        var lost = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task",
            new JsonObject { ["target"] = "codex", ["goal"] = "Long job", ["project_id"] = remote.Id }, ct));
        var lostId = lost["task_id"]!.GetValue<string>();
        host.Disconnect();
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == lostId).Status == CollabTaskStatus.Failed, ct);
        var lostTask = await AwaitTaskAsync(coordinator, parent.Id, lostId, ct);
        Assert.Equal("failed", lostTask["status"]!.GetValue<string>());
        Assert.Equal("connect_failed", lostTask["exit_reason"]?.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task A_remote_session_error_does_not_also_complete_the_turn_as_an_older_answer()
    {
        var ct = TestContext.Current.CancellationToken;
        var (coordinator, parent, parentBridge, remote, host) = await SetUpRemoteAsync("octopus-collab-remote-error-");
        using var _ = coordinator;

        var errored = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task",
            new JsonObject { ["target"] = "codex", ["goal"] = "Error job", ["project_id"] = remote.Id }, ct));
        var erroredChild = errored["session_id"]!.GetValue<string>();
        var erroredId = errored["task_id"]!.GetValue<string>();
        host.Push(erroredChild, Octopus.Remote.Protocol.AcpStates.Error,
            UserEntry("u-" + erroredChild, host.Created[^1].Prompt!),
            AnswerEntry("a-" + erroredChild, "a stale answer"),
            UserEntry("u2-" + erroredChild, "a queued follow-up"));

        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == erroredId).Status == CollabTaskStatus.Failed, ct);
        var erroredTask = await AwaitTaskAsync(coordinator, parent.Id, erroredId, ct);
        Assert.Equal("failed", erroredTask["status"]!.GetValue<string>());
        Assert.Equal("process_exited", erroredTask["exit_reason"]?.GetValue<string>());
        Assert.DoesNotContain(parentBridge.DeliveredPrompts, p => p.Contains("a stale answer", StringComparison.Ordinal));
    }

    [AvaloniaFact, FreshApp]
    public async Task A_remote_delegate_that_requires_collaboration_guarantees_is_refused_before_remote_work_starts()
    {
        var ct = TestContext.Current.CancellationToken;
        var (coordinator, parent, _, remote, host) = await SetUpRemoteAsync("octopus-collab-remote-required-");
        using var _ = coordinator;

        async Task<(bool IsError, string Text)> Delegate(params string[] guarantees)
        {
            var args = new JsonObject
            {
                ["target"] = "codex",
                ["goal"] = "Check the build",
                ["project_id"] = remote.Id,
                ["remote_guarantees"] = new JsonArray([.. guarantees.Select(g => (JsonNode)JsonValue.Create(g))]),
            };
            var res = await coordinator.CallToolAsync(parent.Id, "delegate_task", args, ct);
            var text = res["content"]![0]!["text"]!.GetValue<string>();
            return (res["isError"]?.GetValue<bool>() == true, text);
        }

        // A guarantee this bus does not know is refused with its name.
        var unknown = await Delegate("telepathy");
        Assert.True(unknown.IsError);
        Assert.Contains("telepathy", unknown.Text, StringComparison.Ordinal);

        // This host speaks the phone protocol only: it cannot promise collaboration correlation a caller needs.
        var refused = await Delegate("reply_correlation");
        Assert.True(refused.IsError);
        Assert.Contains("reply_correlation", refused.Text, StringComparison.Ordinal);
        Assert.Contains("Build Server", refused.Text, StringComparison.Ordinal);

        // Nothing was started on the host for either refusal.
        Assert.Empty(host.Created);

        // Callers that require nothing keep the best-effort path, including on an older host.
        var bestEffort = await coordinator.CallToolAsync(parent.Id, "delegate_task",
            new JsonObject { ["target"] = "codex", ["goal"] = "Check the build", ["project_id"] = remote.Id }, ct);
        Assert.Null(bestEffort["isError"]);
        Assert.Single(host.Created);
    }

    [AvaloniaFact, FreshApp]
    public async Task Malformed_remote_guarantees_are_refused_before_any_remote_work_starts()
    {
        var ct = TestContext.Current.CancellationToken;
        var (coordinator, parent, _, remote, host) = await SetUpRemoteAsync("octopus-collab-remote-malformed-");
        using var _ = coordinator;

        async Task<(bool IsError, string Text)> DelegateAsync(Action<JsonObject> setGuarantees)
        {
            var args = new JsonObject { ["target"] = "codex", ["goal"] = "Check the build", ["project_id"] = remote.Id };
            setGuarantees(args);
            var res = await coordinator.CallToolAsync(parent.Id, "delegate_task", args, ct);
            return (res["isError"]?.GetValue<bool>() == true, res["content"]![0]!["text"]!.GetValue<string>());
        }

        // A scalar is not an array and must not silently become "no requirement".
        var scalar = await DelegateAsync(a => a["remote_guarantees"] = JsonValue.Create("reply_correlation"));
        Assert.True(scalar.IsError);
        Assert.Contains("array of strings", scalar.Text, StringComparison.Ordinal);
        Assert.Empty(host.Created);

        // Explicit null is a present malformed value, unlike an omitted property.
        var explicitNull = await DelegateAsync(a => a["remote_guarantees"] = null);
        Assert.True(explicitNull.IsError);
        Assert.Contains("array of strings", explicitNull.Text, StringComparison.Ordinal);
        Assert.Empty(host.Created);

        // Null, blank and non-string entries are malformed too.
        var arrayWithNull = await DelegateAsync(a => a["remote_guarantees"] = new JsonArray(JsonValue.Create((string?)null)));
        Assert.True(arrayWithNull.IsError);
        Assert.Contains("entry 0", arrayWithNull.Text, StringComparison.Ordinal);
        var arrayWithBlank = await DelegateAsync(a => a["remote_guarantees"] = new JsonArray(JsonValue.Create("")));
        Assert.True(arrayWithBlank.IsError);
        Assert.Contains("entry 0", arrayWithBlank.Text, StringComparison.Ordinal);
        Assert.Empty(host.Created);

        // An empty array is an explicit "no requirements" and keeps the best-effort path.
        var empty = await DelegateAsync(a => a["remote_guarantees"] = new JsonArray());
        Assert.False(empty.IsError);
        Assert.Single(host.Created);
    }

    [AvaloniaFact, FreshApp]
    public async Task An_authenticated_delegate_call_refuses_a_scalar_remote_guarantee_before_dispatch()
    {
        var ct = TestContext.Current.CancellationToken;
        var (coordinator, parent, _, remote, host) = await SetUpRemoteAsync("octopus-collab-remote-auth-");
        using var _ = coordinator;
        Assert.True(coordinator.Server.Start());
        var token = coordinator.Server.IssueToken(parent.Id);
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });

        var body = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "delegate_task",
                ["arguments"] = new JsonObject
                {
                    ["target"] = "codex",
                    ["goal"] = "Check the build",
                    ["project_id"] = remote.Id,
                    ["remote_guarantees"] = "reply_correlation",
                },
            },
        }.ToJsonString();
        var response = await PostMcpAsync(http, coordinator.Server.EndpointUrl!, token, body, ct);
        Assert.True(response["result"]!["isError"]?.GetValue<bool>());
        Assert.Contains("array of strings",
            response["result"]!["content"]![0]!["text"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(host.Created);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_reused_remote_terminal_session_cannot_promise_reply_correlation()
    {
        var ct = TestContext.Current.CancellationToken;
        var (coordinator, parent, _, remote, host) = await SetUpRemoteAsync("octopus-collab-remote-reuse-");
        using var _ = coordinator;
        var projects = AppHost.Get<IProjectService>();
        host.SupportsCollabRemote = true;

        const string terminalId = "ops-terminal";
        projects.AddItem(remote, new ProjectItem { Id = terminalId, Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Ops terminal", Surface = AgentSurface.Terminal }, activate: false);
        var refused = await coordinator.CallToolAsync(parent.Id, "delegate_task",
            new JsonObject
            {
                ["target"] = terminalId,
                ["goal"] = "Check the build",
                ["remote_guarantees"] = new JsonArray("reply_correlation"),
            }, ct);
        Assert.True(refused["isError"]?.GetValue<bool>());
        Assert.Contains("terminal session", refused["content"]![0]!["text"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("reply_correlation", refused["content"]![0]!["text"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.DoesNotContain(host.Prompts, p => p.ItemId == terminalId);

        var refusedStops = await coordinator.CallToolAsync(parent.Id, "delegate_task",
            new JsonObject
            {
                ["target"] = terminalId,
                ["goal"] = "Check the build",
                ["remote_guarantees"] = new JsonArray("stop_reasons"),
            }, ct);
        Assert.True(refusedStops["isError"]?.GetValue<bool>());
        Assert.Contains("stop_reasons", refusedStops["content"]![0]!["text"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.DoesNotContain(host.Prompts, p => p.ItemId == terminalId);

        const string guiId = "ops-gui";
        projects.AddItem(remote, new ProjectItem { Id = guiId, Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Ops GUI", Surface = AgentSurface.Gui }, activate: false);
        host.Snapshots[guiId] = new Octopus.Remote.Protocol.AcpSnapshotMessage
        {
            ItemId = guiId,
            Sequence = 1,
            State = Octopus.Remote.Protocol.AcpStates.Ready,
        };
        var accepted = await coordinator.CallToolAsync(parent.Id, "delegate_task",
            new JsonObject
            {
                ["target"] = guiId,
                ["goal"] = "Check the build",
                ["remote_guarantees"] = new JsonArray("reply_correlation"),
            }, ct);
        Assert.Null(accepted["isError"]);
        await WaitUntilAsync(() => host.Prompts.Any(p => p.ItemId == guiId), ct);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_remote_delegate_requiring_reply_correlation_starts_when_the_host_advertises_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var (coordinator, parent, _, remote, host) = await SetUpRemoteAsync("octopus-collab-remote-guaranteed-");
        using var _ = coordinator;
        host.SupportsCollabRemote = true;

        var res = await coordinator.CallToolAsync(parent.Id, "delegate_task",
            new JsonObject
            {
                ["target"] = "codex",
                ["goal"] = "Check the build",
                ["project_id"] = remote.Id,
                ["remote_guarantees"] = new JsonArray("reply_correlation"),
            }, ct);

        Assert.Null(res["isError"]);
        var body = Body(res);
        Assert.Equal(["reply_correlation"], body["guarantees"]!.AsArray().Select(g => g!.GetValue<string>()));
        Assert.Single(host.Created);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_remote_delegate_requiring_typed_stop_reasons_is_refused_on_an_old_host_and_starts_on_a_new_one()
    {
        var ct = TestContext.Current.CancellationToken;
        var (coordinator, parent, _, remote, host) = await SetUpRemoteAsync("octopus-collab-remote-stops-");
        using var _ = coordinator;

        async Task<JsonObject> DelegateAsync()
        {
            return await coordinator.CallToolAsync(parent.Id, "delegate_task",
                new JsonObject
                {
                    ["target"] = "codex",
                    ["goal"] = "Check the build",
                    ["project_id"] = remote.Id,
                    ["remote_guarantees"] = new JsonArray("stop_reasons"),
                }, ct);
        }

        var refused = await DelegateAsync();
        Assert.True(refused["isError"]?.GetValue<bool>());
        Assert.Contains(Octopus.Remote.Protocol.RemoteMethods.CapabilityCollabStopReasons,
            refused["content"]![0]!["text"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(host.Created);

        host.SupportsCollabRemote = true;
        host.SupportsCollabStopReasons = true;
        var accepted = await DelegateAsync();
        Assert.Null(accepted["isError"]);
        Assert.Equal(["stop_reasons"], Body(accepted)["guarantees"]!.AsArray().Select(g => g!.GetValue<string>()));
        Assert.Single(host.Created);
    }

    [AvaloniaFact, FreshApp]
    public async Task Remote_origin_task_and_thread_public_data_agree_through_cancel_disconnect_and_resolved_followups()
    {
        var ct = TestContext.Current.CancellationToken;
        var (coordinator, parent, _, remote, host) = await SetUpRemoteAsync("octopus-pr88-86-combined-");
        using var _ = coordinator;

        async Task<(string ChildId, string TaskId, string ThreadId, string DeliveryId)> StartAsync(string goal)
        {
            var res = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task",
                new JsonObject { ["target"] = "codex", ["goal"] = goal, ["project_id"] = remote.Id }, ct));
            var childId = res["session_id"]!.GetValue<string>();
            var deliveryId = res["delivery_id"]!.GetValue<string>();
            Assert.Equal(deliveryId, host.Created[^1].CollabDeliveryId!);
            host.Push(childId, Octopus.Remote.Protocol.AcpStates.Working, UserEntry("u-" + childId, host.Created[^1].Prompt!));
            return (childId, res["task_id"]!.GetValue<string>(), res["thread_id"]!.GetValue<string>(), deliveryId);
        }

        async Task<(JsonObject Task, JsonObject Thread)> ReadPairAsync(string taskId, string threadId)
        {
            var read = Body(await coordinator.CallToolAsync(parent.Id, "await_events",
                new JsonObject { ["ids"] = new JsonArray(taskId, threadId), ["timeout_seconds"] = 1 }, ct));
            var task = read["tasks"]!.AsArray().Single(t => t!["task_id"]!.GetValue<string>() == taskId)!.AsObject();
            var thread = read["threads"]!.AsArray().Single(t => t!["thread_id"]!.GetValue<string>() == threadId)!.AsObject();
            return (task, thread);
        }

        static string[] StringArray(JsonNode? node) =>
            node is JsonArray arr ? arr.Select(n => n!.GetValue<string>()).ToArray() : [];

        static int PendingCount(CollabCoordinator coord, string targetItemId)
        {
            var ledger = (CollabLedger)typeof(CollabCoordinator)
                .GetField("_ledger", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(coord)!;
            lock (ledger.Gate)
            {
                return ledger.Pending.TryGetValue(targetItemId, out var list) ? list.Count : 0;
            }
        }

        var progressArtifacts = new[] { "  opaque://progress  ", "opaque://dup", "  opaque://progress  " };
        var progressFiles = new[] { "  src/Progress.cs  ", "src/Progress.cs" };

        // 1. Observable remote progress: origin task and thread public data agree and retain exact refs.
        var ownerCancelled = await StartAsync("Owner cancel after progress");
        host.Push(ownerCancelled.ChildId, Octopus.Remote.Protocol.AcpStates.Ready,
            AnswerEntryWithStructuredResult("a-" + ownerCancelled.ChildId, "progress", ownerCancelled.ThreadId, ownerCancelled.TaskId,
                ownerCancelled.DeliveryId, ownerCancelled.DeliveryId, outcome: "needs_input", summary: "Need staging token",
                artifacts: [.. progressArtifacts], modifiedFiles: [.. progressFiles]));
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == ownerCancelled.TaskId).Outcome == CollabResults.NeedsInput, ct);
        var (progTask, progThread) = await ReadPairAsync(ownerCancelled.TaskId, ownerCancelled.ThreadId);
        Assert.Equal("running", progTask["status"]!.GetValue<string>());
        Assert.Equal("active", progThread["status"]!.GetValue<string>());
        Assert.Equal(CollabResults.NeedsInput, progTask["outcome"]!.GetValue<string>());
        Assert.Equal(CollabResults.NeedsInput, progTask["exit_reason"]!.GetValue<string>());
        Assert.Equal(CollabResults.NeedsInput, progThread["exit_reason"]!.GetValue<string>());
        Assert.Equal(ownerCancelled.DeliveryId, progTask["result_delivery_id"]!.GetValue<string>());
        Assert.Equal(ownerCancelled.DeliveryId, progThread["delivery_id"]!.GetValue<string>());
        Assert.Equal(CollabResults.NeedsInput, progThread["structured_result"]!["outcome"]!.GetValue<string>());
        Assert.Equal(progressArtifacts, StringArray(progTask["structured_result"]!["artifacts"]));
        Assert.Equal(progressArtifacts, StringArray(progThread["structured_result"]!["artifacts"]));
        Assert.Equal(progressFiles, StringArray(progTask["structured_result"]!["modified_files"]));
        Assert.Equal(progressFiles, StringArray(progThread["structured_result"]!["modified_files"]));

        // 1b. Owner cancel_task after progress: task and thread agree on cancelled with cleared progress/structured data.
        var cancelRes = await coordinator.CallToolAsync(parent.Id, "cancel_task",
            new JsonObject { ["task_id"] = ownerCancelled.TaskId, ["reason"] = "Owner cancelled after progress." }, ct);
        Assert.Null(cancelRes["isError"]);
        var (cancelTask, cancelThread) = await ReadPairAsync(ownerCancelled.TaskId, ownerCancelled.ThreadId);
        Assert.Equal("cancelled", cancelTask["status"]!.GetValue<string>());
        Assert.Equal("cancelled", cancelThread["status"]!.GetValue<string>());
        Assert.Null(cancelTask["outcome"]);
        Assert.Null(cancelTask["exit_reason"]);
        Assert.Null(cancelThread["exit_reason"]);
        Assert.Equal(ownerCancelled.DeliveryId, cancelTask["delivery_id"]!.GetValue<string>());
        Assert.Null(cancelTask["result_delivery_id"]);
        Assert.Null(cancelThread["delivery_id"]);
        Assert.Null(cancelTask["artifacts"]);
        Assert.Null(cancelTask["modified_files"]);
        Assert.Null(cancelTask["structured_result"]);
        Assert.Null(cancelThread["structured_result"]);
        Assert.Equal("Owner cancelled after progress.", cancelTask["result"]!.GetValue<string>());
        Assert.Equal("Owner cancelled after progress.", cancelThread["latest_message"]!.GetValue<string>());

        // 2. Remote manual_stop after progress: task and thread agree on cancelled + cancelled_by_user, no structured_result.
        var manualStopped = await StartAsync("Manual stop after progress");
        host.Push(manualStopped.ChildId, Octopus.Remote.Protocol.AcpStates.Ready,
            AnswerEntryWithStructuredResult("a-" + manualStopped.ChildId, "progress", manualStopped.ThreadId, manualStopped.TaskId,
                manualStopped.DeliveryId, manualStopped.DeliveryId, outcome: "continue", summary: "Working",
                artifacts: [.. progressArtifacts], modifiedFiles: [.. progressFiles]));
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == manualStopped.TaskId).Outcome == CollabResults.Continue, ct);
        var manualEntry = AnswerEntryWithStructuredResult("a-" + manualStopped.ChildId, "partial", manualStopped.ThreadId, manualStopped.TaskId,
            manualStopped.DeliveryId, manualStopped.DeliveryId, outcome: "continue", summary: "Working",
            artifacts: [.. progressArtifacts], modifiedFiles: [.. progressFiles]);
        manualEntry.StopKind = Octopus.Remote.Protocol.AcpStopKinds.ManualStop;
        host.Push(manualStopped.ChildId, Octopus.Remote.Protocol.AcpStates.Ready, manualEntry);
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == manualStopped.TaskId).Status == CollabTaskStatus.Cancelled, ct);
        var (manTask, manThread) = await ReadPairAsync(manualStopped.TaskId, manualStopped.ThreadId);
        Assert.Equal("cancelled", manTask["status"]!.GetValue<string>());
        Assert.Equal("cancelled", manThread["status"]!.GetValue<string>());
        Assert.Null(manTask["outcome"]);
        Assert.Equal(CollabExitReasons.CancelledByUser, manTask["exit_reason"]!.GetValue<string>());
        Assert.Equal(CollabExitReasons.CancelledByUser, manThread["exit_reason"]!.GetValue<string>());
        Assert.Null(manTask["result_delivery_id"]);
        Assert.Null(manThread["delivery_id"]);
        Assert.Null(manTask["structured_result"]);
        Assert.Null(manThread["structured_result"]);
        Assert.Equal(manTask["result"]!.GetValue<string>(), manThread["latest_message"]!.GetValue<string>());

        // 3. Resolved followup (agreed) on a NEW delivery after needs_input: task & thread agree and keep exact refs.
        var followAgreed = await StartAsync("Followup agreed");
        host.Push(followAgreed.ChildId, Octopus.Remote.Protocol.AcpStates.Ready,
            AnswerEntryWithStructuredResult("a1-" + followAgreed.ChildId, "which?", followAgreed.ThreadId, followAgreed.TaskId,
                followAgreed.DeliveryId, followAgreed.DeliveryId, outcome: "needs_input", summary: "Which env?",
                artifacts: [.. progressArtifacts], modifiedFiles: [.. progressFiles]));
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == followAgreed.TaskId).Outcome == CollabResults.NeedsInput, ct);
        Assert.Null((await coordinator.CallToolAsync(parent.Id, "send_message", new JsonObject
        {
            ["target_session_id"] = followAgreed.ChildId,
            ["thread_id"] = followAgreed.ThreadId,
            ["message"] = "Use staging.",
            ["expect_reply"] = true,
        }, ct))["isError"]);
        var followAgreedDelivery = host.DeliveredPrompts.Last(p => p.ItemId == followAgreed.ChildId).DeliveryId!;
        Assert.NotEqual(followAgreed.DeliveryId, followAgreedDelivery);
        var exactAgreedArtifacts = new[] { "  opaque://agreed-1  ", "opaque://agreed-2", "  opaque://agreed-1  " };
        var exactAgreedFiles = new[] { "  src/Agreed.cs  ", "src/Agreed.cs" };
        host.Push(followAgreed.ChildId, Octopus.Remote.Protocol.AcpStates.Working,
            UserEntry("u2-" + followAgreed.ChildId, host.DeliveredPrompts.Last(p => p.ItemId == followAgreed.ChildId).Text));
        host.Push(followAgreed.ChildId, Octopus.Remote.Protocol.AcpStates.Ready,
            AnswerEntryWithStructuredResult("a2-" + followAgreed.ChildId, "done", followAgreed.ThreadId, "",
                followAgreedDelivery, followAgreedDelivery, outcome: "agreed", summary: "Staging deployed.",
                artifacts: [.. exactAgreedArtifacts], modifiedFiles: [.. exactAgreedFiles], exitReason: "agreed"));
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == followAgreed.TaskId).Status == CollabTaskStatus.Completed, ct);
        var (agTask, agThread) = await ReadPairAsync(followAgreed.TaskId, followAgreed.ThreadId);
        Assert.Equal("completed", agTask["status"]!.GetValue<string>());
        Assert.Equal("agreed", agThread["status"]!.GetValue<string>());
        Assert.Equal(CollabResults.Agreed, agTask["outcome"]!.GetValue<string>());
        Assert.Equal(CollabExitReasons.Agreed, agTask["exit_reason"]!.GetValue<string>());
        Assert.Equal(CollabExitReasons.Agreed, agThread["exit_reason"]!.GetValue<string>());
        Assert.Equal(followAgreed.DeliveryId, agTask["delivery_id"]!.GetValue<string>());
        Assert.Equal(followAgreedDelivery, agTask["result_delivery_id"]!.GetValue<string>());
        Assert.Equal(followAgreedDelivery, agThread["delivery_id"]!.GetValue<string>());
        Assert.Equal("Staging deployed.", agTask["structured_result"]!["summary"]!.GetValue<string>());
        Assert.Equal("Staging deployed.", agThread["structured_result"]!["summary"]!.GetValue<string>());
        Assert.Equal(exactAgreedArtifacts, StringArray(agTask["artifacts"]));
        Assert.Equal(exactAgreedArtifacts, StringArray(agTask["structured_result"]!["artifacts"]));
        Assert.Equal(exactAgreedArtifacts, StringArray(agThread["structured_result"]!["artifacts"]));
        Assert.Equal(exactAgreedFiles, StringArray(agTask["modified_files"]));
        Assert.Equal(exactAgreedFiles, StringArray(agTask["structured_result"]!["modified_files"]));
        Assert.Equal(exactAgreedFiles, StringArray(agThread["structured_result"]!["modified_files"]));
        Assert.Equal(0, PendingCount(coordinator, followAgreed.ChildId));

        // 3b. Reopened completed task resolved by a second followup: task & thread agree and keep exact refs.
        Assert.Null((await coordinator.CallToolAsync(parent.Id, "send_message", new JsonObject
        {
            ["target_session_id"] = followAgreed.ChildId,
            ["thread_id"] = followAgreed.ThreadId,
            ["message"] = "Also verify rollback.",
            ["expect_reply"] = true,
        }, ct))["isError"]);
        var reopenedDelivery = host.DeliveredPrompts.Last(p => p.ItemId == followAgreed.ChildId).DeliveryId!;
        Assert.NotEqual(followAgreedDelivery, reopenedDelivery);
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == followAgreed.TaskId).Status == CollabTaskStatus.Running, ct);
        var exactReopenArtifacts = new[] { "  opaque://rollback  ", "  opaque://rollback  " };
        var exactReopenFiles = new[] { "  src/Rollback.cs  " };
        host.Push(followAgreed.ChildId, Octopus.Remote.Protocol.AcpStates.Working,
            UserEntry("u3-" + followAgreed.ChildId, host.DeliveredPrompts.Last(p => p.ItemId == followAgreed.ChildId).Text));
        host.Push(followAgreed.ChildId, Octopus.Remote.Protocol.AcpStates.Ready,
            AnswerEntryWithStructuredResult("a3-" + followAgreed.ChildId, "verified", followAgreed.ThreadId, "",
                reopenedDelivery, reopenedDelivery, outcome: "agreed", summary: "Rollback verified.",
                artifacts: [.. exactReopenArtifacts], modifiedFiles: [.. exactReopenFiles], exitReason: "agreed"));
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == followAgreed.TaskId).Status == CollabTaskStatus.Completed, ct);
        var (reTask, reThread) = await ReadPairAsync(followAgreed.TaskId, followAgreed.ThreadId);
        Assert.Equal("completed", reTask["status"]!.GetValue<string>());
        Assert.Equal("agreed", reThread["status"]!.GetValue<string>());
        Assert.Equal(followAgreed.DeliveryId, reTask["delivery_id"]!.GetValue<string>());
        Assert.Equal(reopenedDelivery, reTask["result_delivery_id"]!.GetValue<string>());
        Assert.Equal(reopenedDelivery, reThread["delivery_id"]!.GetValue<string>());
        Assert.Equal(exactReopenArtifacts, StringArray(reTask["structured_result"]!["artifacts"]));
        Assert.Equal(exactReopenArtifacts, StringArray(reThread["structured_result"]!["artifacts"]));
        Assert.Equal(exactReopenFiles, StringArray(reTask["structured_result"]!["modified_files"]));
        Assert.Equal(exactReopenFiles, StringArray(reThread["structured_result"]!["modified_files"]));

        // 4. Resolved followup (blocked) on a NEW delivery after needs_input: task & thread agree and keep exact refs.
        var followBlocked = await StartAsync("Followup blocked");
        host.Push(followBlocked.ChildId, Octopus.Remote.Protocol.AcpStates.Ready,
            AnswerEntryWithStructuredResult("a1-" + followBlocked.ChildId, "which?", followBlocked.ThreadId, followBlocked.TaskId,
                followBlocked.DeliveryId, followBlocked.DeliveryId, outcome: "needs_input", summary: "Which key?",
                artifacts: [.. progressArtifacts], modifiedFiles: [.. progressFiles]));
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == followBlocked.TaskId).Outcome == CollabResults.NeedsInput, ct);
        Assert.Null((await coordinator.CallToolAsync(parent.Id, "send_message", new JsonObject
        {
            ["target_session_id"] = followBlocked.ChildId,
            ["thread_id"] = followBlocked.ThreadId,
            ["message"] = "Use key-2.",
            ["expect_reply"] = true,
        }, ct))["isError"]);
        var followBlockedDelivery = host.DeliveredPrompts.Last(p => p.ItemId == followBlocked.ChildId).DeliveryId!;
        var exactBlockedArtifacts = new[] { "  opaque://blocked-log  ", "  opaque://blocked-log  " };
        var exactBlockedFiles = new[] { "  src/Blocked.cs  " };
        host.Push(followBlocked.ChildId, Octopus.Remote.Protocol.AcpStates.Working,
            UserEntry("u2-" + followBlocked.ChildId, host.DeliveredPrompts.Last(p => p.ItemId == followBlocked.ChildId).Text));
        host.Push(followBlocked.ChildId, Octopus.Remote.Protocol.AcpStates.Ready,
            AnswerEntryWithStructuredResult("a2-" + followBlocked.ChildId, "blocked", followBlocked.ThreadId, "",
                followBlockedDelivery, followBlockedDelivery, outcome: "blocked", summary: "Key revoked.",
                artifacts: [.. exactBlockedArtifacts], modifiedFiles: [.. exactBlockedFiles], exitReason: "blocked"));
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == followBlocked.TaskId).Status == CollabTaskStatus.Failed, ct);
        var (blkTask, blkThread) = await ReadPairAsync(followBlocked.TaskId, followBlocked.ThreadId);
        Assert.Equal("failed", blkTask["status"]!.GetValue<string>());
        Assert.Equal("blocked", blkThread["status"]!.GetValue<string>());
        Assert.Equal(CollabResults.Blocked, blkTask["outcome"]!.GetValue<string>());
        Assert.Equal(CollabExitReasons.Blocked, blkTask["exit_reason"]!.GetValue<string>());
        Assert.Equal(CollabExitReasons.Blocked, blkThread["exit_reason"]!.GetValue<string>());
        Assert.Equal(followBlocked.DeliveryId, blkTask["delivery_id"]!.GetValue<string>());
        Assert.Equal(followBlockedDelivery, blkTask["result_delivery_id"]!.GetValue<string>());
        Assert.Equal(followBlockedDelivery, blkThread["delivery_id"]!.GetValue<string>());
        Assert.Equal("Key revoked.", blkTask["structured_result"]!["summary"]!.GetValue<string>());
        Assert.Equal("Key revoked.", blkThread["structured_result"]!["summary"]!.GetValue<string>());
        Assert.Equal(exactBlockedArtifacts, StringArray(blkTask["artifacts"]));
        Assert.Equal(exactBlockedArtifacts, StringArray(blkTask["structured_result"]!["artifacts"]));
        Assert.Equal(exactBlockedArtifacts, StringArray(blkThread["structured_result"]!["artifacts"]));
        Assert.Equal(exactBlockedFiles, StringArray(blkTask["modified_files"]));
        Assert.Equal(exactBlockedFiles, StringArray(blkTask["structured_result"]!["modified_files"]));
        Assert.Equal(exactBlockedFiles, StringArray(blkThread["structured_result"]!["modified_files"]));
        Assert.Equal(0, PendingCount(coordinator, followBlocked.ChildId));

        // 5. Disconnect after progress: task & thread agree on failed/blocked + connect_failed, cleared refs & no structured_result.
        var disconnected = await StartAsync("Disconnect after progress");
        host.Push(disconnected.ChildId, Octopus.Remote.Protocol.AcpStates.Ready,
            AnswerEntryWithStructuredResult("a-" + disconnected.ChildId, "which?", disconnected.ThreadId, disconnected.TaskId,
                disconnected.DeliveryId, disconnected.DeliveryId, outcome: "needs_input", summary: "Which branch?",
                artifacts: [.. progressArtifacts], modifiedFiles: [.. progressFiles]));
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == disconnected.TaskId).Outcome == CollabResults.NeedsInput, ct);
        host.Disconnect();
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == disconnected.TaskId).Status == CollabTaskStatus.Failed, ct);
        var (discTask, discThread) = await ReadPairAsync(disconnected.TaskId, disconnected.ThreadId);
        Assert.Equal("failed", discTask["status"]!.GetValue<string>());
        Assert.Equal("blocked", discThread["status"]!.GetValue<string>());
        Assert.Null(discTask["outcome"]);
        Assert.Equal(CollabExitReasons.ConnectFailed, discTask["exit_reason"]!.GetValue<string>());
        Assert.Equal(CollabExitReasons.ConnectFailed, discThread["exit_reason"]!.GetValue<string>());
        Assert.Equal(disconnected.DeliveryId, discTask["delivery_id"]!.GetValue<string>());
        Assert.Null(discTask["result_delivery_id"]);
        Assert.Null(discThread["delivery_id"]);
        Assert.Null(discTask["artifacts"]);
        Assert.Null(discTask["modified_files"]);
        Assert.Null(discTask["structured_result"]);
        Assert.Null(discThread["structured_result"]);
        Assert.Equal(discTask["result"]!.GetValue<string>(), discThread["latest_message"]!.GetValue<string>());

        // 6. Local needs_input followed by owner cancel_task: origin task and thread public data also agree.
        var localDelegated = await DelegateAsync(coordinator, parent.Id, "Local cancel after progress", ct);
        var localChildId = localDelegated["session_id"]!.GetValue<string>();
        var localTaskId = localDelegated["task_id"]!.GetValue<string>();
        var localThreadId = localDelegated["thread_id"]!.GetValue<string>();
        var localDeliveryId = localDelegated["delivery_id"]!.GetValue<string>();
        Assert.Null((await coordinator.CallToolAsync(localChildId, "reply_thread", new JsonObject
        {
            ["thread_id"] = localThreadId,
            ["delivery_id"] = localDeliveryId,
            ["message"] = "Need local confirmation",
            ["outcome"] = "needs_input",
            ["summary"] = "Need local confirmation",
            ["artifacts"] = new JsonArray("  opaque://local-q  "),
            ["modified_files"] = new JsonArray("  src/LocalQ.cs  "),
        }, ct))["isError"]);
        Assert.Null((await coordinator.CallToolAsync(parent.Id, "cancel_task", new JsonObject
        {
            ["task_id"] = localTaskId,
            ["reason"] = "Local owner cancelled.",
        }, ct))["isError"]);
        var (locTask, locThread) = await ReadPairAsync(localTaskId, localThreadId);
        Assert.Equal("cancelled", locTask["status"]!.GetValue<string>());
        Assert.Equal("cancelled", locThread["status"]!.GetValue<string>());
        Assert.Null(locTask["outcome"]);
        Assert.Null(locTask["exit_reason"]);
        Assert.Null(locThread["exit_reason"]);
        Assert.Equal(localDeliveryId, locTask["delivery_id"]!.GetValue<string>());
        Assert.Null(locTask["result_delivery_id"]);
        Assert.Null(locThread["delivery_id"]);
        Assert.Null(locTask["artifacts"]);
        Assert.Null(locTask["modified_files"]);
        Assert.Null(locTask["structured_result"]);
        Assert.Null(locThread["structured_result"]);
        Assert.Equal("Local owner cancelled.", locTask["result"]!.GetValue<string>());
        Assert.Equal("Local owner cancelled.", locThread["latest_message"]!.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Remote_shared_thread_contributor_progress_does_not_overwrite_owner_task()
    {
        var ct = TestContext.Current.CancellationToken;
        var (coordinator, parent, parentBridge, remote, host) = await SetUpRemoteAsync("octopus-pr88-86-shared-progress-");
        using var _ = coordinator;
        var projects = AppHost.Get<IProjectService>();
        var localProject = projects.FindProjectOf(parent.Id)!;
        var contributor = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "agy", Title = "Contributor", Surface = AgentSurface.Gui };
        projects.AddItem(localProject, contributor, activate: false);
        var contributorBridge = new FakeGuiBridge(contributor.Id, "agy", contributor.Title, localProject.Path);
        coordinator.RegisterGuiSession(contributorBridge);

        var delegated = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task",
            new JsonObject { ["target"] = "codex", ["goal"] = "Review docs", ["project_id"] = remote.Id }, ct));
        var childId = delegated["session_id"]!.GetValue<string>();
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var ownerDelivery = delegated["delivery_id"]!.GetValue<string>();

        var ownerRefs = new[] { "  opaque://owner-doc  ", "opaque://owner-doc" };
        host.Push(childId, Octopus.Remote.Protocol.AcpStates.Working, UserEntry("u1", host.Created[^1].Prompt!));
        host.Push(childId, Octopus.Remote.Protocol.AcpStates.Ready,
            AnswerEntryWithStructuredResult("a1", "Which document?", threadId, taskId, ownerDelivery, ownerDelivery,
                outcome: "needs_input", summary: "Which document?", artifacts: [.. ownerRefs], modifiedFiles: ["  src/Owner.cs  "]));
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == taskId).Outcome == CollabResults.NeedsInput, ct);

        var parentPromptsBefore = parentBridge.DeliveredPrompts.Count;
        var contribPromptsBefore = contributorBridge.DeliveredPrompts.Count;

        // Second participant sends a distinct, taskless message on the same shared thread.
        Assert.Null((await coordinator.CallToolAsync(contributor.Id, "send_message", new JsonObject
        {
            ["target_session_id"] = childId,
            ["thread_id"] = threadId,
            ["message"] = "Contributor side question",
            ["expect_reply"] = true,
        }, ct))["isError"]);
        var contribPrompt = host.DeliveredPrompts.Last(p => p.ItemId == childId);
        var contribDelivery = contribPrompt.DeliveryId!;
        Assert.NotEqual(ownerDelivery, contribDelivery);

        // Delegate reports continue progress on the contributor's delivery.
        host.Push(childId, Octopus.Remote.Protocol.AcpStates.Working, UserEntry("u2", contribPrompt.Text));
        host.Push(childId, Octopus.Remote.Protocol.AcpStates.Ready,
            AnswerEntryWithStructuredResult("a2", "working on contributor question", threadId, "", contribDelivery, contribDelivery,
                outcome: "continue", summary: "Contributor-only progress", artifacts: ["opaque://contrib"]));
        await WaitUntilAsync(() => coordinator.FindThread(threadId)!.Messages.Any(m => m.DeliveryId == contribDelivery), ct);

        // Owner's task-only read must retain the owner's question, delivery, and references untouched.
        var ownerRead = Body(await coordinator.CallToolAsync(parent.Id, "await_events",
            new JsonObject { ["ids"] = new JsonArray(taskId), ["timeout_seconds"] = 1 }, ct));
        var ownerTask = Assert.Single(ownerRead["tasks"]!.AsArray())!.AsObject();
        Assert.Equal("running", ownerTask["status"]!.GetValue<string>());
        Assert.Equal(CollabResults.NeedsInput, ownerTask["outcome"]!.GetValue<string>());
        Assert.Equal(CollabResults.NeedsInput, ownerTask["exit_reason"]!.GetValue<string>());
        Assert.Equal("Which document?", ownerTask["result"]!.GetValue<string>());
        Assert.Equal(ownerDelivery, ownerTask["delivery_id"]!.GetValue<string>());
        Assert.Equal(ownerDelivery, ownerTask["result_delivery_id"]!.GetValue<string>());
        Assert.Equal(ownerRefs, ownerTask["structured_result"]!["artifacts"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());

        // Contributor sees its shared-thread progress with its own delivery and recipient, and no task row.
        var contribRead = Body(await coordinator.CallToolAsync(contributor.Id, "await_events",
            new JsonObject { ["ids"] = new JsonArray(threadId), ["timeout_seconds"] = 1 }, ct));
        Assert.Empty(contribRead["tasks"]!.AsArray());
        var contribThread = Assert.Single(contribRead["threads"]!.AsArray())!.AsObject();
        Assert.Equal("active", contribThread["status"]!.GetValue<string>());
        Assert.Equal(contribDelivery, contribThread["delivery_id"]!.GetValue<string>());
        Assert.Equal("Contributor-only progress", contribThread["latest_message"]!.GetValue<string>());
        Assert.Equal(CollabResults.Continue, contribThread["structured_result"]!["outcome"]!.GetValue<string>());
        Assert.Equal(contributor.Id, coordinator.FindThread(threadId)!.Messages.Last().ToItemId);
        Assert.Equal(parentPromptsBefore, parentBridge.DeliveredPrompts.Count);
        Assert.Equal(contribPromptsBefore, contributorBridge.DeliveredPrompts.Count);

        // Owner's ordinary follow-up still settles the owner's task cleanly without disturbing contributor's open delivery.
        Assert.Null((await coordinator.CallToolAsync(parent.Id, "send_message", new JsonObject
        {
            ["target_session_id"] = childId,
            ["thread_id"] = threadId,
            ["message"] = "Use spec.md.",
            ["expect_reply"] = true,
        }, ct))["isError"]);
        var ownerFollowupPrompt = host.DeliveredPrompts.Last(p => p.ItemId == childId);
        var ownerFollowupDelivery = ownerFollowupPrompt.DeliveryId!;
        var finalRefs = new[] { "  opaque://spec-final  ", "  opaque://spec-final  " };
        host.Push(childId, Octopus.Remote.Protocol.AcpStates.Working, UserEntry("u3", ownerFollowupPrompt.Text));
        host.Push(childId, Octopus.Remote.Protocol.AcpStates.Ready,
            AnswerEntryWithStructuredResult("a3", "done", threadId, "", ownerFollowupDelivery, ownerFollowupDelivery,
                outcome: "agreed", summary: "Reviewed spec.md.", artifacts: [.. finalRefs], modifiedFiles: ["  docs/spec.md  "], exitReason: "agreed"));
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == taskId).Status == CollabTaskStatus.Completed, ct);
        var finalRead = Body(await coordinator.CallToolAsync(parent.Id, "await_events",
            new JsonObject { ["ids"] = new JsonArray(taskId, threadId), ["timeout_seconds"] = 1 }, ct));
        var finalTask = finalRead["tasks"]!.AsArray().Single(t => t!["task_id"]!.GetValue<string>() == taskId)!.AsObject();
        var finalThread = finalRead["threads"]!.AsArray().Single(t => t!["thread_id"]!.GetValue<string>() == threadId)!.AsObject();
        Assert.Equal("completed", finalTask["status"]!.GetValue<string>());
        Assert.Equal("agreed", finalThread["status"]!.GetValue<string>());
        Assert.Equal(ownerDelivery, finalTask["delivery_id"]!.GetValue<string>());
        Assert.Equal(ownerFollowupDelivery, finalTask["result_delivery_id"]!.GetValue<string>());
        Assert.Equal(ownerFollowupDelivery, finalThread["delivery_id"]!.GetValue<string>());
        Assert.Equal(finalRefs, finalTask["structured_result"]!["artifacts"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        Assert.Equal(finalRefs, finalThread["structured_result"]!["artifacts"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        Assert.Equal(contribDelivery, PendingDelivery(coordinator, childId, contributor.Id, threadId));
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("agreed")]
    [InlineData("blocked")]
    public async Task Closed_remote_delivery_replay_does_not_settle_a_reopened_task(string replayOutcome)
    {
        var ct = TestContext.Current.CancellationToken;
        var (coordinator, parent, parentBridge, remote, host) = await SetUpRemoteAsync("octopus-pr88-86-closed-replay-");
        using var _ = coordinator;

        var delegated = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task",
            new JsonObject { ["target"] = "codex", ["goal"] = "Initial work", ["project_id"] = remote.Id }, ct));
        var childId = delegated["session_id"]!.GetValue<string>();
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var creationDelivery = delegated["delivery_id"]!.GetValue<string>();

        host.Push(childId, Octopus.Remote.Protocol.AcpStates.Working, UserEntry("u1", host.Created[^1].Prompt!));
        host.Push(childId, Octopus.Remote.Protocol.AcpStates.Ready,
            AnswerEntryWithStructuredResult("a1", "first done", threadId, taskId, creationDelivery, creationDelivery,
                outcome: "agreed", summary: "First pass done.", exitReason: "agreed"));
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == taskId).Status == CollabTaskStatus.Completed, ct);

        // Reopen the completed task on a new delivery.
        Assert.Null((await coordinator.CallToolAsync(parent.Id, "send_message", new JsonObject
        {
            ["target_session_id"] = childId,
            ["thread_id"] = threadId,
            ["message"] = "Reopen for second pass.",
            ["expect_reply"] = true,
        }, ct))["isError"]);
        var reopenedPrompt = host.DeliveredPrompts.Last(p => p.ItemId == childId);
        var reopenedDelivery = reopenedPrompt.DeliveryId!;
        Assert.NotEqual(creationDelivery, reopenedDelivery);
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == taskId).Status == CollabTaskStatus.Running, ct);

        var hopsBefore = coordinator.FindThread(threadId)!.Hops;
        var messagesBefore = coordinator.FindThread(threadId)!.Messages.Count;
        var wakesBefore = parentBridge.DeliveredPrompts.Count;

        // A closed-delivery replay arrives before the live reopened answer: must be discarded cleanly.
        host.Push(childId, Octopus.Remote.Protocol.AcpStates.Ready,
            AnswerEntryWithStructuredResult("a-stale-replay", "stale", threadId, taskId, creationDelivery, creationDelivery,
                outcome: replayOutcome, summary: "Stale closed delivery.", artifacts: ["opaque://stale"], exitReason: replayOutcome));
        await Task.Delay(250, ct);

        var runningTask = coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == taskId);
        var runningThread = coordinator.FindThread(threadId)!;
        Assert.Equal(CollabTaskStatus.Running, runningTask.Status);
        Assert.Null(runningTask.ResultDeliveryId);
        Assert.Null(runningTask.Outcome);
        Assert.Equal(CollabThreadStatus.Active, runningThread.Status);
        Assert.Equal(hopsBefore, runningThread.Hops);
        Assert.Equal(messagesBefore, runningThread.Messages.Count);
        Assert.Equal(wakesBefore, parentBridge.DeliveredPrompts.Count);
        Assert.Equal(reopenedDelivery, PendingDelivery(coordinator, childId, parent.Id, threadId));

        // The genuine reopened delivery settles cleanly.
        var exactFinalRefs = new[] { "  opaque://reopen-ok  " };
        host.Push(childId, Octopus.Remote.Protocol.AcpStates.Working, UserEntry("u2", reopenedPrompt.Text));
        host.Push(childId, Octopus.Remote.Protocol.AcpStates.Ready,
            AnswerEntryWithStructuredResult("a2", "reopened done", threadId, "", reopenedDelivery, reopenedDelivery,
                outcome: "agreed", summary: "Second pass done.", artifacts: [.. exactFinalRefs], exitReason: "agreed"));
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == taskId).Status == CollabTaskStatus.Completed, ct);

        var read = Body(await coordinator.CallToolAsync(parent.Id, "await_events",
            new JsonObject { ["ids"] = new JsonArray(taskId, threadId), ["timeout_seconds"] = 1 }, ct));
        var doneTask = read["tasks"]!.AsArray().Single(t => t!["task_id"]!.GetValue<string>() == taskId)!.AsObject();
        var doneThread = read["threads"]!.AsArray().Single(t => t!["thread_id"]!.GetValue<string>() == threadId)!.AsObject();
        Assert.Equal(creationDelivery, doneTask["delivery_id"]!.GetValue<string>());
        Assert.Equal(reopenedDelivery, doneTask["result_delivery_id"]!.GetValue<string>());
        Assert.Equal(reopenedDelivery, doneThread["delivery_id"]!.GetValue<string>());
        Assert.Equal(exactFinalRefs, doneTask["structured_result"]!["artifacts"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        Assert.Equal(exactFinalRefs, doneThread["structured_result"]!["artifacts"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
    }

    [AvaloniaFact, FreshApp]
    public async Task Batch_delegation_is_rejected_for_remote_projects_and_existing_remote_sessions()
    {
        var ct = TestContext.Current.CancellationToken;
        var (coordinator, parent, _, remote, host) = await SetUpRemoteAsync("octopus-collab-batch-remote-");
        using var _ = coordinator;

        var opened = Body(await coordinator.CallToolAsync(
            parent.Id,
            "batch_open",
            new JsonObject { ["title"] = "Remote control", ["join_policy"] = "all", ["wake_policy"] = "idle_only" },
            ct));
        var batchId = opened["batch_id"]!.GetValue<string>();

        var spawnRejected = await coordinator.CallToolAsync(parent.Id, "delegate_task",
            new JsonObject { ["target"] = "codex", ["goal"] = "remote work", ["project_id"] = remote.Id, ["batch_id"] = batchId }, ct);
        Assert.True(spawnRejected["isError"]?.GetValue<bool>());
        Assert.Contains("batch_id is not supported for remote projects", MessageText(spawnRejected), StringComparison.Ordinal);
        Assert.Empty(host.Created);

        var remoteTask = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task",
            new JsonObject { ["target"] = "codex", ["goal"] = "remote work", ["project_id"] = remote.Id }, ct));
        var remoteSessionId = remoteTask["session_id"]!.GetValue<string>();
        var existingRejected = await coordinator.CallToolAsync(parent.Id, "delegate_task",
            new JsonObject { ["target"] = remoteSessionId, ["goal"] = "join batch", ["batch_id"] = batchId }, ct);
        Assert.True(existingRejected["isError"]?.GetValue<bool>());
        Assert.Contains("batch_id is not supported for remote sessions or projects", MessageText(existingRejected), StringComparison.Ordinal);
        Assert.Single(host.Created);

        using var ledger = new CollabLedger(AppHost.Get<CollabStateStore>());
        ledger.Restore();
        Assert.Empty(ledger.FindBatch(batchId)?.Members ?? []);
    }

    [AvaloniaFact, FreshApp]
    public async Task Existing_remote_session_uses_remote_accounts_and_ignores_the_local_terminal_bridge_gate()
    {
        var ct = TestContext.Current.CancellationToken;
        var (coordinator, parent, _, remote, _) = await SetUpRemoteAsync("octopus-collab-remote-existing-");
        using var coordinatorLifetime = coordinator;
        var remoteItem = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Remote worker",
            Surface = AgentSurface.Terminal,
        };
        AppHost.Get<IProjectService>().AddItem(remote, remoteItem, activate: false);

        // A local account id cannot describe a session on another computer; that host owns its accounts.
        var refused = await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = remoteItem.Id, ["goal"] = "Use a local account.", ["account"] = "work" },
            ct);
        Assert.True(refused["isError"]?.GetValue<bool>());
        var refusalText = refused["content"]![0]!["text"]!.GetValue<string>();
        Assert.Contains("remote host's accounts", refusalText, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(coordinator.GetTasksForItem(parent.Id));

        // The terminal bridge setting is local-only. A remote terminal is delivered by the remote host's bridge, so
        // disabling it here must not reject the direct delegation before that host is asked.
        AppHost.Get<ISettingsStore>().Update(s => s.Agents.Collab.EnableTerminalBridge = false);
        var attempted = await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = remoteItem.Id, ["goal"] = "Deliver to the remote terminal." },
            ct);
        var attemptedText = attempted["content"]![0]!["text"]!.GetValue<string>();
        Assert.Null(attempted["isError"]);
        Assert.DoesNotContain("Terminal CLI collaboration bridge", attemptedText, StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public void The_sidebar_nests_delegates_from_other_projects_and_computers_and_says_where_work_came_from()
    {
        var projects = AppHost.Get<IProjectService>();
        var home = projects.AddProject(Directory.CreateTempSubdirectory("octopus-collab-side-a-").FullName);
        var lead = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Lead", Surface = AgentSurface.Gui };
        projects.AddItem(home, lead);
        var incoming = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Incoming", CollabOriginDevice = "MacBook Pro", CollabOriginSession = "Claude Code · Boss" };
        projects.AddItem(home, incoming, activate: false);

        var other = projects.AddProject(Directory.CreateTempSubdirectory("octopus-collab-side-b-").FullName, activate: false);
        var localChild = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Local child", ParentItemId = lead.Id };
        projects.AddItem(other, localChild, activate: false);
        // Made remote without AddRemoteProject (which would make the app reconnect to a made-up host in the background).
        var remote = projects.AddProject(Directory.CreateTempSubdirectory("octopus-collab-side-r-").FullName, activate: false);
        remote.RemoteHost = "host-9";
        remote.RemoteId = "rp-9";
        var remoteChild = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Remote child", ParentItemId = lead.Id };
        projects.AddItem(remote, remoteChild, activate: false);
        Frames.Pump();
        Assert.Same(home, projects.Current);

        var panel = AppHost.Get<ShellViewModel>().Panel;
        var leadRow = panel.Items.Single(r => r.Id == lead.Id);
        Assert.Equal(new[] { localChild.Id, remoteChild.Id }.Order(StringComparer.Ordinal), leadRow.SpawnedChildren.Select(c => c.Id).Order(StringComparer.Ordinal));
        Assert.Equal(other.Name, leadRow.SpawnedChildren.Single(c => c.Id == localChild.Id).HostBadge);
        Assert.Equal("host-9", leadRow.SpawnedChildren.Single(c => c.Id == remoteChild.Id).HostBadge);
        Assert.True(leadRow.SpawnedChildren.All(c => c.HasHostBadge));

        // Work another computer delegated here says so, with the session that sent it in the tooltip.
        var incomingRow = panel.Items.Single(r => r.Id == incoming.Id);
        Assert.True(incomingRow.HasOrigin);
        Assert.Contains("MacBook Pro", incomingRow.OriginText, StringComparison.Ordinal);
        Assert.Contains("Claude Code · Boss", incomingRow.OriginTip, StringComparison.Ordinal);

    }

    [AvaloniaFact, FreshApp]
    public void A_delegate_in_another_project_names_the_session_of_this_computer_that_started_it()
    {
        var projects = AppHost.Get<IProjectService>();
        var home = projects.AddProject(Directory.CreateTempSubdirectory("octopus-collab-origin-a-").FullName);
        var lead = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Lead", Surface = AgentSurface.Gui };
        projects.AddItem(home, lead);
        var other = projects.AddProject(Directory.CreateTempSubdirectory("octopus-collab-origin-b-").FullName, activate: false);
        var child = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Child", ParentItemId = lead.Id };
        projects.AddItem(other, child, activate: false);
        var panel = AppHost.Get<ShellViewModel>().Panel;
        Frames.Pump();

        // As clicking its nested row does: the delegate's own project comes to the front with it.
        projects.ActivateItem(child.Id);
        Frames.Pump();
        Assert.Same(other, projects.Current);
        var childRow = panel.Items.Single(r => r.Id == child.Id);
        Assert.True(childRow.HasOrigin);
        Assert.Contains("Lead", childRow.OriginText, StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_remote_delegate_raises_its_permission_cards_here_and_can_be_cancelled_or_lost()
    {
        var ct = TestContext.Current.CancellationToken;
        var (coordinator, parent, _, remote, host) = await SetUpRemoteAsync("octopus-collab-remote-perm-");
        using var _ = coordinator;
        var res = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task",
            new JsonObject { ["target"] = "codex", ["goal"] = "Install deps", ["project_id"] = remote.Id }, ct));
        var childId = res["session_id"]!.GetValue<string>();

        var card = new Octopus.Remote.Protocol.AcpEntryMessage
        {
            Id = "p1",
            Kind = Octopus.Remote.Protocol.AcpEntryKinds.Permission,
            Permission = new Octopus.Remote.Protocol.AcpPermissionMessage
            {
                Title = "npm install",
                Options =
                [
                    new Octopus.Remote.Protocol.AcpOptionMessage { Id = "o-allow", Label = "Allow", Detail = "allow_once" },
                    new Octopus.Remote.Protocol.AcpOptionMessage { Id = "o-reject", Label = "Reject", Detail = "reject_once" },
                ],
            },
        };
        host.Push(childId, Octopus.Remote.Protocol.AcpStates.Waiting, UserEntry("u1", "Install deps"), card);
        var bubbled = Assert.Single(coordinator.GetBubbledApprovalsForParent(parent.Id));
        Assert.Contains("Build Server", bubbled.ChildTitle, StringComparison.Ordinal);
        Assert.Equal(CollabTaskStatus.WaitingApproval, coordinator.GetTasksForItem(parent.Id).Single().Status);

        Assert.True(bubbled.TryRespond(allow: true));
        await WaitUntilAsync(() => host.Responses.Any(r => r.EntryId == "p1" && r.OptionId == "o-allow"), ct);

        // The host resolving the card (here or on the host itself) clears it here.
        card.Permission.IsResolved = true;
        host.Push(childId, Octopus.Remote.Protocol.AcpStates.Working, card);
        Assert.Empty(coordinator.GetBubbledApprovalsForParent(parent.Id));

        // cancel_task stops the remote turn.
        var taskId = res["task_id"]!.GetValue<string>();
        await coordinator.CallToolAsync(parent.Id, "cancel_task", new JsonObject { ["task_id"] = taskId }, ct);
        await WaitUntilAsync(() => host.Cancels.Contains(childId), ct);

        // A second delegate is still running when the connection drops: it fails with an honest reason.
        var second = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task",
            new JsonObject { ["target"] = "codex", ["goal"] = "Long job", ["project_id"] = remote.Id }, ct));
        host.Disconnect();
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).First(t => t.TaskId == second["task_id"]!.GetValue<string>()).Status == CollabTaskStatus.Failed, ct);
        Assert.Contains("Lost the connection to Build Server", coordinator.GetTasksForItem(parent.Id).First(t => t.TaskId == second["task_id"]!.GetValue<string>()).ResultSummary, StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task Messaging_an_existing_remote_session_relays_only_its_new_answer()
    {
        var ct = TestContext.Current.CancellationToken;
        var (coordinator, parent, parentBridge, remote, host) = await SetUpRemoteAsync("octopus-collab-remote-msg-");
        using var _ = coordinator;
        var projects = AppHost.Get<IProjectService>();
        projects.AddItem(remote, new ProjectItem { Id = "ops-1", Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Ops" }, activate: false);
        host.Snapshots["ops-1"] = new Octopus.Remote.Protocol.AcpSnapshotMessage
        {
            ItemId = "ops-1",
            Sequence = 5,
            State = Octopus.Remote.Protocol.AcpStates.Ready,
            Entries = [UserEntry("old-u", "earlier"), AnswerEntry("old-a", "an old answer")],
        };

        var sent = Body(await coordinator.CallToolAsync(parent.Id, "send_message",
            new JsonObject { ["target_session_id"] = "ops-1", ["message"] = "Is the deploy green?" }, ct));
        var threadId = sent["thread_id"]!.GetValue<string>();
        var prompt = Assert.Single(host.Prompts);
        Assert.Equal("ops-1", prompt.ItemId);
        Assert.Contains("comes from another computer", prompt.Text, StringComparison.Ordinal);

        // What it said before is not a reply to us.
        host.Push("ops-1", Octopus.Remote.Protocol.AcpStates.Ready);
        Assert.Single(coordinator.FindThread(threadId)!.Messages);

        host.Push("ops-1", Octopus.Remote.Protocol.AcpStates.Working, UserEntry("new-u", prompt.Text));
        host.Push("ops-1", Octopus.Remote.Protocol.AcpStates.Ready, AnswerEntry("new-a", "Deploy is green."));
        await WaitUntilAsync(() => coordinator.FindThread(threadId)!.Messages.Last().Text == "Deploy is green.", ct);
        await WaitUntilAsync(() => parentBridge.DeliveredPrompts.Any(p => p.Contains("Deploy is green.", StringComparison.Ordinal)), ct);

        var read = Body(await coordinator.CallToolAsync(parent.Id, "read_session", new JsonObject { ["target_session_id"] = "ops-1" }, ct));
        Assert.Contains("Deploy is green.", read["summary"]!.GetValue<string>(), StringComparison.Ordinal);

        // Turning remote hosts off hides them from agents.
        AppHost.Get<ISettingsStore>().Update(s => s.Agents.Collab.AllowRemoteHosts = false);
        var peers = Body(await coordinator.CallToolAsync(parent.Id, "list_peers", null, ct));
        Assert.Null(peers["remote_projects"]);
        Assert.DoesNotContain(peers["active_sessions"]!.AsArray(), p => p!["session_id"]!.GetValue<string>() == "ops-1");
    }

    [AvaloniaFact, FreshApp]
    public async Task A_child_with_several_open_permission_cards_shows_all_of_them_on_its_parent()
    {
        var ct = TestContext.Current.CancellationToken;
        var (parent, _, coordinator, _) = await SetUpParentAsync("octopus-collab-cards-");
        var child = await DelegateAsync(coordinator, parent.Id, "Install and build", ct);
        var childId = child["session_id"]!.GetValue<string>();
        CollabBubbledApproval Card(string id, string tool) => new(id, parent.Id, childId, "codex", "Install and build", tool, null, null, _ => { });

        coordinator.ReportChildApproval(Card("p1", "npm install"));
        coordinator.ReportChildApproval(Card("p2", "dotnet build"));
        Assert.Equal(["npm install", "dotnet build"], coordinator.GetBubbledApprovalsForParent(parent.Id).Select(a => a.ToolTitle).Order().Reverse());
        Assert.Equal(CollabTaskStatus.WaitingApproval, coordinator.GetTasksForItem(parent.Id).Single().Status);

        // One answered: the other still shows, and the task still waits.
        coordinator.ClearChildApproval(childId, "p1");
        Assert.Equal("dotnet build", Assert.Single(coordinator.GetBubbledApprovalsForParent(parent.Id)).ToolTitle);
        Assert.Equal(CollabTaskStatus.WaitingApproval, coordinator.GetTasksForItem(parent.Id).Single().Status);

        coordinator.ClearChildApproval(childId, "p2");
        Assert.Empty(coordinator.GetBubbledApprovalsForParent(parent.Id));
        Assert.Equal(CollabTaskStatus.Running, coordinator.GetTasksForItem(parent.Id).Single().Status);
    }

    private sealed class EchoTool(string name = "echo") : Octopus.App.Collab.Tools.ICollabTool
    {
        public string Name => name;
        public string Description => "Echoes who called.";
        public JsonObject InputSchema => new() { ["type"] = "object" };

        public Task<JsonObject> CallAsync(Octopus.App.Collab.Tools.ICollabOperations ops, string callerItemId, Octopus.App.Collab.Tools.CollabToolArgs args, CancellationToken ct) =>
            Task.FromResult(Octopus.App.Collab.Tools.CollabToolResult.Ok(new JsonObject { ["caller"] = callerItemId, ["peers"] = ops.ListPeers(callerItemId).Count }));
    }

    [AvaloniaFact, FreshApp]
    public async Task A_new_tool_is_one_class_it_is_listed_called_and_can_replace_a_built_in()
    {
        var ct = TestContext.Current.CancellationToken;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(Directory.CreateTempSubdirectory("octopus-collab-tool-").FullName);
        var me = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Me", Surface = AgentSurface.Gui };
        projects.AddItem(project, me);
        using var coordinator = new CollabCoordinator(
            projects,
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            tools: [.. Octopus.App.Collab.Tools.CollabToolRegistry.BuiltIn, new EchoTool(), new EchoTool("read_session")]);

        var names = coordinator.ListTools().Select(t => t!["name"]!.GetValue<string>()).ToList();
        Assert.Equal(12, names.Count);
        Assert.Contains("echo", names);
        Assert.Single(names, n => n == "read_session");

        var echoed = Body(await coordinator.CallToolAsync(me.Id, "echo", null, ct));
        Assert.Equal(me.Id, echoed["caller"]!.GetValue<string>());
        // Registered later under a built-in's name: it replaces that built-in.
        Assert.Equal(me.Id, Body(await coordinator.CallToolAsync(me.Id, "read_session", null, ct))["caller"]!.GetValue<string>());
        Assert.True((await coordinator.CallToolAsync(me.Id, "no_such_tool", null, ct))["isError"]?.GetValue<bool>());
    }

    [AvaloniaFact, FreshApp]
    public async Task A_terminal_agent_gets_messages_pasted_answers_when_its_hook_says_done_and_esc_cancels_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var (parent, parentBridge, coordinator, _) = await SetUpParentAsync("octopus-collab-term-");
        var projects = AppHost.Get<IProjectService>();
        var project = projects.FindProjectOf(parent.Id)!;
        var cli = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "CLI Claude", Surface = AgentSurface.Terminal };
        projects.AddItem(project, cli, activate: false);
        var factory = AppHost.Get<FakeTerminalConnectionFactory>();
        AppHost.Get<Octopus.Terminal.Avalonia.TerminalSessionRegistry>().GetOrStart(
            cli.Id, AppHost.Get<IItemLaunchService>().Plan(project, cli), factory, new TKCode.Terminal.Core.TerminalSize(80, 24, 0, 0),
            Octopus.Terminal.Avalonia.TerminalPalettes.Dark, TKCode.Terminal.Core.ColorScheme.Dark, 1000, out _);
        var pty = factory.Connections.Last();
        string AllWritten() => string.Concat(pty.Written);

        // A message is pasted into the CLI as one submission.
        var sent = Body(await coordinator.CallToolAsync(parent.Id, "send_message",
            new JsonObject { ["target_session_id"] = cli.Id, ["message"] = "Is the build green?" }, ct));
        var threadId = sent["thread_id"]!.GetValue<string>();
        await WaitUntilAsync(() => AllWritten().Contains("Is the build green?", StringComparison.Ordinal), ct);

        // Its turn ends when its Stop hook fires: whatever it printed since is the answer, relayed to the asker.
        AppHost.Get<ISignalHub>().Publish(new AgentSignal("claude", "stop", cli.Id, "", 0, 0, "{}"));
        await WaitUntilAsync(() => coordinator.FindThread(threadId)!.Messages.Last().FromItemId == cli.Id, ct);
        await WaitUntilAsync(() => parentBridge.DeliveredPrompts.Any(p => p.Contains("Terminal session reported turn completion.", StringComparison.Ordinal)), ct);

        // A task handed to it and then cancelled interrupts its turn with Esc.
        var task = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject { ["target"] = cli.Id, ["goal"] = "Run the slow suite" }, ct));
        await coordinator.CallToolAsync(parent.Id, "cancel_task", new JsonObject { ["task_id"] = task["task_id"]!.GetValue<string>() }, ct);
        await WaitUntilAsync(() => AllWritten().EndsWith('\u001b'), ct);
        Assert.Equal(CollabTaskStatus.Cancelled, coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == task["task_id"]!.GetValue<string>()).Status);
    }

    [AvaloniaFact, FreshApp]
    public async Task Ledger_survives_a_restart_and_reports_interrupted_tasks_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var (parent, _, coordinator, _) = await SetUpParentAsync("octopus-collab-persist-");
        var running = await DelegateAsync(coordinator, parent.Id, "Unfinished work", ct);
        var runningId = running["task_id"]!.GetValue<string>();
        coordinator.Dispose(); // flushes the ledger, as on app exit

        var store = AppHost.Get<CollabStateStore>();
        Assert.True(File.Exists(store.FilePath));
        using var restored = new CollabCoordinator(
            AppHost.Get<IProjectService>(),
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            store: store);

        var task = restored.GetTasksForItem(parent.Id).Single();
        Assert.Equal(runningId, task.TaskId);
        Assert.Equal(CollabTaskStatus.Cancelled, task.Status);
        Assert.Contains("restarted", task.ResultSummary, StringComparison.Ordinal);

        var first = Body(await AwaitEventsAsync(restored, parent.Id, 5, ct));
        Assert.True(Assert.Single(first["tasks"]!.AsArray())!["new"]!.GetValue<bool>());
        var second = Body(await AwaitEventsAsync(restored, parent.Id, 5, ct));
        Assert.Empty(second["tasks"]!.AsArray());

        // Ids keep counting up instead of restarting at 1, so an old task id never names a new task.
        static int SeqOf(string id) => int.Parse(id.Split('_')[1], System.Globalization.CultureInfo.InvariantCulture);
        var fresh = await DelegateAsync(restored, parent.Id, "Fresh work", ct);
        Assert.True(SeqOf(fresh["task_id"]!.GetValue<string>()) > SeqOf(runningId));
    }

    [AvaloniaFact, FreshApp]
    public async Task Local_mcp_gateway_authenticates_per_session_token_and_serves_collab_tools()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-collab-mcp-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var claude = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Backend Auth", Surface = AgentSurface.Gui };
        var codexPeer = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Frontend Login", Surface = AgentSurface.Gui };
        projects.AddItem(project, claude);
        projects.AddItem(project, codexPeer, activate: false);

        var coordinator = AppHost.Get<ICollabCoordinator>();
        var server = coordinator.Server;
        Assert.True(server.Start());
        Assert.False(string.IsNullOrWhiteSpace(server.EndpointUrl));

        var token = server.IssueToken(claude.Id);
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });

        // Unauthorized call without Bearer token must be rejected with 401.
        using (var unauthReq = new HttpRequestMessage(HttpMethod.Post, server.EndpointUrl)
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", Encoding.UTF8, "application/json"),
        })
        {
            using var unauthRes = await http.SendAsync(unauthReq, ct);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthRes.StatusCode);
        }

        // tools/list returns the collaboration primitives.
        var listResp = await PostMcpAsync(http, server.EndpointUrl!, token, """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", ct);
        var toolNames = listResp["result"]!["tools"]!.AsArray().Select(n => n!["name"]!.GetValue<string>()).ToList();
        Assert.Contains("list_peers", toolNames);
        Assert.Contains("read_session", toolNames);
        Assert.Contains("delegate_task", toolNames);
        Assert.Contains("send_message", toolNames);
        Assert.Contains("reply_thread", toolNames);
        Assert.Contains("await_events", toolNames);

        // list_peers sees the sibling Codex session in the same project.
        var peersResp = await PostMcpAsync(http, server.EndpointUrl!, token, """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"list_peers","arguments":{}}}""", ct);
        var peersText = peersResp["result"]!["content"]![0]!["text"]!.GetValue<string>();
        var peersJson = JsonNode.Parse(peersText)!.AsObject();
        var activeIds = peersJson["active_sessions"]!.AsArray().Select(n => n!["session_id"]!.GetValue<string>()).ToList();
        Assert.Contains(claude.Id, activeIds);
        Assert.Contains(codexPeer.Id, activeIds);
    }

    [AvaloniaFact, FreshApp]
    public async Task Orchestrator_capabilities_is_listed_and_reports_no_strict_isolation_without_side_effects()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-collab-capabilities-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var caller = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Coordinator", Surface = AgentSurface.Gui };
        projects.AddItem(project, caller);

        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        Assert.True(coordinator.Server.Start());
        var token = coordinator.Server.IssueToken(caller.Id);
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });

        var list = await PostMcpAsync(http, coordinator.Server.EndpointUrl!, token, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", ct);
        var names = list["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToList();
        Assert.Contains("orchestrator_capabilities", names);

        var call = await PostMcpAsync(http, coordinator.Server.EndpointUrl!, token,
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"orchestrator_capabilities","arguments":{}}}""", ct);
        Assert.Null(call["result"]!["isError"]);
        var text = call["result"]!["content"]![0]!["text"]!.GetValue<string>();

        // The whole result is one boolean: the public delegate contract has no strict-isolation mode today.
        Assert.Equal("""{"strict_isolation":false}""", text);

        // The query is observational: it creates no task or thread and wakes nobody.
        Assert.Empty(coordinator.GetTasksForItem(caller.Id));
        Assert.Empty(coordinator.GetThreadsForItem(caller.Id));
    }

    [AvaloniaFact, FreshApp]
    public async Task Delegate_receipts_report_best_effort_isolation_for_spawned_reused_and_duplicate_targets()
    {
        var ct = TestContext.Current.CancellationToken;
        var (parent, _, coordinator, dir) = await SetUpParentAsync("octopus-collab-enforced-");
        HoldDelegatedGuiTurnsInFlight();

        var spawned = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["title"] = "Best effort",
            ["goal"] = "Edit the auth module.",
            ["surface"] = "gui",
        }, ct));
        Assert.False(spawned["isolation_enforced"]!.GetValue<bool>());
        Assert.Equal("shared", spawned["isolation"]!.GetValue<string>());

        var duplicate = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["title"] = "Best effort",
            ["goal"] = "Edit the auth module.",
            ["surface"] = "gui",
        }, ct));
        Assert.True(duplicate["deduplicated"]!.GetValue<bool>());
        Assert.False(duplicate["isolation_enforced"]!.GetValue<bool>());

        var projects = AppHost.Get<IProjectService>();
        var project = projects.FindProjectOf(parent.Id)!;
        var peer = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Peer Codex", Surface = AgentSurface.Gui };
        projects.AddItem(project, peer, activate: false);
        coordinator.RegisterGuiSession(new FakeGuiBridge(peer.Id, "codex", peer.Title, dir));

        var existing = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
        {
            ["target"] = peer.Id,
            ["goal"] = "Review the diff.",
            ["surface"] = "gui",
        }, ct));
        Assert.True(existing["reused_existing_session"]!.GetValue<bool>());
        Assert.False(existing["isolation_enforced"]!.GetValue<bool>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Remote_delegate_receipt_reports_best_effort_isolation()
    {
        var ct = TestContext.Current.CancellationToken;
        var (coordinator, parent, _, remote, host) = await SetUpRemoteAsync("octopus-collab-remote-enforced-");
        using var _ = coordinator;

        var receipt = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["title"] = "Remote best effort",
            ["goal"] = "Run the integration suite.",
            ["project_id"] = remote.Id,
        }, ct));

        Assert.Equal("shared", receipt["isolation"]!.GetValue<string>());
        Assert.False(receipt["isolation_enforced"]!.GetValue<bool>());
        Assert.Single(host.Created);
    }

    [AvaloniaFact, FreshApp]
    public async Task Delegating_spawns_nested_child_under_parent_in_sidebar_with_default_shared_and_override_isolation()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-collab-tree-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var settings = AppHost.Get<ISettingsStore>();
        var project = projects.AddProject(dir);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Main Claude", Surface = AgentSurface.Gui };
        projects.AddItem(project, parent);

        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        coordinator.Server.Start();
        var parentBridge = new FakeGuiBridge(parent.Id, "claude", parent.Title, dir);
        coordinator.RegisterGuiSession(parentBridge);

        // Default global isolation must be Shared.
        Assert.Equal(CollabIsolationMode.Shared, settings.Current.Agents.Collab.DefaultIsolation);

        HoldDelegatedGuiTurnsInFlight();

        // Delegate to "codex" with no isolation override -> uses default Shared & nests under parent.
        var res1 = await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject
            {
                ["target"] = "codex",
                ["title"] = "Write JWT tests",
                ["goal"] = "Add unit tests for JWT refresh token rotation.",
                ["surface"] = "gui",
            },
            ct);
        var body1 = JsonNode.Parse(res1["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
        var codexChildId = body1["session_id"]!.GetValue<string>();
        Assert.Equal("shared", body1["isolation"]!.GetValue<string>());

        // Delegate to Chinese alias "反重力" with explicit read_only override -> resolves to agy in plan mode.
        var res2 = await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject
            {
                ["target"] = "反重力",
                ["title"] = "Security Audit",
                ["goal"] = "Audit AuthController for privilege escalation.",
                ["isolation"] = "read_only",
                ["surface"] = "gui",
            },
            ct);
        var body2 = JsonNode.Parse(res2["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
        var agyChildId = body2["session_id"]!.GetValue<string>();
        Assert.Equal("agy", body2["agent_id"]!.GetValue<string>());
        Assert.Equal("read_only", body2["isolation"]!.GetValue<string>());

        var agyItem = projects.FindItem(agyChildId)!;
        Assert.Equal(parent.Id, agyItem.ParentItemId);
        Assert.Equal(PermissionModes.Plan, agyItem.Launch?.Permission);

        // Verify Scheme C sidebar nests BOTH spawned children directly under the parent row (not duplicated at root).
        Frames.Pump();
        var panel = AppHost.Get<ShellViewModel>().Panel;
        Assert.Single(panel.Items);
        var parentRow = panel.Items[0];
        Assert.Equal(parent.Id, parentRow.Id);
        Assert.True(parentRow.HasSpawnedChildren);
        Assert.Equal(2, parentRow.SpawnedChildrenCount);
        Assert.Equal([codexChildId, agyChildId], parentRow.SpawnedChildren.Select(c => c.Id).ToArray());
        Assert.Equal("ro", parentRow.SpawnedChildren[1].IsolationBadge);

        // Collapsing parent children hides sub-rows while keeping count pill intact.
        parentRow.ToggleChildrenExpandedCommand.Execute(null);
        Assert.False(parentRow.ShowSpawnedChildren);
        parentRow.ToggleChildrenExpandedCommand.Execute(null);
        Assert.True(parentRow.ShowSpawnedChildren);

        // Implicit turn completion on child automatically completes the task and wakes up the parent session!
        // Re-register our spy bridge after UI pump (or inspect the real tab's queue) so wakeup delivery is deterministic.
        coordinator.RegisterGuiSession(parentBridge);
        coordinator.NotifyTurnCompleted(codexChildId, "All 14 JWT unit tests passed.");
        await WaitUntilAsync(() => parentBridge.HasPromptContaining("All 14 JWT unit tests passed."), ct);
        Assert.True(parentBridge.HasPromptContaining("All 14 JWT unit tests passed."));
    }

    [AvaloniaFact, FreshApp]
    public void Agent_gui_shows_scheme_c_collab_ribbon_and_unified_at_mention_picker()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-collab-ui-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var claude = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Main Claude", Surface = AgentSurface.Gui };
        var codexChild = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Child Codex", Surface = AgentSurface.Gui, ParentItemId = claude.Id, CollabIsolation = "worktree" };
        var peer = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "agy", Title = "Peer Agy", Surface = AgentSurface.Gui };
        projects.AddItem(project, claude);
        projects.AddItem(project, codexChild, activate: false);
        projects.AddItem(project, peer, activate: false);

        var coordinator = AppHost.Get<ICollabCoordinator>();
        coordinator.Server.Start();

        var tabRegistry = AppHost.Get<Octopus.App.Workspace.ITabContentRegistry>();
        var control = tabRegistry.GetOrCreate(project, claude);
        var vm = Assert.IsType<Octopus.App.AgentGui.AgentGuiTabViewModel>(control.DataContext);
        Frames.Pump();

        // Collaboration nodes populate both CollabRibbonNodes and the unified bottom Activity Tray (excluding self/parent).
        Assert.True(vm.HasCollabTopology);
        Assert.Contains(vm.CollabRibbonNodes, n => n.Kind == "self" && n.Id == claude.Id);
        Assert.Contains(vm.CollabRibbonNodes, n => n.Kind == "child" && n.Id == codexChild.Id && n.Meta == "wt");
        Assert.True(vm.HasCollabTrayItems);
        Assert.True(vm.HasActivityTray);
        Assert.True(vm.IsMultiActivityTray);
        Assert.DoesNotContain(vm.CollabTrayItems, n => n.Kind == "self");
        Assert.Contains(vm.CollabTrayItems, n => n.Kind == "child" && n.Id == codexChild.Id && n.Meta == "wt");

        // Child session surfaces a back-to-parent header breadcrumb without needing a top ribbon.
        var childControl = tabRegistry.GetOrCreate(project, codexChild);
        var childVm = Assert.IsType<Octopus.App.AgentGui.AgentGuiTabViewModel>(childControl.DataContext);
        Frames.Pump();
        Assert.True(childVm.HasCollabParent);
        Assert.Equal(claude.Id, childVm.CollabParentNode?.Id);
        Assert.False(childVm.HasCollabTrayItems);

        // Unified '@' mention popup finds active peer sessions AND installed agents by Chinese alias ("反重力").
        vm.InputText = "@Peer";
        Frames.Pump();
        Assert.True(vm.IsFilePopupOpen);
        Assert.Contains(vm.FilteredFiles, m => m.IsSession && m.TargetId == peer.Id);

        // Selecting a session mention writes an inline token in place of "@Peer" and exposes the Direct Relay toggle.
        var sessionSuggestion = vm.FilteredFiles.First(m => m.IsSession && m.TargetId == peer.Id);
        vm.InsertFileMention(sessionSuggestion);
        Assert.True(vm.HasSessionMention);
        Assert.False(vm.IsFilePopupOpen);
        var peerToken = Assert.Single(vm.MentionTokens);
        Assert.Equal(peer.Id, peerToken.TargetId);
        Assert.StartsWith("@", peerToken.Text, StringComparison.Ordinal);
        Assert.Equal(peerToken.Text + " ", vm.InputText);
        Assert.DoesNotContain(vm.Attachments, c => c.Attachment.Kind == "session");

        // A second mention typed later in the same sentence is added, not swapped: several targets per prompt.
        vm.InputText += "和 @codex";
        vm.ComposerCaretIndex = vm.InputText.Length;
        Frames.Pump();
        Assert.True(vm.IsFilePopupOpen);
        vm.InsertFileMention(vm.FilteredFiles.First(m => m.IsAgent && m.TargetId == "codex"));
        Assert.Equal(2, vm.MentionTokens.Count);
        Assert.Equal($"{peerToken.Text} 和 {vm.MentionTokens[1].Text} ", vm.InputText);

        // Deleting the session token's text turns the direct relay toggle off again.
        vm.IsDirectRelayMode = true;
        vm.InputText = vm.InputText.Replace(peerToken.Text, "", StringComparison.Ordinal);
        Assert.False(vm.HasSessionMention);
        Assert.False(vm.IsDirectRelayMode);
    }

    [AvaloniaFact, FreshApp]
    public async Task User_broadcast_delivers_one_message_to_every_mentioned_session_in_one_thread()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-collab-broadcast-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var me = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Lead", Surface = AgentSurface.Gui };
        var codex = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Login", Surface = AgentSurface.Gui };
        var agy = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "agy", Title = "Docs", Surface = AgentSurface.Gui };
        projects.AddItem(project, me);
        projects.AddItem(project, codex, activate: false);
        projects.AddItem(project, agy, activate: false);

        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        coordinator.Server.Start();
        var codexBridge = new FakeGuiBridge(codex.Id, "codex", codex.Title, dir);
        var agyBridge = new FakeGuiBridge(agy.Id, "agy", agy.Title, dir);
        coordinator.RegisterGuiSession(new FakeGuiBridge(me.Id, "claude", me.Title, dir));
        coordinator.RegisterGuiSession(codexBridge);
        coordinator.RegisterGuiSession(agyBridge);

        var thread = await coordinator.SendUserBroadcastAsync(me.Id, [codex.Id, agy.Id, codex.Id], "Ship the login page together.", ct);

        Assert.NotNull(thread);
        Assert.Equal([me.Id, codex.Id, agy.Id], thread.ParticipantItemIds.ToArray());
        var toCodex = Assert.Single(codexBridge.DeliveredPrompts);
        var toAgy = Assert.Single(agyBridge.DeliveredPrompts);
        Assert.Contains("Ship the login page together.", toCodex, StringComparison.Ordinal);
        Assert.Contains("Docs", toCodex, StringComparison.Ordinal);   // Codex learns Agy was addressed too
        Assert.Contains("Login", toAgy, StringComparison.Ordinal);    // and the other way round
        Assert.True(thread.MaxHops > thread.Hops, "the fan-out must leave budget for replies");
    }

    [AvaloniaFact, FreshApp]
    public async Task Cross_session_negotiation_enforces_hop_budget_and_supports_user_interjection_and_permission_bubbling()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-collab-nego-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Agents.Collab.MaxNegotiationHops = 2);

        var project = projects.AddProject(dir);
        var claude = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Backend", Surface = AgentSurface.Gui };
        var codex = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Frontend", Surface = AgentSurface.Gui };
        projects.AddItem(project, claude);
        projects.AddItem(project, codex, activate: false);

        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        coordinator.Server.Start();
        var claudeBridge = new FakeGuiBridge(claude.Id, "claude", claude.Title, dir);
        var codexBridge = new FakeGuiBridge(codex.Id, "codex", codex.Title, dir);
        coordinator.RegisterGuiSession(claudeBridge);
        coordinator.RegisterGuiSession(codexBridge);

        // Round 1: Claude sends negotiation message to existing Codex session.
        var send1 = await coordinator.CallToolAsync(
            claude.Id,
            "send_message",
            new JsonObject
            {
                ["target_session_id"] = codex.Id,
                ["title"] = "API contract",
                ["message"] = "Should refreshToken be camelCase?",
            },
            ct);
        var s1Body = JsonNode.Parse(send1["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
        var threadId = s1Body["thread_id"]!.GetValue<string>();
        Assert.Equal(1, s1Body["round"]!.GetValue<int>());
        Assert.Single(codexBridge.DeliveredPrompts);

        // Round 2: Codex replies explicitly via reply_thread -> hits hop budget (2/2) and wakes Claude.
        var reply2 = await coordinator.CallToolAsync(
            codex.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Yes, camelCase works cleanly for web interceptors.",
                ["status"] = "continue",
            },
            ct);
        Assert.Null(reply2["isError"]);
        Assert.Single(claudeBridge.DeliveredPrompts);

        // Round 3: Exceeding hop limit is blocked by loop guard until user extends budget.
        var blocked = await coordinator.CallToolAsync(
            claude.Id,
            "send_message",
            new JsonObject
            {
                ["target_session_id"] = codex.Id,
                ["thread_id"] = threadId,
                ["message"] = "One more ping",
            },
            ct);
        Assert.True(blocked["isError"]?.GetValue<bool>());

        // User interjects and grants +4 rounds -> broadcasts to both participants and re-activates thread.
        var interjected = await coordinator.InterjectInThreadAsync(threadId, "Use camelCase and ship it.", extendBudget: true, ct);
        Assert.True(interjected);
        Assert.Equal(2, claudeBridge.DeliveredPrompts.Count);
        Assert.Equal(2, codexBridge.DeliveredPrompts.Count);
        Assert.Equal(6, coordinator.FindThread(threadId)!.MaxHops);

        // Permission bubbling: child approval surfaces on parent and resolves child callback cleanly.
        bool? approvedDecision = null;
        coordinator.ReportChildApproval(new CollabBubbledApproval(
            "apr-test",
            claude.Id,
            codex.Id,
            "codex",
            "Child Codex",
            "Bash",
            "dotnet test",
            null,
            allow => approvedDecision = allow));
        var bubbled = coordinator.GetBubbledApprovalsForParent(claude.Id);
        Assert.Single(bubbled);
        Assert.True(bubbled[0].TryRespond(allow: true));
        Assert.True(approvedDecision);
    }

    [AvaloniaFact, FreshApp]
    public void Terminal_cli_mcp_injector_plans_claude_and_codex_arguments_and_cleans_up()
    {
        var server = AppHost.Get<CollabMcpServer>();
        Assert.True(server.Start());
        var injector = AppHost.Get<CollabCliMcpInjector>();
        var catalog = AppHost.Get<IAgentCatalog>();

        // Create a dummy forwarder file so File.Exists succeeds in unit tests.
        var tmpDir = Directory.CreateTempSubdirectory("octopus-fwd-").FullName;
        var fakeForwarder = Path.Combine(tmpDir, "octopus-signal");
        File.WriteAllText(fakeForwarder, "");

        var claudeItem = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Claude CLI" };
        var claudeAttach = injector.Plan(catalog.Find("claude")!, claudeItem, fakeForwarder, "claude");
        Assert.NotNull(claudeAttach);
        Assert.Equal(3, claudeAttach!.Arguments.Count);
        Assert.Equal("--mcp-config", claudeAttach.Arguments[0]);
        Assert.Contains(claudeAttach.Arguments, a => a.StartsWith("--allowedTools=mcp__octopus-collab", StringComparison.Ordinal));
        Assert.True(File.Exists(claudeAttach.Arguments[1]));
        var writtenJson = File.ReadAllText(claudeAttach.Arguments[1]);
        Assert.Contains("octopus-collab", writtenJson, StringComparison.Ordinal);
        Assert.Contains("--mcp", writtenJson, StringComparison.Ordinal);

        var codexItem = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Codex CLI" };
        var codexAttach = injector.Plan(catalog.Find("codex")!, codexItem, fakeForwarder, "codex");
        Assert.NotNull(codexAttach);
        Assert.Contains(codexAttach!.Arguments, a => a.Contains("mcp_servers.octopus_collab.command=", StringComparison.Ordinal));
        Assert.True(codexAttach.Environment.ContainsKey(CollabMcpServer.TokenEnvVariable));

        // Cleanup removes temporary Claude MCP config file and revokes session token.
        var cfgPath = claudeAttach.Arguments[1];
        injector.CleanupItem(claudeItem.Id);
        Assert.False(File.Exists(cfgPath));
    }

    [AvaloniaFact, FreshApp]
    public void Global_agent_settings_expose_default_isolation_and_persist_changes()
    {
        var settings = AppHost.Get<ISettingsStore>();
        using var vm = AppHost.Get<AgentsSettingsViewModel>();

        Assert.True(vm.CollabEnabled);
        Assert.Equal(nameof(CollabIsolationMode.Shared), vm.CollabDefaultIsolationKey);
        Assert.True(vm.CollabEnableTerminalBridge);

        vm.CollabDefaultIsolationKey = nameof(CollabIsolationMode.Worktree);
        Assert.Equal(CollabIsolationMode.Worktree, settings.Current.Agents.Collab.DefaultIsolation);

        vm.CollabMaxHopsKey = "10";
        Assert.Equal(10, settings.Current.Agents.Collab.MaxNegotiationHops);
    }

    [AvaloniaFact, FreshApp]
    public async Task Await_events_suppresses_duplicate_wakeup_and_refuses_a_closed_turn_repeat()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-collab-dedup-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "agy", Title = "Calculate 1+1", Surface = AgentSurface.Gui };
        projects.AddItem(project, parent);

        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        coordinator.Server.Start();
        var parentBridge = new FakeGuiBridge(parent.Id, "agy", parent.Title, dir);
        coordinator.RegisterGuiSession(parentBridge);

        // 1. Parent delegates task and immediately blocks in await_events.
        HoldDelegatedGuiTurnsInFlight();
        var delegateRes = await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject
            {
                ["target"] = "claude",
                ["title"] = "计算 1+1",
                ["goal"] = "计算 1+1=? 并直接回复结果。",
                ["surface"] = "gui",
            },
            ct);
        var delegateBody = JsonNode.Parse(delegateRes["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
        var childId = delegateBody["session_id"]!.GetValue<string>();
        var threadId = delegateBody["thread_id"]!.GetValue<string>();

        coordinator.RegisterGuiSession(parentBridge);
        var awaitTask = coordinator.CallToolAsync(
            parent.Id,
            "await_events",
            new JsonObject
            {
                ["ids"] = new JsonArray(threadId),
                ["timeout_seconds"] = 10,
            },
            ct);

        // Give await_events a moment to register its waiter before the child replies.
        await Task.Delay(30, ct);

        var replyRes = await coordinator.CallToolAsync(
            childId,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "1 + 1 = 2",
                ["status"] = "agreed",
            },
            ct);
        Assert.Null(replyRes["isError"]);

        var awaitRes = await awaitTask;
        var awaitBody = JsonNode.Parse(awaitRes["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
        Assert.Equal("agreed", awaitBody["threads"]![0]!["status"]!.GetValue<string>());
        Assert.Equal("1 + 1 = 2", awaitBody["threads"]![0]!["latest_message"]!.GetValue<string>());

        // Because await_events delivered the reply inline, no duplicate wakeup envelope was injected into parent,
        // and no unnecessary broad thread-wide cancellation ran when nothing was queued.
        Assert.Empty(parentBridge.DeliveredPrompts);
        Assert.Empty(parentBridge.CancelledLookups);

        // 2. A typed repeat after that turn closed is refused without appending or waking anyone.
        var threadBefore = coordinator.FindThread(threadId)!;
        var messagesBefore = threadBefore.Messages.Count;
        var hopsBefore = threadBefore.Hops;
        var queuedReplyRes = await coordinator.CallToolAsync(
            childId,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "follow-up detail",
                ["status"] = "agreed",
            },
            ct);
        Assert.True(queuedReplyRes["isError"]?.GetValue<bool>());
        Assert.Empty(parentBridge.DeliveredPrompts);
        Assert.Empty(parentBridge.CancelledLookups);
        var threadAfter = coordinator.FindThread(threadId)!;
        Assert.Equal(messagesBefore, threadAfter.Messages.Count);
        Assert.Equal(hopsBefore, threadAfter.Hops);
    }

    [AvaloniaFact, FreshApp]
    public async Task Initial_collab_prompt_dispatches_after_off_ui_connect_without_sticking_in_input_box()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-collab-init-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);

        var fakeFactory = (FakeAcpSessionFactory)AppHost.Get<Octopus.Acp.Process.IAcpSessionFactory>();
        FakeAcpSession? created = null;
        var promptReceived = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        fakeFactory.ConfigureNext = s =>
        {
            created = s;
            // Force ApplyInitialLaunchPreferencesAsync to yield onto a thread-pool thread,
            // reproducing the real-world ConfigureAwait(false) race before initial prompt dispatch.
            s.Models = new Octopus.Acp.Protocol.AcpSessionModelState
            {
                CurrentModelId = "default-model",
                AvailableModels =
                [
                    new Octopus.Acp.Protocol.AcpModelInfo { ModelId = "default-model", Name = "Default" },
                    new Octopus.Acp.Protocol.AcpModelInfo { ModelId = "sonnet", Name = "Sonnet" },
                ],
            };
            s.SetModelHandler = async (_, _, token) => await Task.Run(() => Task.Delay(15, token), token).ConfigureAwait(false);
            s.PromptHandler = (_, text, _, _) =>
            {
                promptReceived.TrySetResult(text);
                return Task.FromResult(new Octopus.Acp.Protocol.AcpPromptResult { StopReason = "end_turn" });
            };
        };

        var collabPrompt = "[Octopus Collab Task #task_1_8a24 · Thread #t_2_a0e3 · Delegated by @Antigravity CLI · Calculate 1+1]\n"
            + "计算 1+1=? 并直接回复结果。\n\n"
            + "When finished (or if you need clarification from the delegating agent), either call `reply_thread(thread_id=\"t_2_a0e3\", message=..., status=\"agreed\"|\"continue\")` or simply conclude with a concise summary — Octopus will automatically report your final response back.";

        var child = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "计算 1+1",
            Surface = AgentSurface.Gui,
            Launch = new AgentLaunchOptions
            {
                Model = "sonnet",
                Prompt = collabPrompt,
            },
        };
        projects.AddItem(project, child);

        var tabRegistry = AppHost.Get<Octopus.App.Workspace.ITabContentRegistry>();
        var control = tabRegistry.GetOrCreate(project, child);
        var vm = Assert.IsType<Octopus.App.AgentGui.AgentGuiTabViewModel>(control.DataContext);

        await vm.ConnectAsync();
        Frames.Pump();

        var sent = await promptReceived.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(collabPrompt, sent);
        Assert.NotNull(created);
        Assert.Single(created!.SentPrompts);
        Assert.Equal("", vm.InputText);
        // Delegated child keeps its clean title rather than overwriting it with "[Octopus Collab Task ...".
        Assert.Equal("计算 1+1", child.Title);

        // Timeline renders the injected collab task as a distinct collab strip, not a regular user bubble.
        var userTurn = Assert.IsType<Octopus.App.AgentGui.UserTurnItem>(vm.Timeline[0]);
        Assert.True(userTurn.IsCollabMessage);
        Assert.False(userTurn.IsRegularUserMessage);
        Assert.False(userTurn.CanReuse);
        Assert.StartsWith("Collab Task #task_1_8a24", userTurn.CollabHeader, StringComparison.Ordinal);
        Assert.Equal("计算 1+1=? 并直接回复结果。", userTurn.DisplayText);
    }

    [AvaloniaFact, FreshApp]
    public void User_turn_item_parses_collab_reply_and_leaves_regular_user_messages_untouched()
    {
        var regular = new Octopus.App.AgentGui.UserTurnItem("计算一下1+1=?", onReuse: _ => { });
        Assert.False(regular.IsCollabMessage);
        Assert.True(regular.IsRegularUserMessage);
        Assert.True(regular.CanReuse);
        Assert.Equal("计算一下1+1=?", regular.DisplayText);

        var wakeup = "[Octopus Collab Reply · From @Claude Code · 1+1 计算 · Thread #t_2_a0e3 (计算 1+1) · Round 2/6 · Status: agreed]\n"
            + "1 + 1 = 2\n\n"
            + "(The other session marked this thread as agreed/completed; summarize or integrate the result for the user unless further work is needed.)";
        var collab = new Octopus.App.AgentGui.UserTurnItem(wakeup, onReuse: _ => { });
        Assert.True(collab.IsCollabMessage);
        Assert.False(collab.IsRegularUserMessage);
        Assert.False(collab.CanReuse);
        Assert.StartsWith("Collab Reply · From @Claude Code", collab.CollabHeader, StringComparison.Ordinal);
        Assert.Equal("1 + 1 = 2", collab.DisplayText);
    }

    private static async Task<JsonObject> PostMcpAsync(HttpClient http, string url, string token, string json, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var res = await http.SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
        var body = await res.Content.ReadAsStringAsync(ct);
        return JsonNode.Parse(body)!.AsObject();
    }
}
