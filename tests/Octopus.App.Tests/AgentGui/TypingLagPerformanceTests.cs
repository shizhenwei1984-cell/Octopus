using System.Diagnostics;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

public sealed class TypingLagPerformanceTests
{
    [AvaloniaFact]
    public void Typing_more_letters_only_refreshes_send_and_suggestion_bindings_on_state_changes()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var project = AppHost.Get<IProjectService>().AddProject(root.FullName, "typing");
            var item = AppHost.Get<IItemOpener>().OpenAgent("codex", new AgentLaunchOptions { Surface = AgentSurface.Gui });
            Assert.NotNull(item);
            var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
            using var model = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
            var actions = 0;
            var suggestions = 0;
            model.SendPromptCommand.CanExecuteChanged += (_, _) => actions++;
            model.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(model.ShowPromptSuggestion)) suggestions++;
            };

            model.InputText = " ";
            Assert.False(model.HasComposerInput);
            Assert.Equal(1, suggestions);
            model.InputText = "a";
            Assert.True(model.HasComposerInput);
            var before = (actions, suggestions);
            for (var i = 0; i < 59; i++) model.InputText += "w";
            Assert.Equal(before, (actions, suggestions));

            model.InputText = " ";
            Assert.False(model.HasComposerInput);
            Assert.Equal(2, actions);
            model.InputText = "";
            Assert.Equal(2, suggestions);
            Assert.Equal(2, actions);
        }
        finally
        {
            root.Delete(true);
        }
    }

    [AvaloniaFact]
    public void Composer_echoes_every_key_during_five_streams()
    {
        // Use ADEMark's stream-{1..5}.jsonl text with a local ACP cadence. Headless capture excludes the display.
        var fixtures = Environment.GetEnvironmentVariable("OCTOPUS_TYPING_FIXTURES");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(fixtures), "Requires ADEMark stream fixtures.");
        var output = Environment.GetEnvironmentVariable("OCTOPUS_TYPING_OUTPUT");
        Assert.False(string.IsNullOrEmpty(output));
        var texts = Enumerable.Range(1, 5).Select(i =>
        {
            using var json = JsonDocument.Parse(File.ReadLines(Path.Combine(fixtures, $"stream-{i}.jsonl")).Last());
            return json.RootElement.GetProperty("blocks")[0].GetProperty("text").GetString() ?? "";
        }).ToArray();
        var root = Directory.CreateTempSubdirectory();
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        var window = new MainWindow { Width = 1600, Height = 1000 };
        window.Show();
        var project = AppHost.Get<IProjectService>().AddProject(root.FullName, "typing");
        var models = new List<AgentGuiTabViewModel>();
        var sessions = new List<FakeAcpSession>();
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Frames.Pump();
            TextBox? input = null;
            for (var index = 0; index < texts.Length; index++)
            {
                factory.ConfigureNext = session => session.PromptHandler = async (s, _, _, ct) =>
                {
                    sessions.Add(s);
                    await finish.Task.WaitAsync(ct);
                    return new AcpPromptResult { StopReason = "end_turn" };
                };
                var item = AppHost.Get<IItemOpener>().OpenAgent("claude", new AgentLaunchOptions { Surface = AgentSurface.Gui });
                Assert.NotNull(item);
                var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
                var model = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
                models.Add(model);
                Assert.True(Frames.Until(() => model.State == AgentGuiState.Ready));
                model.InputText = "Explain pagination";
                _ = model.SendPromptAsync();
                Assert.True(Frames.Until(() => sessions.Count == models.Count));
                input = view.FindControl<TextBox>("ComposerInput");
            }
            Assert.NotNull(input);
            Assert.True(input.Focus());
            var presenter = input.GetVisualDescendants().OfType<TextPresenter>().Single(p => p.Name == "PART_TextPresenter");
            var actions = 0;
            var suggestions = 0;
            models[^1].SendPromptCommand.CanExecuteChanged += (_, _) => actions++;
            models[^1].PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(AgentGuiTabViewModel.ShowPromptSuggestion)) suggestions++;
            };
            var samples = new List<object>();
            var delays = new List<double>();
            var clock = Stopwatch.StartNew();
            var pos = 0;
            for (var probe = 0; probe < 60; probe++)
            {
                for (var step = 0; step < 5; step++)
                {
                    for (var i = 0; i < sessions.Count; i++)
                    {
                        sessions[i].Emit(new AcpTextDeltaEvent("assistant", texts[i].Substring(pos, 16), "stream"));
                    }
                    pos += 16;
                    var deadline = (probe * 5 + step + 1) * 50;
                    while (clock.ElapsedMilliseconds < deadline)
                    {
                        Dispatcher.UIThread.RunJobs();
                        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                        Thread.Sleep((int)Math.Clamp(deadline - clock.ElapsedMilliseconds, 0, 16));
                    }
                }
                Assert.True(input.IsFocused);
                // KeyTextInput and CaptureRenderedFrame both wait for up to 20 ticks, well beyond the first echo.
                var actionCount = actions;
                var suggestionCount = suggestions;
                var start = Stopwatch.GetTimestamp();
                input.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "w" });
                var dispatch = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                var notifications = actions - actionCount + suggestions - suggestionCount;
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var layout = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                using var frame = window.GetLastRenderedFrame();
                Assert.NotNull(frame);
                Assert.True(presenter.IsEffectivelyVisible && presenter.Bounds.Height > 0);
                Assert.Equal(new string('w', probe + 1), presenter.Text);
                Assert.Equal(presenter.Text, models[^1].InputText);
                delays.Add(elapsed);
                samples.Add(new { probe, dispatch, layout, elapsed, notifications, at = clock.ElapsedMilliseconds });
            }
            Assert.True(Frames.Until(() => models.All(m => Received(m).Length == pos)));
            for (var i = 0; i < models.Count; i++)
            {
                Assert.Equal(AgentGuiState.Working, models[i].State);
                Assert.Equal(texts[i][..pos], Received(models[i]));
            }
            delays.Sort();
            var p50 = delays[29];
            var p95 = delays[56];
            File.WriteAllText(output, JsonSerializer.Serialize(new { p50, p95, max = delays[^1], pos, streams = sessions.Count, samples }));
        }
        finally
        {
            finish.TrySetResult();
            factory.ConfigureNext = null;
            Frames.Pump();
            window.Close();
            foreach (var model in models) model.Dispose();
            Dispatcher.UIThread.RunJobs();
            root.Delete(true);
        }

        static string Received(AgentGuiTabViewModel model) => string.Concat(model.Timeline.OfType<AssistantTurnItem>()
            .SelectMany(t => t.Segments).OfType<MarkdownSegment>().Select(s => s.Block.Text));
    }
}
