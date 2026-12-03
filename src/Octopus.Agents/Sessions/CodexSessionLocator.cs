using System.Text.Json;
using System.Text.Json.Nodes;

namespace Octopus.Agents.Sessions;

/// <summary>
/// Finds the Codex configuration directory (<c>CODEX_HOME</c>) a saved session's rollout file lives in.
/// When a tab resumes a session created under another <c>CODEX_HOME</c> (for example, default <c>~/.codex</c>
/// while an Octopus managed account or provider overlay is active, or a wrapper launcher that points <c>codex</c>
/// at a sibling folder), <c>codex-acp</c> fails <c>session/load</c> with <c>no rollout found</c>. Pointing the
/// adapter at the directory holding the rollout lets it resume and replay the original conversation.
/// </summary>
public static class CodexSessionLocator
{
    private static readonly StringComparison FileNameComparison =
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    /// <summary>
    /// The <c>CODEX_HOME</c> directory holding <paramref name="sessionId"/> when it is not
    /// <paramref name="currentCodexHome"/> (or <c>~/.codex</c> when omitted); null when the current directory
    /// already holds it or no known directory does.
    /// </summary>
    public static string? FindOtherDirectory(
        string home,
        string? dataDirectory,
        string? currentCodexHome,
        string sessionId,
        IEnumerable<string>? extraCandidates = null)
    {
        if (!IsPlainId(sessionId) || string.IsNullOrWhiteSpace(home)) return null;

        var current = string.IsNullOrWhiteSpace(currentCodexHome)
            ? Path.Combine(home, ".codex")
            : ExpandHome(currentCodexHome.Trim(), home);
        if (Holds(current, sessionId)) return null;

        var seen = new HashSet<string>(PathKey.Comparer) { current };
        foreach (var directory in EnumerateCandidates(home, dataDirectory, extraCandidates))
        {
            var expanded = ExpandHome(directory, home);
            if (!seen.Add(expanded)) continue;
            if (Holds(expanded, sessionId)) return expanded;
        }
        return null;
    }

    public static bool Holds(string codexHome, string sessionId) =>
        FindRolloutFile(codexHome, sessionId) is not null;

    /// <summary>Finds the rollout <c>.jsonl</c> file for <paramref name="sessionId"/> under <paramref name="codexHome"/>/sessions.</summary>
    public static string? FindRolloutFile(string codexHome, string sessionId)
    {
        if (!IsPlainId(sessionId) || string.IsNullOrWhiteSpace(codexHome)) return null;
        var sessionsDir = Path.Combine(codexHome, "sessions");
        if (!Directory.Exists(sessionsDir)) return null;

        var suffix = $"-{sessionId}.jsonl";
        var exact = $"{sessionId}.jsonl";
        try
        {
            foreach (var file in Directory.EnumerateFiles(sessionsDir, $"*{sessionId}.jsonl", SearchOption.AllDirectories))
            {
                var name = Path.GetFileName(file);
                if (name.EndsWith(suffix, FileNameComparison) || string.Equals(name, exact, FileNameComparison))
                {
                    return file;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        return null;
    }

    private static IEnumerable<string> EnumerateCandidates(
        string home,
        string? dataDirectory,
        IEnumerable<string>? extraCandidates)
    {
        if (extraCandidates is not null)
        {
            foreach (var dir in extraCandidates)
            {
                if (!string.IsNullOrWhiteSpace(dir)) yield return dir.Trim();
            }
        }

        yield return Path.Combine(home, ".codex");

        if (!string.IsNullOrWhiteSpace(dataDirectory))
        {
            foreach (var sub in EnumerateSubdirectories(Path.Combine(dataDirectory, "accounts", "codex")))
            {
                yield return sub;
            }
            foreach (var sub in EnumerateSubdirectories(Path.Combine(dataDirectory, "provider-homes", "codex")))
            {
                yield return sub;
            }
            foreach (var remembered in ReadRememberedCodexHomes(Path.Combine(dataDirectory, "agent-accounts.json")))
            {
                yield return remembered;
            }
        }

        foreach (var sibling in EnumerateSiblingCodexDirectories(home))
        {
            yield return sibling;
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

    private static IEnumerable<string> EnumerateSiblingCodexDirectories(string home)
    {
        if (!Directory.Exists(home)) yield break;
        string[] dirs;
        try
        {
            dirs = Directory.GetDirectories(home, ".codex*");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            yield break;
        }
        foreach (var dir in dirs)
        {
            if (Directory.Exists(Path.Combine(dir, "sessions")))
            {
                yield return dir;
            }
        }
    }

    private static IEnumerable<string> ReadRememberedCodexHomes(string accountsFile)
    {
        if (!File.Exists(accountsFile)) yield break;
        List<string> results = [];
        try
        {
            if (JsonNode.Parse(File.ReadAllText(accountsFile)) is JsonObject root
                && root["codex"] is JsonArray list)
            {
                foreach (var node in list)
                {
                    if (node?.GetValue<string>() is { Length: > 0 } dir)
                    {
                        results.Add(dir);
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
        }
        foreach (var r in results) yield return r;
    }

    private static string ExpandHome(string path, string home)
    {
        if (path == "~") return home;
        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            return Path.Combine(home, path[2..]);
        }
        return path;
    }

    // The id is matched against rollout file names: letters, digits, '-' and '_' only, so it cannot escape sessions/.
    private static bool IsPlainId(string id) =>
        id.Length is > 0 and <= 128 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
