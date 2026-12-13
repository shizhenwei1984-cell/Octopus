using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using StreamMark.Avalonia;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

public sealed class AssistantSegmentVirtualizationTests
{
    private const int SegmentPairs = 80;

    private static void Pump(Window window)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs(DispatcherPriority.Background);
        window.UpdateLayout();
    }

    private static AssistantTurnItem CreateInterleavedTurn(int pairs, bool longPenultimate = false)
    {
        var turn = new AssistantTurnItem("claude", "Claude", isReplay: true);
        for (var i = 0; i < pairs; i++)
        {
            turn.AppendMessage($"SEGMENT-{i:D3}. A Markdown reply part with enough ordinary prose to wrap in the timeline.");
            turn.UpsertToolCall(new AcpToolCallUpdate
            {
                ToolCallId = $"read-{i}",
                Kind = "read",
                Title = $"Read src/file-{i}.cs",
                Status = "completed",
            });
        }
        if (longPenultimate)
        {
            turn.AppendMessage("SEGMENT-LONG.\n\n```cs\n" + string.Join("\n", Enumerable.Range(0, 18).Select(i => $"var value{i} = {i};")) + "\n```");
            turn.UpsertToolCall(new AcpToolCallUpdate
            {
                ToolCallId = "read-long-tail",
                Kind = "read",
                Title = "Read src/tail.cs",
                Status = "completed",
            });
        }
        turn.AppendMessage("SEGMENT-END. The final Markdown block remains visible at the bottom.");
        turn.Complete(showDuration: false);
        return turn;
    }

    private static AssistantTurnItem CreateToolTurn(int steps, bool leadingMarkdown = false)
    {
        var turn = new AssistantTurnItem("claude", "Claude", isReplay: false);
        if (leadingMarkdown)
        {
            turn.AppendMessage("INTRO_BEFORE_TOOLS precedes the expanded work.");
        }
        for (var i = 0; i < steps; i++)
        {
            turn.UpsertToolCall(new AcpToolCallUpdate
            {
                ToolCallId = $"exec-{i}",
                Kind = "execute",
                Command = $"echo result{i}",
                Status = "completed",
                Stdout = $"SELECT_TOOL_OUTPUT_{i}",
            });
        }
        for (var i = 0; i < SegmentPairs; i++)
        {
            turn.AppendMessage($"Paragraph-{i:D3} follows the tool output.");
            turn.UpsertToolCall(new AcpToolCallUpdate
            {
                ToolCallId = $"read-{i}",
                Kind = "read",
                Title = $"Read src/file-{i}.cs",
                Status = "completed",
            });
        }
        turn.AppendMessage("Last paragraph.");
        return turn;
    }

    [AvaloniaFact]
    public async Task Selecting_from_tool_output_across_viewports_preserves_text_in_order()
    {
        using var turn = CreateToolTurn(1);
        turn.Complete(showDuration: false);
        var first = turn.Segments.OfType<WorkClusterSegment>().First();
        first.IsExpanded = true;
        first.Steps[0].IsExpanded = true;
        var timeline = new AgentTimelineView { ItemsSource = new ObservableCollection<object> { turn }, IsPinnedToBottom = false };
        var window = new Window { Width = 760, Height = 520, Content = timeline };
        window.Show();
        try
        {
            Pump(window);
            var scroll = timeline.GetVisualDescendants().OfType<ScrollArea>().First();
            scroll.Offset = default;
            Pump(window);
            var stdout = timeline.GetVisualDescendants().OfType<SelectableTextBlock>().First(t => t.Text == "SELECT_TOOL_OUTPUT_0");
            var start = stdout.TranslatePoint(new Point(4, stdout.Bounds.Height / 2), window)!.Value;
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(start + new Vector(9, 2), RawInputModifiers.LeftMouseButton);
            scroll.Offset = new Vector(0, scroll.Viewport.Height * 3);
            Pump(window);
            var endView = timeline.GetVisualDescendants().OfType<MarkdownView>()
                .First(m => m.TranslatePoint(default, window)?.Y is > 120 and < 410);
            for (var i = 0; i < 50 && endView.Snapshot is not { Count: > 0 }; i++)
            {
                await Task.Delay(20, TestContext.Current.CancellationToken);
                Pump(window);
            }
            Assert.True(endView.Snapshot is { Count: > 0 });
            var end = endView.TranslatePoint(new Point(endView.Bounds.Width - 4, endView.Bounds.Height / 2), window)!.Value;
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);
            Pump(window);
            var payload = timeline.ReadSelectionPayload();
            Assert.NotNull(payload);
            Assert.Contains("TOOL_OUTPUT_0", payload.PlainText);
            Assert.Contains("Paragraph-000", payload.PlainText);
            Assert.True(payload.PlainText.IndexOf("TOOL_OUTPUT_0", StringComparison.Ordinal)
                < payload.PlainText.IndexOf("Paragraph-000", StringComparison.Ordinal));
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void Markdown_to_markdown_selection_spanning_expanded_tool_output_reads_in_chronological_order()
    {
        using var turn = CreateToolTurn(1, leadingMarkdown: true);
        turn.Complete(showDuration: false);
        var first = turn.Segments.OfType<WorkClusterSegment>().First();
        first.IsExpanded = true;
        first.Steps[0].IsExpanded = true;
        var timeline = new AgentTimelineView { ItemsSource = new ObservableCollection<object> { turn }, IsPinnedToBottom = false };
        var window = new Window { Width = 760, Height = 520, Content = timeline };
        window.Show();
        try
        {
            Pump(window);
            var scroll = timeline.GetVisualDescendants().OfType<ScrollArea>().First();
            scroll.Offset = new Vector(0, scroll.Viewport.Height * 3);
            Pump(window);

            var markdown = turn.Segments.OfType<MarkdownSegment>().Select(s => s.Block).ToList();
            Assert.True(timeline.SelectModelRange(
                markdown[0], AgentTimelineView.TimelineTargetKind.MarkdownBlock, 0, null,
                markdown[4], AgentTimelineView.TimelineTargetKind.MarkdownBlock, 0, null));
            var payload = timeline.ReadSelectionPayload();
            Assert.NotNull(payload);
            var previousIndex = -1;
            foreach (var text in new[]
            {
                "INTRO_BEFORE_TOOLS",
                "TOOL_OUTPUT_0",
                "Paragraph-000",
                "Paragraph-001",
                "Paragraph-002",
                "Paragraph-003",
            })
            {
                var index = payload.PlainText.IndexOf(text, StringComparison.Ordinal);
                Assert.True(index > previousIndex, $"Expected {text} after position {previousIndex} in selection: {payload.PlainText}");
                previousIndex = index;
            }
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Completing_after_scrolling_past_expanded_tools_updates_extent_and_keeps_reading_position(bool expandBelowAnchor)
    {
        using var turn = CreateToolTurn(24);
        var first = turn.Segments.OfType<WorkClusterSegment>().First();
        first.IsExpanded = true;
        var timeline = new AgentTimelineView { ItemsSource = new ObservableCollection<object> { turn }, IsPinnedToBottom = false };
        var window = new Window { Width = 760, Height = 520, Content = timeline };
        window.Show();
        try
        {
            Pump(window);
            var scroll = timeline.GetVisualDescendants().OfType<ScrollArea>().First();
            scroll.Offset = default;
            Pump(window);
            var expanded = timeline.GetVisualDescendants().OfType<Control>().First(c => ReferenceEquals(c.DataContext, first));
            Assert.True(expanded.Bounds.Height > scroll.Viewport.Height, $"Expanded height {expanded.Bounds.Height}");
            scroll.Offset = new Vector(0, scroll.Extent.Height / 2);
            Pump(window);
            Assert.False(timeline.IsPinnedToBottom);
            var anchor = timeline.GetVisualDescendants().OfType<BoundMarkdown>()
                .First(m => m.TranslatePoint(default, window)?.Y is > 120 and < 410);
            var block = anchor.Block;
            if (expandBelowAnchor)
            {
                var visible = timeline.GetVisualDescendants().OfType<Control>()
                    .First(c => c.DataContext is WorkClusterSegment && c.TranslatePoint(default, window)?.Y > anchor.TranslatePoint(default, window)?.Y);
                var second = Assert.IsType<WorkClusterSegment>(visible.DataContext);
                second.IsExpanded = true;
                Pump(window);
                Assert.True(second.IsExpanded);
                Assert.InRange(visible.TranslatePoint(default, window)!.Value.Y, 0, scroll.Viewport.Height);
            }
            var y = anchor.TranslatePoint(default, window)!.Value.Y;
            var extent = scroll.Extent.Height;
            turn.Complete(showDuration: false);
            Pump(window);
            Assert.False(first.IsExpanded);
            Assert.True(extent - scroll.Extent.Height > scroll.Viewport.Height / 2, $"Extent before {extent}, after {scroll.Extent.Height}");
            var after = timeline.GetVisualDescendants().OfType<BoundMarkdown>().Single(m => ReferenceEquals(m.Block, block));
            Assert.InRange(Math.Abs(after.TranslatePoint(default, window)!.Value.Y - y), 0, 2);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static string Describe(AgentTimelineView timeline, Window window, ScrollArea scroller)
    {
        var markdown = timeline.GetVisualDescendants().OfType<BoundMarkdown>().ToList();
        var rows = markdown.Select(b =>
        {
            var y = b.TranslatePoint(default, window)?.Y.ToString("F1") ?? "?";
            var text = b.Block?.StaticText ?? b.Block?.Text ?? "";
            return $"{y}+{b.Bounds.Height:F1}:{text[..Math.Min(18, text.Length)]}";
        });
        return $"offset={scroller.Offset.Y:F1} extent={scroller.Extent.Height:F1} viewport={scroller.Viewport.Height:F1} " +
            $"realized={markdown.Count} rows=[{string.Join("; ", rows)}]";
    }

    [AvaloniaFact]
    public void Bottom_of_long_interleaved_turn_realizes_final_markdown_without_mounting_every_block()
    {
        using var assistant = CreateInterleavedTurn(SegmentPairs);
        var timeline = new AgentTimelineView
        {
            AutoCollapseHistoricalTurns = false,
            ItemsSource = new ObservableCollection<object> { assistant },
        };
        var window = new Window { Width = 760, Height = 520, Content = timeline };
        window.Show();
        try
        {
            Pump(window);
            var scroller = timeline.GetVisualDescendants().OfType<ScrollArea>().First();
            scroller.ScrollToEnd();
            Pump(window);

            var markdown = timeline.GetVisualDescendants().OfType<BoundMarkdown>().ToList();
            var lastText = markdown.LastOrDefault()?.Block?.StaticText ?? markdown.LastOrDefault()?.Block?.Text ?? "";
            Assert.True(lastText.StartsWith("SEGMENT-END", StringComparison.Ordinal), Describe(timeline, window, scroller));
            Assert.True(markdown.Count < SegmentPairs / 2,
                $"Expected bounded realization, found {markdown.Count}: {Describe(timeline, window, scroller)}");
            var finalView = markdown.Last().GetVisualDescendants().OfType<MarkdownView>().Single();
            Assert.True(finalView.Snapshot is { Count: > 0 } && finalView.Bounds.Height > 0);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void Scrolling_and_resizing_a_long_turn_shows_content_at_the_top_middle_and_end()
    {
        using var assistant = CreateInterleavedTurn(SegmentPairs, longPenultimate: true);
        var timeline = new AgentTimelineView
        {
            AutoCollapseHistoricalTurns = false,
            ItemsSource = new ObservableCollection<object> { assistant },
        };
        var window = new Window { Width = 760, Height = 520, Content = timeline };
        window.Show();
        try
        {
            Pump(window);
            var scroller = timeline.GetVisualDescendants().OfType<ScrollArea>().First();
            scroller.Offset = default;
            Pump(window);
            Assert.Contains(VisibleText(), text => text.StartsWith("SEGMENT-000", StringComparison.Ordinal));
            scroller.Offset = new Vector(0, (scroller.Extent.Height - scroller.Viewport.Height) / 2);
            Pump(window);
            Assert.NotEmpty(VisibleText());
            Assert.False(timeline.IsPinnedToBottom);
            window.Width = 400;
            Pump(window);
            Assert.NotEmpty(VisibleText());
            Assert.False(timeline.IsPinnedToBottom);
            scroller.ScrollToEnd();
            Pump(window);
            Assert.Contains(VisibleText(), text => text.StartsWith("SEGMENT-END", StringComparison.Ordinal));

            string[] VisibleText() => timeline.GetVisualDescendants().OfType<BoundMarkdown>()
                .Where(b => b.IsEffectivelyVisible && b.Bounds.Height > 0 && b.TranslatePoint(default, window) is { } p
                    && p.Y < window.Bounds.Height && p.Y + b.Bounds.Height > 0)
                .Select(b => b.Block?.Text ?? "").ToArray();
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void Moving_the_viewport_keeps_work_buttons_and_markdown_bound_to_their_own_segments()
    {
        using var assistant = CreateInterleavedTurn(SegmentPairs);
        var timeline = new AgentTimelineView
        {
            AutoCollapseHistoricalTurns = false,
            ItemsSource = new ObservableCollection<object> { assistant },
        };
        var window = new Window { Width = 760, Height = 520, Content = timeline };
        window.Show();
        try
        {
            Pump(window);
            var scroll = timeline.GetVisualDescendants().OfType<ScrollArea>().First();
            foreach (var fraction in new[] { 0.0, 0.1, 0.3, 0.8, 0.7, 0.5, 0.0, 1.0 })
            {
                scroll.Offset = new Vector(0, (scroll.Extent.Height - scroll.Viewport.Height) * fraction);
                Pump(window);
                var panel = Assert.Single(timeline.GetVisualDescendants().OfType<AssistantSegmentVirtualizingPanel>());
                var previous = -1;
                Assert.NotEmpty(panel.Children);
                foreach (var child in panel.Children)
                {
                    var segment = Assert.IsAssignableFrom<AssistantSegment>(child.DataContext);
                    var index = assistant.Segments.IndexOf(segment);
                    Assert.True(index >= 0 && (previous < 0 || index == previous + 1));
                    previous = index;
                    if (segment is MarkdownSegment markdown)
                    {
                        Assert.Same(markdown.Block, child.GetVisualDescendants().OfType<BoundMarkdown>().Single().Block);
                    }
                    else if (segment is WorkClusterSegment work)
                    {
                        var button = child.GetVisualDescendants().OfType<Avalonia.Controls.Button>().Single(b => b.Classes.Contains("workHeader"));
                        Assert.Same(work.ToggleExpandedCommand, button.Command);
                    }
                }
            }
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void Bottom_of_long_interleaved_turn_with_large_penultimate_block_still_realizes_final_markdown()
    {
        using var assistant = CreateInterleavedTurn(SegmentPairs, longPenultimate: true);
        var timeline = new AgentTimelineView
        {
            AutoCollapseHistoricalTurns = false,
            ItemsSource = new ObservableCollection<object> { assistant },
        };
        var window = new Window { Width = 760, Height = 520, Content = timeline };
        window.Show();
        try
        {
            Pump(window);
            var scroller = timeline.GetVisualDescendants().OfType<ScrollArea>().First();
            scroller.ScrollToEnd();
            Pump(window);

            var markdown = timeline.GetVisualDescendants().OfType<BoundMarkdown>().ToList();
            var lastText = markdown.LastOrDefault()?.Block?.StaticText ?? markdown.LastOrDefault()?.Block?.Text ?? "";
            Assert.True(lastText.StartsWith("SEGMENT-END", StringComparison.Ordinal), Describe(timeline, window, scroller));
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void Reattached_bottom_pinned_long_turn_restores_final_markdown()
    {
        using var assistant = CreateInterleavedTurn(SegmentPairs, longPenultimate: true);
        var timeline = new AgentTimelineView
        {
            AutoCollapseHistoricalTurns = false,
            ItemsSource = new ObservableCollection<object> { assistant },
        };
        var window = new Window { Width = 760, Height = 520, Content = timeline };
        window.Show();
        try
        {
            Pump(window);
            var scroller = timeline.GetVisualDescendants().OfType<ScrollArea>().First();
            scroller.ScrollToEnd();
            Pump(window);
            var beforeDetach = Describe(timeline, window, scroller);
            window.Content = null;
            Pump(window);

            window.Content = timeline;
            Pump(window);

            scroller = timeline.GetVisualDescendants().OfType<ScrollArea>().First();
            var markdown = timeline.GetVisualDescendants().OfType<BoundMarkdown>().ToList();
            var lastText = markdown.LastOrDefault()?.Block?.StaticText ?? markdown.LastOrDefault()?.Block?.Text ?? "";
            Assert.True(lastText.StartsWith("SEGMENT-END", StringComparison.Ordinal),
                $"before=[{beforeDetach}] after=[{Describe(timeline, window, scroller)}]");
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }
}
