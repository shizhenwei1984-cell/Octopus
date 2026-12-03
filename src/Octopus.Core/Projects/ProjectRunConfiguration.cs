namespace Octopus.Core.Projects;

/// <summary>
/// A named Run/Test command configured on a project, launched relative to the active git worktree (or the project's
/// default directory when in the main workspace). Secret environment variable values are never persisted in
/// <c>projects.json</c>; only their keys are listed in <see cref="SecretEnvKeys"/> and their values live in
/// <c>ISecretStore</c>.
/// </summary>
public sealed class ProjectRunConfiguration
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Command { get; set; } = "";

    /// <summary>
    /// Working directory relative to the active worktree (or project root). Empty or null means the worktree/project root.
    /// </summary>
    public string? WorkingDirectory { get; set; }

    /// <summary>Non-secret environment variables persisted in <c>projects.json</c>.</summary>
    public Dictionary<string, string> Env { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Keys of secret environment variables whose values live exclusively in <c>ISecretStore</c>.
    /// Values are never written to <c>projects.json</c>.
    /// </summary>
    public List<string> SecretEnvKeys { get; set; } = [];

    public ProjectRunConfiguration Clone()
    {
        var secretKeys = SecretEnvKeys is null
            ? new List<string>()
            : SecretEnvKeys
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .Select(k => k.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToList();
        var secretSet = new HashSet<string>(secretKeys, StringComparer.Ordinal);
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Env is not null)
        {
            foreach (var (k, v) in Env)
            {
                if (!string.IsNullOrWhiteSpace(k) && !secretSet.Contains(k.Trim()))
                {
                    env[k.Trim()] = v ?? "";
                }
            }
        }
        return new ProjectRunConfiguration
        {
            Id = Id,
            Name = Name,
            Command = Command,
            WorkingDirectory = WorkingDirectory,
            Env = env,
            SecretEnvKeys = secretKeys,
        };
    }
}

/// <summary>Helpers for keying Run/Test configuration secret environment variables in <c>ISecretStore</c>.</summary>
public static class RunConfigSecrets
{
    public const string SecretServiceName = "Octopus/run-configs";

    public static string SecretName(string projectId, string configId, string envKey) =>
        $"{Uri.EscapeDataString(projectId)}/{Uri.EscapeDataString(configId)}/{Uri.EscapeDataString(envKey)}";
}

/// <summary>
/// Resolves and validates relative working directories for <see cref="ProjectRunConfiguration"/> against the active
/// worktree directory (or project root), preventing path traversal outside that root.
/// </summary>
public static class RunConfigurationPaths
{
    public static ProjectWorkspace? ResolveTargetWorkspace(Project project, string? workspaceId)
    {
        if (!ProjectLocation.IsOnThisComputer(project))
        {
            return null;
        }
        // Empty string explicitly selects the main project directory (matching IItemOpener.DefaultWorkspaceId).
        if (workspaceId is not null && workspaceId.Length == 0)
        {
            return null;
        }
        if (workspaceId is { Length: > 0 })
        {
            return project.Workspaces.FirstOrDefault(w => !w.IsOnOtherDevice() && string.Equals(w.Id, workspaceId, StringComparison.Ordinal));
        }
        if (project.ActiveItemId is { } activeId
            && project.Items.FirstOrDefault(i => string.Equals(i.Id, activeId, StringComparison.Ordinal))?.WorkspaceId is { Length: > 0 } activeWsId)
        {
            return project.Workspaces.FirstOrDefault(w => !w.IsOnOtherDevice() && string.Equals(w.Id, activeWsId, StringComparison.Ordinal));
        }
        return null;
    }

    public static bool TryResolveForProject(
        Project project,
        string? workspaceId,
        string? relativeWorkingDirectory,
        out ProjectWorkspace? workspace,
        out string resolvedDirectory,
        out string? error)
    {
        workspace = ResolveTargetWorkspace(project, workspaceId);
        var baseDir = workspace?.Path ?? project.Path;
        return TryResolveWorkingDirectory(baseDir, relativeWorkingDirectory, out resolvedDirectory, out error);
    }

    public static bool TryResolveWorkingDirectory(
        string baseDirectory,
        string? relativeWorkingDirectory,
        out string resolvedDirectory,
        out string? error)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory))
        {
            resolvedDirectory = "";
            error = "Project or worktree path is empty.";
            return false;
        }

        string normalizedBase;
        try
        {
            normalizedBase = TrimTrailingSeparator(Path.GetFullPath(baseDirectory));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            resolvedDirectory = "";
            error = ex.Message;
            return false;
        }

        if (string.IsNullOrWhiteSpace(relativeWorkingDirectory))
        {
            resolvedDirectory = normalizedBase;
            error = null;
            return true;
        }

        var trimmed = relativeWorkingDirectory.Trim();
        if (trimmed == ".")
        {
            resolvedDirectory = normalizedBase;
            error = null;
            return true;
        }

        if (Path.IsPathRooted(trimmed)
            || trimmed == "~"
            || trimmed.StartsWith("~/", StringComparison.Ordinal)
            || trimmed.StartsWith("~\\", StringComparison.Ordinal))
        {
            resolvedDirectory = "";
            error = "Working directory must be relative to the active worktree or project root.";
            return false;
        }

        var normalizedRelative = trimmed
            .Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar);

        string candidate;
        try
        {
            candidate = TrimTrailingSeparator(Path.GetFullPath(Path.Combine(normalizedBase, normalizedRelative)));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            resolvedDirectory = "";
            error = ex.Message;
            return false;
        }

        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var prefix = normalizedBase.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedBase
            : normalizedBase + Path.DirectorySeparatorChar;
        var isInside = string.Equals(candidate, normalizedBase, comparison)
            || candidate.StartsWith(prefix, comparison);

        if (!isInside)
        {
            resolvedDirectory = "";
            error = "Working directory cannot escape the active worktree or project root.";
            return false;
        }

        resolvedDirectory = candidate;
        error = null;
        return true;
    }

    private static string TrimTrailingSeparator(string path)
    {
        var root = Path.GetPathRoot(path);
        if (!string.IsNullOrEmpty(root) && string.Equals(path, root, StringComparison.OrdinalIgnoreCase))
        {
            return path;
        }
        return Path.TrimEndingDirectorySeparator(path);
    }
}
