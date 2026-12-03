using Octopus.Platform;

namespace Octopus.Git.Tests;

/// <summary>
/// Moving a repository between computers (design/27): origin identity, ref tips, and sending only the missing commits
/// as a bundle into <c>refs/octopus/incoming/*</c>.
/// </summary>
public class GitTransferTests : IDisposable
{
    private sealed class PathEnvironment : ILoginEnvironment
    {
        public Task<IReadOnlyDictionary<string, string>> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string> { ["PATH"] = Environment.GetEnvironmentVariable("PATH") ?? "" });
    }

    private readonly string _root = Directory.CreateTempSubdirectory("octopus-gitxfer-").FullName;
    private readonly string? _git;
    private readonly GitService _service;
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    public GitTransferTests()
    {
        var locator = new Octopus.Platform.Unix.UnixExecutableLocator();
        _git = locator.FindAll("git", Environment.GetEnvironmentVariable("PATH")).FirstOrDefault();
        _service = new GitService(new ProcessRunner(), locator, new PathEnvironment());
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private string Git(string dir, params string[] args)
    {
        var result = new ProcessRunner().RunAsync(_git!, ["-C", dir, "-c", "commit.gpgsign=false", "-c", "core.hooksPath=/dev/null", .. args]).GetAwaiter().GetResult();
        Assert.True(result.Succeeded, result.StandardError);
        return result.StandardOutput.Trim();
    }

    private string Repo(string name)
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        Git(dir, "init", "-q", "-b", "main");
        Git(dir, "config", "user.name", "Tester");
        Git(dir, "config", "user.email", "t@example.com");
        return dir;
    }

    private string Commit(string dir, string file, string text)
    {
        File.WriteAllText(Path.Combine(dir, file), text);
        Git(dir, "add", ".");
        Git(dir, "commit", "-q", "-m", file);
        return Git(dir, "rev-parse", "HEAD");
    }

    [Theory]
    [InlineData("git@github.com:Org/Repo.git", "github.com/org/repo")]
    [InlineData("https://github.com/org/repo", "github.com/org/repo")]
    [InlineData("https://user:token@github.com/org/repo.git", "github.com/org/repo")]
    [InlineData("ssh://git@github.com:22/org/repo.git", "github.com/org/repo")]
    [InlineData("github.com:org/repo", "github.com/org/repo")]
    [InlineData("/srv/git/repo.git", "/srv/git/repo")]
    [InlineData("  ", null)]
    public void Normalize_gives_one_key_for_the_forms_of_a_remote(string url, string? expected) =>
        Assert.Equal(expected, RepoIdentity.Normalize(url));

    [Fact]
    public void StripCredentials_drops_passwords_but_keeps_an_ssh_user()
    {
        Assert.Equal("https://github.com/org/repo.git", RepoIdentity.StripCredentials("https://user:token@github.com/org/repo.git"));
        Assert.Equal("ssh://git@github.com/org/repo.git", RepoIdentity.StripCredentials("ssh://git@github.com/org/repo.git"));
        Assert.Equal("git@github.com:org/repo.git", RepoIdentity.StripCredentials("git@github.com:org/repo.git"));
    }

    [Fact]
    public void ReadOriginUrl_reads_the_config_of_a_worktree_through_its_common_directory()
    {
        if (_git is null) return;
        var repo = Repo("main");
        Commit(repo, "a.txt", "a");
        Git(repo, "remote", "add", "origin", "https://user:secret@example.com/Team/App.git");
        var worktree = Path.Combine(_root, "wt");
        Git(repo, "worktree", "add", "-q", "-b", "feat", worktree);

        Assert.Equal("https://example.com/Team/App.git", RepoIdentity.ReadOriginUrl(Path.Combine(worktree)));
        Assert.Equal("example.com/team/app", RepoIdentity.KeyOf(repo));
        Assert.Null(RepoIdentity.KeyOf(_root));
    }

    [Fact]
    public async Task A_bundle_bounded_by_the_receivers_tips_carries_only_new_commits_into_incoming_refs()
    {
        if (_git is null) return;
        var local = Repo("local");
        var shared = Commit(local, "a.txt", "a");
        var device = Path.Combine(_root, "device");
        Assert.True((await _service.CloneAsync(local, device, _ct)).Succeeded);

        // New work here the device lacks.
        Git(local, "checkout", "-q", "-b", "feat");
        var fresh = Commit(local, "b.txt", "b");
        Assert.False(await _service.HasCommitAsync(device, fresh, _ct));

        var deviceTips = await _service.GetRefTipsAsync(device, _ct);
        Assert.Contains(deviceTips, t => t.Sha == shared);

        var carrier = "refs/octopus/outgoing/test";
        Assert.True((await _service.UpdateRefAsync(local, carrier, fresh, _ct)).Succeeded);
        var bundle = Path.Combine(_root, "x.bundle");
        var made = await _service.CreateBundleAsync(local, bundle, [carrier], [shared], _ct);
        Assert.True(made.Succeeded, made.Error);
        Assert.True(made.Written);
        Assert.True((await _service.DeleteRefAsync(local, carrier, _ct)).Succeeded);

        var fetched = await _service.FetchBundleAsync(device, bundle, _ct);
        Assert.True(fetched.Succeeded, fetched.Error);
        Assert.True(await _service.HasCommitAsync(device, fresh, _ct));
        // The device's own branches did not move.
        Assert.Equal(shared, Git(device, "rev-parse", "main"));
    }

    [Fact]
    public async Task A_bundle_with_nothing_new_is_not_written()
    {
        if (_git is null) return;
        var local = Repo("local");
        var only = Commit(local, "a.txt", "a");
        var bundle = Path.Combine(_root, "empty.bundle");
        var made = await _service.CreateBundleAsync(local, bundle, ["main"], [only], _ct);
        Assert.True(made.Succeeded, made.Error);
        Assert.False(made.Written);
    }

    [Fact]
    public async Task Clone_refuses_a_folder_that_is_not_empty()
    {
        if (_git is null) return;
        var local = Repo("local");
        Commit(local, "a.txt", "a");
        var target = Path.Combine(_root, "busy");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "x"), "x");
        Assert.False((await _service.CloneAsync(local, target, _ct)).Succeeded);
    }

    [Fact]
    public async Task A_fetched_back_branch_squashes_into_uncommitted_changes_and_reports_its_diffstat()
    {
        if (_git is null) return;
        var repo = Repo("squash");
        var baseSha = Commit(repo, "a.txt", "a");
        Git(repo, "checkout", "-q", "-b", "octopus/device/mini/feat");
        Commit(repo, "b.txt", "b");
        var tip = Commit(repo, "c.txt", "c");
        Git(repo, "checkout", "-q", "main");

        Assert.Contains("2 files changed", await _service.GetDiffStatAsync(repo, baseSha, tip, _ct) ?? "", StringComparison.Ordinal);
        Assert.Null(await _service.GetDiffStatAsync(repo, "--output=x", tip, _ct));

        Assert.True((await _service.SquashMergeAsync(repo, "octopus/device/mini/feat", _ct)).Succeeded);
        Assert.Equal(baseSha, Git(repo, "rev-parse", "HEAD"));
        Assert.Contains("A  b.txt", Git(repo, "status", "--porcelain"), StringComparison.Ordinal);
        Assert.False((await _service.SquashMergeAsync(repo, "--abort", _ct)).Succeeded);
    }

    [Fact]
    public async Task Ref_updates_take_only_full_ref_names()
    {
        if (_git is null) return;
        var repo = Repo("refs");
        var sha = Commit(repo, "a.txt", "a");
        Assert.False((await _service.UpdateRefAsync(repo, "main2", sha, _ct)).Succeeded);
        Assert.True((await _service.UpdateRefAsync(repo, "refs/octopus/outgoing/x", sha, _ct)).Succeeded);
        Assert.Equal(sha, Git(repo, "rev-parse", "refs/octopus/outgoing/x"));
        Assert.True((await _service.DeleteRefAsync(repo, "refs/octopus/outgoing/x", _ct)).Succeeded);
        Assert.Equal("", Git(repo, "for-each-ref", "refs/octopus"));
    }
}
