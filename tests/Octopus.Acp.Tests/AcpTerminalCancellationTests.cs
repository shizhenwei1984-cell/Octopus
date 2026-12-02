using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Acp.Protocol;

namespace Octopus.Acp.Tests;

public class AcpTerminalCancellationTests
{
    [Fact]
    public async Task Cancelled_v2_turn_cancels_owned_agent_terminal_without_touching_prior_terminal_or_session_reuse()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-acp-cancel-").FullName;
        System.Diagnostics.Process? ownedProcess = null;
        System.Diagnostics.Process? priorProcess = null;
        try
        {
            var ownedStarted = Path.Combine(tempDir, "owned-started");
            var ownedFinished = Path.Combine(tempDir, "owned-finished");
            var priorStarted = Path.Combine(tempDir, "prior-started");
            var priorFinished = Path.Combine(tempDir, "prior-finished");
            var terminalCancelSeen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

            using var clientToAgentServer = new AnonymousPipeServerStream(PipeDirection.In);
            using var clientToAgentClient = new AnonymousPipeClientStream(PipeDirection.Out, clientToAgentServer.ClientSafePipeHandle);
            using var agentToClientServer = new AnonymousPipeServerStream(PipeDirection.Out);
            using var agentToClientClient = new AnonymousPipeClientStream(PipeDirection.In, agentToClientServer.ClientSafePipeHandle);

            var serverTask = Task.Run(async () =>
            {
                using var reader = new StreamReader(clientToAgentServer, Encoding.UTF8);
                await using var writer = new StreamWriter(agentToClientServer, new UTF8Encoding(false)) { AutoFlush = true };

                async Task SendAsync(JsonObject node) => await writer.WriteLineAsync(node.ToJsonString());

                async Task<JsonElement> ReadMessageAsync()
                {
                    var line = await reader.ReadLineAsync();
                    Assert.False(line is null, "Mock ACP agent reached end of input.");
                    return JsonDocument.Parse(line!).RootElement.Clone();
                }

                static int RequestId(JsonElement message) => message.GetProperty("id").GetInt32();

                var initialize = await ReadMessageAsync();
                Assert.Equal("initialize", initialize.GetProperty("method").GetString());
                await SendAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = RequestId(initialize),
                    ["result"] = new JsonObject
                    {
                        ["protocolVersion"] = 2,
                        ["agentInfo"] = new JsonObject { ["name"] = "mock-agent", ["version"] = "1.0" },
                        ["agentCapabilities"] = new JsonObject(),
                    },
                });

                var sessionNew = await ReadMessageAsync();
                Assert.Equal("session/new", sessionNew.GetProperty("method").GetString());
                var promptResponseId = 0;
                await SendAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = RequestId(sessionNew),
                    ["result"] = new JsonObject { ["sessionId"] = "sess-cancel" },
                });

                priorProcess = StartMarkerProcess(tempDir, "prior", priorStarted, priorFinished, 2.0);
                await SendAsync(TerminalUpdate("term-prior", cancellable: true));

                var firstPrompt = await ReadMessageAsync();
                Assert.Equal("session/prompt", firstPrompt.GetProperty("method").GetString());
                promptResponseId = RequestId(firstPrompt);

                ownedProcess = StartMarkerProcess(tempDir, "owned", ownedStarted, ownedFinished, 1.5);
                await SendAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["method"] = "session/update",
                    ["params"] = new JsonObject
                    {
                        ["sessionId"] = "sess-cancel",
                        ["update"] = new JsonObject
                        {
                            ["sessionUpdate"] = "tool_call",
                            ["toolCallId"] = "term-owned",
                            ["title"] = "Run bounded wait",
                            ["kind"] = "execute",
                            ["status"] = "in_progress",
                            ["content"] = new JsonArray(new JsonObject
                            {
                                ["type"] = "terminal",
                                ["terminalId"] = "term-owned",
                            }),
                        },
                    },
                });
                await SendAsync(TerminalUpdate("term-owned", cancellable: false));

                var answeredFirstPrompt = false;
                while (true)
                {
                    var message = await ReadMessageAsync();
                    if (message.TryGetProperty("method", out var methodEl))
                    {
                        var method = methodEl.GetString();
                        if (method == "session/cancel")
                        {
                            await SendAsync(TerminalUpdate("term-owned", cancellable: true));
                            await SendAsync(new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = promptResponseId,
                                ["result"] = new JsonObject { ["stopReason"] = "cancelled" },
                            });
                            answeredFirstPrompt = true;
                            continue;
                        }
                        if (method == "terminal/cancel")
                        {
                            var terminalId = message.GetProperty("params").GetProperty("terminalId").GetString()!;
                            terminalCancelSeen.TrySetResult(terminalId);
                            KillProcess(terminalId == "term-owned" ? ownedProcess : priorProcess);
                            await SendAsync(new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = message.GetProperty("id").GetInt32(),
                                ["result"] = new JsonObject(),
                            });
                            continue;
                        }
                        if (method == "session/prompt")
                        {
                            Assert.True(answeredFirstPrompt);
                            await SendAsync(new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = RequestId(message),
                                ["result"] = new JsonObject { ["stopReason"] = "end_turn" },
                            });
                            return;
                        }
                    }
                }
            });

            await using var runtime = new AcpSessionRuntime(
                agentToClientClient,
                clientToAgentClient,
                new AcpSessionRuntimeOptions { PreferredProtocolVersion = 2 });

            var started = await runtime.StartSessionAsync(tempDir);
            Assert.Equal("sess-cancel", started.SessionId);

            var firstPromptTask = runtime.PromptAsync("run the bounded wait");
            Assert.True(await WaitForFileAsync(ownedStarted, TimeSpan.FromSeconds(3)), "The owned subprocess did not start.");
            Assert.True(await WaitForFileAsync(priorStarted, TimeSpan.FromSeconds(3)), "The prior subprocess did not start.");

            await runtime.CancelAsync();
            var cancelled = await firstPromptTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("cancelled", cancelled.StopReason);
            Assert.Equal("term-owned", await terminalCancelSeen.Task.WaitAsync(TimeSpan.FromSeconds(3)));

            var reused = await runtime.PromptAsync("continue the same session").WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("end_turn", reused.StopReason);
            await serverTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(await WaitForFileAsync(priorFinished, TimeSpan.FromSeconds(4)), "The prior terminal should have been left running.");
            Assert.False(File.Exists(ownedFinished), "The cancelled turn's subprocess ran to completion.");
        }
        finally
        {
            KillProcess(ownedProcess);
            KillProcess(priorProcess);
            ownedProcess?.Dispose();
            priorProcess?.Dispose();
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static JsonObject TerminalUpdate(string terminalId, bool cancellable)
    {
        var update = new JsonObject
        {
            ["sessionUpdate"] = "terminal_update",
            ["terminalId"] = terminalId,
            ["command"] = "bounded wait",
        };
        if (cancellable)
        {
            update["capabilities"] = new JsonObject { ["cancel"] = new JsonObject() };
        }
        return new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "session/update",
            ["params"] = new JsonObject
            {
                ["sessionId"] = "sess-cancel",
                ["update"] = update,
            },
        };
    }

    private static System.Diagnostics.Process StartMarkerProcess(string directory, string name, string startedPath, string finishedPath, double sleepSeconds)
    {
        var isWindows = OperatingSystem.IsWindows();
        var scriptPath = Path.Combine(directory, name + (isWindows ? ".cmd" : ".sh"));
        if (isWindows)
        {
            File.WriteAllText(scriptPath, $"@echo off\r\necho started>\"{startedPath}\"\r\ntimeout /t {Math.Ceiling(sleepSeconds)} /nobreak >nul\r\necho finished>\"{finishedPath}\"\r\n");
        }
        else
        {
            File.WriteAllText(scriptPath, $"printf started > {ShellQuote(startedPath)}\nsleep {sleepSeconds:0.0}\nprintf finished > {ShellQuote(finishedPath)}\n");
        }

        var psi = new ProcessStartInfo
        {
            FileName = isWindows ? "cmd.exe" : "/bin/sh",
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (isWindows)
        {
            psi.ArgumentList.Add("/c");
        }
        psi.ArgumentList.Add(scriptPath);
        return System.Diagnostics.Process.Start(psi) ?? throw new InvalidOperationException("Failed to start marker process.");
    }

    private static string ShellQuote(string path) => "'" + path.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static async Task<bool> WaitForFileAsync(string path, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(path)) return true;
            await Task.Delay(25);
        }
        return File.Exists(path);
    }

    private static void KillProcess(System.Diagnostics.Process? process)
    {
        try
        {
            if (process is { HasExited: false })
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch { }
    }
}
