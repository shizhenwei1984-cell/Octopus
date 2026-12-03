using System.Text.Json.Nodes;

namespace Octopus.App.Collab.Tools;

/// <summary>MCP tool <c>delegate_task</c> of the collaboration bus: its contract (name, description, schema, arguments).</summary>
public sealed class DelegateTaskTool : ICollabTool
{
    public string Name => "delegate_task";

    public string Description => "Assign a task asynchronously to another agent (e.g. 'codex', 'agy', 'claude') or to an existing session id. Spawning a new agent nests it visually under your session in Octopus and automatically notifies you upon completion. A local receipt includes task_id, session_id, thread_id and the creation delivery_id, including a deduplicated identical task; remote delegation follows the remote-host contract. A reply_thread with default status 'continue' keeps the task Running; 'agreed'/'blocked' finish it and 'needs_input' waits for your answer.";

    public JsonObject InputSchema => new()
    {
        ["type"] = "object",
        ["required"] = new JsonArray("target", "goal"),
        ["properties"] = new JsonObject
        {
            ["target"] = new JsonObject { ["type"] = "string", ["description"] = "Agent id/alias (e.g. 'codex', 'agy', 'claude') to spawn, OR an existing session_id to reuse." },
            ["goal"] = new JsonObject { ["type"] = "string", ["description"] = "Clear, self-contained task specification and expected output." },
            ["title"] = new JsonObject { ["type"] = "string", ["description"] = "Short title shown under your session in the sidebar and collab ribbon." },
            ["isolation"] = new JsonObject
            {
                ["type"] = "string",
                ["enum"] = new JsonArray("shared", "worktree", "read_only"),
                ["description"] = "Workspace isolation override. Omit to follow the user's global Octopus setting (default: shared). Use 'worktree' for isolated git branch edits or 'read_only' for audits/reviews.",
            },
            ["strict_isolation"] = new JsonObject
            {
                ["type"] = "boolean",
                ["description"] = "Opt in to host-enforced isolation. The host refuses with isolation_unavailable when it cannot guarantee confinement; worktree, read_only and shared stay best-effort. Default false.",
            },
            ["surface"] = new JsonObject
            {
                ["type"] = "string",
                ["enum"] = new JsonArray("gui", "terminal"),
                ["description"] = "Optional UI surface override ('gui' ACP or 'terminal' CLI). Defaults to Octopus settings.",
            },
            ["model"] = new JsonObject { ["type"] = "string", ["description"] = "Optional model id override for the target agent." },
            ["effort"] = new JsonObject { ["type"] = "string", ["description"] = "Optional reasoning effort override." },
            ["device"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Optional device_id from list_peers.devices: runs the agent on that other computer, in a new git worktree "
                    + "of your project there made from your current HEAD (always worktree isolation; nothing is merged back automatically).",
            },
            ["project_id"] = new JsonObject { ["type"] = "string", ["description"] = "Optional remote project id from list_peers.remote_projects: starts the agent on that other computer (isolation 'shared' only)." },
            ["account"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Optional account id configured for the target agent (Settings → Agents → Accounts). "
                    + "Only a newly spawned session can select one; an existing session keeps the account it started with. Omit to use the user's default.",
            },
            ["context_files"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject { ["type"] = "string" },
                ["description"] = "Optional list of relevant workspace file paths to highlight for the delegate.",
            },
            ["remote_guarantees"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("reply_correlation", "stop_reasons") },
                ["description"] = "Optional guarantees a delegate on another computer must have. Checked against that host before any work starts; omitted means best effort, which older hosts still serve. 'reply_correlation': the mirror follows this delivery through the host's structured turn attribution instead of the prompt text. 'stop_reasons': the host sends a typed stop kind so a manual stop, an ordinary end and a lost agent stay distinct.",
            },
            ["batch_id"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Optional: join an open batch you own (from batch_open). Its wake policy then decides when you hear about reports.",
            },
            ["stage"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Optional stage label stored on batch membership (for example 'build' or 'review'); milestone batches can match it.",
            },
        },
    };

    public Task<JsonObject> CallAsync(ICollabOperations ops, string callerItemId, CollabToolArgs args, CancellationToken ct)
    {
        if (!args.TryStringList("remote_guarantees", out var guarantees, out var guaranteeError))
        {
            return Task.FromResult(CollabToolResult.Error($"'remote_guarantees' {guaranteeError}."));
        }
        var batchId = args.PresentString("batch_id", out _, out var batchIdMalformed);
        if (batchIdMalformed && !args.IsNull("batch_id"))
        {
            return Task.FromResult(CollabToolResult.Error("'batch_id' must be a string when present."));
        }
        var strictIsolation = args.Bool("strict_isolation");
        if (args.Has("strict_isolation") && strictIsolation is null)
        {
            return Task.FromResult(CollabToolResult.Error("'strict_isolation' must be a boolean (true or false)."));
        }

        if (!args.TryNonBlankStringIfPresent("account", out var account, out var accountError))
        {
            return Task.FromResult(CollabToolResult.Error(accountError!));
        }
        if (!BatchToolArgs.TryOptionalString(args, "stage", out var stage, out var stageError))
        {
            return Task.FromResult(CollabToolResult.Error(stageError!));
        }
        return ops.DelegateTaskAsync(callerItemId, new CollabDelegateRequest(args.Str("target") ?? "", args.Str("goal") ?? "")
        {
            Title = args.Str("title"),
            Isolation = args.Str("isolation"),
            StrictIsolation = strictIsolation ?? false,
            Surface = args.Str("surface"),
            Model = args.Str("model"),
            Effort = args.Str("effort"),
            ContextFiles = args.StringList("context_files"),
            ProjectId = args.Str("project_id"),
            Device = args.Str("device"),
            RemoteGuarantees = guarantees,
            Account = account,
            BatchId = batchId,
            Stage = stage,
        }, ct);
    }
}
