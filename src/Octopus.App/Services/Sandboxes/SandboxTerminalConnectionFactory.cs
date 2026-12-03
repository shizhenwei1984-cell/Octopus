using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Octopus.Core.Projects;
using Octopus.Core.Terminals;
using Octopus.Sandbox;
using Octopus.Terminal;

namespace Octopus.App.Services.Sandboxes;

/// <summary>
/// <see cref="ITerminalConnectionFactory"/> that provisions/starts a project or worktree sandbox asynchronously
/// while streaming live startup progress into the terminal tab, then seamlessly attaches to the sandbox PTY.
/// </summary>
public sealed class SandboxTerminalConnectionFactory(
    ISandboxManager sandboxes,
    Project project,
    ProjectWorkspace? workspace) : ITerminalConnectionFactory
{
    public ITerminalConnection Start(LaunchSpec spec, int columns, int rows) =>
        new PendingSandboxTerminalConnection(sandboxes, project, workspace, spec, columns, rows);
}

internal sealed class PendingSandboxTerminalConnection : ITerminalConnection
{
    private readonly ISandboxManager _sandboxes;
    private readonly Project _project;
    private readonly ProjectWorkspace? _workspace;
    private readonly LaunchSpec _spec;
    private readonly Channel<ReadOnlyMemory<byte>> _output = Channel.CreateBounded<ReadOnlyMemory<byte>>(
        new BoundedChannelOptions(256)
        {
            SingleWriter = true,
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
    private readonly TaskCompletionSource<TerminalExit> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private ITerminalConnection? _inner;
    private int _columns;
    private int _rows;
    private int _disposed;

    public PendingSandboxTerminalConnection(
        ISandboxManager sandboxes,
        Project project,
        ProjectWorkspace? workspace,
        LaunchSpec spec,
        int columns,
        int rows)
    {
        _sandboxes = sandboxes;
        _project = project;
        _workspace = workspace;
        _spec = spec;
        _columns = Math.Max(1, columns);
        _rows = Math.Max(1, rows);
        _ = Task.Run(ConnectAndPumpAsync);
    }

    public int ProcessId => Volatile.Read(ref _inner)?.ProcessId ?? 0;

    public Task<TerminalExit> Exited => _exited.Task;

    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (await _output.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            while (_output.Reader.TryRead(out var chunk))
            {
                yield return chunk;
            }
        }
    }

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken cancellationToken = default)
    {
        var inner = Volatile.Read(ref _inner);
        if (inner is not null)
        {
            await inner.WriteAsync(input, cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask ResizeAsync(int columns, int rows, int pixelWidth, int pixelHeight)
    {
        lock (_gate)
        {
            _columns = Math.Max(1, columns);
            _rows = Math.Max(1, rows);
        }

        var inner = Volatile.Read(ref _inner);
        if (inner is not null)
        {
            await inner.ResizeAsync(columns, rows, pixelWidth, pixelHeight).ConfigureAwait(false);
        }
    }

    public async ValueTask SignalAsync(TerminalSignal signal)
    {
        var inner = Volatile.Read(ref _inner);
        if (inner is not null)
        {
            await inner.SignalAsync(signal).ConfigureAwait(false);
        }
        else if (signal is TerminalSignal.Kill or TerminalSignal.Hangup)
        {
            await DisposeAsync().ConfigureAwait(false);
        }
    }

    public ValueTask<string?> GetForegroundProcessNameAsync()
    {
        var inner = Volatile.Read(ref _inner);
        return inner is not null ? inner.GetForegroundProcessNameAsync() : ValueTask.FromResult<string?>(null);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _cts.CancelAsync().ConfigureAwait(false);
        var inner = Interlocked.Exchange(ref _inner, null);
        if (inner is not null)
        {
            await inner.DisposeAsync().ConfigureAwait(false);
        }
        _output.Writer.TryComplete();
        _exited.TrySetResult(new TerminalExit(0, null));
        _cts.Dispose();
    }

    private async Task ConnectAndPumpAsync()
    {
        try
        {
            var profile = _sandboxes.ResolveProfile(_project, _workspace);
            var scopeLabel = _workspace is not null ? $"worktree '{_workspace.DisplayName}'" : $"project '{_project.Name}'";
            WriteStatusLine($"[sandbox] Preparing {profile?.ProviderKind.ToString() ?? "sandbox"} for {scopeLabel}...");

            var command = BuildCommand(_spec);
            int cols;
            int rows;
            lock (_gate)
            {
                cols = _columns;
                rows = _rows;
            }

            var exec = new SandboxExecSpec(
                Command: command,
                WorkingDirectory: _spec.WorkingDirectory ?? profile?.MountPolicy.ContainerWorkdir ?? "/workspace",
                Environment: _spec.Environment);

            var connection = await _sandboxes.AttachTerminalAsync(
                _project,
                _workspace,
                exec,
                cols,
                rows,
                onProgress: msg => WriteStatusLine($"[sandbox] {msg}"),
                cancellationToken: _cts.Token).ConfigureAwait(false);

            if (Volatile.Read(ref _disposed) != 0)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                return;
            }

            Volatile.Write(ref _inner, connection);
            WriteStatusLine("\x1b[32m[sandbox] Connected.\x1b[0m\r\n");

            // Apply any resize that happened while the container was starting.
            int latestCols;
            int latestRows;
            lock (_gate)
            {
                latestCols = _columns;
                latestRows = _rows;
            }
            if (latestCols != cols || latestRows != rows)
            {
                await connection.ResizeAsync(latestCols, latestRows, 0, 0).ConfigureAwait(false);
            }

            await foreach (var chunk in connection.ReadOutputAsync(_cts.Token).ConfigureAwait(false))
            {
                _output.Writer.TryWrite(chunk);
            }

            var exit = await connection.Exited.ConfigureAwait(false);
            _exited.TrySetResult(exit);
        }
        catch (OperationCanceledException)
        {
            _exited.TrySetResult(new TerminalExit(0, null));
        }
        catch (Exception e)
        {
            WriteStatusLine($"\x1b[31m[sandbox] Failed to start sandbox: {e.Message}\x1b[0m");
            _exited.TrySetResult(new TerminalExit(1, null));
        }
        finally
        {
            _output.Writer.TryComplete();
        }
    }

    private void WriteStatusLine(string text)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }
        _output.Writer.TryWrite(Encoding.UTF8.GetBytes($"\x1b[90m{text}\x1b[0m\r\n"));
    }

    private static IReadOnlyList<string> BuildCommand(LaunchSpec spec)
    {
        if (string.IsNullOrWhiteSpace(spec.FileName))
        {
            return ["/bin/bash", "-l"];
        }
        var cmd = new List<string>(1 + spec.Arguments.Count) { spec.FileName };
        cmd.AddRange(spec.Arguments);
        return cmd;
    }
}
