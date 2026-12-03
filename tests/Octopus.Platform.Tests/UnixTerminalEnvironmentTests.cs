using Octopus.Platform.Linux;
using Octopus.Platform.MacOS;
using Octopus.Platform.Unix;

namespace Octopus.Platform.Tests;

public class UnixTerminalEnvironmentTests
{
    private sealed class Env(Dictionary<string, string> snapshot, string lang = "fallback.UTF-8")
        : UnixTerminalEnvironmentBase(snapshot, "9.9")
    {
        protected override string GetDefaultLang() => lang;
    }

    [Fact]
    public void Strips_host_variables_and_keeps_others()
    {
        var env = new Env(new()
        {
            ["PATH"] = "/bin",
            ["HOME"] = "/h",
            ["LANG"] = "en_US.UTF-8",
            ["OCTOPUS_TOKEN"] = "x",
            ["TKCODE_X"] = "x",
            ["TMUX"] = "x",
            ["TMUX_PANE"] = "x",
            ["TERMCAP"] = "x",
            ["SHLVL"] = "2",
            ["PWD"] = "/stale",
            ["OLDPWD"] = "/older",
            ["__CFBundleIdentifier"] = "x",
            ["XPC_FLAGS"] = "x",
            ["ITERM_SESSION_ID"] = "x",
            ["VSCODE_PID"] = "1",
            ["DOTNET_STARTUP_HOOKS"] = "x",
            ["COR_ENABLE_PROFILING"] = "1",
            ["WT_SESSION"] = "x",
        }).Build();
        Assert.Equal(new[] { "HOME", "LANG", "PATH", "COLORTERM", "TERM", "TERM_PROGRAM", "TERM_PROGRAM_VERSION" }.Order(),
            env.Keys.Order());
        Assert.Equal("en_US.UTF-8", env["LANG"]);
    }

    [Fact]
    public void Sets_terminal_variables()
    {
        var env = new Env(new() { ["TERM"] = "dumb", ["TERM_PROGRAM"] = "Apple_Terminal" }).Build();
        Assert.Equal("xterm-256color", env["TERM"]);
        Assert.Equal("truecolor", env["COLORTERM"]);
        Assert.Equal("Octopus", env["TERM_PROGRAM"]);
        Assert.Equal("9.9", env["TERM_PROGRAM_VERSION"]);
    }

    [Fact]
    public void Fills_missing_lang_and_extra_wins()
    {
        var env = new Env(new() { ["PATH"] = "/bin" }).Build(new Dictionary<string, string>
        {
            ["TERM"] = "screen",
            ["FOO"] = "1",
        });
        Assert.Equal("fallback.UTF-8", env["LANG"]);
        Assert.Equal("screen", env["TERM"]);
        Assert.Equal("1", env["FOO"]);
    }

    [Fact]
    public void Linux_keeps_non_utf8_lang_but_fills_missing()
    {
        Assert.Equal("C", new LinuxTerminalEnvironment(new Dictionary<string, string> { ["LANG"] = "C" }).Build()["LANG"]);
        Assert.Equal("C.UTF-8", new LinuxTerminalEnvironment(new Dictionary<string, string>()).Build()["LANG"]);
    }

    [Fact]
    public void Mac_apple_locale_mapping()
    {
        Assert.Equal("zh_CN.UTF-8", MacTerminalEnvironment.LangFromAppleLocale("zh_CN\n", _ => true));
        Assert.Equal("en_US.UTF-8", MacTerminalEnvironment.LangFromAppleLocale("xx_YY", _ => false));
        Assert.Equal("en_GB.UTF-8", MacTerminalEnvironment.LangFromAppleLocale("en_GB@rg=cnzzzz", n => n == "en_GB.UTF-8"));
    }

    [Fact]
    public void Parsers()
    {
        Assert.Equal("/bin/zsh", MacShellResolver.ParseDsclOutput("UserShell: /bin/zsh\n"));
        Assert.Null(MacShellResolver.ParseDsclOutput("nothing"));
        Assert.Equal("/usr/bin/fish", LinuxShellResolver.ParsePasswdLine("u:x:1000:1000:U:/home/u:/usr/bin/fish\n"));
        var parsed = UnixLoginEnvironment.Parse("banner\nMK" + "A=1\0B=x=y\0", "MK");
        Assert.Equal("1", parsed!["A"]);
        Assert.Equal("x=y", parsed["B"]);
        Assert.Null(UnixLoginEnvironment.Parse("A=1\0", "MK"));
    }

    [Fact]
    public async Task UnixLoginEnvironment_refresh_reloads_login_shell_and_updates_cached_snapshot()
    {
        var currentPath = "/usr/bin";
        var calls = 0;
        var runner = new StubProcessRunner((_, args) =>
        {
            calls++;
            var cmd = args.Last();
            var start = cmd.IndexOf("__OCTOPUS_ENV_", StringComparison.Ordinal);
            var end = cmd.IndexOf('\'', start);
            var marker = cmd[start..end];
            return new ProcessResult(0, $"{marker}PATH={currentPath}\0HOME=/home/octo\0", "", false);
        });
        var env = new UnixLoginEnvironment(new StubShellResolver(), runner);

        var first = await env.GetAsync();
        Assert.Equal("/usr/bin", first["PATH"]);
        Assert.Equal(1, calls);

        // Cached GetAsync does not spawn the login shell again.
        currentPath = "/home/octo/.local/bin:/usr/bin";
        var cached = await env.GetAsync();
        Assert.Equal("/usr/bin", cached["PATH"]);
        Assert.Equal(1, calls);

        // RefreshAsync re-queries the login shell and replaces the cached snapshot for future GetAsync calls.
        var refreshed = await env.RefreshAsync();
        Assert.Equal("/home/octo/.local/bin:/usr/bin", refreshed["PATH"]);
        Assert.Equal(2, calls);

        var afterRefresh = await env.GetAsync();
        Assert.Equal("/home/octo/.local/bin:/usr/bin", afterRefresh["PATH"]);
        Assert.Equal(2, calls);
    }

    private sealed class StubShellResolver : IShellResolver
    {
        private static readonly ShellInfo Bash = new("/bin/bash", "bash", ShellKind.Posix);
        public ShellInfo GetDefaultShell() => Bash;
        public IReadOnlyList<ShellInfo> GetAvailableShells() => [Bash];
        public ShellInfo? Describe(string pathOrName) => Bash;
        public IReadOnlyList<string> GetInteractiveArguments(ShellInfo shell) => ["-l"];
        public IReadOnlyList<string> GetCommandArguments(ShellInfo shell, string commandLine) => ["-l", "-i", "-c", commandLine];
    }

    private sealed class StubProcessRunner(Func<string, IReadOnlyList<string>, ProcessResult> handler) : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(string fileName, IEnumerable<string> arguments,
            IReadOnlyDictionary<string, string>? environment = null, string? workingDirectory = null,
            TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(handler(fileName, arguments.ToList()));
    }
}
