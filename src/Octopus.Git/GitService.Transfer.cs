namespace Octopus.Git;

// Moving a repository between computers: clone, ref tips, bundles (design/27-跨设备分支工作区与设备智能体.md §6.2, §8).
public sealed partial class GitService
{
    private static readonly TimeSpan TransferTimeout = TimeSpan.FromMinutes(30);

    /// <summary>Where a bundle's branches land in the receiving repository, so none of its own branches move.</summary>
    public const string IncomingRefPrefix = "refs/octopus/incoming/";

    /// <summary>Where a sender points a temporary ref at a single commit to bundle it; it lands under <see cref="IncomingRefPrefix"/>.</summary>
    public const string OutgoingRefPrefix = "refs/octopus/outgoing/";

    public async Task<GitCommandResult> CloneAsync(string url, string targetDirectory, CancellationToken cancellationToken = default)
    {
        if (Directory.Exists(targetDirectory) && Directory.EnumerateFileSystemEntries(targetDirectory).Any())
        {
            return new GitCommandResult(false, $"{targetDirectory} already exists and is not empty.");
        }
        var environment = await LongEnvironmentAsync(cancellationToken).ConfigureAwait(false);
        var result = await RunAsync(["clone", "-q", "--", url, targetDirectory], null, cancellationToken, TransferTimeout, environment).ConfigureAwait(false);
        return Failure(result) ?? GitCommandResult.Ok;
    }

    public async Task<IReadOnlyList<GitRefTip>> GetRefTipsAsync(string repositoryRoot, CancellationToken cancellationToken = default)
    {
        var result = await RunAsync(
            ["-C", repositoryRoot, "for-each-ref", "--format=%(objectname) %(refname)", "refs/heads", "refs/tags", "refs/remotes"],
            null, cancellationToken).ConfigureAwait(false);
        if (result is not { Succeeded: true }) return [];
        var tips = new List<GitRefTip>();
        foreach (var line in result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var space = line.IndexOf(' ');
            if (space > 0) tips.Add(new GitRefTip(line[(space + 1)..], line[..space]));
        }
        return tips;
    }

    public async Task<bool> HasCommitAsync(string repositoryRoot, string sha, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sha) || sha.StartsWith('-')) return false;
        var result = await RunAsync(["-C", repositoryRoot, "cat-file", "-e", sha + "^{commit}"], null, cancellationToken).ConfigureAwait(false);
        return result is { Succeeded: true };
    }

    public async Task<GitBundleResult> CreateBundleAsync(
        string repositoryRoot,
        string bundlePath,
        IReadOnlyList<string> refs,
        IReadOnlyList<string> exclude,
        CancellationToken cancellationToken = default)
    {
        if (refs.Count == 0) return new GitBundleResult(true, false);
        if (refs.Any(r => r.StartsWith('-') && r != "--all")) return new GitBundleResult(false, false, "A ref may not start with '-'.");
        string[] arguments = ["-C", repositoryRoot, "bundle", "create", "-q", bundlePath, .. refs, .. exclude.Where(e => !e.StartsWith('-')).Select(e => "^" + e)];
        var result = await RunAsync(arguments, null, cancellationToken, TransferTimeout).ConfigureAwait(false);
        if (result is { ExitCode: not 0 } && (result.StandardError.Contains("empty bundle", StringComparison.OrdinalIgnoreCase)
                                                || result.StandardError.Contains("Refusing to create empty bundle", StringComparison.OrdinalIgnoreCase)))
        {
            return new GitBundleResult(true, false);
        }
        return Failure(result) is { } failure ? new GitBundleResult(false, false, failure.Error) : new GitBundleResult(true, File.Exists(bundlePath));
    }

    public async Task<GitCommandResult> FetchBundleAsync(string repositoryRoot, string bundlePath, CancellationToken cancellationToken = default)
    {
        var verify = await RunAsync(["-C", repositoryRoot, "bundle", "verify", "-q", bundlePath], null, cancellationToken, TransferTimeout).ConfigureAwait(false);
        if (Failure(verify) is { } bad) return bad;
        var fetch = await RunAsync(
            ["-C", repositoryRoot, "fetch", "-q", "--no-write-fetch-head", bundlePath,
             "+refs/heads/*:" + IncomingRefPrefix + "*", "+" + OutgoingRefPrefix + "*:" + IncomingRefPrefix + "*", "+refs/tags/*:refs/tags/*"],
            null, cancellationToken, TransferTimeout).ConfigureAwait(false);
        return Failure(fetch) ?? GitCommandResult.Ok;
    }

    public async Task<GitCommandResult> SquashMergeAsync(string repositoryRoot, string branchName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(branchName) || branchName.StartsWith('-')) return new GitCommandResult(false, "Branch name is required.");
        return await RunLongAsync(["-C", repositoryRoot, "merge", "--squash", branchName.Trim()], cancellationToken).ConfigureAwait(false);
    }

    public async Task<string?> GetDiffStatAsync(string repositoryRoot, string from, string to, CancellationToken cancellationToken = default)
    {
        if (from.StartsWith('-') || to.StartsWith('-')) return null;
        var result = await RunAsync(["-C", repositoryRoot, "diff", "--shortstat", from, to], null, cancellationToken).ConfigureAwait(false);
        return result is { Succeeded: true } ? result.StandardOutput.Trim() : null;
    }

    public async Task<GitCommandResult> UpdateRefAsync(string repositoryRoot, string name, string sha, CancellationToken cancellationToken = default)
    {
        if (!name.StartsWith("refs/", StringComparison.Ordinal) || sha.StartsWith('-')) return new GitCommandResult(false, "Not a full ref name.");
        var result = await RunAsync(["-C", repositoryRoot, "update-ref", name, sha], null, cancellationToken).ConfigureAwait(false);
        return Failure(result) ?? GitCommandResult.Ok;
    }

    public async Task<GitCommandResult> DeleteRefAsync(string repositoryRoot, string name, CancellationToken cancellationToken = default)
    {
        if (!name.StartsWith("refs/", StringComparison.Ordinal)) return new GitCommandResult(false, "Not a full ref name.");
        var result = await RunAsync(["-C", repositoryRoot, "update-ref", "-d", name], null, cancellationToken).ConfigureAwait(false);
        return Failure(result) ?? GitCommandResult.Ok;
    }

    public async Task<GitCommandResult> FetchBundleRefAsync(string repositoryRoot, string bundlePath, string sourceRef, string targetRef, CancellationToken cancellationToken = default)
    {
        if (sourceRef.StartsWith('-') || !targetRef.StartsWith("refs/", StringComparison.Ordinal)) return new GitCommandResult(false, "Not a ref.");
        var verify = await RunAsync(["-C", repositoryRoot, "bundle", "verify", "-q", bundlePath], null, cancellationToken, TransferTimeout).ConfigureAwait(false);
        if (Failure(verify) is { } bad) return bad;
        var fetch = await RunAsync(["-C", repositoryRoot, "fetch", "-q", "--no-write-fetch-head", bundlePath, "+" + sourceRef + ":" + targetRef],
            null, cancellationToken, TransferTimeout).ConfigureAwait(false);
        return Failure(fetch) ?? GitCommandResult.Ok;
    }

    public async Task<GitCommandResult> SetRemoteUrlAsync(string repositoryRoot, string remote, string url, CancellationToken cancellationToken = default)
    {
        var set = await RunAsync(["-C", repositoryRoot, "remote", "set-url", remote, url], null, cancellationToken).ConfigureAwait(false);
        if (set is { Succeeded: true }) return GitCommandResult.Ok;
        var add = await RunAsync(["-C", repositoryRoot, "remote", "add", remote, url], null, cancellationToken).ConfigureAwait(false);
        return Failure(add) ?? GitCommandResult.Ok;
    }
}
