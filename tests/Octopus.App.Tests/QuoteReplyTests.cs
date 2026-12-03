using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.Common.Mentions;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>Quote reply and "new session with the selection" (#173): the quote text rules and what the two commands do.</summary>
public sealed class QuoteReplyTests
{
    [Fact]
    public void Format_quotes_every_line_and_keeps_code_fences_and_empty_lines_in_one_block()
    {
        var quote = QuoteText.Format("先说结论:\r\n\r\n```cs\r\nvar x = 1;\r\n```\r\n");

        Assert.Equal("> 先说结论:\n>\n> ```cs\n> var x = 1;\n> ```", quote);
        Assert.Equal("", QuoteText.Format("  \n "));
        Assert.Equal("", QuoteText.Format(null));
    }

    [Fact]
    public void Format_cuts_a_very_long_selection_and_says_so()
    {
        var quote = QuoteText.Format(new string('a', 50), maxChars: 10);

        Assert.Equal("> aaaaaaaaaa\n> " + QuoteText.Ellipsis, quote);
    }

    [Fact]
    public void Compose_puts_each_quote_block_ahead_of_the_prompt()
    {
        Assert.Equal("跟进", QuoteText.Compose([], "跟进"));
        Assert.Equal("> a\n\n跟进", QuoteText.Compose(["a"], "跟进"));
        Assert.Equal("> a\n> b\n\n> c", QuoteText.Compose(["a\nb", "c"], ""));
        Assert.Equal("跟进", QuoteText.Compose([" \n "], "跟进"));
    }

    [Fact]
    public void Preview_collapses_whitespace_and_cuts_a_long_quote()
    {
        Assert.Equal("第一行 第二行", QuoteText.Preview("  第一行\n\n  第二行 "));
        Assert.Equal("abc" + QuoteText.Ellipsis, QuoteText.Preview("abcdef", 3));
    }

    [AvaloniaFact, FreshApp]
    public async Task Quote_reply_fills_the_composer_and_a_side_quest_forks_into_a_child_tab_with_the_quote_as_its_draft()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-quote-").FullName;
        Window? window = null;
        try
        {
            AppHost.Get<FakeAcpSessionFactory>().ConfigureNext = session =>
            {
                session.Initialized = new AcpInitializeResult
                {
                    ProtocolVersion = 1,
                    AgentCapabilities = new() { SessionCapabilities = new() { SupportsFork = true } },
                };
            };
            AppHost.Get<ISettingsStore>().Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);
            var project = AppHost.Get<IProjectService>().AddProject(dir, "quote-test");
            var opener = AppHost.Get<IItemOpener>();
            var registry = AppHost.Get<ITabContentRegistry>();

            var source = opener.OpenAgent("opencode")!;
            var view = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(project, source));
            var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
            window = new Window { Width = 900, Height = 700, Content = view };
            window.Show();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && vm.CanForkSession);

            // Quote reply: a card above the composer; the draft text stays as typed.
            vm.InputText = "这里不对";
            vm.QuoteSelectionCommand.Execute("第一行\n第二行");
            Assert.Equal("这里不对", vm.InputText);
            var card = Assert.Single(vm.Quotes);
            Assert.Equal("第一行 第二行", card.Preview);
            Assert.True(vm.HasQuotes);
            vm.QuoteSelectionCommand.Execute("  ");
            vm.QuoteSelectionCommand.Execute("第一行\n第二行"); // the same text is not staged twice
            Assert.Single(vm.Quotes);
            card.RemoveCommand.Execute(null);
            Assert.Empty(vm.Quotes);
            Assert.False(vm.HasQuotes);

            // Side quest: a forked tab under the source, with the quote (and a mention of the source) waiting as a draft.
            var itemsBefore = project.Items.Count;
            await vm.SideQuestCommand.ExecuteAsync("术语 X 是什么意思");
            Assert.Equal(itemsBefore + 1, project.Items.Count);
            var child = project.Items[^1];
            Assert.Equal(source.Id, child.ParentItemId);
            Assert.EndsWith("-fork", child.Launch?.SessionId);
            Assert.Equal(source.Id, child.Launch?.DraftSourceItemId);
            Assert.Equal("> 术语 X 是什么意思\n\n", child.Launch?.DraftText);

            // The composer of the source is left alone.
            Assert.Equal("这里不对", vm.InputText);
            Assert.Empty(vm.Quotes);

            var childView = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(project, child));
            var childVm = Assert.IsType<AgentGuiTabViewModel>(childView.DataContext);
            childVm.EnsureStarted();
            var mention = Assert.Single(childVm.MentionTokens);
            Assert.Equal("session", mention.Kind);
            Assert.Equal(source.Id, mention.TargetId);
            Assert.Equal(mention.Text + "\n\n> 术语 X 是什么意思\n\n", childVm.InputText);
            Assert.Equal(childVm.InputText.Length, childVm.ComposerCaretIndex);
            Assert.Null(child.Launch?.DraftText); // seeded once

            await childView.CloseAsync();
            childVm.Dispose();
            await view.CloseAsync();
            vm.Dispose();
        }
        finally
        {
            window?.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Timed out waiting for headless UI condition.");
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(15);
        }
    }
}
