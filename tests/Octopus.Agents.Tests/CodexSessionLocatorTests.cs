using Octopus.Agents.Sessions;

namespace Octopus.Agents.Tests;

public sealed class CodexSessionLocatorTests : IDisposable
{
    private const string SessionId = "01a2192c-80bf-7802-9cd8-52966842bd4c";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "octopus-codex-locator-" + Guid.NewGuid().ToString("N"));
    private readonly string _home;
    private readonly string _dataDir;

    public CodexSessionLocatorTests()
    {
        _home = Path.Combine(_root, "home");
        _dataDir = Path.Combine(_root, "data");
        Directory.CreateDirectory(_home);
        Directory.CreateDirectory(_dataDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private string Dir(params string[] parts)
    {
        var path = Path.Combine(parts);
        Directory.CreateDirectory(path);
        return path;
    }

    private static string WriteRollout(string codexHome, string sessionId, string? content = null)
    {
        var folder = Path.Combine(codexHome, "sessions", "2026", "12", "02");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"rollout-2026-12-02T10-00-00-{sessionId}.jsonl");
        File.WriteAllText(path, content ?? "{\"type\":\"session_meta\",\"payload\":{\"id\":\"" + sessionId + "\",\"cwd\":\"/work/proj\"}}\n");
        return path;
    }

    [Fact]
    public void Default_directory_holding_the_session_needs_no_override()
    {
        WriteRollout(Dir(_home, ".codex"), SessionId);
        Assert.Null(CodexSessionLocator.FindOtherDirectory(_home, _dataDir, null, SessionId));
    }

    [Fact]
    public void Native_codex_home_is_found_when_active_backend_is_provider_overlay()
    {
        var nativeHome = Dir(_home, ".codex");
        var providerHome = Dir(_dataDir, "provider-homes", "codex", "my-provider");
        WriteRollout(nativeHome, SessionId);

        Assert.Equal(nativeHome, CodexSessionLocator.FindOtherDirectory(_home, _dataDir, providerHome, SessionId));
    }

    [Fact]
    public void Managed_account_directory_holding_the_session_is_found()
    {
        Dir(_home, ".codex");
        var accountHome = Dir(_dataDir, "accounts", "codex", "work");
        WriteRollout(accountHome, SessionId);

        Assert.Equal(accountHome, CodexSessionLocator.FindOtherDirectory(_home, _dataDir, null, SessionId));
    }

    [Fact]
    public void Sibling_codex_directory_holding_the_session_is_found()
    {
        Dir(_home, ".codex");
        var sibling = Dir(_home, ".codex-work");
        WriteRollout(sibling, SessionId);

        Assert.Equal(sibling, CodexSessionLocator.FindOtherDirectory(_home, _dataDir, null, SessionId));
    }

    [Fact]
    public void Configured_directory_holding_the_session_needs_no_override()
    {
        var accountHome = Dir(_dataDir, "accounts", "codex", "work");
        WriteRollout(accountHome, SessionId);

        Assert.Null(CodexSessionLocator.FindOtherDirectory(_home, _dataDir, accountHome, SessionId));
    }

    [Fact]
    public void ReadTurnsFromFile_parses_user_assistant_and_tool_turns()
    {
        var nativeHome = Dir(_home, ".codex");
        var rollout = WriteRollout(
            nativeHome,
            SessionId,
            """
            {"timestamp":"2026-12-02T10:00:00Z","type":"session_meta","payload":{"id":"01a2192c-80bf-7802-9cd8-52966842bd4c","cwd":"/work/proj"}}
            {"timestamp":"2026-12-02T10:00:01Z","type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"Add shift logging"}]}}
            {"timestamp":"2026-12-02T10:00:02Z","type":"response_item","payload":{"type":"message","role":"assistant","content":[{"type":"output_text","text":"Sure, inspecting the project."}]}}
            """);

        Assert.Equal(rollout, CodexSessionLocator.FindRolloutFile(nativeHome, SessionId));
        var turns = CodexSessionSource.ReadTurnsFromFile(rollout);
        Assert.Equal(2, turns.Count);
        Assert.Equal(SessionTurnRole.User, turns[0].Role);
        Assert.Equal("Add shift logging", turns[0].Text);
        Assert.Equal(SessionTurnRole.Assistant, turns[1].Role);
        Assert.Equal("Sure, inspecting the project.", turns[1].Text);
    }

    [Theory]
    [InlineData("../s1")]
    [InlineData("a/b")]
    [InlineData("")]
    public void Ids_that_are_not_plain_are_refused(string id)
    {
        WriteRollout(Dir(_home, ".codex"), SessionId);
        Assert.False(CodexSessionLocator.Holds(Path.Combine(_home, ".codex"), id));
        Assert.Null(CodexSessionLocator.FindOtherDirectory(_home, _dataDir, null, id));
    }
}
