using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>GUI launch regressions driven through the real ACP runtime/parser over an in-memory wire fixture.</summary>
public sealed class AgentGuiAcpWireTests
{
    private static async Task WaitUntilAsync(Func<bool> predicate, string what, int timeoutMs = 8000)
    {
        var end = Environment.TickCount64 + timeoutMs;
        while (!predicate() && Environment.TickCount64 < end)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Assert.True(predicate(), what);
    }

    [AvaloniaFact]
    public async Task Devin_v1_launch_effort_is_attempted_after_mode_and_before_the_first_prompt_without_being_reported_when_rejected()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-devin-wire-").FullName;
        var wire = new DevinV1WireSession.Server(rejectThoughtLevelWrite: true, initialThoughtLevel: "low");
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) => new DevinV1WireSession(plan, callbacks, wire);
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "devin", Path = "/usr/local/bin/devin" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "devin-wire");
        var item = AppHost.Get<IItemOpener>().OpenAgent("devin", new AgentLaunchOptions
        {
            Model = "swe-2-1-medium",
            Effort = "xhigh",
            Surface = AgentSurface.Gui,
            Prompt = "reply with the wire marker",
        })!;
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(
                () => wire.Calls.Any(c => c.Method == "session/prompt") && vm.State == AgentGuiState.Ready,
                "the first prompt did not complete through the wire fixture");

            var ordered = wire.OrderedMethods().ToArray();
            Assert.Equal(["initialize", "session/new", "session/set_config_option", "session/set_config_option", "session/prompt"], ordered);
            var modeWrite = wire.Calls.First(c => c.Method == "session/set_config_option");
            var effortWrite = wire.Calls.Last(c => c.Method == "session/set_config_option");
            Assert.Equal("mode", modeWrite.ConfigId);
            Assert.Equal("ask", modeWrite.Value);
            Assert.Equal("thought_level", effortWrite.ConfigId);
            Assert.Equal("xhigh", effortWrite.Value);
            Assert.Null(effortWrite.Type);
            Assert.Equal("low", vm.Composer.SelectedEffortId);
            Assert.False(vm.Composer.ShowEffortSelector);
        }
        finally
        {
            factory.CreateOverride = null;
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await wire.DisposeAsync();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Devin_v1_launch_effort_already_reported_by_the_provider_gets_no_extra_mutation_before_the_first_prompt()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-devin-wire-").FullName;
        var wire = new DevinV1WireSession.Server(rejectThoughtLevelWrite: false, initialThoughtLevel: "xhigh");
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) => new DevinV1WireSession(plan, callbacks, wire);
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "devin", Path = "/usr/local/bin/devin" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "devin-wire");
        var item = AppHost.Get<IItemOpener>().OpenAgent("devin", new AgentLaunchOptions
        {
            Model = "swe-2-1-medium",
            Effort = "xhigh",
            Surface = AgentSurface.Gui,
            Prompt = "reply with the wire marker",
        })!;
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(
                () => wire.Calls.Any(c => c.Method == "session/prompt") && vm.State == AgentGuiState.Ready,
                "the first prompt did not complete through the wire fixture");

            Assert.Equal(
                ["initialize", "session/new", "session/set_config_option", "session/prompt"],
                wire.OrderedMethods().ToArray());
            Assert.DoesNotContain(wire.Calls, c => c.Method == "session/set_config_option" && c.ConfigId == "thought_level");
            Assert.Equal("xhigh", vm.Composer.SelectedEffortId);
        }
        finally
        {
            factory.CreateOverride = null;
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await wire.DisposeAsync();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Devin_v1_launch_effort_uses_the_session_config_snapshot_while_the_composer_is_still_rebuilding()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-devin-wire-").FullName;
        var wire = new DevinV1WireSession.Server(rejectThoughtLevelWrite: false, initialThoughtLevel: "low", deferEffortConfig: true, suppressConfigOptionUpdateEvents: true);
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) => new DevinV1WireSession(plan, callbacks, wire);
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "devin", Path = "/usr/local/bin/devin" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "devin-wire");
        var item = AppHost.Get<IItemOpener>().OpenAgent("devin", new AgentLaunchOptions
        {
            Model = "swe-2-1-medium",
            Effort = "xhigh",
            Surface = AgentSurface.Gui,
            Prompt = "reply with the wire marker",
        })!;
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(
                () => wire.Calls.Any(c => c.Method == "session/prompt") && vm.State == AgentGuiState.Ready,
                "the first prompt did not complete through the wire fixture");

            Assert.Null(vm.Composer.EffortConfigId);
            Assert.Equal(
                ["initialize", "session/new", "session/set_config_option", "session/set_config_option", "session/prompt"],
                wire.OrderedMethods().ToArray());
            var effortWrite = wire.Calls.Last(c => c.Method == "session/set_config_option");
            Assert.Equal("thought_level", effortWrite.ConfigId);
            Assert.Equal("xhigh", effortWrite.Value);
            Assert.Null(effortWrite.Type);
        }
        finally
        {
            factory.CreateOverride = null;
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await wire.DisposeAsync();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    /// <summary>An <see cref="IAcpSession"/> backed by the production runtime/parser, with the agent replaced by the wire server.</summary>
    private sealed class DevinV1WireSession : IAcpSession
    {
        private readonly AcpSessionRuntime _runtime;
        private readonly Server _server;

        public DevinV1WireSession(AcpLaunchPlan plan, AcpSessionCallbacks callbacks, Server server)
        {
            _server = server;
            var clientToAgentServer = new AnonymousPipeServerStream(PipeDirection.In);
            var clientToAgentClient = new AnonymousPipeClientStream(PipeDirection.Out, clientToAgentServer.ClientSafePipeHandle);
            var agentToClientServer = new AnonymousPipeServerStream(PipeDirection.Out);
            var agentToClientClient = new AnonymousPipeClientStream(PipeDirection.In, agentToClientServer.ClientSafePipeHandle);
            _server.Attach(clientToAgentServer, agentToClientServer);
            _runtime = new AcpSessionRuntime(
                agentToClientClient,
                clientToAgentClient,
                new AcpSessionRuntimeOptions
                {
                    Dialect = new AcpDialectRegistry().Resolve(plan.DialectId),
                    PermissionStrategy = plan.PermissionStrategy,
                    PreferredProtocolVersion = callbacks.PreferredProtocolVersion,
                    EnableFormElicitation = callbacks.EnableFormElicitation,
                    EnableUrlElicitation = callbacks.EnableUrlElicitation,
                    EnableClientFileSystem = callbacks.EnableClientFileSystem,
                    EnableClientTerminal = callbacks.EnableClientTerminal,
                    EnableTerminalAuth = callbacks.EnableTerminalAuth,
                    McpServers = callbacks.McpServers,
                    OnPermissionRequest = callbacks.OnPermissionRequest,
                    OnQuestionRequest = callbacks.OnQuestionRequest,
                    OnFormElicitationRequest = callbacks.OnFormElicitationRequest,
                    OnUrlElicitationRequest = callbacks.OnUrlElicitationRequest,
                });
            _runtime.EventReceived += evt =>
            {
                if (!server.SuppressConfigOptionUpdateEvents || evt is not AcpConfigOptionsUpdatedEvent)
                {
                    EventReceived?.Invoke(evt);
                }
            };
        }

        public event Action<AcpRuntimeEvent>? EventReceived;
        public bool IsConnected => !_runtime.IsClosed;
        public string? SessionId => _runtime.SessionId;
        public AcpInitializeResult? Initialized => _runtime.Initialized;
        public AcpSessionModeState? Modes => _runtime.Modes;
        public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => _runtime.ConfigOptions;
        public AcpSessionModelState? Models => _runtime.Models;
        public IReadOnlyList<AcpAvailableCommand> AvailableCommands => _runtime.AvailableCommands;
        public IAcpDialect Dialect => _runtime.Dialect;
        public string SourceLabel => "devin-v1-wire";
        public string GetStderrSnapshot() => "";
        public Task<AcpSessionStartResult> StartAsync(string workingDirectory, IReadOnlyList<string>? additionalDirectories = null, string? resumeSessionId = null, CancellationToken cancellationToken = default) =>
            _runtime.StartSessionAsync(workingDirectory, additionalDirectories, resumeSessionId, cancellationToken);
        public Task<AcpPromptResult> PromptAsync(string text, IReadOnlyList<AcpPromptAttachment>? attachments = null, CancellationToken cancellationToken = default) =>
            _runtime.PromptAsync(text, attachments, cancellationToken);
        public Task CancelAsync() => _runtime.CancelAsync();
        public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => _runtime.SetModeAsync(modeId, cancellationToken);
        public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default) => _runtime.SetModelAsync(modelId, cancellationToken);
        public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) => _runtime.SetConfigOptionAsync(configId, value, cancellationToken);
        public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) => _runtime.SetBooleanConfigOptionAsync(configId, value, cancellationToken);
        public async ValueTask DisposeAsync() => await _runtime.DisposeAsync();

        public sealed record Call(string Method, string? ConfigId, string? Value, string? Type);

        public sealed class Server : IAsyncDisposable
        {
            private readonly bool _rejectThoughtLevelWrite;
            private readonly bool _deferEffortConfig;
            private readonly bool _suppressConfigOptionUpdateEvents;
            private readonly object _gate = new();
            private readonly List<Call> _calls = [];
            private string _mode = "ask";
            private string _thoughtLevel;
            private AnonymousPipeServerStream? _input;
            private AnonymousPipeServerStream? _output;
            private Task? _task;

            public Server(bool rejectThoughtLevelWrite, string initialThoughtLevel, bool deferEffortConfig = false, bool suppressConfigOptionUpdateEvents = false)
            {
                _rejectThoughtLevelWrite = rejectThoughtLevelWrite;
                _deferEffortConfig = deferEffortConfig;
                _suppressConfigOptionUpdateEvents = suppressConfigOptionUpdateEvents;
                _thoughtLevel = initialThoughtLevel;
            }

            public bool SuppressConfigOptionUpdateEvents => _suppressConfigOptionUpdateEvents;

            public IReadOnlyList<Call> Calls
            {
                get { lock (_gate) return _calls.ToArray(); }
            }

            public IEnumerable<string> OrderedMethods()
            {
                lock (_gate) return _calls.Select(c => c.Method).ToArray();
            }

            public void Attach(AnonymousPipeServerStream input, AnonymousPipeServerStream output)
            {
                _input = input;
                _output = output;
                _task = Task.Run(RunAsync);
            }

            private JsonArray ConfigOptions(bool includeEffort = true)
            {
                var config = new JsonArray
                {
                    Select("mode", "mode", _mode, new JsonArray(
                        new JsonObject { ["value"] = "ask", ["name"] = "Ask" },
                        new JsonObject { ["value"] = "smart", ["name"] = "Smart" })),
                    Select("model", "model", "swe-2-1-medium", new JsonArray(
                        new JsonObject { ["value"] = "swe-2-1-medium", ["name"] = "SWE 2.1 Medium" })),
                };
                if (includeEffort)
                {
                    config.Add(Select("thought_level", "thought_level", _thoughtLevel, new JsonArray()));
                }
                config.Add(Select("speed", "model_config", "normal", new JsonArray(
                    new JsonObject { ["value"] = "normal", ["name"] = "Normal" })));
                return config;
            }

            private static JsonObject Select(string id, string category, string current, JsonArray options) => new()
            {
                ["id"] = id,
                ["name"] = id,
                ["category"] = category,
                ["type"] = "select",
                ["currentValue"] = current,
                ["options"] = options,
            };

            private async Task RunAsync()
            {
                try
                {
                    using var reader = new StreamReader(_input!, Encoding.UTF8);
                    await using var writer = new StreamWriter(_output!, new UTF8Encoding(false)) { AutoFlush = true };
                    while (await reader.ReadLineAsync() is { } line)
                    {
                        using var doc = JsonDocument.Parse(line);
                        var root = doc.RootElement;
                        if (!root.TryGetProperty("method", out var methodEl)) continue;
                        var method = methodEl.GetString()!;
                        var id = root.GetProperty("id").GetInt32();
                        string? configId = null;
                        string? value = null;
                        string? type = null;
                        if (method == "session/set_config_option")
                        {
                            var p = root.GetProperty("params");
                            configId = p.GetProperty("configId").GetString();
                            value = p.TryGetProperty("value", out var valueEl) && valueEl.ValueKind == JsonValueKind.String ? valueEl.GetString() : null;
                            type = p.TryGetProperty("type", out var typeEl) ? typeEl.GetString() : null;
                        }
                        JsonObject response;
                        lock (_gate) _calls.Add(new Call(method, configId, value, type));
                        if (method == "initialize")
                        {
                            response = Result(id, new JsonObject
                            {
                                ["protocolVersion"] = 1,
                                ["agentInfo"] = new JsonObject { ["name"] = "devin-wire", ["version"] = "v1" },
                                ["agentCapabilities"] = new JsonObject(),
                            });
                        }
                        else if (method == "session/new")
                        {
                            response = Result(id, new JsonObject
                            {
                                ["sessionId"] = "devin-wire-session",
                                ["configOptions"] = ConfigOptions(includeEffort: !_deferEffortConfig),
                            });
                        }
                        else if (method == "session/set_config_option")
                        {
                            if (configId == "thought_level" && _rejectThoughtLevelWrite)
                            {
                                response = new JsonObject
                                {
                                    ["jsonrpc"] = "2.0",
                                    ["id"] = id,
                                    ["error"] = new JsonObject { ["code"] = -32602, ["message"] = "provider rejected thought_level" },
                                };
                            }
                            else
                            {
                                if (configId == "mode" && value is not null) _mode = value;
                                if (configId == "thought_level" && value is not null) _thoughtLevel = value;
                                response = Result(id, new JsonObject { ["configOptions"] = ConfigOptions() });
                            }
                        }
                        else if (method == "session/prompt")
                        {
                            response = Result(id, new JsonObject { ["stopReason"] = "end_turn" });
                        }
                        else
                        {
                            response = new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = id,
                                ["error"] = new JsonObject { ["code"] = -32601, ["message"] = $"Method not found: {method}" },
                            };
                        }

                        await writer.WriteLineAsync(response.ToJsonString());
                    }
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
                {
                }
            }

            private static JsonObject Result(int id, JsonObject result) => new()
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["result"] = result,
            };

            public async ValueTask DisposeAsync()
            {
                try { _input?.Dispose(); } catch { }
                try { _output?.Dispose(); } catch { }
                if (_task is not null)
                {
                    try { await _task.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
                }
            }
        }
    }
}
