namespace Octopus.Core.Agents;

/// <summary>
/// How a terminal CLI accepts a private, per-session MCP server definition. Data, not code: the host supports a
/// fixed set of routes and fails closed for anything else. Null on <see cref="AgentDefinition.CliMcp"/> means the CLI
/// has no route Octopus can use without writing the user's global or project configuration.
/// </summary>
public sealed class AgentCliMcpCapability
{
    /// <summary>One of <see cref="AgentCliMcpModes"/>; any other value is unsupported and fails closed.</summary>
    public string? Mode { get; set; }

    /// <summary>
    /// Oldest CLI version whose private route is known to work. Nothing is attached below it or when the installed
    /// version is unknown. Null means the route does not require a version check.
    /// </summary>
    public string? MinVersion { get; set; }

    /// <summary>Where the route is documented, or why it is unsupported. For whoever maintains the definition.</summary>
    public string? Note { get; set; }

    /// <summary>
    /// Extra CLI arguments that pre-approve the collaboration server's tools for this session, so the agent never
    /// routes Octopus's first-party IPC through interactive approval or a remote approval review. Empty or null when
    /// the CLI auto-approves MCP tools on its own or has no such flag.
    /// </summary>
    public string[]? ApproveArgs { get; set; }
}

/// <summary>The private per-session CLI MCP routes the host knows how to generate.</summary>
public static class AgentCliMcpModes
{
    /// <summary>A private JSON file passed with <c>--mcp-config</c>.</summary>
    public const string ClaudeConfig = "claudeConfig";

    /// <summary><c>-c mcp_servers.*</c> overrides, with environment variables forwarded through <c>env_vars</c>.</summary>
    public const string CodexConfig = "codexConfig";

    /// <summary>A private Cursor plugin directory passed with <c>--plugin-dir</c>.</summary>
    public const string CursorPlugin = "cursorPlugin";

    /// <summary>Declared so an unsupported route can explain itself; never injected.</summary>
    public const string Unsupported = "unsupported";

    public static bool IsSupported(string? mode) =>
        mode is ClaudeConfig or CodexConfig or CursorPlugin;
}
