using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Octopus.Acp.Protocol;
using Octopus.App.Activity;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.App.Sidebar;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Core.Settings;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>Tests slot-based workbench layout customization, Codex single-column tree sidebar, and live TPS / cache telemetry.</summary>
public class WorkbenchLayoutAndTelemetryTests
{
    private static Project AddProject(string name) =>
        AppHost.Get<IProjectService>().AddProject(
            Directory.CreateTempSubdirectory("octopus-layout-" + name + "-").FullName,
            name);

    [Fact]
    public void SessionTelemetry_Computes_OpenAi_And_Anthropic_CacheHitRates_And_Tps()
    {
        using var service = new SessionTelemetryService();
        service.SetActiveItem("item-1");
        service.RegisterSession("item-1", "claude", "Claude Code", "claude-sonnet-4");

        // Streaming phase produces live estimated TPS.
        service.RecordTurnStart("item-1", "claude", "Claude Code", "claude-sonnet-4");
        service.RecordStreamChunk("item-1", "Here is a streaming response with plenty of tokens to estimate speed cleanly.", isThought: false);
        var streaming = service.Active;
        Assert.NotNull(streaming);
        Assert.True(streaming.IsStreaming);
        Assert.True(streaming.CurrentTps > 0);
        Assert.True(streaming.IsTpsEstimated);

        // Turn 1: Anthropic style (InputTokens = uncached 2_000, CachedReadTokens = 18_000 -> 90% cache hit).
        service.RecordTurnComplete(
            "item-1",
            "claude",
            "Claude Code",
            "claude-sonnet-4",
            new AcpUsage
            {
                InputTokens = 2_000,
                OutputTokens = 600,
                CachedReadTokens = 18_000,
                CachedWriteTokens = 0,
                TotalTokens = 20_600,
            },
            elapsedSeconds: 10.0);

        var afterTurn1 = service.Active!;
        Assert.False(afterTurn1.IsStreaming);
        Assert.False(afterTurn1.IsTpsEstimated);
        Assert.True(afterTurn1.CurrentTps > 0);
        Assert.NotNull(afterTurn1.CacheHitRate);
        Assert.InRange(afterTurn1.CacheHitRate!.Value, 0.899, 0.901);
        Assert.Equal(1, afterTurn1.TurnCount);
        Assert.Equal(20_600, afterTurn1.TotalTokens);

        // Turn 2: OpenAI/Gemini subset style (InputTokens = 10_000 includes CachedReadTokens = 8_000 -> 80% cache hit).
        service.SetActiveItem("item-2");
        service.RegisterSession("item-2", "codex", "Codex", "gpt-5");
        service.RecordTurnComplete(
            "item-2",
            "codex",
            "Codex",
            "gpt-5",
            new AcpUsage
            {
                InputTokens = 10_000,
                OutputTokens = 500,
                CachedReadTokens = 8_000,
                TotalTokens = 10_500,
            },
            elapsedSeconds: 5.0);

        var openAiSnap = service.Active!;
        Assert.Equal(100.0, openAiSnap.CurrentTps, 1);
        Assert.NotNull(openAiSnap.CacheHitRate);
        Assert.InRange(openAiSnap.CacheHitRate!.Value, 0.799, 0.801);
        Assert.Equal(80.0, openAiSnap.ToJson()["cacheHitRate"]!.GetValue<double>(), 1);
    }

    [Fact]
    public void SessionTelemetry_Uses_Cumulative_Reported_Usage_As_Turn_Deltas()
    {
        using var service = new SessionTelemetryService();
        service.SetActiveItem("devin-item");
        service.RegisterSession("devin-item", "devin", "Devin CLI", "swe-2-1-medium");

        // A resumed Devin session first reports its historical cumulative totals: they become the baseline.
        service.RecordCumulativeUsage("devin-item", new AcpUsage
        {
            InputTokens = 10_000,
            OutputTokens = 1_000,
            CachedReadTokens = 50_000,
            TotalTokens = 61_000,
        });

        service.RecordTurnStart("devin-item", "devin", "Devin CLI", "swe-2-1-medium");
        service.RecordStreamChunk("devin-item", "working", isThought: false);
        service.RecordCumulativeUsage("devin-item", new AcpUsage
        {
            InputTokens = 12_000,
            OutputTokens = 1_250,
            CachedReadTokens = 58_000,
            TotalTokens = 71_250,
        });

        // Devin's prompt response can carry an empty usage object; the cumulative delta is the real turn usage.
        service.RecordTurnComplete("devin-item", "devin", "Devin CLI", "swe-2-1-medium", new AcpUsage(), elapsedSeconds: 5.0);

        var snapshot = service.Active!;
        Assert.Equal(2_000, snapshot.LastInputTokens);
        Assert.Equal(250, snapshot.LastOutputTokens);
        Assert.Equal(8_000, snapshot.LastCachedReadTokens);
        Assert.Equal(12_000, snapshot.TotalInputTokens);
        Assert.Equal(1_250, snapshot.TotalOutputTokens);
        Assert.Equal(58_000, snapshot.TotalCachedReadTokens);
        Assert.NotNull(snapshot.CacheHitRate);
        Assert.InRange(snapshot.CacheHitRate!.Value, 0.79, 0.81);
    }

    [AvaloniaFact, FreshApp]
    public void WorkbenchLayoutService_Switches_Presets_Reorders_Sections_And_Filters_Menus()
    {
        var layout = AppHost.Get<WorkbenchLayoutService>();
        var settings = AppHost.Get<ISettingsStore>();
        var shell = AppHost.Get<ShellViewModel>();

        // Default is Classic with Activity Bar visible.
        Assert.Equal(WorkbenchLayoutPresets.Classic, layout.Preset);
        Assert.True(shell.ShowActivityBar);
        Assert.True(shell.ShowClassicProjectSidebar);
        Assert.False(shell.ShowCodexProjectSidebar);
        Assert.True(shell.EffectiveRailWidth > 0);

        // Switch to Codex preset: Activity Bar hides and Codex Tree becomes active.
        Assert.True(layout.ApplyPreset(WorkbenchLayoutPresets.Codex));
        Assert.False(layout.ShowActivityBar);
        Assert.Equal(SidebarLayoutModes.CodexTree, layout.SidebarMode);
        Assert.False(shell.ShowActivityBar);
        Assert.Equal(0, shell.EffectiveRailWidth);
        Assert.True(shell.ShowCodexProjectSidebar);
        Assert.False(shell.ShowClassicProjectSidebar);
        Assert.Equal(WorkbenchLayoutPresets.Codex, settings.Current.Layout.Preset);

        // Switch to Focus preset: primary & right sidebars collapse.
        Assert.True(layout.ApplyPreset(WorkbenchLayoutPresets.Focus));
        Assert.True(shell.IsSidebarCollapsed);
        Assert.False(shell.IsRightPanelOpen);

        // Reorder sidebar sections and toggle visibility.
        layout.ApplyPreset(WorkbenchLayoutPresets.Codex);
        var beforeOrder = layout.GetOrderedSections().Select(s => s.Id).ToList();
        Assert.Equal(WorkbenchLayoutService.SectionProjects, beforeOrder[0]);
        layout.MoveSection(WorkbenchLayoutService.SectionRecent, -1);
        var afterOrder = layout.GetOrderedSections().Select(s => s.Id).ToList();
        Assert.Equal(WorkbenchLayoutService.SectionRecent, afterOrder[0]);

        layout.SetSectionVisible(WorkbenchLayoutService.SectionBots, false);
        Assert.False(layout.IsSectionVisible(WorkbenchLayoutService.SectionBots));

        // Filter project menu item and status bar item.
        layout.SetProjectMenuItemVisible(WorkbenchLayoutService.ProjectMenuRemove, false);
        Assert.False(layout.IsProjectMenuItemVisible(WorkbenchLayoutService.ProjectMenuRemove));
        layout.SetStatusBarItemVisible("octopus.session-telemetry.metrics", false);
        Assert.False(layout.IsStatusBarItemVisible("octopus.session-telemetry.metrics"));

        var exported = layout.ExportLayoutJson();
        Assert.Contains("\"sidebarMode\": \"codex-tree\"", exported);
        Assert.Contains("octopus.session-telemetry.metrics", exported);

        layout.ResetToDefault();
        Assert.Equal(WorkbenchLayoutPresets.Classic, layout.Preset);
        Assert.True(layout.ShowActivityBar);
        Assert.True(layout.IsStatusBarItemVisible("octopus.session-telemetry.metrics"));
    }

    [AvaloniaFact, FreshApp]
    public void ExportLayoutJson_preserves_the_complete_utf8_output()
    {
        AppHost.Get<ISettingsStore>().Update(s =>
        {
            s.Layout.Preset = WorkbenchLayoutPresets.Custom;
            s.Layout.ShowActivityBar = false;
            s.Layout.SidebarMode = SidebarLayoutModes.CodexTree;
            s.Sidebar.IsCollapsed = true;
            s.RightPanel.IsOpen = true;
            s.Layout.ShowStatusBar = false;
            s.Layout.SidebarSectionOrder = [WorkbenchLayoutService.SectionRecent, WorkbenchLayoutService.SectionProjects, WorkbenchLayoutService.SectionBots];
            s.Layout.HiddenSidebarSections = [WorkbenchLayoutService.SectionBots];
            s.Layout.HiddenProjectMenuItems = [WorkbenchLayoutService.ProjectMenuRemove];
            s.Layout.HiddenStatusBarItems = ["octopus.session-telemetry.metrics"];
        });

        // Pin the UTF-8 bytes, including property/array order and pretty-print formatting.
        var expected = """
            {
              "preset": "custom",
              "showActivityBar": false,
              "sidebarMode": "codex-tree",
              "showPrimarySidebar": false,
              "showSecondarySidebar": true,
              "showStatusBar": false,
              "sidebarSectionOrder": [
                "recent",
                "projects",
                "bots"
              ],
              "hiddenSidebarSections": [
                "bots"
              ],
              "hiddenProjectMenuItems": [
                "builtin:remove"
              ],
              "hiddenStatusBarItems": [
                "octopus.session-telemetry.metrics"
              ]
            }
            """.ReplaceLineEndings(Environment.NewLine);
        Assert.Equal(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(AppHost.Get<WorkbenchLayoutService>().ExportLayoutJson()));
    }

    [AvaloniaFact, FreshApp]
    public void ProjectChipContextMenu_And_CodexPopover_Respect_Layout_Menu_Customization()
    {
        var layout = AppHost.Get<WorkbenchLayoutService>();
        var rail = AppHost.Get<ProjectRailViewModel>();
        var codex = AppHost.Get<CodexSidebarViewModel>();
        var project = AddProject("ArcGallery");

        var chip = rail.Chips.Single(c => c.Id == project.Id);
        Assert.Contains(ProjectChipView.ContextMenuEntriesOf(chip),
            e => e.Header == AppLangResources.Get(AppLangResourceKind.RemoveProject));

        layout.SetProjectMenuItemVisible(WorkbenchLayoutService.ProjectMenuRemove, false);
        Assert.DoesNotContain(ProjectChipView.ContextMenuEntriesOf(chip),
            e => e.Header == AppLangResources.Get(AppLangResourceKind.RemoveProject));

        var node = Assert.Single(codex.VisibleProjects, p => p.Id == project.Id);
        Assert.True(node.ShowEmptySessions);
        codex.PrepareProjectPopover(node);
        Assert.Equal(project.Name, codex.PopoverProject?.Name);
        Assert.DoesNotContain(codex.ActiveProjectMenuActions, a => a.Id == WorkbenchLayoutService.ProjectMenuRemove);
        Assert.Contains(codex.ActiveProjectMenuActions, a => a.Id == WorkbenchLayoutService.ProjectMenuEdit);
    }

    [AvaloniaFact, FreshApp]
    public void ShellView_Renders_CodexSidebar_LayoutCustomizer_And_StatusBarPluginStrips()
    {
        var layout = AppHost.Get<WorkbenchLayoutService>();
        AddProject("ArcGallery");
        AddProject("ArcGalleryServer");
        layout.ApplyPreset(WorkbenchLayoutPresets.Codex);

        var shell = new ShellView { DataContext = AppHost.Get<ShellViewModel>() };
        var window = new Window { Width = 1200, Height = 760, Content = shell };
        window.Show();
        try
        {
            var codex = shell.FindControl<CodexSidebarView>("CodexSidebar");
            var leftStrip = shell.FindControl<Octopus.App.Plugins.StatusBarPluginStrip>("LeftStatusBarPluginStrip");
            var rightStrip = shell.FindControl<Octopus.App.Plugins.StatusBarPluginStrip>("RightStatusBarPluginStrip");
            Assert.NotNull(codex);
            Assert.NotNull(leftStrip);
            Assert.NotNull(rightStrip);
            Assert.True(codex!.IsVisible);
            Assert.True(codex.Bounds.Width > 180);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact, FreshApp]
    public void MinimalComposerFooter_Hides_When_Idle_And_Shows_Live_Telemetry_On_Turn()
    {
        var projects = AppHost.Get<IProjectService>();
        var project = AddProject("FooterTelemetry");
        var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Main", Surface = AgentSurface.Gui };
        projects.AddItem(project, item);

        var tabRegistry = AppHost.Get<Octopus.App.Workspace.ITabContentRegistry>();
        var control = tabRegistry.GetOrCreate(project, item);
        var vm = Assert.IsType<Octopus.App.AgentGui.AgentGuiTabViewModel>(control.DataContext);
        var telemetry = AppHost.Get<ISessionTelemetryService>();
        Frames.Pump();

        // Idle fresh session stays completely quiet (no "TPS --" noise).
        Assert.False(vm.HasComposerFooterTelemetry);
        Assert.NotEmpty(vm.ComposerFooterShortcutHint);

        // Streaming chunk surfaces live speed in the minimal footer caption.
        telemetry.RecordTurnStart(item.Id, "claude", "Claude Code", "claude-sonnet-4");
        telemetry.RecordStreamChunk(item.Id, "Streaming tokens for speed calculation in composer footer.", isThought: false);
        Frames.Pump();
        Assert.True(vm.HasComposerFooterTelemetry);
        Assert.True(vm.IsComposerFooterStreaming);
        Assert.Contains("tok/s", vm.ComposerFooterTelemetryText);

        // Turn completion surfaces speed + cache hit rate and clears streaming accent.
        telemetry.RecordTurnComplete(
            item.Id,
            "claude",
            "Claude Code",
            "claude-sonnet-4",
            new AcpUsage { InputTokens = 2_000, OutputTokens = 500, CachedReadTokens = 18_000, TotalTokens = 20_500 },
            elapsedSeconds: 5.0);
        Frames.Pump();
        Assert.True(vm.HasComposerFooterTelemetry);
        Assert.False(vm.IsComposerFooterStreaming);
        Assert.Contains("100 tok/s", vm.ComposerFooterTelemetryText);
        Assert.Contains("90%", vm.ComposerFooterTelemetryText);
    }
}
