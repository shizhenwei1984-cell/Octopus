using Octopus.App.Common;
using Octopus.Core.Projects;
using Octopus.Git;

namespace Octopus.App.Services.Workspaces;

/// <summary>Filesystem and git-link health of a tracked branch workspace directory.</summary>
public enum WorkspacePathIssue
{
    None = 0,
    /// <summary>The workspace directory no longer exists on disk.</summary>
    Missing,
    /// <summary>The directory exists, but its linked git worktree metadata (<c>.git</c> / <c>gitdir</c>) is missing or broken.</summary>
    BrokenGitLink,
}

/// <summary>One tracked workspace that remains missing or broken after project relocation.</summary>
public sealed record WorktreeRepairIssue(
    string WorkspaceId,
    string WorkspaceName,
    string Path,
    WorkspacePathIssue Issue,
    string? Detail = null);

/// <summary>Summary of attempting <c>git worktree repair</c> after relocating a local project.</summary>
public sealed record WorktreeRepairReport(
    bool IsGitRepository,
    bool Attempted,
    int RepairedCount,
    IReadOnlyList<WorktreeRepairIssue> Issues,
    string? RepairError = null)
{
    public bool HasIssues => Issues.Count > 0 || !string.IsNullOrWhiteSpace(RepairError);
}

/// <summary>
/// Fast, zero-subprocess linked git worktree health inspection and non-destructive <c>git worktree repair</c>
/// coordination after relocating a local project folder.
/// </summary>
public static class WorktreeHealth
{
    private static readonly PathComparer PlatformPaths = new(!OperatingSystem.IsLinux());

    /// <summary>
    /// Inspects <paramref name="workspacePath"/> for missing directory or broken git worktree links without spawning git.
    /// When <paramref name="projectRoot"/> is a git repository, verifies the worktree links back to the same repository.
    /// </summary>
    public static WorkspacePathIssue Check(string? workspacePath, string? projectRoot = null, PathComparer? paths = null)
    {
        if (string.IsNullOrWhiteSpace(workspacePath))
        {
            return WorkspacePathIssue.Missing;
        }
        string fullWs;
        try
        {
            fullWs = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspacePath));
        }
        catch
        {
            return WorkspacePathIssue.Missing;
        }
        if (!Directory.Exists(fullWs))
        {
            return WorkspacePathIssue.Missing;
        }

        var comparer = paths ?? PlatformPaths;
        var dotGit = Path.Combine(fullWs, ".git");
        if (File.Exists(dotGit))
        {
            return ValidateLinkedWorktreeFile(fullWs, dotGit, projectRoot, comparer);
        }
        if (Directory.Exists(dotGit))
        {
            return File.Exists(Path.Combine(dotGit, "HEAD"))
                ? WorkspacePathIssue.None
                : WorkspacePathIssue.BrokenGitLink;
        }

        // Only require .git metadata inside a workspace directory when the owning project itself is a git repository.
        if (!string.IsNullOrWhiteSpace(projectRoot) && ResolveGitCommonDir(projectRoot) is not null)
        {
            return WorkspacePathIssue.BrokenGitLink;
        }
        return WorkspacePathIssue.None;
    }

    /// <summary>True when <paramref name="directory"/> is inside a git repository whose <c>.git</c> metadata resolves cleanly.</summary>
    public static bool HasValidGitMetadata(string? directory) => ResolveGitCommonDir(directory) is not null;

    /// <summary>
    /// Runs non-destructive <c>git worktree repair</c> on <paramref name="project"/> (when it is a git repository),
    /// covering both unmoved external worktrees and internal worktrees that moved along with the project folder.
    /// Never deletes user files or workspace records.
    /// </summary>
    public static async Task<WorktreeRepairReport> RepairAfterRelocateAsync(
        IGitService git,
        Project project,
        string? previousProjectPath,
        PathComparer? paths = null,
        CancellationToken cancellationToken = default)
    {
        var comparer = paths ?? PlatformPaths;
        if (!ProjectLocation.IsOnThisComputer(project) || string.IsNullOrWhiteSpace(project.Path) || !Directory.Exists(project.Path))
        {
            return new WorktreeRepairReport(false, false, 0, InspectWorkspaceIssues(project, null, comparer));
        }

        var repoRoot = await git.FindRepositoryRootAsync(project.Path, cancellationToken).ConfigureAwait(false);
        if (repoRoot is null)
        {
            return new WorktreeRepairReport(false, false, 0, InspectWorkspaceIssues(project, null, comparer));
        }

        var beforeBroken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ws in LocalWorkspaces(project))
        {
            if (Check(ws.Path, repoRoot, comparer) == WorkspacePathIssue.BrokenGitLink)
            {
                beforeBroken.Add(ws.Id);
            }
        }

        var candidates = new List<string>();
        var seen = new HashSet<string>(comparer);
        void AddCandidate(string? candidatePath)
        {
            if (string.IsNullOrWhiteSpace(candidatePath)) return;
            var normalized = TryFullPathOrRaw(candidatePath);
            if (!seen.Add(normalized)) return;
            if (Directory.Exists(normalized) && File.Exists(Path.Combine(normalized, ".git")))
            {
                candidates.Add(normalized);
            }
        }

        foreach (var ws in LocalWorkspaces(project))
        {
            AddCandidate(ws.Path);
        }

        var worktrees = await git.GetWorktreesAsync(repoRoot, cancellationToken).ConfigureAwait(false);
        var normalizedPrev = string.IsNullOrWhiteSpace(previousProjectPath) ? null : TryFullPathOrRaw(previousProjectPath);
        var normalizedNew = TryFullPathOrRaw(project.Path);
        var newIsInsideOld = normalizedPrev is not null
            && !comparer.Equals(normalizedPrev, normalizedNew)
            && comparer.IsUnderOrEqual(normalizedPrev, normalizedNew);

        foreach (var wt in worktrees)
        {
            if (wt.IsMain || wt.IsBare) continue;
            AddCandidate(wt.Path);
            if (normalizedPrev is not null)
            {
                var wtNormalized = TryFullPathOrRaw(wt.Path);
                if (comparer.IsUnderOrEqual(normalizedPrev, wtNormalized)
                    && !(newIsInsideOld && comparer.IsUnderOrEqual(normalizedNew, wtNormalized))
                    && TryRemapSubpath(normalizedPrev, normalizedNew, wtNormalized, out var remapped))
                {
                    AddCandidate(remapped);
                }
            }
        }

        var hasAnyLinkedWorktrees = LocalWorkspaces(project).Any()
            || worktrees.Any(w => !w.IsMain && !w.IsBare)
            || candidates.Count > 0;
        if (!hasAnyLinkedWorktrees)
        {
            return new WorktreeRepairReport(true, false, 0, []);
        }

        var repairResult = await git.RepairWorktreesAsync(repoRoot, candidates, cancellationToken).ConfigureAwait(false);

        var issues = InspectWorkspaceIssues(project, repoRoot, comparer);
        var brokenAfterIds = issues
            .Where(i => i.Issue == WorkspacePathIssue.BrokenGitLink)
            .Select(i => i.WorkspaceId)
            .ToHashSet(StringComparer.Ordinal);
        var repairedCount = beforeBroken.Count(id => !brokenAfterIds.Contains(id));

        return new WorktreeRepairReport(
            IsGitRepository: true,
            Attempted: true,
            RepairedCount: repairedCount,
            Issues: issues,
            RepairError: repairResult.Succeeded ? null : repairResult.Error);
    }

    // A workspace on another computer (design/27) has no folder here to check or repair.
    private static IEnumerable<ProjectWorkspace> LocalWorkspaces(Project project) =>
        project.Workspaces.Where(w => !w.IsOnOtherDevice());

    private static List<WorktreeRepairIssue> InspectWorkspaceIssues(Project project, string? repoRoot, PathComparer comparer)
    {
        var issues = new List<WorktreeRepairIssue>();
        foreach (var ws in LocalWorkspaces(project))
        {
            var issue = Check(ws.Path, repoRoot, comparer);
            if (issue != WorkspacePathIssue.None)
            {
                issues.Add(new WorktreeRepairIssue(ws.Id, ws.DisplayName, ws.Path, issue));
            }
        }
        return issues;
    }

    private static WorkspacePathIssue ValidateLinkedWorktreeFile(string workspacePath, string dotGitFile, string? projectRoot, PathComparer comparer)
    {
        try
        {
            var gitDir = ReadGitDirPointer(dotGitFile, workspacePath);
            if (gitDir is null || !Directory.Exists(gitDir) || !File.Exists(Path.Combine(gitDir, "HEAD")))
            {
                return WorkspacePathIssue.BrokenGitLink;
            }

            // Validate commondir (linked worktrees store a relative pointer like "../.." to the main .git dir).
            var commonDir = ResolveCommonDirFromGitDir(gitDir);
            if (commonDir is null || !Directory.Exists(commonDir) || !File.Exists(Path.Combine(commonDir, "HEAD")))
            {
                return WorkspacePathIssue.BrokenGitLink;
            }

            // Validate backpointer (<main>/.git/worktrees/<id>/gitdir -> <worktree>/.git) when present.
            var backpointerFile = Path.Combine(gitDir, "gitdir");
            if (File.Exists(backpointerFile))
            {
                var rawBack = File.ReadLines(backpointerFile).FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim();
                if (string.IsNullOrWhiteSpace(rawBack))
                {
                    return WorkspacePathIssue.BrokenGitLink;
                }
                var backDotGit = Path.IsPathRooted(rawBack)
                    ? Path.GetFullPath(rawBack)
                    : Path.GetFullPath(Path.Combine(gitDir, rawBack));
                var backParent = Path.GetDirectoryName(backDotGit);
                if (string.IsNullOrWhiteSpace(backParent)
                    || !comparer.Equals(SafeResolveRealPath(backParent), SafeResolveRealPath(workspacePath)))
                {
                    return WorkspacePathIssue.BrokenGitLink;
                }
            }

            // When the owning project root is a git repository, ensure this worktree belongs to that same repository
            // (catches worktrees still pointing at an old copy of the repo after relocation).
            if (!string.IsNullOrWhiteSpace(projectRoot) && ResolveGitCommonDir(projectRoot) is { } projectCommonDir)
            {
                if (!comparer.Equals(SafeResolveRealPath(commonDir), SafeResolveRealPath(projectCommonDir)))
                {
                    return WorkspacePathIssue.BrokenGitLink;
                }
            }

            return WorkspacePathIssue.None;
        }
        catch
        {
            return WorkspacePathIssue.BrokenGitLink;
        }
    }

    private static string? ResolveGitCommonDir(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return null;
        try
        {
            var current = new DirectoryInfo(Path.GetFullPath(directory));
            while (current is not null)
            {
                var dotGit = Path.Combine(current.FullName, ".git");
                if (Directory.Exists(dotGit))
                {
                    return File.Exists(Path.Combine(dotGit, "HEAD")) ? Path.TrimEndingDirectorySeparator(dotGit) : null;
                }
                if (File.Exists(dotGit))
                {
                    var gitDir = ReadGitDirPointer(dotGit, current.FullName);
                    if (gitDir is null || !Directory.Exists(gitDir)) return null;
                    var common = ResolveCommonDirFromGitDir(gitDir);
                    return common is not null && Directory.Exists(common) && File.Exists(Path.Combine(common, "HEAD"))
                        ? common
                        : null;
                }
                current = current.Parent;
            }
        }
        catch
        {
            // Unreadable directory: treat as non-git.
        }
        return null;
    }

    private static string? ReadGitDirPointer(string dotGitFile, string baseDir)
    {
        var line = File.ReadLines(dotGitFile).FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim();
        const string prefix = "gitdir:";
        if (line is null || !line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var target = line[prefix.Length..].Trim();
        if (target.Length == 0)
        {
            return null;
        }
        var resolved = Path.IsPathRooted(target)
            ? Path.GetFullPath(target)
            : Path.GetFullPath(Path.Combine(baseDir, target));
        return Path.TrimEndingDirectorySeparator(resolved);
    }

    private static string? ResolveCommonDirFromGitDir(string gitDir)
    {
        var commonDirFile = Path.Combine(gitDir, "commondir");
        if (!File.Exists(commonDirFile))
        {
            return gitDir;
        }
        var raw = File.ReadLines(commonDirFile).FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }
        var resolved = Path.IsPathRooted(raw)
            ? Path.GetFullPath(raw)
            : Path.GetFullPath(Path.Combine(gitDir, raw));
        return Path.TrimEndingDirectorySeparator(resolved);
    }

    private static bool TryRemapSubpath(string oldRoot, string newRoot, string fullPath, out string remapped)
    {
        remapped = "";
        try
        {
            var relative = Path.GetRelativePath(oldRoot, fullPath);
            if (string.IsNullOrEmpty(relative) || relative == ".")
            {
                remapped = newRoot;
                return true;
            }
            if (Path.IsPathRooted(relative)
                || relative == ".."
                || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
            {
                return false;
            }
            remapped = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(newRoot, relative)));
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string TryFullPathOrRaw(string path)
    {
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch { return path; }
    }

    private static string SafeResolveRealPath(string path)
    {
        try { return Path.TrimEndingDirectorySeparator(RealPath.Resolve(path)); }
        catch { return TryFullPathOrRaw(path); }
    }
}
