using System.Globalization;
using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.Acp.Protocol;
using Octopus.Core.Usage;

namespace Octopus.App.AgentGui;

public sealed partial class AgentGuiTabViewModel
{
    private string? _statsSessionId;
    private string? _statsAccountId;
    private string? _statsModel;
    private DateTimeOffset? _statsStartedAt;
    private bool _statsHasStartedTurn;
    private bool _statsFinalized;
    private string _statsLastTurnOutcome = SessionExitReasons.Completed;
    private bool _statsLastTurnFailedOrCancelled;
    private bool _statsHasReportedCumulativeUsage;

    private long _statsPreResumeInputTokens;
    private long _statsPreResumeOutputTokens;
    private long _statsPreResumeCachedTokens;
    private long _statsPreResumeThoughtTokens;
    private long _statsPreResumeTotalTokens;
    private long _statsReportedInputTokens;
    private long _statsReportedOutputTokens;
    private long _statsReportedCachedTokens;
    private long _statsReportedThoughtTokens;
    private long _statsReportedTotalTokens;

    private readonly Dictionary<string, (string Category, bool Failed)> _statsTrackedTools = new(StringComparer.Ordinal);
    /// <summary>How many of <see cref="_statsTrackedTools"/> failed, kept as they change instead of recounted per tool call.</summary>
    private int _statsTrackedFailedTools;
    /// <summary>A coalesced stats notification is queued on the dispatcher (see <see cref="ScheduleStatsUiNotify"/>).</summary>
    private bool _statsNotifyPending;
    /// <summary>When a usage update last persisted the running session's stats (they persist at turn boundaries anyway).</summary>
    private DateTimeOffset _statsLastUsagePersist;
    private static readonly TimeSpan StatsUsagePersistInterval = TimeSpan.FromSeconds(15);
    private readonly Dictionary<string, int> _statsPreResumeToolCategories = new(StringComparer.OrdinalIgnoreCase);
    private int _statsPreResumeTotalTools;
    private int _statsPreResumeFailedTools;
    private int _statsSyntheticToolSeq;

    [ObservableProperty] public partial long SessionInputTokens { get; private set; }
    [ObservableProperty] public partial long SessionOutputTokens { get; private set; }
    [ObservableProperty] public partial long SessionCachedTokens { get; private set; }
    [ObservableProperty] public partial long SessionThoughtTokens { get; private set; }
    [ObservableProperty] public partial long SessionTotalTokens { get; private set; }
    [ObservableProperty] public partial double? SessionCostUsd { get; private set; }
    [ObservableProperty] public partial string? SessionCostCurrency { get; private set; }
    [ObservableProperty] public partial long SessionDurationMs { get; private set; }
    [ObservableProperty] public partial int SessionToolCalls { get; private set; }
    [ObservableProperty] public partial int SessionFailedToolCalls { get; private set; }
    [ObservableProperty] public partial int SessionTurnCount { get; private set; }
    [ObservableProperty] public partial int SessionRetryCount { get; private set; }

    public bool HasSessionStats =>
        SessionTotalTokens > 0
        || SessionCostUsd is > 0
        || SessionDurationMs > 0
        || SessionToolCalls > 0
        || SessionTurnCount > 0;

    public bool HasUsageStats => HasContextUsage || HasSessionStats;

    public string UsageStatsText
    {
        get
        {
            if (HasContextUsage) return ContextUsageText;
            if (!HasSessionStats) return "";
            if (SessionTotalTokens > 0) return $"{FormatTokens(SessionTotalTokens)} tok";
            if (SessionTurnCount > 0)
            {
                return SessionTurnCount == 1
                    ? "1 turn"
                    : string.Create(CultureInfo.InvariantCulture, $"{SessionTurnCount} turns");
            }
            if (SessionToolCalls > 0)
            {
                return SessionToolCalls == 1
                    ? "1 tool"
                    : string.Create(CultureInfo.InvariantCulture, $"{SessionToolCalls} tools");
            }
            if (SessionCostUsd is > 0) return SessionStatsFormatting.FormatCost(SessionCostUsd, SessionCostCurrency);
            return SessionStatsFormatting.FormatDuration(SessionDurationMs);
        }
    }

    public string ContextUsageValueText => !HasContextUsage
        ? ""
        : ContextSize > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{ContextUsed:N0} / {ContextSize:N0} tokens")
            : string.Create(CultureInfo.InvariantCulture, $"{ContextUsed:N0} tokens");

    public bool HasContextUsageLimit => HasContextUsage && ContextSize > 0;
    public string ContextUsagePercentText => HasContextUsageLimit
        ? string.Create(CultureInfo.InvariantCulture, $"{ContextUsagePercent:0.#}%")
        : "";
    public bool HasSessionTokenUsage => SessionTotalTokens > 0;
    public string SessionTotalTokensText => SessionTotalTokens.ToString("N0", CultureInfo.InvariantCulture);
    public string SessionTokenBreakdownText
    {
        get
        {
            if (!HasSessionTokenUsage) return "";
            var parts = new List<string>(4)
            {
                string.Create(CultureInfo.InvariantCulture, $"in {SessionInputTokens:N0}"),
                string.Create(CultureInfo.InvariantCulture, $"out {SessionOutputTokens:N0}"),
            };
            if (SessionCachedTokens > 0) parts.Add(string.Create(CultureInfo.InvariantCulture, $"cached {SessionCachedTokens:N0}"));
            if (SessionThoughtTokens > 0) parts.Add(string.Create(CultureInfo.InvariantCulture, $"thought {SessionThoughtTokens:N0}"));
            return string.Join(" · ", parts);
        }
    }

    public bool HasSessionCost => SessionCostUsd is > 0;
    public string SessionCostText => HasSessionCost ? SessionStatsFormatting.FormatCost(SessionCostUsd, SessionCostCurrency) : "";
    public bool HasSessionDuration => SessionDurationMs > 0;
    public string SessionDurationText => SessionStatsFormatting.FormatDuration(SessionDurationMs);
    public bool HasSessionToolCalls => SessionToolCalls > 0;
    public string SessionToolCallsText
    {
        get
        {
            if (!HasSessionToolCalls) return "";
            var text = SessionToolCalls.ToString("N0", CultureInfo.InvariantCulture);
            return SessionFailedToolCalls > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{text} ({SessionFailedToolCalls:N0} failed)")
                : text;
        }
    }
    public bool HasSessionToolBreakdown => BuildMergedToolCategories().Count > 0;
    public string SessionToolBreakdownText => !HasSessionToolBreakdown
        ? ""
        : string.Join(" · ", BuildMergedToolCategories()
            .OrderByDescending(static kv => kv.Value)
            .ThenBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(static kv => string.Create(CultureInfo.InvariantCulture, $"{kv.Key} {kv.Value}")));
    public bool HasSessionTurnStats => HasSessionTurns || HasSessionRetries;
    public bool HasSessionTurns => SessionTurnCount > 0;
    public string SessionTurnsText => SessionTurnCount.ToString("N0", CultureInfo.InvariantCulture);
    public bool HasSessionRetries => SessionRetryCount > 0;
    public string SessionRetriesText => SessionRetryCount.ToString("N0", CultureInfo.InvariantCulture);

    public string SessionStatsText
    {
        get
        {
            if (!HasSessionStats) return "";
            var summary = SessionStatsFormatting.FormatSummary(
                SessionTotalTokens,
                SessionCostUsd,
                SessionDurationMs,
                SessionToolCalls,
                SessionFailedToolCalls,
                SessionCostCurrency);
            if (!string.IsNullOrEmpty(summary)) return summary;
            return SessionTurnCount == 1
                ? "1 turn"
                : string.Create(CultureInfo.InvariantCulture, $"{SessionTurnCount} turns");
        }
    }

    public string ContextUsageTooltip
    {
        get
        {
            if (!HasContextUsage) return "";
            return ContextSize > 0
                ? string.Create(CultureInfo.InvariantCulture, $"Current context window: {ContextUsed:N0} / {ContextSize:N0} tokens ({ContextUsagePercent:0.#}%)")
                : string.Create(CultureInfo.InvariantCulture, $"Current context window: {ContextUsed:N0} tokens");
        }
    }

    public string SessionStatsTooltip
    {
        get
        {
            if (!HasSessionStats) return "";
            var sb = new StringBuilder();
            sb.Append("Session cumulative");
            if (SessionTurnCount > 0)
            {
                sb.Append(CultureInfo.InvariantCulture, $" · {SessionTurnCount} {(SessionTurnCount == 1 ? "turn" : "turns")}");
            }
            if (SessionRetryCount > 0)
            {
                sb.Append(CultureInfo.InvariantCulture, $" · {SessionRetryCount} {(SessionRetryCount == 1 ? "retry" : "retries")}");
            }
            if (SessionTotalTokens > 0)
            {
                sb.AppendLine();
                sb.Append(CultureInfo.InvariantCulture, $"Tokens: {SessionTotalTokens:N0} (In {SessionInputTokens:N0}, Out {SessionOutputTokens:N0}");
                if (SessionCachedTokens > 0) sb.Append(CultureInfo.InvariantCulture, $", Cached {SessionCachedTokens:N0}");
                if (SessionThoughtTokens > 0) sb.Append(CultureInfo.InvariantCulture, $", Thought {SessionThoughtTokens:N0}");
                sb.Append(')');
            }
            if (SessionCostUsd is > 0)
            {
                sb.AppendLine();
                sb.Append(CultureInfo.InvariantCulture, $"Estimated cost: {SessionStatsFormatting.FormatCost(SessionCostUsd, SessionCostCurrency)}");
            }
            if (SessionDurationMs > 0)
            {
                sb.AppendLine();
                sb.Append(CultureInfo.InvariantCulture, $"Active duration: {SessionStatsFormatting.FormatDuration(SessionDurationMs)}");
            }
            if (SessionToolCalls > 0)
            {
                sb.AppendLine();
                sb.Append(CultureInfo.InvariantCulture, $"Tool calls: {SessionToolCalls}");
                if (SessionFailedToolCalls > 0)
                {
                    sb.Append(CultureInfo.InvariantCulture, $" ({SessionFailedToolCalls} failed)");
                }
                var categories = BuildMergedToolCategories();
                if (categories.Count > 0)
                {
                    sb.Append(" — ");
                    sb.Append(string.Join(", ", categories
                        .OrderByDescending(static kv => kv.Value)
                        .ThenBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                        .Select(static kv => string.Create(CultureInfo.InvariantCulture, $"{kv.Key}: {kv.Value}"))));
                }
            }
            return sb.ToString();
        }
    }

    private void OnStatsSessionStarted(string sessionId, string? accountId, string? modelId, bool isResumed)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;

        var isSameSession = string.Equals(_statsSessionId, sessionId, StringComparison.Ordinal);
        _statsSessionId = sessionId;
        if (!string.IsNullOrWhiteSpace(accountId)) _statsAccountId = accountId;
        if (!string.IsNullOrWhiteSpace(modelId)) _statsModel = modelId;
        _statsFinalized = false;

        if (isSameSession)
        {
            PersistSessionStatsSnapshotIfActive(SessionExitReasons.Active, endedAt: null, background: true);
            return;
        }

        _statsStartedAt ??= DateTimeOffset.UtcNow;
        if (isResumed && _sessionStats?.GetBySessionId(sessionId) is { } saved)
        {
            HydrateStatsFromRecord(saved);
            PersistSessionStatsSnapshot(SessionExitReasons.Active, endedAt: null, background: true);
        }
        NotifyStatsUiProperties();
    }

    private void RecordStatsRetry()
    {
        SessionRetryCount++;
        _statsFinalized = false;
        NotifyStatsUiProperties();
        PersistSessionStatsSnapshotIfActive(SessionExitReasons.Active, endedAt: null, background: true);
    }

    private void OnStatsTurnStarted()
    {
        _statsStartedAt ??= DateTimeOffset.UtcNow;
        _statsSessionId ??= _session?.SessionId ?? _item.AcpSessionId;
        _statsModel = Composer.SelectedModelId ?? _confirmedModelId ?? _desiredModelId ?? _statsModel;
        _statsFinalized = false;

        if (_statsLastTurnFailedOrCancelled)
        {
            SessionRetryCount++;
            _statsLastTurnFailedOrCancelled = false;
        }

        _statsHasStartedTurn = true;
        OnDashboardTurnStarted();
        PersistSessionStatsSnapshotIfActive(SessionExitReasons.Active, endedAt: null, background: true);
        NotifyStatsUiProperties();
    }

    private void OnStatsUsageEvent(AcpContextUsage usage)
    {
        if (usage.CostAmount is > 0 || !SessionCostUsd.HasValue)
        {
            SessionCostUsd = usage.CostAmount;
        }
        if (!string.IsNullOrWhiteSpace(usage.CostCurrency))
        {
            SessionCostCurrency = usage.CostCurrency;
        }
        ScheduleStatsUiNotify();
        // Usage updates arrive many times a turn; the stats are written at every turn boundary, so mid-turn a write
        // (a synchronous SQLite upsert on the UI thread) is needed only now and then, for a crash mid-turn.
        var now = DateTimeOffset.UtcNow;
        if (usage.CostAmount is > 0 && SessionTurnCount > 0 && now - _statsLastUsagePersist >= StatsUsagePersistInterval)
        {
            _statsLastUsagePersist = now;
            PersistSessionStatsSnapshotIfActive(SessionExitReasons.Active, endedAt: null, background: true);
        }
    }

    private void OnStatsCumulativeUsage(AcpUsage usage)
    {
        _statsHasReportedCumulativeUsage = true;
        _statsReportedInputTokens = Math.Max(0, usage.InputTokens);
        _statsReportedOutputTokens = Math.Max(0, usage.OutputTokens);
        _statsReportedCachedTokens = Math.Max(0, usage.CachedReadTokens ?? 0) + Math.Max(0, usage.CachedWriteTokens ?? 0);
        _statsReportedThoughtTokens = Math.Max(0, usage.ThoughtTokens ?? 0);
        _statsReportedTotalTokens = usage.TotalTokens > 0
            ? usage.TotalTokens
            : _statsReportedInputTokens + _statsReportedOutputTokens + _statsReportedCachedTokens + _statsReportedThoughtTokens;

        SessionInputTokens = Math.Max(_statsPreResumeInputTokens, _statsReportedInputTokens);
        SessionOutputTokens = Math.Max(_statsPreResumeOutputTokens, _statsReportedOutputTokens);
        SessionCachedTokens = Math.Max(_statsPreResumeCachedTokens, _statsReportedCachedTokens);
        SessionThoughtTokens = Math.Max(_statsPreResumeThoughtTokens, _statsReportedThoughtTokens);
        SessionTotalTokens = Math.Max(_statsPreResumeTotalTokens, _statsReportedTotalTokens);
        ScheduleStatsUiNotify();
    }

    private void OnStatsToolCallUpdate(AcpToolCallUpdate update)
    {
        OnDashboardToolCallUpdate(update);
        if (update.WorkflowAction is "background_output" or "background_stop") return;

        var key = !string.IsNullOrWhiteSpace(update.ToolCallId)
            ? update.ToolCallId
            : string.Create(CultureInfo.InvariantCulture, $"__tool_{++_statsSyntheticToolSeq}");
        var category = NormalizeToolCategory(update);
        var isFailed = string.Equals(update.Status, "failed", StringComparison.OrdinalIgnoreCase);

        if (_statsTrackedTools.TryGetValue(key, out var existing))
        {
            var updatedCategory = existing.Category == "other" && category != "other" ? category : existing.Category;
            var updatedFailed = existing.Failed || isFailed;
            if (updatedCategory == existing.Category && updatedFailed == existing.Failed) return;
            _statsTrackedTools[key] = (updatedCategory, updatedFailed);
            if (updatedFailed && !existing.Failed) _statsTrackedFailedTools++;
        }
        else
        {
            _statsTrackedTools[key] = (category, isFailed);
            if (isFailed) _statsTrackedFailedTools++;
        }

        SessionToolCalls = _statsPreResumeTotalTools + _statsTrackedTools.Count;
        SessionFailedToolCalls = _statsPreResumeFailedTools + _statsTrackedFailedTools;
        ScheduleStatsUiNotify();
    }

    private void OnStatsTurnCompleted(AcpUsage? usage, string? stopReason, double elapsedSeconds)
    {
        _statsStartedAt ??= DateTimeOffset.UtcNow;
        _statsSessionId ??= _session?.SessionId ?? _item.AcpSessionId;
        _statsModel = Composer.SelectedModelId ?? _confirmedModelId ?? _desiredModelId ?? _statsModel;

        var durationDeltaMs = Math.Max(0L, (long)Math.Round(elapsedSeconds * 1000.0));
        SessionDurationMs += durationDeltaMs;
        SessionTurnCount++;

        if (!_statsHasReportedCumulativeUsage && usage is not null)
        {
            var input = Math.Max(0, usage.InputTokens);
            var output = Math.Max(0, usage.OutputTokens);
            var cached = Math.Max(0, usage.CachedReadTokens ?? 0) + Math.Max(0, usage.CachedWriteTokens ?? 0);
            var thought = Math.Max(0, usage.ThoughtTokens ?? 0);
            var total = usage.TotalTokens > 0
                ? usage.TotalTokens
                : input + output + cached + thought;

            SessionInputTokens += input;
            SessionOutputTokens += output;
            SessionCachedTokens += cached;
            SessionThoughtTokens += thought;
            SessionTotalTokens += total;
        }

        var isCancelled = string.Equals(stopReason, "cancelled", StringComparison.OrdinalIgnoreCase);
        _statsLastTurnFailedOrCancelled = isCancelled;
        _statsLastTurnOutcome = isCancelled ? SessionExitReasons.Cancelled : SessionExitReasons.Completed;
        _statsFinalized = false;

        NotifyStatsUiProperties();
        OnDashboardTurnStopped();
        PersistSessionStatsSnapshot(SessionExitReasons.Active, endedAt: null, background: true);
    }

    private void OnStatsTurnCancelled(double elapsedSeconds)
    {
        _statsStartedAt ??= DateTimeOffset.UtcNow;
        _statsSessionId ??= _session?.SessionId ?? _item.AcpSessionId;
        SessionDurationMs += Math.Max(0L, (long)Math.Round(elapsedSeconds * 1000.0));
        _statsLastTurnFailedOrCancelled = true;
        _statsLastTurnOutcome = SessionExitReasons.Cancelled;
        _statsFinalized = false;

        NotifyStatsUiProperties();
        OnDashboardTurnStopped();
        PersistSessionStatsSnapshot(SessionExitReasons.Active, endedAt: null, background: true);
    }

    private void OnStatsTurnFailed(double elapsedSeconds)
    {
        _statsStartedAt ??= DateTimeOffset.UtcNow;
        _statsSessionId ??= _session?.SessionId ?? _item.AcpSessionId;
        SessionDurationMs += Math.Max(0L, (long)Math.Round(elapsedSeconds * 1000.0));
        _statsLastTurnFailedOrCancelled = true;
        _statsLastTurnOutcome = SessionExitReasons.Error;
        _statsFinalized = false;

        NotifyStatsUiProperties();
        OnDashboardTurnStopped();
        PersistSessionStatsSnapshot(SessionExitReasons.Active, endedAt: null, background: true);
    }

    private void FinalizeSessionStats(string? explicitExitReason = null)
    {
        if (_statsFinalized) return;
        var sessionId = _statsSessionId ?? _session?.SessionId ?? _item.AcpSessionId;
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        if (!_statsHasStartedTurn && !HasSessionStats) return;

        var exitReason = explicitExitReason is not null
            ? SessionExitReasons.Normalize(explicitExitReason)
            : ResolveTerminalExitReason();
        _statsFinalized = true;
        PersistSessionStatsSnapshot(exitReason, endedAt: DateTimeOffset.UtcNow);
    }

    private void ResetStatsForNewSession()
    {
        FinalizeSessionStats();
        _statsSessionId = null;
        _statsAccountId = null;
        _statsModel = null;
        _statsStartedAt = null;
        _statsHasStartedTurn = false;
        _statsFinalized = false;
        _statsLastTurnOutcome = SessionExitReasons.Completed;
        _statsLastTurnFailedOrCancelled = false;
        _statsHasReportedCumulativeUsage = false;

        _statsPreResumeInputTokens = 0;
        _statsPreResumeOutputTokens = 0;
        _statsPreResumeCachedTokens = 0;
        _statsPreResumeThoughtTokens = 0;
        _statsPreResumeTotalTokens = 0;
        _statsReportedInputTokens = 0;
        _statsReportedOutputTokens = 0;
        _statsReportedCachedTokens = 0;
        _statsReportedThoughtTokens = 0;
        _statsReportedTotalTokens = 0;

        _statsTrackedTools.Clear();
        _statsTrackedFailedTools = 0;
        _statsPreResumeToolCategories.Clear();
        _statsPreResumeTotalTools = 0;
        _statsPreResumeFailedTools = 0;
        _statsSyntheticToolSeq = 0;

        SessionInputTokens = 0;
        SessionOutputTokens = 0;
        SessionCachedTokens = 0;
        SessionThoughtTokens = 0;
        SessionTotalTokens = 0;
        SessionCostUsd = null;
        SessionCostCurrency = null;
        SessionDurationMs = 0;
        SessionToolCalls = 0;
        SessionFailedToolCalls = 0;
        SessionTurnCount = 0;
        SessionRetryCount = 0;
        NotifyStatsUiProperties();
    }

    private void HydrateStatsFromRecord(SessionStatsRecord saved)
    {
        _statsStartedAt = saved.StartedAt;
        _statsHasStartedTurn = saved.TurnCount > 0 || saved.TotalToolCalls > 0 || saved.EffectiveTotalTokens > 0;

        _statsPreResumeInputTokens = saved.InputTokens;
        _statsPreResumeOutputTokens = saved.OutputTokens;
        _statsPreResumeCachedTokens = saved.CachedTokens;
        _statsPreResumeThoughtTokens = saved.ThoughtTokens;
        _statsPreResumeTotalTokens = saved.EffectiveTotalTokens;

        SessionInputTokens = saved.InputTokens;
        SessionOutputTokens = saved.OutputTokens;
        SessionCachedTokens = saved.CachedTokens;
        SessionThoughtTokens = saved.ThoughtTokens;
        SessionTotalTokens = saved.EffectiveTotalTokens;
        SessionCostUsd = saved.EstimatedCostUsd;
        SessionDurationMs = saved.DurationMs;

        _statsPreResumeToolCategories.Clear();
        foreach (var (cat, count) in saved.GetToolCountsByCategory())
        {
            _statsPreResumeToolCategories[cat] = count;
        }
        _statsPreResumeTotalTools = saved.TotalToolCalls;
        _statsPreResumeFailedTools = saved.FailedToolCalls;
        _statsTrackedTools.Clear();
        _statsTrackedFailedTools = 0;

        SessionToolCalls = saved.TotalToolCalls;
        SessionFailedToolCalls = saved.FailedToolCalls;
        SessionTurnCount = saved.TurnCount;
        SessionRetryCount = saved.RetryCount;
    }

    private string ResolveTerminalExitReason()
    {
        if (State == AgentGuiState.Error || IsAuthRequired) return SessionExitReasons.Error;
        if (_isTurnActive || State is AgentGuiState.Working or AgentGuiState.Waiting) return SessionExitReasons.Cancelled;
        return SessionExitReasons.IsValid(_statsLastTurnOutcome) ? _statsLastTurnOutcome : SessionExitReasons.Completed;
    }

    private void PersistSessionStatsSnapshotIfActive(string exitReason, DateTimeOffset? endedAt, bool background = false)
    {
        if (_statsHasStartedTurn || HasSessionStats)
        {
            PersistSessionStatsSnapshot(exitReason, endedAt, background);
        }
    }

    private void PersistSessionStatsSnapshot(string exitReason, DateTimeOffset? endedAt, bool background = false)
    {
        if (_sessionStats is null) return;
        var sessionId = _statsSessionId ?? _session?.SessionId ?? _item.AcpSessionId;
        if (string.IsNullOrWhiteSpace(sessionId)) return;

        var now = DateTimeOffset.UtcNow;
        var record = new SessionStatsRecord
        {
            SessionId = sessionId,
            ProjectId = _project.Id,
            AgentId = AgentId,
            AccountId = _statsAccountId ?? ReadLaunchedEvidence()?.AccountId ?? _item.Launch?.AccountId,
            Model = _statsModel ?? Composer.SelectedModelId ?? _confirmedModelId ?? _desiredModelId,
            StartedAt = _statsStartedAt ?? now,
            EndedAt = endedAt,
            UpdatedAt = now,
            DurationMs = SessionDurationMs,
            InputTokens = SessionInputTokens,
            OutputTokens = SessionOutputTokens,
            CachedTokens = SessionCachedTokens,
            ThoughtTokens = SessionThoughtTokens,
            TotalTokens = SessionTotalTokens,
            EstimatedCostUsd = SessionCostUsd,
            TotalToolCalls = SessionToolCalls,
            ToolCountsByCategoryJson = SessionStatsRecord.SerializeToolCounts(BuildMergedToolCategories()),
            FailedToolCalls = SessionFailedToolCalls,
            TurnCount = SessionTurnCount,
            RetryCount = SessionRetryCount,
            ExitReason = exitReason,
        };
        if (background)
        {
            var store = _sessionStats;
            _ = Task.Run(() =>
            {
                try { store.Upsert(record); }
                catch { }
            });
        }
        else
        {
            _sessionStats.Upsert(record);
        }
    }

    private Dictionary<string, int> BuildMergedToolCategories()
    {
        var merged = new Dictionary<string, int>(_statsPreResumeToolCategories, StringComparer.OrdinalIgnoreCase);
        foreach (var entry in _statsTrackedTools.Values)
        {
            merged[entry.Category] = merged.GetValueOrDefault(entry.Category) + 1;
        }
        return merged;
    }

    private static string NormalizeToolCategory(AcpToolCallUpdate update)
    {
        if (update.IsSubagentLaunch) return "subagent";
        if (!string.IsNullOrWhiteSpace(update.Kind)) return update.Kind.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(update.WorkflowAction)) return "workflow";
        return "other";
    }

    /// <summary>
    /// Raises the stats properties once for a burst of high-frequency updates (usage, cumulative usage, tool calls): a
    /// flush is queued at background priority, after input and rendering, and a later immediate notify supersedes it.
    /// </summary>
    private void ScheduleStatsUiNotify()
    {
        if (_statsNotifyPending) return;
        _statsNotifyPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_statsNotifyPending) return;
            NotifyStatsUiProperties();
        }, DispatcherPriority.Background);
    }

    private void NotifyStatsUiProperties()
    {
        _statsNotifyPending = false;
        OnPropertyChanged(nameof(HasContextUsage));
        OnPropertyChanged(nameof(ContextUsageText));
        OnPropertyChanged(nameof(ContextUsagePercent));
        OnPropertyChanged(nameof(HasSessionStats));
        OnPropertyChanged(nameof(SessionStatsText));
        OnPropertyChanged(nameof(SessionStatsTooltip));
        OnPropertyChanged(nameof(ContextUsageTooltip));
        NotifyUsagePresentationProperties();
    }

    private void NotifyUsagePresentationProperties()
    {
        OnPropertyChanged(nameof(HasUsageStats));
        OnPropertyChanged(nameof(HasHeaderTelemetry));
        OnPropertyChanged(nameof(HasHeaderTelemetrySeparator));
        OnPropertyChanged(nameof(UsageStatsText));
        OnPropertyChanged(nameof(ContextUsageValueText));
        OnPropertyChanged(nameof(HasContextUsageLimit));
        OnPropertyChanged(nameof(ContextUsagePercentText));
        OnPropertyChanged(nameof(HasSessionTokenUsage));
        OnPropertyChanged(nameof(SessionTotalTokensText));
        OnPropertyChanged(nameof(SessionTokenBreakdownText));
        OnPropertyChanged(nameof(HasSessionCost));
        OnPropertyChanged(nameof(SessionCostText));
        OnPropertyChanged(nameof(HasSessionDuration));
        OnPropertyChanged(nameof(SessionDurationText));
        OnPropertyChanged(nameof(HasSessionToolCalls));
        OnPropertyChanged(nameof(SessionToolCallsText));
        OnPropertyChanged(nameof(HasSessionToolBreakdown));
        OnPropertyChanged(nameof(SessionToolBreakdownText));
        OnPropertyChanged(nameof(HasSessionTurnStats));
        OnPropertyChanged(nameof(HasSessionTurns));
        OnPropertyChanged(nameof(SessionTurnsText));
        OnPropertyChanged(nameof(HasSessionRetries));
        OnPropertyChanged(nameof(SessionRetriesText));
    }
}
