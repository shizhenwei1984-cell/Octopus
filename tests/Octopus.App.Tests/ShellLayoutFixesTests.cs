using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.App.Appearance;
using Octopus.App.Bots;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.App.Shell.Chrome;
using Octopus.App.Sidebar;
using Octopus.App.Workspace;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>Regression tests for shell fullscreen/collapsed insets (#47), right panel max width (#46), tooltips (#50), group borders, and bottom status bar.</summary>
public class ShellLayoutFixesTests
{
    [AvaloniaFact]
    public void Disposing_app_host_unregisters_the_old_shell_from_bot_settings_messages()
    {
        var shell = AppHost.Get<ShellViewModel>();
        var messenger = WeakReferenceMessenger.Default;
        Assert.True(messenger.IsRegistered<OpenBotSettingsRequested>(shell));

        AppHost.Reset();

        Assert.False(messenger.IsRegistered<OpenBotSettingsRequested>(shell));
        Assert.True(messenger.IsRegistered<OpenBotSettingsRequested>(AppHost.Get<ShellViewModel>()));
    }

    [AvaloniaFact]
    public void SetFullScreen_clears_and_restores_left_inset()
    {
        var original = AppHost.ConfigureOverrides;
        AppHost.ConfigureOverrides = services =>
        {
            original?.Invoke(services);
            services.Replace(ServiceDescriptor.Singleton<IWindowChrome>(new WindowChrome(78, false)));
        };
        AppHost.Reset();
        AppHost.Get<ThemeService>().Track();
        AppHost.ConfigureOverrides = original;

        var shell = AppHost.Get<ShellViewModel>();
        var changed = new List<string?>();
        shell.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        Assert.False(shell.IsFullScreen);
        Assert.Equal(78, shell.LeftInset);

        shell.SetFullScreen(true);
        Assert.True(shell.IsFullScreen);
        Assert.Equal(0, shell.LeftInset);
        Assert.Contains(nameof(ShellViewModel.LeftInset), changed);

        changed.Clear();
        shell.SetFullScreen(false);
        Assert.False(shell.IsFullScreen);
        Assert.Equal(78, shell.LeftInset);
        Assert.Contains(nameof(ShellViewModel.LeftInset), changed);
    }

    [AvaloniaFact]
    public void Collapsed_sidebar_toggles_lead_visibility_and_reserves_non_dock_top_chrome()
    {
        var window = new MainWindow();
        window.Show();
        Frames.Pump();
        window.UpdateLayout();
        try
        {
            var shell = AppHost.Get<ShellViewModel>();
            var main = window.GetVisualDescendants().OfType<Grid>().First(g => g.Name == "Main");
            var lead = window.GetVisualDescendants().OfType<StackPanel>().First(p => p.Name == "CollapsedLead");
            var workspace = window.GetVisualDescendants().OfType<WorkspaceView>().Single();
            var nonDockChrome = workspace.FindControl<Border>("NonDockTopChrome")!;
            var statusBar = window.GetVisualDescendants().OfType<Border>().First(b => b.Name == "StatusBar");

            // Status bar is hidden by default (minimal composer footer caption replaces it); when enabled it spans full width at 24px height.
            Assert.False(statusBar.IsVisible);
            var layout = AppHost.Get<WorkbenchLayoutService>();
            layout.SetShowStatusBar(true);
            Frames.Pump();
            window.UpdateLayout();
            Assert.True(statusBar.IsVisible);
            Assert.Equal(24, statusBar.Bounds.Height, 0.5);
            Assert.Equal(window.Bounds.Width, statusBar.Bounds.Width, 1.0);
            layout.SetShowStatusBar(false);
            Frames.Pump();
            window.UpdateLayout();
            Assert.False(statusBar.IsVisible);

            // While sidebar is expanded, CollapsedLead is truly hidden (not just zero opacity).
            Assert.False(lead.IsVisible);
            Assert.Equal(0, lead.Opacity);

            // Collapse sidebar: CollapsedLead becomes visible and WorkspaceView reserves top chrome clearance.
            shell.IsSidebarCollapsed = true;
            Assert.True(Frames.Until(() => main.ColumnDefinitions[0].Width.Value < 0.01));
            Frames.Pump();
            window.UpdateLayout();

            Assert.True(lead.IsVisible);
            Assert.Equal(1, lead.Opacity);
            Assert.True(workspace.LeftInset > 0);
            Assert.True(nonDockChrome.IsVisible);
            Assert.Equal(ThemeService.CurrentMetrics.TopRowHeight, nonDockChrome.Bounds.Height, 0.5);

            // Expand sidebar again: wait for slide to settle, then CollapsedLead hides cleanly.
            shell.IsSidebarCollapsed = false;
            Assert.True(Frames.Until(() => Math.Abs(main.ColumnDefinitions[0].Width.Value - shell.LeftColumnWidth.Value) < 0.01 && !lead.IsVisible));
            Frames.Pump();
            window.UpdateLayout();

            Assert.False(lead.IsVisible);
            Assert.Equal(0, lead.Opacity);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void MaxRightPanelWidth_supports_wide_panels_and_persists_width()
    {
        Assert.True(ShellViewModel.MaxRightPanelWidth >= 900);

        var window = new MainWindow();
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var shell = AppHost.Get<ShellViewModel>();
            var main = window.GetVisualDescendants().OfType<Grid>().First(g => g.Name == "Main");
            shell.IsRightPanelOpen = true;
            Assert.True(Frames.Until(() => Math.Abs(main.ColumnDefinitions[4].Width.Value - shell.RightPanelWidth) < 0.01));
            Frames.Pump();
            window.UpdateLayout();

            shell.CommitRightPanelWidth(820);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.Equal(820, shell.RightPanelWidth);
            Assert.Equal(820, AppHost.Get<ISettingsStore>().Current.RightPanel.Width);
            Assert.Equal(820, main.ColumnDefinitions[4].Width.Value);

            shell.CommitRightPanelWidth(1200);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.Equal(ShellViewModel.MaxRightPanelWidth, shell.RightPanelWidth);
            Assert.Equal(ShellViewModel.MaxRightPanelWidth, AppHost.Get<ISettingsStore>().Current.RightPanel.Width);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void ProjectGroupViewModel_exposes_visible_group_border_brushes()
    {
        var projects = AppHost.Get<IProjectService>();
        var rail = AppHost.Get<ProjectRailViewModel>();
        var a = projects.AddProject(Directory.CreateTempSubdirectory("octopus-border-a-").FullName, "Alpha");
        var b = projects.AddProject(Directory.CreateTempSubdirectory("octopus-border-b-").FullName, "Beta");
        var group = projects.AddGroup("Work", [a.Id]);
        projects.SetExpandedGroup(null);
        projects.SetCurrent(b.Id);

        var groupVm = rail.Entries.OfType<ProjectGroupViewModel>().Single(g => g.Id == group.Id);
        var folderBrush = Assert.IsType<SolidColorBrush>(groupVm.FolderBorder);
        var capsuleBrush = Assert.IsType<SolidColorBrush>(groupVm.CapsuleBorder);
        Assert.True(folderBrush.Opacity >= 0.5, $"FolderBorder opacity {folderBrush.Opacity}");
        Assert.True(capsuleBrush.Opacity >= 0.5, $"CapsuleBorder opacity {capsuleBrush.Opacity}");
        Assert.True(folderBrush.Color.A > 0);
        Assert.True(capsuleBrush.Color.A > 0);

        var window = new MainWindow();
        window.Show();
        Frames.Pump();
        window.UpdateLayout();
        try
        {
            var groupView = window.GetVisualDescendants().OfType<ProjectGroupView>().Single();
            var folderBorder = groupView.FindControl<Border>("FolderFrameBorder")!;
            var capsuleBorder = groupView.FindControl<Border>("CapsuleFrameBorder")!;
            Assert.True(folderBorder.IsVisible);
            Assert.Equal(new Thickness(1), folderBorder.BorderThickness);
            Assert.Same(groupVm.FolderBorder, folderBorder.BorderBrush);
            Assert.Equal(new Thickness(1), capsuleBorder.BorderThickness);
            Assert.Same(groupVm.CapsuleBorder, capsuleBorder.BorderBrush);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void Tooltip_controls_receive_opaque_surface_and_border_styles()
    {
        var standardTip = new ToolTip { Content = "Standard tooltip" };
        var arcTip = new TKCode.Arc.Tooltip { Content = "Arc tooltip" };
        var window = new Window
        {
            Width = 400,
            Height = 200,
            Content = new StackPanel { Children = { standardTip, arcTip } },
        };
        window.Show();
        Frames.Pump();
        window.UpdateLayout();
        try
        {
            Assert.NotNull(standardTip.Template);
            Assert.NotNull(standardTip.Background);
            Assert.NotNull(standardTip.BorderBrush);
            Assert.Equal(1, standardTip.Opacity);
            Assert.Equal(new Thickness(1), standardTip.BorderThickness);
            Assert.Equal(new Thickness(8, 4), standardTip.Padding);

            Assert.NotNull(arcTip.Background);
            Assert.NotNull(arcTip.Foreground);
            Assert.NotNull(arcTip.BorderBrush);
            Assert.Equal(1, arcTip.Opacity);
            Assert.Equal(new Thickness(1), arcTip.BorderThickness);
            Assert.Equal(new Thickness(8, 4), arcTip.Padding);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }
}
