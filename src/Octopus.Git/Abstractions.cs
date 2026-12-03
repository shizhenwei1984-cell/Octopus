namespace Octopus.Git;

public enum GitChangeKind
{
    Modified,
    Added,
    Deleted,
    Renamed,
    Untracked,
    Conflicted
}

/// <summary>One changed file of the working tree or the index.</summary>
/// <param name="Path">Relative to the repository root, with forward slashes.</param>
/// <param name="OriginalPath">For a rename: the old path.</param>
/// <param name="IsDirectory">An untracked folder listed as one entry (see <see cref="IGitService.GetStatusAsync"/>); <paramref name="Path"/> has no trailing slash.</param>
public sealed record GitChange(string Path, string FullPath, GitChangeKind Kind, bool IsStaged, string? OriginalPath = null, bool IsDirectory = false);

/// <param name="Branch">The current branch; null on a detached HEAD.</param>
/// <param name="Head">Short hash of HEAD; null in a repository without commits.</param>
public sealed record GitStatus(
    string? Branch,
    string? Head,
    string? Upstream,
    int Ahead,
    int Behind,
    IReadOnlyList<GitChange> Changes);

public sealed record GitCommit(string Hash, string ShortHash, string Subject, string Author, DateTimeOffset Date);

/// <summary>One commit for the branch graph: hash, parents, ref decorations, message, author and optional diff stats.</summary>
public sealed record GitGraphCommit(
    string Hash,
    string ShortHash,
    IReadOnlyList<string> ParentHashes,
    IReadOnlyList<string> Branches,
    string? Tag,
    string Subject,
    string? Body,
    string Author,
    DateTimeOffset Date,
    int? Additions = null,
    int? Deletions = null,
    int? Files = null);

/// <summary>What a command that changes the repository did: success, or git's own words on why not.</summary>
public sealed record GitCommandResult(bool Succeeded, string? Error = null)
{
    public static GitCommandResult Ok { get; } = new(true);
}

/// <summary>A branch: local (<c>main</c>) or of a remote (<c>origin/main</c>).</summary>
/// <param name="Upstream">For a local branch: the remote branch it follows, if any.</param>
public sealed record GitBranch(string Name, bool IsRemote, bool IsCurrent, string ShortHash, string? Upstream, DateTimeOffset? Date);

/// <summary>A file a commit changed, against its first parent (a root commit: against nothing).</summary>
public sealed record GitCommitFile(string Path, GitChangeKind Kind, string? OriginalPath = null);

/// <summary>One worktree reported by <c>git worktree list --porcelain</c>.</summary>
/// <param name="Branch">Short branch name (without <c>refs/heads/</c>); null when detached or bare.</param>
public sealed record GitWorktree(
    string Path,
    string? Head,
    string? Branch,
    bool IsBare,
    bool IsDetached,
    bool IsLocked,
    bool IsPrunable,
    bool IsMain);

/// <summary>
/// Read-only git snapshot of a linked worktree relative to the repository's default branch and remotes, used to
/// evaluate automatic and manual workspace cleanup rules safely.
/// </summary>
public sealed record GitWorkspaceCleanupProbe(
    string? DefaultBranch,
    string? DefaultRef,
    string? HeadHash,
    int CommitsAheadOfDefault,
    bool IsAncestorOfDefault,
    bool IsMergedByCommitOrPatch,
    bool IsMergedIntoRemoteDefault,
    bool HasRemotes,
    int UnpushedCommitCount,
    DateTimeOffset? LastCommitDate,
    bool HasUncommittedChanges,
    int UncommittedChangeCount,
    bool StatusUnavailable);

/// <summary>
/// A git repository, through the user's own <c>git</c>. The <c>Get</c> methods only read; the others change the
/// repository the way the same git command in a terminal would. Commands that reach a remote use the login shell's
/// PATH and never ask for a password on a terminal (there is none): credential helpers and the SSH agent answer, or
/// the command fails with git's words.
/// </summary>
public interface IGitService
{
    /// <summary>The root of the repository that contains <paramref name="directory"/>; null when it is not in one or git is not installed.</summary>
    Task<string?> FindRepositoryRootAsync(string directory, CancellationToken cancellationToken = default);

    /// <summary>
    /// Branch, upstream distance and changed files; null when the command fails. Every untracked file is listed; when
    /// that takes longer than two seconds (a huge repository with nothing ignored) the repository is read with untracked
    /// folders as single entries from then on.
    /// </summary>
    Task<GitStatus?> GetStatusAsync(string repositoryRoot, CancellationToken cancellationToken = default);

    /// <summary>The latest commits of the current branch, newest first; empty when there are none.</summary>
    Task<IReadOnlyList<GitCommit>> GetLogAsync(string repositoryRoot, int count = 50, CancellationToken cancellationToken = default);

    /// <summary>A page of commits of the current branch starting after <paramref name="skip"/> commits, newest first.</summary>
    Task<IReadOnlyList<GitCommit>> GetLogPageAsync(string repositoryRoot, int count, int skip, CancellationToken cancellationToken = default) =>
        skip <= 0 ? GetLogAsync(repositoryRoot, count, cancellationToken) : Task.FromResult<IReadOnlyList<GitCommit>>([]);

    /// <summary>Recent commits across local branches (and HEAD) in topological order with parent links and ref decorations.</summary>
    Task<IReadOnlyList<GitGraphCommit>> GetBranchGraphAsync(string repositoryRoot, int count = 20, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<GitGraphCommit>>([]);

    /// <summary>
    /// The diff of one file, ready to show: staged (index against HEAD) or unstaged (working tree against index); an
    /// untracked file is all added. Binary and oversized files give a kind without lines. Null when git fails.
    /// <paramref name="originalPath"/> (staged renames) lets git pair the old and new name.
    /// </summary>
    Task<GitFileDiff?> GetFileDiffAsync(string repositoryRoot, string path, bool staged, string? originalPath = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// The directories git keeps its state in for the repository that contains <paramref name="directory"/>: the real
    /// git directory (a file named <c>.git</c> in a worktree points elsewhere) and the common one that holds the refs.
    /// Null when it is not in a repository.
    /// </summary>
    Task<GitDirectories?> GetGitDirectoriesAsync(string directory, CancellationToken cancellationToken = default);

    /// <summary>Puts the files as they are now into the index: changed, new and deleted alike (<c>git add -A</c>). Paths are relative to the root.</summary>
    Task<GitCommandResult> StageAsync(string repositoryRoot, IReadOnlyList<string> paths, CancellationToken cancellationToken = default);

    /// <summary>Takes the files out of the index again, keeping the working tree as it is (<c>git reset</c>).</summary>
    Task<GitCommandResult> UnstageAsync(string repositoryRoot, IReadOnlyList<string> paths, CancellationToken cancellationToken = default);

    /// <summary>
    /// Commits what is staged with <paramref name="message"/>. The repository's hooks run, with the login shell's PATH,
    /// and may take a while; the error is git's (or the hook's) last words when it fails.
    /// </summary>
    Task<GitCommandResult> CommitAsync(string repositoryRoot, string message, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the last commit with one that also has what is staged (<c>git commit --amend</c>); an empty
    /// <paramref name="message"/> keeps the old message.
    /// </summary>
    Task<GitCommandResult> AmendAsync(string repositoryRoot, string? message, CancellationToken cancellationToken = default);

    /// <summary>The full message of the last commit; null when there is none.</summary>
    Task<string?> GetLastCommitMessageAsync(string repositoryRoot, CancellationToken cancellationToken = default);

    /// <summary>Puts the working tree back to the index for these tracked files, throwing their unstaged changes away.</summary>
    Task<GitCommandResult> DiscardAsync(string repositoryRoot, IReadOnlyList<string> paths, CancellationToken cancellationToken = default);

    /// <summary>Deletes these untracked files and folders (<c>git clean -fd</c>, never ignored files).</summary>
    Task<GitCommandResult> DeleteUntrackedAsync(string repositoryRoot, IReadOnlyList<string> paths, CancellationToken cancellationToken = default);

    /// <summary>Local branches, then remote ones, each by name; the remotes' <c>HEAD</c> pointers are left out.</summary>
    Task<IReadOnlyList<GitBranch>> GetBranchesAsync(string repositoryRoot, CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks a branch out. A remote branch (<c>origin/feature</c>) becomes a local one of the same short name that
    /// follows it, or the local one that already exists.
    /// </summary>
    Task<GitCommandResult> SwitchBranchAsync(string repositoryRoot, string name, bool isRemote, CancellationToken cancellationToken = default);

    /// <summary>Starts a branch at HEAD and checks it out.</summary>
    Task<GitCommandResult> CreateBranchAsync(string repositoryRoot, string name, CancellationToken cancellationToken = default);

    /// <summary>Deletes a local branch; without <paramref name="force"/> git refuses one that is not merged.</summary>
    Task<GitCommandResult> DeleteBranchAsync(string repositoryRoot, string name, bool force, CancellationToken cancellationToken = default);

    /// <summary>True when the name is one git accepts for a branch (<c>git check-ref-format --branch</c>).</summary>
    Task<bool> IsValidBranchNameAsync(string repositoryRoot, string name, CancellationToken cancellationToken = default);

    /// <summary>Reads every remote (<c>git fetch --all --prune</c>).</summary>
    Task<GitCommandResult> FetchAsync(string repositoryRoot, CancellationToken cancellationToken = default);

    /// <summary>Brings the upstream's commits in (<c>git pull</c>, merging or rebasing as the repository is configured; a merge commit takes git's message).</summary>
    Task<GitCommandResult> PullAsync(string repositoryRoot, CancellationToken cancellationToken = default);

    /// <summary>Sends the branch to its upstream; a branch without one is pushed to the first remote and follows it from then on.</summary>
    Task<GitCommandResult> PushAsync(string repositoryRoot, CancellationToken cancellationToken = default);

    /// <summary>Puts every change, untracked files included, away in a new stash.</summary>
    Task<GitCommandResult> StashAsync(string repositoryRoot, string? message, CancellationToken cancellationToken = default);

    /// <summary>Applies the latest stash and drops it (git keeps it when it does not apply cleanly).</summary>
    Task<GitCommandResult> StashPopAsync(string repositoryRoot, CancellationToken cancellationToken = default);

    /// <summary>How many stashes there are.</summary>
    Task<int> GetStashCountAsync(string repositoryRoot, CancellationToken cancellationToken = default);

    /// <summary>The files a commit changed, against its first parent.</summary>
    Task<IReadOnlyList<GitCommitFile>> GetCommitFilesAsync(string repositoryRoot, string commit, CancellationToken cancellationToken = default);

    /// <summary>The diff one commit made to one file (against its first parent), ready to show; null when git fails.</summary>
    Task<GitFileDiff?> GetCommitFileDiffAsync(string repositoryRoot, string commit, string path, string? originalPath = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Full original and modified text of one file diff (working tree vs index, index vs HEAD, or commit vs parent)
    /// for an interactive diff editor; null when binary, oversized, or unsupported.
    /// </summary>
    Task<GitFileDiffPair?> GetFileDiffPairAsync(string repositoryRoot, string path, bool staged, string? originalPath = null, string? commit = null, CancellationToken cancellationToken = default) =>
        Task.FromResult<GitFileDiffPair?>(null);

    /// <summary>Every worktree linked to the repository (<c>git worktree list --porcelain</c>), main worktree first.</summary>
    Task<IReadOnlyList<GitWorktree>> GetWorktreesAsync(string repositoryRoot, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a git worktree at <paramref name="path"/>. When <paramref name="createBranch"/> is true, creates a new
    /// branch <paramref name="branch"/> starting from <paramref name="baseRef"/> (or HEAD when null). Otherwise checks out
    /// the existing local or remote branch <paramref name="branch"/>.
    /// </summary>
    Task<GitCommandResult> AddWorktreeAsync(
        string repositoryRoot,
        string path,
        string branch,
        string? baseRef = null,
        bool createBranch = true,
        bool isRemote = false,
        CancellationToken cancellationToken = default);

    /// <summary>Removes a linked worktree (<c>git worktree remove</c>); without <paramref name="force"/> git refuses dirty worktrees.</summary>
    Task<GitCommandResult> RemoveWorktreeAsync(string repositoryRoot, string path, bool force = false, CancellationToken cancellationToken = default);

    /// <summary>Cleans stale administrative files for deleted worktrees (<c>git worktree prune</c>).</summary>
    Task<GitCommandResult> PruneWorktreesAsync(string repositoryRoot, CancellationToken cancellationToken = default);

    /// <summary>
    /// Repairs bidirectional gitdir links between <paramref name="repositoryRoot"/> and its linked worktrees
    /// (<c>git worktree repair</c>), e.g. after moving or renaming the repository folder. Never deletes user files.
    /// </summary>
    Task<GitCommandResult> RepairWorktreesAsync(
        string repositoryRoot,
        IReadOnlyList<string>? worktreePaths = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new GitCommandResult(false, "Worktree repair is not supported on this git backend."));

    /// <summary>Full 40-character hash of <c>HEAD</c> in <paramref name="repositoryRoot"/>; null when unborn or unavailable.</summary>
    Task<string?> GetHeadHashAsync(string repositoryRoot, CancellationToken cancellationToken = default);

    /// <summary>
    /// Probes a linked worktree's git status, merge relationship to the repository's default branch, unpushed commits,
    /// and last commit timestamp for workspace cleanup evaluation.
    /// </summary>
    Task<GitWorkspaceCleanupProbe> ProbeWorkspaceCleanupAsync(
        string repositoryRoot,
        string worktreePath,
        string? baseRef = null,
        CancellationToken cancellationToken = default,
        bool allowObjectWrites = true);

    /// <summary>Detects any in-progress merge, rebase, cherry-pick, revert, squash-merge, sequencer run, or bisect operation and all unmerged paths (works in linked worktrees too).</summary>
    Task<GitOperationState> GetOperationStateAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
        Task.FromResult(GitOperationState.Idle);

    /// <summary>
    /// Detects in-progress repository operation state reusing already-known conflicted paths from
    /// <see cref="GetStatusAsync"/>, avoiding a redundant <c>git diff --diff-filter=U</c> subprocess on every refresh.
    /// </summary>
    Task<GitOperationState> GetOperationStateAsync(
        string repositoryRoot,
        IReadOnlyList<string>? knownConflictedPaths,
        CancellationToken cancellationToken = default) =>
        GetOperationStateAsync(repositoryRoot, cancellationToken);

    /// <summary>Merges <paramref name="branchName"/> into HEAD without spawning an interactive editor.</summary>
    Task<GitCommandResult> MergeAsync(string repositoryRoot, string branchName, CancellationToken cancellationToken = default) =>
        Task.FromResult(new GitCommandResult(false, "Merge is not supported on this git backend."));

    Task<GitCommandResult> MergeContinueAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
        Task.FromResult(new GitCommandResult(false, "Merge continue is not supported on this git backend."));

    Task<GitCommandResult> MergeAbortAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
        Task.FromResult(new GitCommandResult(false, "Merge abort is not supported on this git backend."));

    /// <summary>Rebases the current branch onto <paramref name="ontoRef"/>.</summary>
    Task<GitCommandResult> RebaseAsync(string repositoryRoot, string ontoRef, CancellationToken cancellationToken = default) =>
        Task.FromResult(new GitCommandResult(false, "Rebase is not supported on this git backend."));

    Task<GitCommandResult> RebaseContinueAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
        Task.FromResult(new GitCommandResult(false, "Rebase continue is not supported on this git backend."));

    Task<GitCommandResult> RebaseAbortAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
        Task.FromResult(new GitCommandResult(false, "Rebase abort is not supported on this git backend."));

    Task<GitCommandResult> RebaseSkipAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
        Task.FromResult(new GitCommandResult(false, "Rebase skip is not supported on this git backend."));

    /// <summary>Applies <paramref name="commitHash"/> onto HEAD via <c>git cherry-pick</c>.</summary>
    Task<GitCommandResult> CherryPickAsync(string repositoryRoot, string commitHash, CancellationToken cancellationToken = default) =>
        Task.FromResult(new GitCommandResult(false, "Cherry-pick is not supported on this git backend."));

    Task<GitCommandResult> CherryPickContinueAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
        Task.FromResult(new GitCommandResult(false, "Cherry-pick continue is not supported on this git backend."));

    Task<GitCommandResult> CherryPickAbortAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
        Task.FromResult(new GitCommandResult(false, "Cherry-pick abort is not supported on this git backend."));

    Task<GitCommandResult> RevertContinueAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
        Task.FromResult(new GitCommandResult(false, "Revert continue is not supported on this git backend."));

    Task<GitCommandResult> RevertAbortAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
        Task.FromResult(new GitCommandResult(false, "Revert abort is not supported on this git backend."));

    /// <summary>Undoes a <c>git merge --squash</c> by resetting index and conflicted files to HEAD (<c>git reset --merge</c>).</summary>
    Task<GitCommandResult> SquashMergeAbortAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
        Task.FromResult(new GitCommandResult(false, "Squash merge abort is not supported on this git backend."));

    /// <summary>Ends an in-progress bisection and returns to the branch it started on (<c>git bisect reset</c>).</summary>
    Task<GitCommandResult> BisectResetAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
        Task.FromResult(new GitCommandResult(false, "Bisect reset is not supported on this git backend."));

    /// <summary>Reads base (:1:), ours (:2:), theirs (:3:), and current working-tree text for a conflicted file.</summary>
    Task<GitConflictVersions?> GetConflictVersionsAsync(string repositoryRoot, string path, CancellationToken cancellationToken = default) =>
        Task.FromResult<GitConflictVersions?>(null);

    /// <summary>Resolves a conflicted file by taking our version and staging it.</summary>
    Task<GitCommandResult> ResolveConflictUseOursAsync(string repositoryRoot, string path, CancellationToken cancellationToken = default) =>
        Task.FromResult(new GitCommandResult(false, "Conflict resolution is not supported on this git backend."));

    /// <summary>Resolves a conflicted file by taking their version and staging it.</summary>
    Task<GitCommandResult> ResolveConflictUseTheirsAsync(string repositoryRoot, string path, CancellationToken cancellationToken = default) =>
        Task.FromResult(new GitCommandResult(false, "Conflict resolution is not supported on this git backend."));

    /// <summary>Marks a manually edited conflicted file as resolved (<c>git add</c>).</summary>
    Task<GitCommandResult> MarkConflictResolvedAsync(string repositoryRoot, string path, CancellationToken cancellationToken = default) =>
        StageAsync(repositoryRoot, [path], cancellationToken);

    /// <summary>
    /// Summarizes commits ahead/behind and per-file added/deleted line counts comparing <paramref name="headRef"/>
    /// against <paramref name="baseRef"/> (uses merge-base semantics when <paramref name="useThreeDot"/> is true, or direct A..B diff when false).
    /// </summary>
    Task<GitBranchDiffSummary?> GetBranchDiffSummaryAsync(
        string repositoryRoot,
        string baseRef,
        string headRef,
        bool useThreeDot = true,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<GitBranchDiffSummary?>(null);

    /// <summary>Reads the unified diff of one file between <paramref name="baseRef"/> and <paramref name="headRef"/>.</summary>
    Task<GitFileDiff?> GetRefFileDiffAsync(
        string repositoryRoot,
        string baseRef,
        string headRef,
        string path,
        string? originalPath = null,
        bool useThreeDot = true,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<GitFileDiff?>(null);

    /// <summary>Reads full original and modified text of one file between <paramref name="baseRef"/> and <paramref name="headRef"/>.</summary>
    Task<GitFileDiffPair?> GetRefFileDiffPairAsync(
        string repositoryRoot,
        string baseRef,
        string headRef,
        string path,
        string? originalPath = null,
        bool useThreeDot = true,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<GitFileDiffPair?>(null);

    /// <summary>Applies only the selected file paths from <paramref name="sourceRef"/> into the working tree and index of <paramref name="repositoryRoot"/>.</summary>
    Task<GitCommandResult> CheckoutFilesFromRefAsync(
        string repositoryRoot,
        string sourceRef,
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new GitCommandResult(false, "Selective file checkout is not supported on this git backend."));

    // Moving a repository between computers (design/27-跨设备分支工作区与设备智能体.md §6.2).

    /// <summary>Clones <paramref name="url"/> into <paramref name="targetDirectory"/> (which must not exist), with this computer's credentials.</summary>
    Task<GitCommandResult> CloneAsync(string url, string targetDirectory, CancellationToken cancellationToken = default) =>
        Task.FromResult(new GitCommandResult(false, "Cloning is not supported on this git backend."));

    /// <summary>Every branch and tag with the commit it points at (<c>refs/heads/main</c> → sha).</summary>
    Task<IReadOnlyList<GitRefTip>> GetRefTipsAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<GitRefTip>>([]);

    /// <summary>Whether the repository has the commit <paramref name="sha"/>.</summary>
    Task<bool> HasCommitAsync(string repositoryRoot, string sha, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    /// <summary>
    /// Writes a bundle of <paramref name="refs"/> (branches, tags, or <c>--all</c>) without the history reachable from
    /// <paramref name="exclude"/> commits; succeeds with nothing written when there is nothing new to send.
    /// </summary>
    Task<GitBundleResult> CreateBundleAsync(string repositoryRoot, string bundlePath, IReadOnlyList<string> refs, IReadOnlyList<string> exclude, CancellationToken cancellationToken = default) =>
        Task.FromResult(new GitBundleResult(false, false, "Bundles are not supported on this git backend."));

    /// <summary>Checks a bundle, then fetches its branches into <c>refs/octopus/incoming/*</c> and its tags.</summary>
    Task<GitCommandResult> FetchBundleAsync(string repositoryRoot, string bundlePath, CancellationToken cancellationToken = default) =>
        Task.FromResult(new GitCommandResult(false, "Bundles are not supported on this git backend."));

    /// <summary>
    /// <c>git merge --squash</c>: the branch's changes staged on the current branch, not committed (leaves
    /// <c>SQUASH_MSG</c>; conflicts stay for the person, undone with <see cref="SquashMergeAbortAsync"/>).
    /// </summary>
    Task<GitCommandResult> SquashMergeAsync(string repositoryRoot, string branchName, CancellationToken cancellationToken = default) =>
        Task.FromResult(new GitCommandResult(false, "Squash merge is not supported on this git backend."));

    /// <summary>The short summary of <c>git diff --shortstat from..to</c> ("3 files changed, 10 insertions(+)"); null when it fails.</summary>
    Task<string?> GetDiffStatAsync(string repositoryRoot, string from, string to, CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(null);

    /// <summary>Points the ref <paramref name="name"/> (full, under <c>refs/</c>) at <paramref name="sha"/>.</summary>
    Task<GitCommandResult> UpdateRefAsync(string repositoryRoot, string name, string sha, CancellationToken cancellationToken = default) =>
        Task.FromResult(new GitCommandResult(false, "Refs are not supported on this git backend."));

    /// <summary>Deletes the ref <paramref name="name"/> (full, under <c>refs/</c>).</summary>
    Task<GitCommandResult> DeleteRefAsync(string repositoryRoot, string name, CancellationToken cancellationToken = default) =>
        Task.FromResult(new GitCommandResult(false, "Refs are not supported on this git backend."));

    /// <summary>Checks a bundle, then fetches its <paramref name="sourceRef"/> (e.g. <c>HEAD</c>) into <paramref name="targetRef"/> (forced).</summary>
    Task<GitCommandResult> FetchBundleRefAsync(string repositoryRoot, string bundlePath, string sourceRef, string targetRef, CancellationToken cancellationToken = default) =>
        Task.FromResult(new GitCommandResult(false, "Bundles are not supported on this git backend."));

    /// <summary>Points the remote <paramref name="remote"/> at <paramref name="url"/>, adding it when missing.</summary>
    Task<GitCommandResult> SetRemoteUrlAsync(string repositoryRoot, string remote, string url, CancellationToken cancellationToken = default) =>
        Task.FromResult(new GitCommandResult(false, "Remotes are not supported on this git backend."));
}

/// <summary>A branch or tag (<see cref="Name"/> is the full ref) and its commit.</summary>
public sealed record GitRefTip(string Name, string Sha);

/// <summary>A bundle written (<see cref="Written"/>), or nothing to send (<see cref="Succeeded"/> without it).</summary>
public sealed record GitBundleResult(bool Succeeded, bool Written, string? Error = null);

public sealed record GitBranchDiffFile(
    string Path,
    GitChangeKind Kind,
    int AddedLines,
    int DeletedLines,
    string? OriginalPath = null);

public sealed record GitBranchDiffSummary(
    string BaseRef,
    string HeadRef,
    int CommitsAhead,
    int CommitsBehind,
    int TotalAdded,
    int TotalDeleted,
    IReadOnlyList<GitBranchDiffFile> Files);

public enum GitOperationKind
{
    None,
    Merge,
    Rebase,
    CherryPick,
    Revert,
    /// <summary><c>git merge --squash</c> staged but uncommitted (<c>SQUASH_MSG</c>); no <c>MERGE_HEAD</c> exists.</summary>
    SquashMerge,
    /// <summary>A <c>git bisect</c> session (<c>BISECT_LOG</c>); HEAD is detached on a bisection commit.</summary>
    Bisect,
}

public sealed record GitOperationState(
    GitOperationKind Kind,
    string? TargetRef,
    IReadOnlyList<string> ConflictedPaths,
    int? RebaseStep = null,
    int? RebaseTotal = null)
{
    public static GitOperationState Idle { get; } = new(GitOperationKind.None, null, []);
    public bool IsActive => Kind != GitOperationKind.None || ConflictedPaths.Count > 0;
}

public sealed record GitConflictVersions(
    string Path,
    string BaseText,
    string OursText,
    string TheirsText,
    string WorkingText,
    bool HasBase,
    bool HasOurs,
    bool HasTheirs);

/// <param name="GitDirectory">Holds HEAD and index (per worktree).</param>
/// <param name="CommonDirectory">Holds refs and packed-refs; the same as <paramref name="GitDirectory"/> outside a linked worktree.</param>
public sealed record GitDirectories(string GitDirectory, string CommonDirectory);
