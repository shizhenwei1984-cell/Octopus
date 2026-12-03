using Octopus.Agents.Signals;

namespace Octopus.Agents.Sessions;

/// <summary>
/// Finds the Claude configuration directory a saved session's transcript lives in. A launcher that wraps <c>claude</c>
/// (an account manager such as <c>rec</c>) picks the directory only for the CLI it spawns; the ACP adapter replays
/// <c>session/load</c> history from its own <c>CLAUDE_CONFIG_DIR</c> (default <c>~/.claude</c>), finds nothing, and still
/// answers success with an empty history, so the tab opens blank. Pointing the adapter at the directory that holds the
/// transcript makes it read the same file the CLI resumes.
/// </summary>
public static class ClaudeSessionLocator
{
    /// <summary>
    /// The directory holding the session's transcript when it is not the one a process with
    /// <paramref name="configDirVariable"/> would already read; null when that one has it, or no directory does.
    /// </summary>
    /// <param name="home">The user's home directory.</param>
    /// <param name="configDirVariable">The <c>CLAUDE_CONFIG_DIR</c> the adapter will start with; null or empty for none.</param>
    /// <param name="projectPath">The project working directory.</param>
    /// <param name="sessionId">The Claude session id.</param>
    /// <param name="dataDirectory">Optional Octopus data directory so managed accounts and provider homes are also searched.</param>
    public static string? FindOtherDirectory(
        string home,
        string? configDirVariable,
        string projectPath,
        string sessionId,
        string? dataDirectory = null)
    {
        if (!IsPlainId(sessionId) || string.IsNullOrWhiteSpace(projectPath) || string.IsNullOrWhiteSpace(home)) return null;

        var current = string.IsNullOrWhiteSpace(configDirVariable) ? Path.Combine(home, ".claude") : configDirVariable;
        if (Holds(current, projectPath, sessionId)) return null;

        var seen = new HashSet<string>(PathKey.Comparer) { current };
        foreach (var directory in EnumerateCandidates(home, configDirVariable, dataDirectory))
        {
            if (!seen.Add(directory)) continue;
            if (Holds(directory, projectPath, sessionId)) return directory;
        }
        return null;
    }

    public static bool Holds(string accountDirectory, string projectPath, string sessionId) =>
        FindTranscriptFile(accountDirectory, projectPath, sessionId) is not null;

    /// <summary>Finds the transcript <c>.jsonl</c> file for <paramref name="sessionId"/> under <paramref name="accountDirectory"/>.</summary>
    public static string? FindTranscriptFile(string accountDirectory, string projectPath, string sessionId)
    {
        if (!IsPlainId(sessionId) || string.IsNullOrWhiteSpace(accountDirectory) || string.IsNullOrWhiteSpace(projectPath)) return null;
        try
        {
            foreach (var folder in ClaudeProjectFolder.Candidates(accountDirectory, projectPath))
            {
                var path = Path.Combine(folder, sessionId + ".jsonl");
                if (File.Exists(path)) return path;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        return null;
    }

    private static IEnumerable<string> EnumerateCandidates(string home, string? configDirVariable, string? dataDirectory)
    {
        yield return Path.Combine(home, ".claude");

        if (!string.IsNullOrWhiteSpace(dataDirectory))
        {
            foreach (var sub in EnumerateSubdirectories(Path.Combine(dataDirectory, "accounts", "claude")))
            {
                yield return sub;
            }
            foreach (var sub in EnumerateSubdirectories(Path.Combine(dataDirectory, "provider-homes", "claude")))
            {
                yield return sub;
            }
        }

        foreach (var directory in ClaudeConfigDirectories.Find(home, configDirVariable))
        {
            yield return directory;
        }
    }

    private static IEnumerable<string> EnumerateSubdirectories(string parent)
    {
        if (!Directory.Exists(parent)) yield break;
        string[] dirs;
        try
        {
            dirs = Directory.GetDirectories(parent);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            yield break;
        }
        foreach (var dir in dirs)
        {
            yield return dir;
        }
    }

    // The id becomes a file name: letters, digits, '-' and '_' only, so it cannot leave the project folder.
    private static bool IsPlainId(string id) =>
        id.Length is > 0 and <= 128 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
