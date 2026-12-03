using System.Text;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.Core.Projects;
using Octopus.Git;

namespace Octopus.App.Services.Workspaces;

public enum WorkspaceTriageDecision
{
    Undecided,
    Keep,
    Discard,
    Later,
}

public enum ConvergenceStrategy
{
    /// <summary>Merge kept worktree branches sequentially into the target branch; halt on conflicts for manual or agent resolution.</summary>
    SequentialMerge,
    /// <summary>Create a single staging/integration branch from the target branch and merge all kept branches into it.</summary>
    CombineIntoBranch,
    /// <summary>Apply only user-selected files from kept worktree branches into the target branch.</summary>
    CherryPickFiles,
}

public sealed record WorktreeReviewSnapshot(
    ProjectWorkspace Workspace,
    string Branch,
    string BaseRef,
    string AgentName,
    ItemActivity Activity,
    DateTimeOffset? LastActivityAt,
    int UncommittedCount,
    GitBranchDiffSummary DiffSummary)
{
    public int ChangedFileCount => DiffSummary.Files.Count;
    public int AddedLines => DiffSummary.TotalAdded;
    public int DeletedLines => DiffSummary.TotalDeleted;
    public int CommitsAhead => DiffSummary.CommitsAhead;
    public int CommitsBehind => DiffSummary.CommitsBehind;
}

public sealed record ConvergencePreflightReport(
    string TargetBranch,
    bool TargetBranchClean,
    int TargetUncommittedCount,
    bool TargetHasActiveOperation,
    IReadOnlyList<string> WorktreesToRemove,
    /// <summary>Branches that will actually be deleted — unmerged tips are excluded unless the request opted in to force-deletion.</summary>
    IReadOnlyList<string> BranchesToDelete,
    string? BlockingReason,
    IReadOnlyList<string> Warnings,
    /// <summary>Branches scheduled for deletion whose tip is not merged into <see cref="TargetBranch"/>; kept unless the caller opts in to force-deletion.</summary>
    IReadOnlyList<string>? UnmergedBranches = null,
    /// <summary>Whether the evaluated request opted in to force-deleting unmerged branches.</summary>
    bool ForceDeleteUnmergedBranches = false)
{
    public bool CanProceed => string.IsNullOrEmpty(BlockingReason);

    /// <summary>Unmerged branches whose worktree will be removed but which the run will keep on disk.</summary>
    public IReadOnlyList<string> BranchesToPreserve =>
        ForceDeleteUnmergedBranches ? [] : (UnmergedBranches ?? []);
}

public sealed record ConvergenceRequest(
    Project Project,
    string TargetBranch,
    ConvergenceStrategy Strategy,
    bool RebaseBeforeMerge,
    IReadOnlyList<string> KeepWorkspaceIds,
    IReadOnlyList<string> DiscardWorkspaceIds,
    bool RemoveMergedWorkspaces = false,
    string? IntegrationBranchName = null,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? SelectedFilesByWorkspace = null,
    /// <summary>Explicit opt-in to force-delete branches that contain commits not merged into the target branch. Never set silently.</summary>
    bool ForceDeleteUnmergedBranches = false);

public sealed record ConvergenceResult(
    bool Succeeded,
    bool HasConflicts,
    string? ConflictingBranch,
    IReadOnlyList<string> ConflictedPaths,
    IReadOnlyList<string> MergedBranches,
    IReadOnlyList<string> RemovedWorkspaces,
    string? CreatedBranch,
    string Summary,
    string? Error = null,
    /// <summary>Branch name → tip hash for every branch actually deleted, so deletion can be recovered with <c>git branch name hash</c>.</summary>
    IReadOnlyDictionary<string, string>? DeletedBranchTips = null,
    /// <summary>Branches whose worktree was removed but which were kept because they still hold commits the target does not contain (or deletion failed).</summary>
    IReadOnlyList<string>? PreservedBranches = null,
    /// <summary>The branch the main checkout sits on after the run, so callers can show it instead of assuming.</summary>
    string? CurrentBranch = null);

/// <summary>
/// Inspects all parallel worktrees in a project, runs convergence pre-flight checks, executes multi-branch
/// merge/combine/selective-file convergence strategies, and formats review/conflict prompts for agent handoff.
/// </summary>
public interface IWorkspaceConvergenceService
{
    Task<string> ResolveDefaultTargetBranchAsync(Project project, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<WorktreeReviewSnapshot>> InspectProjectAsync(Project project, string? baseRefOverride = null, CancellationToken cancellationToken = default);
    Task<GitBranchDiffSummary?> CompareBranchesAsync(string repositoryRoot, string branchA, string branchB, CancellationToken cancellationToken = default);
    Task<ConvergencePreflightReport> EvaluatePreflightAsync(ConvergenceRequest request, CancellationToken cancellationToken = default);
    Task<ConvergenceResult> ExecuteAsync(ConvergenceRequest request, CancellationToken cancellationToken = default);
    string BuildAgentComparisonPrompt(WorktreeReviewSnapshot first, WorktreeReviewSnapshot second, GitBranchDiffSummary? directDiff = null);
    string BuildConflictResolutionPrompt(string targetBranch, string sourceBranch, IReadOnlyList<string> conflictedPaths);
}

public sealed class WorkspaceConvergenceService(
    IGitService git,
    IWorkspaceManager workspaces,
    IItemActivityService activity,
    IAgentCatalog catalog) : IWorkspaceConvergenceService
{
    public async Task<string> ResolveDefaultTargetBranchAsync(Project project, CancellationToken cancellationToken = default)
    {
        var status = await git.GetStatusAsync(project.Path, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(status?.Branch)) return status.Branch;

        var branches = await git.GetBranchesAsync(project.Path, cancellationToken).ConfigureAwait(false);
        var current = branches.FirstOrDefault(b => b.IsCurrent && !b.IsRemote);
        if (current is not null) return current.Name;

        var main = branches.FirstOrDefault(b => !b.IsRemote && (string.Equals(b.Name, "main", StringComparison.OrdinalIgnoreCase) || string.Equals(b.Name, "master", StringComparison.OrdinalIgnoreCase)));
        return main?.Name ?? "main";
    }

    public async Task<IReadOnlyList<WorktreeReviewSnapshot>> InspectProjectAsync(
        Project project,
        string? baseRefOverride = null,
        CancellationToken cancellationToken = default)
    {
        var defaultBase = string.IsNullOrWhiteSpace(baseRefOverride)
            ? await ResolveDefaultTargetBranchAsync(project, cancellationToken).ConfigureAwait(false)
            : baseRefOverride.Trim();

        var results = new List<WorktreeReviewSnapshot>(project.Workspaces.Count);
        foreach (var ws in project.Workspaces)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Its git is on another computer; reviewing it here comes with fetching results back (design/27 P3).
            if (ws.IsOnOtherDevice()) continue;

            var baseRef = string.IsNullOrWhiteSpace(baseRefOverride)
                ? (string.IsNullOrWhiteSpace(ws.BaseRef) ? defaultBase : ws.BaseRef!)
                : baseRefOverride.Trim();

            var wsItems = project.Items.Where(i => string.Equals(i.WorkspaceId, ws.Id, StringComparison.Ordinal)).ToList();
            var agentName = ResolveAgentDisplayName(wsItems);
            var aggregateActivity = AggregateActivity(wsItems);

            var uncommittedCount = 0;
            if (!string.IsNullOrWhiteSpace(ws.Path) && Directory.Exists(ws.Path))
            {
                var wsStatus = await git.GetStatusAsync(ws.Path, cancellationToken).ConfigureAwait(false);
                if (wsStatus is not null) uncommittedCount = wsStatus.Changes.Count;
            }

            var diffSummary = await git.GetBranchDiffSummaryAsync(project.Path, baseRef, ws.Branch, useThreeDot: true, cancellationToken).ConfigureAwait(false)
                ?? new GitBranchDiffSummary(baseRef, ws.Branch, 0, 0, 0, 0, []);

            results.Add(new WorktreeReviewSnapshot(
                ws,
                ws.Branch,
                baseRef,
                agentName,
                aggregateActivity,
                ws.LastActivityAt ?? ws.CreatedAt,
                uncommittedCount,
                diffSummary));
        }

        return results;
    }

    public Task<GitBranchDiffSummary?> CompareBranchesAsync(
        string repositoryRoot,
        string branchA,
        string branchB,
        CancellationToken cancellationToken = default) =>
        git.GetBranchDiffSummaryAsync(repositoryRoot, branchA, branchB, useThreeDot: false, cancellationToken);

    public async Task<ConvergencePreflightReport> EvaluatePreflightAsync(
        ConvergenceRequest request,
        CancellationToken cancellationToken = default)
    {
        var warnings = new List<string>();
        var targetBranch = string.IsNullOrWhiteSpace(request.TargetBranch)
            ? await ResolveDefaultTargetBranchAsync(request.Project, cancellationToken).ConfigureAwait(false)
            : request.TargetBranch.Trim();

        var status = await git.GetStatusAsync(request.Project.Path, cancellationToken).ConfigureAwait(false);
        var opState = await git.GetOperationStateAsync(request.Project.Path, cancellationToken).ConfigureAwait(false);

        var uncommitted = status?.Changes.Count ?? 0;
        var clean = uncommitted == 0 && !opState.IsActive;

        var workspaceById = request.Project.Workspaces.ToDictionary(w => w.Id, StringComparer.Ordinal);

        // Every participating worktree's own mid-operation state must block: the project root can look idle
        // while a kept worktree sits mid-rebase (detached HEAD, partially replayed commits).
        var busyWorktrees = new List<string>();
        foreach (var id in request.KeepWorkspaceIds.Concat(request.DiscardWorkspaceIds))
        {
            if (!workspaceById.TryGetValue(id, out var ws) || string.IsNullOrWhiteSpace(ws.Path) || !Directory.Exists(ws.Path)) continue;
            var wsOp = await git.GetOperationStateAsync(ws.Path, cancellationToken).ConfigureAwait(false);
            if (wsOp.IsActive)
            {
                busyWorktrees.Add($"{ws.Branch} ({DescribeOperation(wsOp)})");
            }
        }

        string? blocking = null;
        if (request.KeepWorkspaceIds.Count == 0 && request.DiscardWorkspaceIds.Count == 0)
        {
            blocking = "Select at least one worktree to Keep or Discard before converging.";
        }
        else if (busyWorktrees.Count > 0)
        {
            blocking = $"Worktree(s) with a git operation in progress: {string.Join(", ", busyWorktrees)}. Finish or abort it there before converging.";
        }
        else if (request.KeepWorkspaceIds.Count > 0 && opState.IsActive)
        {
            blocking = $"Repository has an active {opState.Kind} operation in progress. Finish or abort it first.";
        }
        else if (request.KeepWorkspaceIds.Count > 0 && uncommitted > 0)
        {
            blocking = $"Target repository has {uncommitted} uncommitted change(s). Commit or stash them before merging.";
        }
        else if (request.Strategy == ConvergenceStrategy.CombineIntoBranch && request.KeepWorkspaceIds.Count > 0)
        {
            var integrationName = request.IntegrationBranchName?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(integrationName))
            {
                blocking = "Provide a name for the combined integration branch.";
            }
            else if (!await git.IsValidBranchNameAsync(request.Project.Path, integrationName, cancellationToken).ConfigureAwait(false))
            {
                blocking = $"Invalid branch name: {integrationName}";
            }
        }
        else if (request.Strategy == ConvergenceStrategy.CherryPickFiles && request.KeepWorkspaceIds.Count > 0)
        {
            var totalSelected = request.SelectedFilesByWorkspace?.Values.Sum(v => v.Count) ?? 0;
            if (totalSelected == 0)
            {
                blocking = "Select at least one file to apply in selective-file mode.";
            }
        }

        var worktreesToRemove = new List<string>();
        var branchesToDelete = new List<string>();
        var unmergedBranches = new List<string>();

        foreach (var keepId in request.KeepWorkspaceIds)
        {
            if (!workspaceById.TryGetValue(keepId, out var ws)) continue;
            if (Directory.Exists(ws.Path))
            {
                var wsStatus = await git.GetStatusAsync(ws.Path, cancellationToken).ConfigureAwait(false);
                if (wsStatus is { Changes.Count: > 0 })
                {
                    warnings.Add($"Worktree '{ws.Branch}' has {wsStatus.Changes.Count} uncommitted file(s) that will not be included in git merge.");
                }
            }
            if (request.RemoveMergedWorkspaces)
            {
                worktreesToRemove.Add(ws.Path);
                branchesToDelete.Add(ws.Branch);
            }
        }

        foreach (var discardId in request.DiscardWorkspaceIds)
        {
            if (!workspaceById.TryGetValue(discardId, out var ws)) continue;
            worktreesToRemove.Add(ws.Path);
            branchesToDelete.Add(ws.Branch);

            if (Directory.Exists(ws.Path))
            {
                var wsStatus = await git.GetStatusAsync(ws.Path, cancellationToken).ConfigureAwait(false);
                if (wsStatus is { Changes.Count: > 0 })
                {
                    warnings.Add($"Discarded worktree '{ws.Branch}' has {wsStatus.Changes.Count} uncommitted file(s) that will be lost.");
                }
            }
        }

        // Flag every branch scheduled for deletion that still carries commits the target does not contain.
        // Cherry-pick kept branches never merge their history in, so they need the same check.
        var unmergedCandidates = new List<ProjectWorkspace>();
        foreach (var discardId in request.DiscardWorkspaceIds)
        {
            if (workspaceById.TryGetValue(discardId, out var ws)) unmergedCandidates.Add(ws);
        }
        if (request.RemoveMergedWorkspaces && request.Strategy == ConvergenceStrategy.CherryPickFiles)
        {
            foreach (var keepId in request.KeepWorkspaceIds)
            {
                if (workspaceById.TryGetValue(keepId, out var ws)) unmergedCandidates.Add(ws);
            }
        }
        foreach (var ws in unmergedCandidates)
        {
            var ahead = await UnmergedCommitCountAsync(request.Project.Path, targetBranch, ws.Branch, cancellationToken).ConfigureAwait(false);
            if (ahead is not 0 && !unmergedBranches.Contains(ws.Branch, StringComparer.Ordinal))
            {
                unmergedBranches.Add(ws.Branch);
            }
        }

        foreach (var branch in unmergedBranches)
        {
            warnings.Add(request.ForceDeleteUnmergedBranches
                ? $"Branch '{branch}' has commits not merged into '{targetBranch}' and will be force-deleted."
                : $"Branch '{branch}' has commits not merged into '{targetBranch}'; its worktree will be removed but the branch kept. Enable force-delete to remove it.");
        }

        // The delete list must reflect what will actually happen: unmerged branches are preserved unless
        // the caller opted in to force-deletion — showing them as deleted would mislead the UI.
        var effectiveDelete = request.ForceDeleteUnmergedBranches
            ? branchesToDelete
            : branchesToDelete.Where(b => !unmergedBranches.Contains(b, StringComparer.Ordinal)).ToList();

        return new ConvergencePreflightReport(
            targetBranch,
            clean,
            uncommitted,
            opState.IsActive,
            worktreesToRemove,
            effectiveDelete,
            blocking,
            warnings,
            unmergedBranches,
            request.ForceDeleteUnmergedBranches);
    }

    public async Task<ConvergenceResult> ExecuteAsync(ConvergenceRequest request, CancellationToken cancellationToken = default)
    {
        var preflight = await EvaluatePreflightAsync(request, cancellationToken).ConfigureAwait(false);
        if (!preflight.CanProceed)
        {
            return new ConvergenceResult(false, false, null, [], [], [], null, preflight.BlockingReason!, preflight.BlockingReason);
        }

        var workspaceById = request.Project.Workspaces.ToDictionary(w => w.Id, StringComparer.Ordinal);
        var keptWorkspaces = request.KeepWorkspaceIds
            .Select(id => workspaceById.GetValueOrDefault(id))
            .Where(w => w is not null)
            .Cast<ProjectWorkspace>()
            .ToList();
        var discardedWorkspaces = request.DiscardWorkspaceIds
            .Select(id => workspaceById.GetValueOrDefault(id))
            .Where(w => w is not null)
            .Cast<ProjectWorkspace>()
            .ToList();

        var mergedBranches = new List<string>();
        var removedWorkspaces = new List<string>();
        string? createdBranch = null;

        ConvergenceResult? failure = null;
        string? branchNote = null;

        if (keptWorkspaces.Count > 0)
        {
            var currentStatus = await git.GetStatusAsync(request.Project.Path, cancellationToken).ConfigureAwait(false);
            var originalBranch = currentStatus?.Branch;
            var switched = false;
            if (!string.Equals(originalBranch, preflight.TargetBranch, StringComparison.Ordinal))
            {
                var sw = await git.SwitchBranchAsync(request.Project.Path, preflight.TargetBranch, isRemote: false, cancellationToken).ConfigureAwait(false);
                if (!sw.Succeeded)
                {
                    var err = sw.Error ?? $"Failed to switch to target branch '{preflight.TargetBranch}'.";
                    return new ConvergenceResult(false, false, null, [], mergedBranches, removedWorkspaces, createdBranch, err, err);
                }
                switched = true;
            }

            try
            {
                failure = await RunKeptWorkspacesAsync();
            }
            catch
            {
                // Best effort on the exception path too: don't leave the checkout on the target branch.
                if (switched && originalBranch is not null)
                {
                    try { await git.SwitchBranchAsync(request.Project.Path, originalBranch, isRemote: false, CancellationToken.None).ConfigureAwait(false); }
                    catch { }
                }
                throw;
            }

            // A failed run must not silently leave the checkout on the target branch. When an operation is
            // in progress in the main checkout itself (e.g. a merge conflict resolved in place) the checkout
            // stays and the result says so; a conflict confined to a worktree still lets us switch back.
            if (failure is not null && switched)
            {
                var rootOp = failure.HasConflicts
                    ? await git.GetOperationStateAsync(request.Project.Path, cancellationToken).ConfigureAwait(false)
                    : GitOperationState.Idle;
                if (rootOp.IsActive)
                {
                    branchNote = $"The repository stays on '{preflight.TargetBranch}' with the {DescribeOperation(rootOp)} in progress; resolve or abort it there, then switch back to '{originalBranch}'.";
                }
                else if (originalBranch is null)
                {
                    branchNote = $"The repository stays on '{preflight.TargetBranch}' (the previous HEAD was detached and cannot be restored by name).";
                }
                else
                {
                    var back = await git.SwitchBranchAsync(request.Project.Path, originalBranch, isRemote: false, cancellationToken).ConfigureAwait(false);
                    branchNote = back.Succeeded
                        ? $"The repository was switched back to '{originalBranch}'."
                        : $"Could not switch back to '{originalBranch}' ({back.Error ?? "checkout failed"}); the repository stays on '{preflight.TargetBranch}'.";
                }
            }
        }

        if (failure is not null)
        {
            var failSummary = branchNote is null ? failure.Summary : $"{failure.Summary} {branchNote}";
            var failError = (failure.Error, branchNote) switch
            {
                (null, null) => null,
                (null, { } note) => note,
                ({ } e, null) => e,
                ({ } e, { } note) => $"{e} {note}",
            };
            return failure with { Summary = failSummary, Error = failError, CurrentBranch = await CurrentBranchAsync() };
        }

        // Cleanup discarded worktrees (and merged ones when explicitly confirmed). A branch is deleted with
        // -d only when its tip is already in the target branch; -D requires the explicit
        // ForceDeleteUnmergedBranches opt-in — otherwise the branch is preserved, never silently destroyed.
        var toRemove = new List<ProjectWorkspace>(discardedWorkspaces);
        if (request.RemoveMergedWorkspaces)
        {
            foreach (var ws in keptWorkspaces)
            {
                if (mergedBranches.Contains(ws.Branch, StringComparer.Ordinal))
                {
                    toRemove.Add(ws);
                }
            }
        }

        var preservedBranches = new List<string>();
        var deletedBranches = new List<string>();
        var deletedBranchTips = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var ws in toRemove)
        {
            var ahead = await UnmergedCommitCountAsync(request.Project.Path, preflight.TargetBranch, ws.Branch, cancellationToken).ConfigureAwait(false);
            var deleteBranch = ahead is 0 || (ahead > 0 && request.ForceDeleteUnmergedBranches);
            var tip = deleteBranch ? await BranchTipAsync(request.Project, ws, cancellationToken) : null;

            var rm = await workspaces.RemoveWorkspaceAsync(
                request.Project,
                ws,
                force: true,
                deleteBranch: deleteBranch,
                forceDeleteBranch: ahead > 0 && request.ForceDeleteUnmergedBranches,
                cancellationToken).ConfigureAwait(false);
            if (!rm.Succeeded) continue;
            removedWorkspaces.Add(ws.Branch);
            if (rm.BranchDeleted)
            {
                deletedBranches.Add(ws.Branch);
                if (tip is not null) deletedBranchTips[ws.Branch] = tip;
            }
            else
            {
                preservedBranches.Add(ws.Branch);
            }
        }

        var summaryParts = new List<string>();
        if (createdBranch is not null) summaryParts.Add($"created integration branch '{createdBranch}'");
        if (mergedBranches.Count > 0)
        {
            var verb = request.Strategy == ConvergenceStrategy.CherryPickFiles ? "applied files from" : "merged";
            summaryParts.Add($"{verb} {mergedBranches.Count} branch(es): {string.Join(", ", mergedBranches)}");
        }
        if (removedWorkspaces.Count > 0)
        {
            summaryParts.Add($"cleaned up {removedWorkspaces.Count} worktree(s): {string.Join(", ", removedWorkspaces)}");
        }
        if (deletedBranches.Count > 0)
        {
            var restore = deletedBranchTips.Count > 0
                ? $" (restore: {string.Join(", ", deletedBranchTips.Select(kv => $"git branch {kv.Key} {kv.Value[..Math.Min(12, kv.Value.Length)]}"))})"
                : "";
            summaryParts.Add($"deleted {deletedBranches.Count} branch(es): {string.Join(", ", deletedBranches)}{restore}");
        }
        if (preservedBranches.Count > 0)
        {
            summaryParts.Add($"kept {preservedBranches.Count} branch(es) with unmerged or undeletable commits: {string.Join(", ", preservedBranches)}");
        }

        var summary = summaryParts.Count > 0
            ? string.Join("; ", summaryParts)
            : "Convergence finished with no changes.";

        return new ConvergenceResult(true, false, null, [], mergedBranches, removedWorkspaces, createdBranch, summary,
            DeletedBranchTips: deletedBranchTips.Count > 0 ? deletedBranchTips : null,
            PreservedBranches: preservedBranches.Count > 0 ? preservedBranches : null,
            CurrentBranch: await CurrentBranchAsync());

        async Task<ConvergenceResult?> RunKeptWorkspacesAsync()
        {
            if (request.RebaseBeforeMerge)
            {
                foreach (var ws in keptWorkspaces)
                {
                    if (string.IsNullOrWhiteSpace(ws.Path) || !Directory.Exists(ws.Path)) continue;
                    var rebase = await git.RebaseAsync(ws.Path, preflight.TargetBranch, cancellationToken).ConfigureAwait(false);
                    if (!rebase.Succeeded)
                    {
                        var op = await git.GetOperationStateAsync(ws.Path, cancellationToken).ConfigureAwait(false);
                        if (op.ConflictedPaths.Count > 0 || op.Kind == GitOperationKind.Rebase)
                        {
                            var msg = $"Rebase conflict on '{ws.Branch}' onto '{preflight.TargetBranch}' ({op.ConflictedPaths.Count} conflicted file(s)). Worktree '{ws.Branch}' is left mid-rebase; finish or abort it there before converging again.";
                            return new ConvergenceResult(false, true, ws.Branch, op.ConflictedPaths, mergedBranches, removedWorkspaces, createdBranch, msg, rebase.Error ?? msg);
                        }
                        var err = rebase.Error ?? $"Failed to rebase '{ws.Branch}' onto '{preflight.TargetBranch}'.";
                        return new ConvergenceResult(false, false, ws.Branch, [], mergedBranches, removedWorkspaces, createdBranch, err, err);
                    }
                }
            }

            if (request.Strategy == ConvergenceStrategy.CombineIntoBranch)
            {
                var integrationName = request.IntegrationBranchName!.Trim();
                var create = await git.CreateBranchAsync(request.Project.Path, integrationName, cancellationToken).ConfigureAwait(false);
                if (!create.Succeeded)
                {
                    var err = create.Error ?? $"Failed to create integration branch '{integrationName}'.";
                    return new ConvergenceResult(false, false, null, [], mergedBranches, removedWorkspaces, null, err, err);
                }
                createdBranch = integrationName;
            }

            foreach (var ws in keptWorkspaces)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (request.Strategy == ConvergenceStrategy.CherryPickFiles)
                {
                    if (request.SelectedFilesByWorkspace is null
                        || !request.SelectedFilesByWorkspace.TryGetValue(ws.Id, out var files)
                        || files.Count == 0)
                    {
                        continue;
                    }

                    var apply = await git.CheckoutFilesFromRefAsync(request.Project.Path, ws.Branch, files, cancellationToken).ConfigureAwait(false);
                    if (!apply.Succeeded)
                    {
                        var err = apply.Error ?? $"Failed to apply selected files from '{ws.Branch}'.";
                        return new ConvergenceResult(false, false, ws.Branch, [], mergedBranches, removedWorkspaces, createdBranch, err, err);
                    }
                    mergedBranches.Add(ws.Branch);
                }
                else
                {
                    var merge = await git.MergeAsync(request.Project.Path, ws.Branch, cancellationToken).ConfigureAwait(false);
                    if (!merge.Succeeded)
                    {
                        var op = await git.GetOperationStateAsync(request.Project.Path, cancellationToken).ConfigureAwait(false);
                        if (op.ConflictedPaths.Count > 0 || op.Kind == GitOperationKind.Merge)
                        {
                            var msg = $"Merge conflict while merging '{ws.Branch}' ({op.ConflictedPaths.Count} conflicted file(s)). Resolve conflicts in the Git panel or hand off to an agent.";
                            return new ConvergenceResult(false, true, ws.Branch, op.ConflictedPaths, mergedBranches, removedWorkspaces, createdBranch, msg, merge.Error ?? msg);
                        }
                        var err = merge.Error ?? $"Failed to merge '{ws.Branch}'.";
                        return new ConvergenceResult(false, false, ws.Branch, [], mergedBranches, removedWorkspaces, createdBranch, err, err);
                    }
                    mergedBranches.Add(ws.Branch);
                }
            }
            return null;
        }

        async Task<string?> CurrentBranchAsync() =>
            (await git.GetStatusAsync(request.Project.Path, cancellationToken).ConfigureAwait(false))?.Branch;
    }

    public string BuildAgentComparisonPrompt(
        WorktreeReviewSnapshot first,
        WorktreeReviewSnapshot second,
        GitBranchDiffSummary? directDiff = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Please compare two parallel worktree implementations and recommend which one to keep (or which parts to combine):");
        sb.AppendLine();
        sb.AppendLine($"### Branch A: `{first.Branch}` (Agent: {first.AgentName})");
        sb.AppendLine($"- Base: `{first.BaseRef}` | Commits ahead: {first.CommitsAhead} | Files: {first.ChangedFileCount} (+{first.AddedLines} -{first.DeletedLines})");
        foreach (var file in first.DiffSummary.Files.Take(25))
        {
            sb.AppendLine($"  - `{file.Path}` ({file.Kind}, +{file.AddedLines} -{file.DeletedLines})");
        }
        sb.AppendLine();
        sb.AppendLine($"### Branch B: `{second.Branch}` (Agent: {second.AgentName})");
        sb.AppendLine($"- Base: `{second.BaseRef}` | Commits ahead: {second.CommitsAhead} | Files: {second.ChangedFileCount} (+{second.AddedLines} -{second.DeletedLines})");
        foreach (var file in second.DiffSummary.Files.Take(25))
        {
            sb.AppendLine($"  - `{file.Path}` ({file.Kind}, +{file.AddedLines} -{file.DeletedLines})");
        }
        if (directDiff is { Files.Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine($"### Direct Differences (`{first.Branch}..{second.Branch}`): {directDiff.Files.Count} file(s)");
            foreach (var file in directDiff.Files.Take(25))
            {
                sb.AppendLine($"  - `{file.Path}` (+{file.AddedLines} -{file.DeletedLines})");
            }
        }
        sb.AppendLine();
        sb.AppendLine($"You can inspect exact diffs with `git diff {first.BaseRef}...{first.Branch}`, `git diff {second.BaseRef}...{second.Branch}`, and `git diff {first.Branch}..{second.Branch}`.");
        sb.AppendLine("Compare correctness, edge cases, code simplicity, and test coverage, then give a clear Keep / Discard / Combine recommendation.");
        return sb.ToString();
    }

    public string BuildConflictResolutionPrompt(string targetBranch, string sourceBranch, IReadOnlyList<string> conflictedPaths)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Help resolve git merge conflicts from merging `{sourceBranch}` into `{targetBranch}`.");
        sb.AppendLine();
        sb.AppendLine("Conflicted files:");
        foreach (var path in conflictedPaths)
        {
            sb.AppendLine($"- `{path}`");
        }
        sb.AppendLine();
        sb.AppendLine("Inspect the conflict markers in each file, preserve the intent of both changes cleanly, run tests to verify, and stage the resolved files (`git add`). Do not force-push.");
        return sb.ToString();
    }

    /// <summary>Commits <paramref name="branch"/> has that <paramref name="targetRef"/> does not; null when the comparison cannot run (callers treat that as unmerged).</summary>
    private async Task<int?> UnmergedCommitCountAsync(string repositoryRoot, string targetRef, string branch, CancellationToken cancellationToken) =>
        (await git.GetBranchDiffSummaryAsync(repositoryRoot, targetRef, branch, useThreeDot: true, cancellationToken).ConfigureAwait(false))?.CommitsAhead;

    /// <summary>The current tip hash of a workspace's branch, captured before deletion so the summary can offer a restore command.</summary>
    private async Task<string?> BranchTipAsync(Project project, ProjectWorkspace workspace, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(workspace.Path) && Directory.Exists(workspace.Path))
        {
            var head = await git.GetHeadHashAsync(workspace.Path, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(head)) return head;
        }
        var branches = await git.GetBranchesAsync(project.Path, cancellationToken).ConfigureAwait(false);
        return branches.FirstOrDefault(b => !b.IsRemote && string.Equals(b.Name, workspace.Branch, StringComparison.Ordinal))?.ShortHash;
    }

    private static string DescribeOperation(GitOperationState op) =>
        op.Kind == GitOperationKind.None
            ? $"{op.ConflictedPaths.Count} unresolved conflict(s)"
            : op.Kind.ToString();

    private string ResolveAgentDisplayName(List<ProjectItem> wsItems)
    {
        var agentItem = wsItems.FirstOrDefault(i => i.Kind == ProjectItemKind.Agent && !string.IsNullOrWhiteSpace(i.AgentId));
        if (agentItem?.AgentId is { } id)
        {
            var def = catalog.Definitions.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase));
            return def?.Name ?? id;
        }
        if (wsItems.Any(i => i.Kind == ProjectItemKind.Terminal)) return "Terminal";
        return "—";
    }

    private ItemActivity AggregateActivity(List<ProjectItem> wsItems)
    {
        var current = ItemActivity.Idle;
        foreach (var item in wsItems)
        {
            var state = activity.Of(item.Id);
            if (state == ItemActivity.Working) return ItemActivity.Working;
            if (state == ItemActivity.Waiting) current = ItemActivity.Waiting;
            else if (state == ItemActivity.Error && current != ItemActivity.Waiting) current = ItemActivity.Error;
            else if (state == ItemActivity.Done && current == ItemActivity.Idle) current = ItemActivity.Done;
        }
        return current;
    }
}
