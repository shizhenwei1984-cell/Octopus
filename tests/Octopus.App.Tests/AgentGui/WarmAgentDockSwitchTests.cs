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
using Octopus.App.Windows;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

public sealed class WarmAgentDockSwitchTests
{
    [AvaloniaFact]
    public void Reopening_a_warm_agent_tab_keeps_its_logical_tree_attached()
    {
        var root = Directory.CreateTempSubdirectory();
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        var projects = AppHost.Get<IProjectService>();
        var window = new MainWindow { Width = 1280, Height = 800 };
        window.Show();
        var project = projects.AddProject(root.FullName, "warm-switch");
        var ids = new Dictionary<AgentGuiTabView, string>();
        var models = new List<AgentGuiTabViewModel>();
        try
        {
            Frames.Pump();
            var small = Open("WARM-SMALL-MARK");
            var large = Open("WARM-LARGE-MARK");
            Render();
            CheckMarker(large, "WARM-LARGE-MARK");

            var logicalAttachments = 0;
            var logicalDetachments = 0;
            large.AttachedToLogicalTree += (_, _) => logicalAttachments++;
            large.DetachedFromLogicalTree += (_, _) => logicalDetachments++;
            var initialLogicalParent = large.Parent;
            Assert.NotNull(initialLogicalParent);

            Show(small);
            CheckMarker(small, "WARM-SMALL-MARK");
            Assert.False(large.IsAttachedToVisualTree());
            Assert.Equal(0, logicalDetachments);
            Assert.Same(initialLogicalParent, large.Parent);

            Show(large);
            CheckMarker(large, "WARM-LARGE-MARK");
            Assert.Equal(0, logicalDetachments);
            Assert.Equal(0, logicalAttachments);
            Assert.Same(initialLogicalParent, large.Parent);
            var input = Assert.IsType<TextBox>(large.FindControl<TextBox>("ComposerInput"));
            Assert.True(input.Focus());

            AppHost.Get<IWorkspaceCommands>().MoveToNewGroup(ids[large]);
            Render();
            CheckMarker(large, "WARM-LARGE-MARK");
            Assert.Equal(0, logicalDetachments);

            var largeModel = large.DataContext;
            var layout = (DockLayout)AppHost.Get<WorkspaceViewModel>().CurrentLayout!;
            var pane = layout.Workspace.FindPane(ids[large])!;
            layout.Close(pane);
            Render();
            Assert.Equal(1, logicalDetachments);
            Assert.Null(large.Parent);
            Assert.IsNotType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().Find(ids[large]));

            projects.ActivateItem(ids[large]);
            Render();
            var reopened = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().Find(ids[large]));
            Assert.NotSame(large, reopened);
            Assert.Same(largeModel, reopened.DataContext);
            CheckMarker(reopened, "WARM-LARGE-MARK");
        }
        finally
        {
            factory.ConfigureNext = null;
            window.Close();
            foreach (var model in models) model.Dispose();
            Dispatcher.UIThread.RunJobs();
            root.Delete(true);
        }

        AgentGuiTabView Open(string marker)
        {
            factory.ConfigureNext = session => session.StartHandler = (s, _) =>
            {
                s.Emit(new AcpUserMessageEvent("Show a marker", "request") { IsReplay = true });
                s.Emit(new AcpTextDeltaEvent("assistant", marker, "marker") { IsReplay = true });
            };
            var item = AppHost.Get<IItemOpener>().OpenAgent("claude", new AgentLaunchOptions { Surface = AgentSurface.Gui })!;
            var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
            var model = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
            models.Add(model);
            ids.Add(view, item.Id);
            Render();
            Assert.True(Frames.Until(() => model.State == AgentGuiState.Ready, milliseconds: 10000));
            Render();
            return view;
        }

        void Show(AgentGuiTabView view)
        {
            projects.ActivateItem(ids[view]);
            Render();
        }

        void Render()
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
        }

        static void CheckMarker(AgentGuiTabView view, string marker)
        {
            Assert.True(view.IsEffectivelyVisible && view.IsAttachedToVisualTree());
            Assert.Contains(view.GetVisualDescendants().OfType<BoundMarkdown>(),
                block => (block.Block?.StaticText ?? block.Block?.Text ?? "").StartsWith(marker, StringComparison.Ordinal));
        }
    }

    [AvaloniaFact]
    public void Evicting_the_oldest_warm_agent_releases_its_logical_tree_and_live_registry_entry()
    {
        var root = Directory.CreateTempSubdirectory();
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        var projects = AppHost.Get<IProjectService>();
        var registry = AppHost.Get<ITabContentRegistry>();
        var window = new MainWindow { Width = 1280, Height = 800 };
        window.Show();
        var project = projects.AddProject(root.FullName, "warm-eviction");
        var models = new List<AgentGuiTabViewModel>();
        try
        {
            Frames.Pump();
            var first = Open();
            var logicalDetachments = 0;
            first.View.DetachedFromLogicalTree += (_, _) => logicalDetachments++;
            var second = Open();
            var third = Open();
            var fourth = Open();
            Render();

            Assert.Equal(1, logicalDetachments);
            Assert.Null(first.View.Parent);
            Assert.IsNotType<AgentGuiTabView>(registry.Find(first.Id));
            Assert.Same(second.View, registry.Find(second.Id));
            Assert.Same(third.View, registry.Find(third.Id));
            Assert.Same(fourth.View, registry.Find(fourth.Id));
            Assert.True(fourth.View.IsEffectivelyVisible && fourth.View.IsAttachedToVisualTree());
        }
        finally
        {
            factory.ConfigureNext = null;
            window.Close();
            foreach (var model in models) model.Dispose();
            Dispatcher.UIThread.RunJobs();
            root.Delete(true);
        }

        (AgentGuiTabView View, AgentGuiTabViewModel Model, string Id) Open()
        {
            var item = AppHost.Get<IItemOpener>().OpenAgent("claude", new AgentLaunchOptions { Surface = AgentSurface.Gui })!;
            var view = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(project, item));
            var model = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
            models.Add(model);
            Render();
            Assert.True(Frames.Until(() => model.State == AgentGuiState.Ready, milliseconds: 10000));
            Render();
            return (view, model, item.Id);
        }

        void Render()
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
        }
    }

    [AvaloniaFact]
    public void Detached_window_round_trip_reuses_the_live_view_and_restores_its_warm_logical_owner()
    {
        var root = Directory.CreateTempSubdirectory();
        var projects = AppHost.Get<IProjectService>();
        var registry = AppHost.Get<ITabContentRegistry>();
        var window = new MainWindow { Width = 1280, Height = 800 };
        window.Show();
        var project = projects.AddProject(root.FullName, "warm-detach");
        DetachedSessionWindow? detachedWindow = null;
        AgentGuiTabViewModel? model = null;
        try
        {
            Frames.Pump();
            var item = AppHost.Get<IItemOpener>().OpenAgent("claude", new AgentLaunchOptions { Surface = AgentSurface.Gui })!;
            var view = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(project, item));
            model = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
            Render();
            Assert.True(Frames.Until(() => model.State == AgentGuiState.Ready, milliseconds: 10000));
            Render();
            var initialLogicalParent = view.Parent;
            Assert.NotNull(initialLogicalParent);

            using var opened = Window.WindowOpenedEvent.AddClassHandler<Window>((openedWindow, _) =>
            {
                if (openedWindow is DetachedSessionWindow detached)
                {
                    detachedWindow = detached;
                }
            });
            var detachedWindows = AppHost.Get<IDetachedWindowService>();
            Assert.True(detachedWindows.OpenProjectItem(item.Id));
            Render();

            var popped = detachedWindow ?? throw new InvalidOperationException("The detached window did not open.");
            Assert.True(detachedWindows.IsDetached(item.Id));
            Assert.True(view.IsAttachedToVisualTree());
            Assert.Same(popped, TopLevel.GetTopLevel(view));
            Assert.NotSame(initialLogicalParent, view.Parent);
            var layout = (DockLayout)AppHost.Get<WorkspaceViewModel>().CurrentLayout!;
            Assert.IsType<DetachedSessionPlaceholderView>(layout.Workspace.FindPane(item.Id)!.Content);

            popped.Close();
            Render();

            Assert.False(detachedWindows.IsDetached(item.Id));
            Assert.True(view.IsEffectivelyVisible && view.IsAttachedToVisualTree());
            Assert.Same(window, TopLevel.GetTopLevel(view));
            Assert.Same(initialLogicalParent, view.Parent);
        }
        finally
        {
            if (detachedWindow?.IsVisible == true)
            {
                detachedWindow.Close();
            }
            window.Close();
            model?.Dispose();
            Dispatcher.UIThread.RunJobs();
            root.Delete(true);
        }

        void Render()
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
        }
    }
}
