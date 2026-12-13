using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using StreamMark.Avalonia;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

public sealed class LongThreadPerformanceTests
{
    [AvaloniaFact]
    public void Switch_and_scroll_replayed_tool_session()
    {
        // Supply ADEMark's bench/replay/sessions/long-2000.jsonl externally. Only replay the text and tool events.
        if (Environment.GetEnvironmentVariable("OCTOPUS_LONG_THREAD_FIXTURE") is not { Length: > 0 } fixture) return;
        var output = Environment.GetEnvironmentVariable("OCTOPUS_LONG_THREAD_OUTPUT");
        Assert.False(string.IsNullOrEmpty(output));
        var messages = File.ReadLines(fixture).Skip(1).Select(line =>
        {
            using var json = JsonDocument.Parse(line);
            return json.RootElement.GetProperty("blocks")[0].GetProperty("text").GetString() ?? "";
        }).ToArray();
        Assert.Equal(1001, messages.Length);
        Assert.StartsWith("LONGTHREAD-END", messages[^1], StringComparison.Ordinal);
        var root = Directory.CreateTempSubdirectory();
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        var projects = AppHost.Get<IProjectService>();
        var window = new MainWindow { Width = 1600, Height = 1000 };
        window.Show();
        var project = projects.AddProject(root.FullName, "long-thread");
        var ids = new Dictionary<AgentGuiTabView, string>();
        var models = new List<AgentGuiTabViewModel>();
        var samples = new List<object>();
        var opens = new List<double>();
        var scrollTimes = new List<double>();
        var activationMs = 0d;
        try
        {
            Frames.Pump();
            var small = Open(["Seeded"]);
            var initial = Stopwatch.GetTimestamp();
            var large = Open(messages);
            var loadMs = Stopwatch.GetElapsedTime(initial).TotalMilliseconds;
            var turn = Assert.Single(models[1].Timeline.OfType<AssistantTurnItem>());
            Assert.Equal(1000, turn.ToolCallCount);
            Assert.Equal(2001, turn.Segments.Count);
            var input = Assert.IsType<TextBox>(large.FindControl<TextBox>("ComposerInput"));
            var timeline = large.GetVisualDescendants().OfType<AgentTimelineView>().First();
            var scroll = timeline.GetVisualDescendants().OfType<ScrollArea>().First(a => a.Name == "PART_ScrollViewer");
            var center = scroll.TranslatePoint(new Point(300, 300), window) ?? throw new InvalidOperationException();
            Show(small);
            for (var rep = 0; rep < 5; rep++)
            {
                var before = GC.GetTotalAllocatedBytes();
                var open = Show(large);
                var allocated = GC.GetTotalAllocatedBytes() - before;
                opens.Add(open);
                var activate = activationMs;
                CheckMarker(large, "LONGTHREAD-END");
                var realized = timeline.GetVisualDescendants().OfType<BoundMarkdown>().Count();
                Assert.True(input.Focus());
                var key = Stopwatch.GetTimestamp();
                window.KeyTextInput("x");
                Render();
                var typingMs = Stopwatch.GetElapsedTime(key).TotalMilliseconds;
                Assert.Equal(new string('x', rep + 1), input.Text);
                var bottom = scroll.Offset.Y;
                var wheel = new List<double>();
                for (var i = 0; i < 20; i++)
                {
                    var start = Stopwatch.GetTimestamp();
                    window.MouseWheel(center, new Vector(0, 5));
                    Render();
                    wheel.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                }
                var moved = bottom - scroll.Offset.Y;
                Assert.True(moved > 0, $"Expected scroll motion from {bottom}, found {scroll.Offset.Y}");
                for (var i = 0; i < 40 && scroll.Offset.Y < bottom; i++)
                {
                    window.MouseWheel(center, new Vector(0, -5));
                    Render();
                }
                CheckMarker(large, "LONGTHREAD-END");
                var back = Show(small);
                CheckMarker(small, "Seeded");
                scrollTimes.AddRange(wheel);
                samples.Add(new { rep, loadMs, open, activate, back, allocated, realized, typingMs, wheel, moved, turn.ToolCallCount });

                File.WriteAllText(output, JsonSerializer.Serialize(samples));
            }
            if (int.TryParse(Environment.GetEnvironmentVariable("OCTOPUS_LONG_THREAD_BUDGET_MS"), out var budget))
            {
                var median = opens.Order().ElementAt(opens.Count / 2);
                Assert.True(median <= budget, $"Median long thread open {median:F1} ms exceeded {budget} ms");
            }
            if (int.TryParse(Environment.GetEnvironmentVariable("OCTOPUS_LONG_THREAD_SCROLL_HZ"), out var hz) && hz > 0)
            {
                var mean = scrollTimes.Average();
                Assert.True(mean <= 1000d / hz, $"Mean wheel and render time {mean:F1} ms exceeded the {hz} Hz budget");
            }
        }
        finally
        {
            factory.ConfigureNext = null;
            window.Close();
            foreach (var model in models) model.Dispose();
            Dispatcher.UIThread.RunJobs();
            root.Delete(true);
        }

        AgentGuiTabView Open(string[] texts)
        {
            factory.ConfigureNext = session => session.StartHandler = (s, _) =>
            {
                s.Emit(new AcpUserMessageEvent("Read invoices", "request") { IsReplay = true });
                for (var i = 0; i < texts.Length; i++)
                {
                    s.Emit(new AcpTextDeltaEvent("assistant", texts[i], $"m{i}") { IsReplay = true });
                    if (i == texts.Length - 1) break;
                    s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                    {
                        ToolCallId = $"read{i}",
                        Kind = "read",
                        Title = "Read src/invoices.ts",
                        Status = "completed",
                    })
                    { IsReplay = true });
                }
            };
            var item = AppHost.Get<IItemOpener>().OpenAgent("claude", new AgentLaunchOptions { Surface = AgentSurface.Gui })!;
            var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
            var model = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
            models.Add(model);
            ids.Add(view, item.Id);
            Render();
            Assert.True(Frames.Until(() => model.State == AgentGuiState.Ready, milliseconds: 30000));
            Frames.Pump();
            return view;
        }

        double Show(AgentGuiTabView view)
        {
            var start = Stopwatch.GetTimestamp();
            projects.ActivateItem(ids[view]);
            activationMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Render();
            return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }

        void Render()
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
        }

        void CheckMarker(AgentGuiTabView view, string marker)
        {
            Assert.True(view.IsEffectivelyVisible && view.IsAttachedToVisualTree());
            var last = view.GetVisualDescendants().OfType<BoundMarkdown>().Last();
            Assert.StartsWith(marker, last.Block?.StaticText, StringComparison.Ordinal);
            var text = Assert.Single(last.GetVisualDescendants().OfType<MarkdownView>());
            Assert.True(text.Snapshot is { Count: > 0 } && text.Bounds.Height > 0);
            var point = text.TranslatePoint(default, window) ?? throw new InvalidOperationException();
            Assert.InRange(point.Y, 0, window.Bounds.Height);
        }
    }
}
