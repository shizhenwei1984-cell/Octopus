namespace Octopus.Git;

/// <summary>
/// Tells whether two folders on different computers hold the same repository (design/27-跨设备分支工作区与设备智能体.md
/// §6.2): by the <c>origin</c> remote, read straight from the repository's config (no git process), normalized so the
/// SSH and HTTPS forms of one remote compare equal.
/// </summary>
public static class RepoIdentity
{
    /// <summary>The origin of the repository holding <paramref name="directory"/>, without credentials; null when none.</summary>
    public static string? ReadOriginUrl(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return null;
        try
        {
            var config = FindConfig(directory);
            var raw = config is null ? null : ReadRemoteUrl(config, "origin");
            return raw is null ? null : StripCredentials(raw);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// <c>host/owner/name</c> in lower case for a remote URL (<c>git@github.com:Org/Repo.git</c>,
    /// <c>https://user@github.com/org/repo</c> and <c>ssh://git@github.com:22/org/repo.git</c> all give
    /// <c>github.com/org/repo</c>); a local path gives the path without a trailing <c>.git</c>. Null for blank input.
    /// </summary>
    public static string? Normalize(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var text = url.Trim();
        string host;
        string path;
        if (text.Contains("://", StringComparison.Ordinal) && Uri.TryCreate(text, UriKind.Absolute, out var uri) && !uri.IsFile)
        {
            host = uri.Host;
            path = uri.AbsolutePath;
        }
        else if (TrySplitScp(text, out var scpHost, out var scpPath))
        {
            host = scpHost;
            path = scpPath;
        }
        else
        {
            // A path on disk (or file:// URL): compared as written.
            var local = text.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ? text["file://".Length..] : text;
            local = local.Replace('\\', '/').TrimEnd('/');
            return TrimGit(local).ToLowerInvariant();
        }
        path = TrimGit(path.Replace('\\', '/').Trim('/'));
        return path.Length == 0 ? host.ToLowerInvariant() : (host + "/" + path).ToLowerInvariant();
    }

    /// <summary>The identity of the repository holding <paramref name="directory"/>; null when it has no origin.</summary>
    public static string? KeyOf(string? directory) => Normalize(ReadOriginUrl(directory));

    /// <summary>Removes <c>user:password@</c> from an HTTP(S) or SSH URL so a token never travels.</summary>
    public static string StripCredentials(string url)
    {
        var trimmed = url.Trim();
        if (!trimmed.Contains("://", StringComparison.Ordinal) || !Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.UserInfo))
        {
            return trimmed;
        }
        // Keep an SSH user (git@), which is not a secret; drop anything with a password.
        if (uri.Scheme is "ssh" && !uri.UserInfo.Contains(':')) return trimmed;
        var builder = new UriBuilder(uri) { UserName = "", Password = "" };
        return builder.Uri.GetComponents(UriComponents.AbsoluteUri, UriFormat.UriEscaped);
    }

    private static bool TrySplitScp(string text, out string host, out string path)
    {
        // user@host:path or host:path (not C:\ drive letters, not paths with a slash before the colon).
        host = path = "";
        var colon = text.IndexOf(':');
        if (colon <= 1) return false;
        var slash = text.IndexOf('/');
        if (slash >= 0 && slash < colon) return false;
        var left = text[..colon];
        var at = left.LastIndexOf('@');
        host = at >= 0 ? left[(at + 1)..] : left;
        path = text[(colon + 1)..];
        return host.Length > 0;
    }

    private static string TrimGit(string path) =>
        path.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? path[..^4] : path;

    private static string? FindConfig(string directory)
    {
        var current = new DirectoryInfo(Path.GetFullPath(directory));
        while (current is not null)
        {
            var dotGit = Path.Combine(current.FullName, ".git");
            if (Directory.Exists(dotGit)) return ConfigIn(dotGit);
            if (File.Exists(dotGit))
            {
                // A worktree or submodule: ".git" names the git directory; a worktree's shares the common one's config.
                var pointer = File.ReadLines(dotGit).FirstOrDefault(l => l.StartsWith("gitdir:", StringComparison.Ordinal));
                if (pointer is null) return null;
                var gitDir = pointer["gitdir:".Length..].Trim();
                if (!Path.IsPathRooted(gitDir)) gitDir = Path.GetFullPath(Path.Combine(current.FullName, gitDir));
                var commonFile = Path.Combine(gitDir, "commondir");
                if (File.Exists(commonFile))
                {
                    var common = File.ReadAllText(commonFile).Trim();
                    if (!Path.IsPathRooted(common)) common = Path.GetFullPath(Path.Combine(gitDir, common));
                    return ConfigIn(common);
                }
                return ConfigIn(gitDir);
            }
            current = current.Parent;
        }
        return null;
    }

    private static string? ConfigIn(string gitDir)
    {
        var config = Path.Combine(gitDir, "config");
        return File.Exists(config) ? config : null;
    }

    private static string? ReadRemoteUrl(string configPath, string remote)
    {
        var header = "[remote \"" + remote + "\"]";
        var inSection = false;
        foreach (var rawLine in File.ReadLines(configPath))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] is '#' or ';') continue;
            if (line.StartsWith('['))
            {
                inSection = line.Equals(header, StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (!inSection) continue;
            var eq = line.IndexOf('=');
            if (eq > 0 && line[..eq].Trim().Equals("url", StringComparison.OrdinalIgnoreCase))
            {
                var value = line[(eq + 1)..].Trim().Trim('"');
                return value.Length > 0 ? value : null;
            }
        }
        return null;
    }
}
