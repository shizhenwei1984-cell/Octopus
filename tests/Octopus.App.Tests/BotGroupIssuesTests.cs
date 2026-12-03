using System.Collections.Specialized;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.Bots;
using Octopus.App.Bots.Groups;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class BotGroupIssuesTests : IDisposable
{
    private readonly string _tempRoot = Directory.CreateTempSubdirectory("octopus-bot-group-issues-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempRoot, true);
        }
        catch (IOException)
        {
        }
    }

    // ---- Issue #43: Copyable messages & error text ----

    [AvaloniaFact]
    public async Task Issue43_OwnerMessagesAndBotTurnsExposeCopyableTextAndErrorFallback()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = CreateHarness();
        var botA = harness.CreateBot("Sage");
        var botB = harness.CreateBot("Atlas");
        var group = harness.Groups.CreateGroup(new CreateBotGroupRequest(
            "Copy Team",
            [botA.Id, botB.Id],
            new BotGroupReplyMode { Kind = BotGroupReplyModeKind.All }));

        var sent = await harness.Groups.SendMessageAsync(group.Id, group.Revision, "Please review PR #43", cancellationToken: ct);
        Assert.Equal(2, harness.Deliveries.Count);

        var dA = harness.Deliveries.Single(d => d.BotId == botA.Id);
        var dB = harness.Deliveries.Single(d => d.BotId == botB.Id);

        await harness.Groups.HandleTurnSettledAsync(dA.ChatId, dA.OperationId, "## Review\nLooks good!", cancelled: false, error: null);
        await harness.Groups.HandleTurnSettledAsync(dB.ChatId, dB.OperationId, null, cancelled: false, error: "Connection timed out");

        using var vm = harness.CreateRoomViewModel();
        Dispatcher.UIThread.RunJobs();
        var msgVm = Assert.Single(vm.Messages);

        // Owner message exposes full text for copy button & selection.
        Assert.True(msgVm.CanCopy);
        Assert.Equal("Please review PR #43", msgVm.CopyableText);
        Assert.Equal(sent.Id, msgVm.MessageId);

        // Completed bot turn exposes its markdown body as CopyableText.
        var turnA = Assert.Single(msgVm.Turns, t => t.BotId == botA.Id);
        Assert.True(turnA.CanCopy);
        Assert.True(turnA.HasBody);
        Assert.Equal("## Review\nLooks good!", turnA.CopyableText);

        // Failed bot turn with empty body falls back to ErrorText for CopyableText.
        var turnB = Assert.Single(msgVm.Turns, t => t.BotId == botB.Id);
        Assert.True(turnB.CanCopy);
        Assert.False(turnB.HasBody);
        Assert.True(turnB.HasError);
        Assert.Equal("Connection timed out", turnB.CopyableText);
    }

    // ---- Issue #44: Work mode / permission mode setting, persistence & auto-approval ----

    [Fact]
    public void Issue44_PermissionModeNormalizationAndJsonRoundTripAreAotSafe()
    {
        Assert.Equal(BotGroupPermissionModes.Auto, BotGroupPermissionModes.Normalize("auto"));
        Assert.Equal(BotGroupPermissionModes.Auto, BotGroupPermissionModes.Normalize("FULL"));
        Assert.Equal(BotGroupPermissionModes.Auto, BotGroupPermissionModes.Normalize("bypass"));
        Assert.Equal(BotGroupPermissionModes.AcceptEdits, BotGroupPermissionModes.Normalize("acceptEdits"));
        Assert.Equal(BotGroupPermissionModes.Ask, BotGroupPermissionModes.Normalize("ask"));
        Assert.Equal(BotGroupPermissionModes.ReadOnly, BotGroupPermissionModes.Normalize("plan"));
        Assert.Null(BotGroupPermissionModes.Normalize("default"));
        Assert.Null(BotGroupPermissionModes.Normalize(null));

        Assert.Equal(PermissionModes.Full, BotGroupPermissionModes.ToAgentPermissionMode(BotGroupPermissionModes.Auto));
        Assert.Equal(PermissionModes.AcceptEdits, BotGroupPermissionModes.ToAgentPermissionMode(BotGroupPermissionModes.AcceptEdits));
        Assert.Equal(PermissionModes.Default, BotGroupPermissionModes.ToAgentPermissionMode(BotGroupPermissionModes.Ask));
        Assert.Equal(PermissionModes.Plan, BotGroupPermissionModes.ToAgentPermissionMode(BotGroupPermissionModes.ReadOnly));
        Assert.Equal(PermissionModes.Plan, BotGroupPermissionModes.ToAgentPermissionMode(null, "read_only"));

        var doc = new BotGroupsDocument
        {
            Groups =
            [
                new BotGroupDefinition
                {
                    Id = "g1",
                    Name = "Ops",
                    PermissionMode = BotGroupPermissionModes.Auto,
                },
            ],
        };

        var json = JsonSerializer.Serialize(doc, OctopusJsonContext.FileTypeInfo<BotGroupsDocument>());
        var roundTripped = JsonSerializer.Deserialize(json, OctopusJsonContext.FileTypeInfo<BotGroupsDocument>());
        Assert.NotNull(roundTripped);
        Assert.Equal(BotGroupPermissionModes.Auto, Assert.Single(roundTripped!.Groups).PermissionMode);
    }

    [AvaloniaFact]
    public async Task Issue44_SetPermissionModePersistsPropagatesToMembersAndAutoApprovesSafeRequests()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = CreateHarness();
        var botA = harness.CreateBot("Sage");
        var botB = harness.CreateBot("Atlas");
        var group = harness.Groups.CreateGroup(new CreateBotGroupRequest("Deploy Team", [botA.Id, botB.Id]));
        var thread = await harness.Groups.CreateThreadAsync(group.Id, ct);

        // Start in "ask" mode: approvals must dock and wait for the owner.
        var askGroup = await harness.Groups.SetPermissionModeAsync(group.Id, BotGroupPermissionModes.Ask, ct);
        Assert.Equal(BotGroupPermissionModes.Ask, askGroup.PermissionMode);
        Assert.True(harness.AppliedPermissions.Count >= 4); // 2 main members + 2 thread members
        Assert.All(harness.AppliedPermissions, p => Assert.Equal(PermissionModes.Default, p.AgentPermissionMode));

        // Verify backing ProjectItem launch permissions were updated for both main room and thread chats.
        foreach (var member in askGroup.Members.Concat(thread.Members))
        {
            var backing = harness.Bots.GetGroupMemberBackingItem(member.BotId, member.ChatId);
            Assert.NotNull(backing);
            Assert.Equal(PermissionModes.Default, backing!.Launch?.Permission);
        }

        string? safeApprovedOption = null;
        string? warningApprovedOption = null;
        IReadOnlyList<AcpPermissionOption> options =
        [
            new() { OptionId = "opt-allow", Name = "Allow once", Kind = "allow_once" },
            new() { OptionId = "opt-reject", Name = "Reject", Kind = "reject_once" },
        ];

        var safePending = new BotGroupPendingApproval(
            "ap-safe",
            group.Id,
            null,
            botA.Id,
            botA.Name,
            botA.Color,
            askGroup.Members.Single(m => m.BotId == botA.Id).ChatId,
            "Edit Program.cs",
            "Modify lines 10-20",
            warningMessage: null,
            options,
            opt => { safeApprovedOption = opt; return true; });

        var warningPending = new BotGroupPendingApproval(
            "ap-warn",
            group.Id,
            null,
            botB.Id,
            botB.Name,
            botB.Color,
            askGroup.Members.Single(m => m.BotId == botB.Id).ChatId,
            "Run destructive command",
            "rm -rf /tmp/foo",
            warningMessage: "Requires explicit confirmation",
            options,
            opt => { warningApprovedOption = opt; return true; });

        Assert.True(harness.Groups.RegisterPendingApproval(safePending));
        Assert.True(harness.Groups.RegisterPendingApproval(warningPending));
        Assert.Equal(2, harness.Groups.GetPendingApprovals(group.Id).Count);

        // Switch group to Auto-approve: propagates Full permission, retroactively approves safe pending request,
        // and keeps security-warning requests docked for manual confirmation.
        harness.AppliedPermissions.Clear();
        var autoGroup = await harness.Groups.SetPermissionModeAsync(group.Id, BotGroupPermissionModes.Auto, ct);
        Assert.Equal(BotGroupPermissionModes.Auto, autoGroup.PermissionMode);
        Assert.All(harness.AppliedPermissions, p => Assert.Equal(PermissionModes.Full, p.AgentPermissionMode));
        Assert.Equal("opt-allow", safeApprovedOption);
        Assert.Null(warningApprovedOption);
        var remaining = Assert.Single(harness.Groups.GetPendingApprovals(group.Id));
        Assert.Equal("ap-warn", remaining.ApprovalId);

        // Subsequent safe approvals in Auto mode are auto-approved immediately without docking.
        string? nextAutoOption = null;
        var nextSafe = new BotGroupPendingApproval(
            "ap-safe-2",
            group.Id,
            null,
            botA.Id,
            botA.Name,
            botA.Color,
            autoGroup.Members.Single(m => m.BotId == botA.Id).ChatId,
            "Write test file",
            "tests/FooTests.cs",
            warningMessage: null,
            options,
            opt => { nextAutoOption = opt; return true; });

        Assert.False(harness.Groups.RegisterPendingApproval(nextSafe));
        Assert.Equal("opt-allow", nextAutoOption);

        // Delivering a new turn in Auto mode also propagates Full permission before delivery.
        harness.AppliedPermissions.Clear();
        await harness.Groups.SendMessageAsync(group.Id, autoGroup.Revision, "@Sage run tests", cancellationToken: ct);
        Assert.Contains(harness.AppliedPermissions, p => p.BotId == botA.Id && p.AgentPermissionMode == PermissionModes.Full);

        // ViewModel picker reflects persisted mode and can switch mode via choice command.
        using var vm = harness.CreateRoomViewModel();
        Dispatcher.UIThread.RunJobs();
        Assert.True(vm.IsAutoApproveMode);
        Assert.Equal(5, vm.PermissionModeChoices.Count);
        var readOnlyChoice = Assert.Single(vm.PermissionModeChoices, c => c.Mode == BotGroupPermissionModes.ReadOnly);
        await readOnlyChoice.SelectCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(BotGroupPermissionModes.ReadOnly, harness.Groups.FindGroup(group.Id)!.PermissionMode);
        Assert.True(vm.IsReadOnlyMode);
    }

    // ---- Issue #52: Throttled streaming coalescing, in-place mutation & plain-text threshold ----

    [AvaloniaFact]
    public async Task Issue52_StreamingUpdatesCoalesceInPlaceWithoutRebuildingMessagesAndSwitchToPlainTextAboveThreshold()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = CreateHarness();
        var botA = harness.CreateBot("Sage");
        var group = harness.Groups.CreateGroup(new CreateBotGroupRequest("Perf Room", [botA.Id]));

        using var vm = harness.CreateRoomViewModel();
        // Use a long throttle interval so rapid synchronous bursts stay buffered until explicit flush.
        vm.StreamingThrottleInterval = TimeSpan.FromSeconds(10);

        await harness.Groups.SendMessageAsync(group.Id, group.Revision, "@Sage generate a long report", cancellationToken: ct);
        Dispatcher.UIThread.RunJobs();
        var delivery = Assert.Single(harness.Deliveries);

        var initialMsg = Assert.Single(vm.Messages);
        var initialTurn = Assert.Single(initialMsg.Turns);
        Assert.True(initialTurn.IsRunning);

        var resetCount = 0;
        vm.Messages.CollectionChanged += (_, args) =>
        {
            if (args.Action == NotifyCollectionChangedAction.Reset) resetCount++;
        };

        var bodyChanges = 0;
        var renderedMarkdownChanges = 0;
        initialTurn.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(BotGroupTurnItemViewModel.BodyMarkdown)) bodyChanges++;
            if (args.PropertyName == nameof(BotGroupTurnItemViewModel.RenderedMarkdown)) renderedMarkdownChanges++;
        };

        // Emit 50 rapid streaming deltas crossing the 2KB plain-text streaming threshold.
        var accumulated = "";
        for (var i = 1; i <= 50; i++)
        {
            accumulated += $"Line {i}: " + new string('x', 60) + "\n";
            harness.Groups.PublishStreamingPreview(group.Id, null, delivery.OperationId, accumulated);
        }

        // Before flush, nothing spammed the UI thread yet.
        Assert.Equal(0, bodyChanges);

        // Flush once -> all 50 deltas coalesced into 1 update!
        vm.FlushPendingStreamingUpdates();
        Assert.Equal(1, bodyChanges);
        Assert.Equal(0, resetCount);
        Assert.Same(initialMsg, Assert.Single(vm.Messages));
        Assert.Same(initialTurn, Assert.Single(initialMsg.Turns));

        // Above 2KB while running: switches to fast plain-text rendering and suppresses Markdown reparsing.
        Assert.True(accumulated.Length > BotGroupTurnItemViewModel.PlainStreamingThresholdChars);
        Assert.True(initialTurn.UsePlainStreamingBody);
        Assert.False(initialTurn.UseMarkdownBody);
        Assert.Equal("", initialTurn.RenderedMarkdown);
        Assert.Equal(accumulated, initialTurn.StreamingPlainText);
        Assert.Equal(accumulated, initialTurn.CopyableText);
        Assert.Equal(0, renderedMarkdownChanges);

        // Additional long streaming updates must NOT notify RenderedMarkdown at all.
        var moreText = accumulated + new string('y', 1000);
        harness.Groups.PublishStreamingPreview(group.Id, null, delivery.OperationId, moreText);
        vm.FlushPendingStreamingUpdates();
        Assert.Equal(0, renderedMarkdownChanges);
        Assert.Equal(moreText, initialTurn.StreamingPlainText);

        // Settling the turn updates the existing VM in-place (no Messages reset!) and switches back to Markdown once.
        var finalReply = "# Final Report\n\n" + moreText;
        await harness.Groups.HandleTurnSettledAsync(delivery.ChatId, delivery.OperationId, finalReply, cancelled: false, error: null);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(0, resetCount);
        Assert.Same(initialMsg, Assert.Single(vm.Messages));
        Assert.Same(initialTurn, Assert.Single(initialMsg.Turns));
        Assert.True(initialTurn.IsCompleted);
        Assert.False(initialTurn.UsePlainStreamingBody);
        Assert.True(initialTurn.UseMarkdownBody);
        Assert.Equal(finalReply, initialTurn.RenderedMarkdown);
        Assert.Equal("", initialTurn.StreamingPlainText);
        Assert.Equal(1, renderedMarkdownChanges);
    }

    // ---- Issue #51: Team modified/created files overview ----

    [AvaloniaFact]
    public async Task Issue51_AggregatesImpactedFilesAcrossBotsIsolatesThreadsAndPopulatesViewModel()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = CreateHarness();
        var botA = harness.CreateBot("Sage");
        var botB = harness.CreateBot("Atlas");
        var group = harness.Groups.CreateGroup(new CreateBotGroupRequest(
            "Feature Squad",
            [botA.Id, botB.Id],
            new BotGroupReplyMode { Kind = BotGroupReplyModeKind.All }));

        await harness.Groups.SendMessageAsync(group.Id, group.Revision, "Implement feature X", cancellationToken: ct);
        Assert.Equal(2, harness.Deliveries.Count);
        var dA = harness.Deliveries.Single(d => d.BotId == botA.Id);
        var dB = harness.Deliveries.Single(d => d.BotId == botB.Id);

        await harness.Groups.HandleTurnSettledAsync(
            dA.ChatId,
            dA.OperationId,
            "Created service and updated models.",
            cancelled: false,
            error: null,
            impactedFiles:
            [
                new BotGroupFileChange { Path = "src/App/FeatureService.cs", Kind = "create", AddedLines = 120, RemovedLines = 0 },
                new BotGroupFileChange { Path = "src/Core/Models.cs", Kind = "edit", AddedLines = 15, RemovedLines = 3 },
            ]);

        await harness.Groups.HandleTurnSettledAsync(
            dB.ChatId,
            dB.OperationId,
            "Added tests and refined models.",
            cancelled: false,
            error: null,
            impactedFiles:
            [
                new BotGroupFileChange { Path = "src/Core/Models.cs", Kind = "edit", AddedLines = 8, RemovedLines = 2 },
                new BotGroupFileChange { Path = "tests/FeatureServiceTests.cs", Kind = "create", AddedLines = 64, RemovedLines = 0 },
            ]);

        // Also create a separate thread with its own file change to verify thread isolation.
        var thread = await harness.Groups.CreateThreadAsync(group.Id, ct);
        var currentRev = harness.Groups.FindGroup(group.Id)!.Revision;
        await harness.Groups.SendMessageAsync(group.Id, currentRev, "@Sage update README", threadId: thread.Id, cancellationToken: ct);
        var threadDelivery = harness.Deliveries.Last();
        await harness.Groups.HandleTurnSettledAsync(
            threadDelivery.ChatId,
            threadDelivery.OperationId,
            "Updated README.",
            cancelled: false,
            error: null,
            impactedFiles:
            [
                new BotGroupFileChange { Path = "README.md", Kind = "edit", AddedLines = 4, RemovedLines = 1 },
            ]);

        // Main room has 3 unique files (overlapping Models.cs merged with accumulated line stats).
        var mainFiles = harness.Groups.GetImpactedFiles(group.Id, threadId: null);
        Assert.Equal(3, mainFiles.Count);
        var modelsFile = Assert.Single(mainFiles, f => f.Path == "src/Core/Models.cs");
        Assert.Equal(23, modelsFile.AddedLines);
        Assert.Equal(5, modelsFile.RemovedLines);
        Assert.Equal("Atlas", modelsFile.BotName);
        Assert.Contains(mainFiles, f => f.Path == "src/App/FeatureService.cs" && f.Kind == "create" && f.BotName == "Sage");
        Assert.Contains(mainFiles, f => f.Path == "tests/FeatureServiceTests.cs" && f.Kind == "create" && f.BotName == "Atlas");

        // Thread only has README.md.
        var threadFiles = harness.Groups.GetImpactedFiles(group.Id, threadId: thread.Id);
        var readme = Assert.Single(threadFiles);
        Assert.Equal("README.md", readme.Path);

        // Verify persisted room JSON round-trip via NativeAOT source-gen context.
        var roomDoc = harness.GroupStore.ReadRoom(group.Id);
        var roomJson = JsonSerializer.Serialize(roomDoc, OctopusJsonContext.FileTypeInfo<BotGroupRoomDocument>());
        var deserializedRoom = JsonSerializer.Deserialize(roomJson, OctopusJsonContext.FileTypeInfo<BotGroupRoomDocument>());
        Assert.NotNull(deserializedRoom);
        Assert.Contains(deserializedRoom!.Messages.SelectMany(m => m.Turns), t => t.ImpactedFiles is { Count: 2 });

        // Select main room and verify ViewModel binds ImpactedFiles cleanly.
        harness.Groups.SelectGroup(group.Id, threadId: null);
        using var vm = harness.CreateRoomViewModel();
        Assert.True(vm.HasImpactedFiles);
        Assert.Equal(3, vm.ImpactedFileCount);
        Assert.Equal(3, vm.ImpactedFiles.Count);
        Assert.Contains("3", vm.ImpactedFilesSummaryText);
        var vmModels = Assert.Single(vm.ImpactedFiles, f => f.Path == "src/Core/Models.cs");
        Assert.Equal("Models.cs", vmModels.FileName);
        Assert.Equal("src/Core", vmModels.DirectoryHint);
        Assert.Equal("+23", vmModels.AddedText);
        Assert.Equal("-5", vmModels.RemovedText);
    }

    [AvaloniaFact]
    public async Task Member_activity_and_impacted_files_follow_every_change_of_the_room()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = CreateHarness();
        var botA = harness.CreateBot("Sage");
        var botB = harness.CreateBot("Atlas");
        var group = harness.Groups.CreateGroup(new CreateBotGroupRequest(
            "Pair",
            [botA.Id, botB.Id],
            new BotGroupReplyMode { Kind = BotGroupReplyModeKind.All }));

        await harness.Groups.SendMessageAsync(group.Id, group.Revision, "Split the work", cancellationToken: ct);
        var dA = harness.Deliveries.Single(d => d.BotId == botA.Id);
        var dB = harness.Deliveries.Single(d => d.BotId == botB.Id);
        Assert.True(harness.Groups.IsGroupWorking(group.Id));
        Assert.True(harness.Groups.GetMemberLiveActivity(group.Id, null, botA.Id)!.IsRunning);
        Assert.True(harness.Groups.GetMemberLiveActivity(group.Id, null, botB.Id)!.IsRunning);
        Assert.Empty(harness.Groups.GetImpactedFiles(group.Id));

        await harness.Groups.HandleTurnSettledAsync(dA.ChatId, dA.OperationId, "Done.", cancelled: false, error: null,
            impactedFiles: [new BotGroupFileChange { Path = "src/A.cs", Kind = "create", AddedLines = 10 }]);
        Assert.False(harness.Groups.GetMemberLiveActivity(group.Id, null, botA.Id)!.IsRunning);
        Assert.True(harness.Groups.GetMemberLiveActivity(group.Id, null, botB.Id)!.IsRunning);
        var created = Assert.Single(harness.Groups.GetImpactedFiles(group.Id));
        Assert.Equal(("src/A.cs", "Sage", 10), (created.Path, created.BotName, created.AddedLines));

        // A bot renamed later is shown under its new name, though the transcript did not change.
        harness.Bots.RenameBot(botA.Id, "Sage II");
        Assert.Equal("Sage II", Assert.Single(harness.Groups.GetImpactedFiles(group.Id)).BotName);

        await harness.Groups.HandleTurnSettledAsync(dB.ChatId, dB.OperationId, "Done too.", cancelled: false, error: null,
            impactedFiles: [new BotGroupFileChange { Path = "src/A.cs", Kind = "edit", AddedLines = 2, RemovedLines = 1 }]);
        Assert.False(harness.Groups.IsGroupWorking(group.Id));
        Assert.False(harness.Groups.GetMemberLiveActivity(group.Id, null, botB.Id)!.IsRunning);
        var edited = Assert.Single(harness.Groups.GetImpactedFiles(group.Id));
        Assert.Equal(("Atlas", "edit", 12, 1), (edited.BotName, edited.Kind, edited.AddedLines, edited.RemovedLines));
    }

    // ---- Issue #65: Stop All stops every thread, clears spinner/approvals, and cancels in-flight turns ----

    [AvaloniaFact]
    public async Task Issue65_StopAllCommand_StopsAllThreadsClearsSpinnerApprovalsAndBlocksLateHandoffs()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = CreateHarness();
        var botA = harness.CreateBot("运维工程师");
        var botB = harness.CreateBot("测试工程师");
        var group = harness.Groups.CreateGroup(new CreateBotGroupRequest(
            "项目开发群",
            [botA.Id, botB.Id],
            new BotGroupReplyMode { Kind = BotGroupReplyModeKind.All }));

        var thread = await harness.Groups.CreateThreadAsync(group.Id, ct);
        var rev = harness.Groups.FindGroup(group.Id)!.Revision;

        // Main room turn finishes, while the secondary thread still has active turns + a pending approval.
        await harness.Groups.SendMessageAsync(group.Id, rev, "主房间核查", threadId: null, cancellationToken: ct);
        foreach (var d in harness.Deliveries.ToList())
        {
            await harness.Groups.HandleTurnSettledAsync(d.ChatId, d.OperationId, "主房间已完成", cancelled: false, error: null);
        }

        await harness.Groups.SendMessageAsync(group.Id, rev, "子话题排查", threadId: thread.Id, cancellationToken: ct);
        var threadDeliveries = harness.Deliveries.Skip(2).ToList();
        Assert.Equal(2, threadDeliveries.Count);

        var approvalResponse = (string?)"unanswered";
        var threadMemberA = harness.Groups.FindGroup(group.Id)!.GetRoomMembers(thread.Id).Single(m => m.BotId == botA.Id);
        harness.Groups.RegisterPendingApproval(new BotGroupPendingApproval(
            "ap-thread-stop",
            group.Id,
            thread.Id,
            botA.Id,
            botA.Name,
            botA.Color,
            threadMemberA.ChatId,
            "Run command",
            "echo test",
            warningMessage: null,
            [new AcpPermissionOption { OptionId = "allow", Name = "Allow", Kind = "allow_once" }],
            opt => { approvalResponse = opt; return true; }));

        // User is viewing the main room: header spinner is spinning because the thread is still working.
        harness.Groups.SelectGroup(group.Id, threadId: null);
        using var vm = harness.CreateRoomViewModel();
        Dispatcher.UIThread.RunJobs();
        Assert.True(vm.IsWorking);
        Assert.True(harness.Groups.IsGroupWorking(group.Id));

        // Clicking Stop All must stop BOTH main room and threads, clear approvals, and stop the spinner.
        await vm.StopAllCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Assert.False(harness.Groups.IsGroupWorking(group.Id));
        Assert.False(vm.IsWorking);
        Assert.Empty(harness.Groups.GetPendingApprovals(group.Id));
        Assert.Null(approvalResponse);

        var room = harness.GroupStore.ReadRoom(group.Id);
        Assert.DoesNotContain(
            room.Messages.SelectMany(m => m.Turns),
            t => t.Status is BotGroupTurnStatus.Queued or BotGroupTurnStatus.Running);
        Assert.Contains(harness.Stopped, s => s.ChatId == threadMemberA.ChatId);
    }

    // ---- Issue #66: Clickable bot @mention handoff pill reveals the exact @ content ----

    [AvaloniaFact]
    public async Task Issue66_HandoffPill_PersistsResolvesLegacyAndTogglesExpandedContent()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = CreateHarness();
        var botA = harness.CreateBot("全能支持工程师");
        var botB = harness.CreateBot("总调度主控");
        var group = harness.Groups.CreateGroup(new CreateBotGroupRequest(
            "项目开发群",
            [botA.Id, botB.Id],
            new BotGroupReplyMode { Kind = BotGroupReplyModeKind.Mentions }));

        await harness.Groups.SendMessageAsync(group.Id, group.Revision, "@全能支持工程师 请检查最新接口", cancellationToken: ct);
        var dA = Assert.Single(harness.Deliveries);
        const string replyWithMention = "已核对完差异。\n\n@总调度主控 请优先处理旧书风格配置被重写的问题，并安排回归验收。";
        await harness.Groups.HandleTurnSettledAsync(dA.ChatId, dA.OperationId, replyWithMention, cancelled: false, error: null);

        // Verify persisted handoff message includes HandoffContent & round-trips through NativeAOT JSON context.
        var roomDoc = harness.GroupStore.ReadRoom(group.Id);
        var handoffMsg = Assert.Single(roomDoc.Messages, m => m.IsMentionHandoff);
        Assert.Equal(dA.OperationId, handoffMsg.HandoffSourceOperationId);
        Assert.Contains("@总调度主控 请优先处理旧书风格配置被重写的问题", handoffMsg.HandoffContent);

        var json = JsonSerializer.Serialize(roomDoc, OctopusJsonContext.FileTypeInfo<BotGroupRoomDocument>());
        var roundTripped = JsonSerializer.Deserialize(json, OctopusJsonContext.FileTypeInfo<BotGroupRoomDocument>());
        var persistedHandoff = Assert.Single(roundTripped!.Messages, m => m.IsMentionHandoff);
        Assert.Equal(handoffMsg.HandoffContent, persistedHandoff.HandoffContent);

        // ViewModel renders the handoff pill as expandable and highlights the @mention inside its content.
        using var vm = harness.CreateRoomViewModel();
        Dispatcher.UIThread.RunJobs();
        var handoffVm = Assert.Single(vm.Messages, m => m.IsHandoffLine);
        Assert.True(handoffVm.HasHandoffContent);
        Assert.False(handoffVm.IsHandoffExpanded);
        Assert.Contains("旧书风格配置被重写", handoffVm.HandoffContent);
        Assert.Contains(handoffVm.HandoffContentSegments, s => s.IsMention && s.Text == "@总调度主控");

        handoffVm.ToggleHandoffExpandedCommand.Execute(null);
        Assert.True(handoffVm.IsHandoffExpanded);
        handoffVm.ToggleHandoffExpandedCommand.Execute(null);
        Assert.False(handoffVm.IsHandoffExpanded);

        // Legacy persisted handoff messages without HandoffContent still resolve content from the source turn's Reply.
        var legacyMsg = new BotGroupMessage
        {
            Id = $"handoff:{dA.OperationId}:{botB.Id}",
            GroupId = group.Id,
            IsOwner = false,
            IsMentionHandoff = true,
            RequesterBotId = botA.Id,
            RequesterBotName = botA.Name,
            HandoffContent = null,
            HandoffSourceOperationId = null,
        };
        var resolvedLegacy = harness.Groups.ResolveHandoffContent(group.Id, legacyMsg);
        Assert.Contains("@总调度主控 请优先处理旧书风格配置被重写的问题", resolvedLegacy);
    }

    // ---- Issue #64 (Group Room): Clicking an impacted file opens the file directly in the Bot dock ----

    [AvaloniaFact]
    public async Task Issue64_BotGroupImpactedFile_ClickOpensExistingFileInOwningBotDock()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = CreateHarness();
        var botA = harness.CreateBot("后端开发");
        var group = harness.Groups.CreateGroup(new CreateBotGroupRequest("开发群", [botA.Id]));

        var targetFile = Path.Combine(_tempRoot, "service.go");
        await File.WriteAllTextAsync(targetFile, "package service\n", ct);

        await harness.Groups.SendMessageAsync(group.Id, group.Revision, "@后端开发 更新 service.go", cancellationToken: ct);
        var dA = Assert.Single(harness.Deliveries);
        await harness.Groups.HandleTurnSettledAsync(
            dA.ChatId,
            dA.OperationId,
            "已更新",
            cancelled: false,
            error: null,
            impactedFiles: [new BotGroupFileChange { Path = targetFile, Kind = "edit", AddedLines = 3, RemovedLines = 1 }]);

        using var vm = harness.CreateRoomViewModel();
        Dispatcher.UIThread.RunJobs();
        var fileVm = Assert.Single(vm.ImpactedFiles);
        vm.IsImpactedFilesOpen = true;

        fileVm.InspectCommand.Execute(null);

        Assert.False(vm.IsImpactedFilesOpen);
        var backing = harness.Bots.GetBackingProject(botA);
        var opened = Assert.Single(backing.Items, i => i.Kind == Octopus.Core.Projects.ProjectItemKind.File && i.FilePath == targetFile);
        Assert.Equal(opened.Id, backing.ActiveItemId);
    }

    // ---- Headless UI smoke test covering all new XAML controls & compiled bindings ----

    [AvaloniaFact]
    public async Task BotGroupRoomView_RendersCopyButtonsPermissionPickerVirtualizedTranscriptAndImpactedFilesCleanly()
    {
        var bots = AppHost.Get<IBotService>();
        var groups = AppHost.Get<IBotGroupService>();
        var bot = bots.CreateBot(new NewBotRequest("测试Bot", "claude", "#d97757", null, null));
        var group = groups.CreateGroup(new CreateBotGroupRequest("UI Smoke Group", [bot.Id]));
        await groups.SetPermissionModeAsync(group.Id, BotGroupPermissionModes.Auto);

        var roomVm = AppHost.Get<BotGroupRoomViewModel>();
        roomVm.Refresh();

        var window = new Window
        {
            Width = 960,
            Height = 700,
            Content = new BotGroupRoomView { DataContext = roomVm },
        };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        Assert.True(roomVm.IsAutoApproveMode);
        Assert.Equal(5, roomVm.PermissionModeChoices.Count);

        window.Close();
        Dispatcher.UIThread.RunJobs();

        await groups.DeleteGroupAsync(group.Id);
        bots.DeleteBot(bot.Id);
    }

    [AvaloniaFact]
    public async Task BotGroupRoomView_OwnerMessage_MatchesAgentTimelineUserTurnBubbleAndActions()
    {
        using var harness = CreateHarness();
        var bot = harness.CreateBot("发布助手");
        var group = harness.Groups.CreateGroup(new CreateBotGroupRequest("发布群", [bot.Id]));
        await harness.Groups.SendMessageAsync(group.Id, group.Revision, "@发布助手 帮我发布新版本", cancellationToken: CancellationToken.None);

        using var roomVm = harness.CreateRoomViewModel();
        roomVm.Refresh();

        var view = new BotGroupRoomView { DataContext = roomVm };
        var window = new Window
        {
            Width = 960,
            Height = 700,
            Content = view,
        };
        window.Show();
        try
        {
            Frames.Pump();

            var ownerTurn = Assert.Single(view.GetVisualDescendants().OfType<StackPanel>(), p => p.Classes.Contains("userTurn") && p.IsVisible);
            var bubble = Assert.Single(ownerTurn.GetVisualDescendants().OfType<Border>(), b => b.Classes.Contains("userBubble"));
            Assert.Equal(new Avalonia.CornerRadius(9), bubble.CornerRadius);
            Assert.NotNull(Assert.Single(bubble.GetVisualDescendants().OfType<ExpandableContent>()));

            var actions = Assert.Single(ownerTurn.GetVisualDescendants().OfType<StackPanel>(), p => p.Classes.Contains("turnActions"));
            Assert.Equal(0, actions.Opacity);
            Assert.Single(actions.GetVisualDescendants().OfType<LucideIcon>(), i => i.Kind == LucideIconKind.Pencil);
            var copy = Assert.Single(actions.GetVisualDescendants().OfType<CopyButton>());
            Assert.Equal("@发布助手 帮我发布新版本", copy.Value);

            var ownerMsg = Assert.Single(roomVm.Messages, m => m.IsOwner);
            ownerMsg.ReusePromptCommand.Execute(null);
            Assert.Equal("@发布助手 帮我发布新版本", roomVm.ComposerText);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    // ---- helpers ----

    private IssueHarness CreateHarness()
    {
        var dir = Path.Combine(_tempRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return new IssueHarness(dir);
    }

    private sealed record DeliveryRecord(string BotId, string ChatId, string OperationId, string Prompt);
    private sealed record AppliedPermRecord(string BotId, string ChatId, string? AgentPermissionMode);

    private sealed class IssueHarness : IDisposable
    {
        public InMemoryBotStore BotStore { get; } = new();
        public InMemoryBotGroupStore GroupStore { get; } = new();
        public AgentCatalog Catalog { get; }
        public BotService Bots { get; }
        public BotGroupService Groups { get; }
        public List<DeliveryRecord> Deliveries { get; } = [];
        public List<(string BotId, string ChatId)> Stopped { get; } = [];
        public List<AppliedPermRecord> AppliedPermissions { get; } = [];

        public IssueHarness(string rootDir)
        {
            var paths = new FixedAppPaths(rootDir);
            var settings = new InMemorySettingsStore();
            Catalog = new AgentCatalog(paths);
            var scanner = new FakeAgentScanner("claude", "codex");
            var home = new BotHomeManager(new BotRootOptions(rootDir));

            Bots = new BotService(BotStore, Catalog, scanner, settings, new PathComparer(ignoreCase: false), home);
            Groups = new BotGroupService(GroupStore, Bots, () => null)
            {
                DeliverOverride = (bot, chatId, opId, prompt) =>
                {
                    Deliveries.Add(new DeliveryRecord(bot.Id, chatId, opId, prompt));
                    return Task.FromResult(true);
                },
                StopOverride = (botId, chatId) =>
                {
                    Stopped.Add((botId, chatId));
                    return Task.CompletedTask;
                },
                PermissionModeAppliedOverride = (botId, chatId, mode) =>
                    AppliedPermissions.Add(new AppliedPermRecord(botId, chatId, mode)),
            };
        }

        public BotDefinition CreateBot(string name, string agentId = "claude") =>
            Bots.CreateBot(new NewBotRequest(name, agentId, "#5b5bd6", "blank", $"{name} role"));

        public BotGroupRoomViewModel CreateRoomViewModel() =>
            new(Groups, Bots, new FakeDialogService(), Catalog);

        public void Dispose() => Groups.Dispose();
    }
}
