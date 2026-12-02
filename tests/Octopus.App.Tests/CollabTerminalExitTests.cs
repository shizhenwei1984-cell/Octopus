using Octopus.App.Collab;
using Octopus.Core.Terminals;
using Xunit;

namespace Octopus.App.Tests;

public sealed class CollabTerminalExitTests
{
    [Fact]
    public void Ordinary_and_abnormal_terminal_exits_are_described_truthfully()
    {
        Assert.Equal("Terminal session ended normally before the task reported a result (code 0).", CollabTerminalExit.Describe(new TerminalExit(0, null)));
        Assert.Equal("Terminal session exited unexpectedly before the task reported a result (code 1).", CollabTerminalExit.Describe(new TerminalExit(1, null)));
        Assert.Equal("Terminal session was terminated by signal 15 before the task reported a result.", CollabTerminalExit.Describe(new TerminalExit(null, 15)));
    }
}
