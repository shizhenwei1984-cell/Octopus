using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using Octopus.Mobile.Common;
using Octopus.Mobile.Conversations;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Settings;
using Octopus.Mobile.Terminals;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using Octopus.Remote.Tests;
using TKCode.Arc;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// Regression tests for the mobile background/foreground anti-freeze architecture and Me -> Settings Center navigation:
/// minimal-diff collection sync, streaming Markdown throttling + prefix reuse, lazy single-tab mounting,
/// background stream suspension + single-snapshot recovery, and Settings Center controls.
/// </summary>
public class AntiFreezeTests
{
    [Fact]
    public void Collection_diff_sync_avoids_clear_and_add_storms_for_unchanged_and_incremental_updates()
    {
        var a = new object();
        var b = new object();
        var c = new object();
        var d = new object();
        var collection = new ObservableCollection<object> { a, b, c };
        var events = new List<NotifyCollectionChangedAction>();
        collection.CollectionChanged += (_, e) => events.Add(e.Action);

        // Identical list -> zero events!
        Assert.False(MobileCollectionSync.SyncByReference(collection, [a, b, c]));
        Assert.Empty(events);

        // Adding 1 item at end -> single Add, never Reset!
        Assert.True(MobileCollectionSync.SyncByReference(collection, [a, b, c, d]));
        Assert.Equal([NotifyCollectionChangedAction.Add], events);
        Assert.Equal([a, b, c, d], collection);

        // Removing 1 item -> single Remove, never Reset!
        events.Clear();
        Assert.True(MobileCollectionSync.SyncByReference(collection, [a, c, d]));
        Assert.Equal([NotifyCollectionChangedAction.Remove], events);
        Assert.Equal([a, c, d], collection);

        // Reordering -> Move, never Reset!
        events.Clear();
        Assert.True(MobileCollectionSync.SyncByReference(collection, [c, a, d]));
        Assert.DoesNotContain(NotifyCollectionChangedAction.Reset, events);
        Assert.Equal([c, a, d], collection);
    }

    [AvaloniaFact]
    public void Markdown_view_throttles_streaming_bursts_reuses_unchanged_prefix_blocks_and_flushes_on_completion()
    {
        var view = new MobileMarkdownView { IsStreaming = true };

        // First non-empty render happens immediately so UI isn't blank.
        view.Markdown = "# Heading\n\nFirst paragraph.\n\nStreaming start";
        Assert.Equal(1, view.RebuildCount);
        Assert.Equal(3, view.Blocks.Count);

        // Burst of 25 rapid streaming deltas within <120ms: must be coalesced instead of 25 full rebuilds!
        for (var i = 1; i <= 25; i++)
        {
            view.Markdown = $"# Heading\n\nFirst paragraph.\n\nStreaming token {i}";
        }
        Assert.Equal(1, view.RebuildCount);

        // Ending streaming flushes the final text immediately and reuses the 2 unchanged prefix blocks (Heading + First paragraph).
        view.IsStreaming = false;
        Assert.Equal(2, view.RebuildCount);
        Assert.Equal(2, view.LastReusedBlockCount);
        Assert.Equal(3, view.Blocks.Count);
        Assert.Contains("Streaming token 25", view.Blocks[2].RawText);
    }

    [AvaloniaFact]
    public void Hosts_page_lazily_mounts_only_one_root_tab_at_a_time_and_opens_settings_from_me_tab()
    {
        MobilePreferences.Current.ResetToDefaults();
        try
        {
            using var phone = new Phone();
            var page = phone.Top<HostsPage>();
            var hosts = (HostsViewModel)page.DataContext!;

            // Tab 0 (Activity): only ActivityTabContent is mounted in the visual tree.
            Assert.Same(page.FindControl<Control>("ActivityTabContent"), page.ActiveTabView);
            Assert.NotNull(TopLevel.GetTopLevel(page.FindControl<Control>("ActivityTabContent")!));
            Assert.Null(TopLevel.GetTopLevel(page.FindControl<Control>("HostsTabContent")!));
            Assert.False(page.FindControl<Control>("HostsTabContent")!.IsEffectivelyVisible);
            Assert.Null(TopLevel.GetTopLevel(page.FindControl<Control>("AccountTabContent")!));
            Assert.False(page.FindControl<Control>("AccountTabContent")!.IsEffectivelyVisible);

            // Switch to Tab 3 (Me): AccountTabContent mounts lazily while previously visited ActivityTabContent stays
            // hidden (zero-detach avoids Avalonia style re-evaluation storms on tab back-switches) and unvisited tabs stay detached.
            hosts.SelectedTab = HostsViewModel.TabAccount;
            Phone.Pump();
            Assert.Same(page.FindControl<Control>("AccountTabContent"), page.ActiveTabView);
            Assert.NotNull(TopLevel.GetTopLevel(page.FindControl<Control>("AccountTabContent")!));
            Assert.NotNull(TopLevel.GetTopLevel(page.FindControl<Control>("ActivityTabContent")!));
            Assert.False(page.FindControl<Control>("ActivityTabContent")!.IsVisible);
            Assert.False(page.FindControl<Control>("ActivityTabContent")!.IsEffectivelyVisible);
            Assert.Null(TopLevel.GetTopLevel(page.FindControl<Control>("HostsTabContent")!));
            Assert.Null(page.FindControl<Control>("NavSettingsButton"));
            Assert.True(page.FindControl<Control>("MeSettingsRow")!.IsEffectivelyVisible);
            Assert.True(page.FindControl<Control>("MeDiagnosticsRow")!.IsEffectivelyVisible);

            // Clicking Settings from Me tab pushes focused SettingsPage.
            hosts.OpenSettingsCommand.Execute(null);
            Phone.Settle();
            var settingsPage = phone.Top<SettingsPage>();
            var settingsVm = (SettingsViewModel)settingsPage.DataContext!;

            // Theme switching updates both ArcThemeManager (palette tokens) and Avalonia RequestedThemeVariant.
            settingsVm.SelectedThemeIndex = (int)MobileThemeMode.Dark;
            Assert.Equal(MobileThemeMode.Dark, MobilePreferences.Current.ThemeMode);
            Assert.Equal(ThemeVariant.Dark, Avalonia.Application.Current?.RequestedThemeVariant);
            Assert.Equal(ArcAppearance.Dark, ArcTheme.State.Appearance);
            Assert.True(ArcTheme.Manager.IsDark);

            settingsVm.SelectedThemeIndex = (int)MobileThemeMode.Light;
            Assert.Equal(MobileThemeMode.Light, MobilePreferences.Current.ThemeMode);
            Assert.Equal(ThemeVariant.Light, Avalonia.Application.Current?.RequestedThemeVariant);
            Assert.Equal(ArcAppearance.Light, ArcTheme.State.Appearance);
            Assert.False(ArcTheme.Manager.IsDark);

            // Unified anti-freeze toggle keeps both underlying background flags in sync.
            settingsVm.BackgroundAntiFreezeProtection = false;
            Assert.False(MobilePreferences.Current.SuspendStreamInBackground);
            Assert.False(MobilePreferences.Current.SnapshotResyncOnResume);
            settingsVm.BackgroundAntiFreezeProtection = true;
            Assert.True(MobilePreferences.Current.SuspendStreamInBackground);
            Assert.True(MobilePreferences.Current.SnapshotResyncOnResume);

            var beforeFont = settingsVm.TerminalFontSize;
            settingsVm.LargerFontCommand.Execute(null);
            Assert.Equal(beforeFont + 1, settingsVm.TerminalFontSize);

            // Live CompactDensity toggle applies/removes .compact CSS class on MobileShell root immediately.
            Assert.Contains("compact", phone.Shell.Classes);
            settingsVm.CompactDensity = false;
            Phone.Pump();
            Assert.DoesNotContain("compact", phone.Shell.Classes);
            settingsVm.ResetDefaultsCommand.Execute(null);
            Phone.Pump();
            Assert.Equal(ArcAppearance.System, ArcTheme.State.Appearance);
            Assert.True(MobilePreferences.Current.CompactDensity);
            Assert.Contains("compact", phone.Shell.Classes);
            Assert.Equal(12, settingsVm.TerminalFontSize);

            settingsVm.BackCommand.Execute(null);
            Phone.Settle();
            phone.Top<HostsPage>();
        }
        finally
        {
            MobilePreferences.Current.ResetToDefaults();
        }
    }

    [AvaloniaFact]
    public void Terminal_paste_confirm_preference_guards_multiline_sends_and_allows_single_line()
    {
        MobilePreferences.Current.ResetToDefaults();
        try
        {
            using var phone = new Phone();
            var session = phone.Workspace.Hosts[0].Projects[0].Sessions[1];
            phone.Shell.ShowHost(session.Project.Host);
            phone.Shell.ShowSession(session);
            Assert.True(Phone.Until(() => phone.Top<TerminalPage>().ReadScreenText().Trim().Length > 0));
            var terminal = (TerminalViewModel)phone.Top<TerminalPage>().DataContext!;
            terminal.FitCommand.Execute(null);
            Phone.Pump();

            // Multi-line composer text prompts for confirmation when TerminalPasteConfirm is enabled.
            Assert.True(MobilePreferences.Current.TerminalPasteConfirm);
            terminal.ComposeText = "echo first\necho second";
            terminal.SendCommand.Execute(null);
            Assert.True(terminal.IsPasteConfirmOpen);
            Assert.Equal("echo first\necho second", terminal.ComposeText);

            // Cancelling leaves terminal untouched.
            terminal.CancelPasteCommand.Execute(null);
            Assert.False(terminal.IsPasteConfirmOpen);
            Assert.Equal("", phone.Workspace.ConnectionOf(session)!.Received);

            // Re-sending and confirming transmits the payload and clears the composer.
            terminal.SendCommand.Execute(null);
            Assert.True(terminal.IsPasteConfirmOpen);
            terminal.ConfirmPasteCommand.Execute(null);
            Assert.False(terminal.IsPasteConfirmOpen);
            Assert.Equal("", terminal.ComposeText);
            Assert.True(Phone.Until(() => phone.Workspace.ConnectionOf(session)!.Received == "echo first\necho second\r"));

            // Disabling TerminalPasteConfirm sends multi-line text directly without confirmation.
            MobilePreferences.Current.TerminalPasteConfirm = false;
            terminal.ComposeText = "ls\npwd";
            terminal.SendCommand.Execute(null);
            Assert.False(terminal.IsPasteConfirmOpen);
            Assert.True(Phone.Until(() => phone.Workspace.ConnectionOf(session)!.Received.EndsWith("ls\npwd\r", StringComparison.Ordinal)));
        }
        finally
        {
            MobilePreferences.Current.ResetToDefaults();
        }
    }

    [AvaloniaFact]
    public async Task Background_dirty_host_reloads_cleanly_on_foreground_without_stale_projects()
    {
        MobilePreferences.Current.ResetToDefaults();
        await using var relay = new FakeRelay();
        await using var studio = await Computer.StartAsync(relay);
        studio.Workspace.AddProject("Octopus", "/home/ada/code/Octopus");

        using var phone = new RealPhone(relay);
        phone.SignIn(relay);
        phone.Pair(studio);

        var host = phone.Remote.Workspace.Hosts.Single(h => h.Id == studio.Identity.Id);
        Assert.True(Phone.Until(() => host.Projects.Count == 1));

        try
        {
            // Background the phone and add a project on Desktop while backgrounded (workspace event suppressed while asleep).
            MobileHost.NotifyBackgrounded();
            phone.Remote.Workspace.OnAppBackgrounded();
            studio.Workspace.AddProject("Octopus-New", "/home/ada/code/Octopus-New");
            await Task.Delay(120);
            Assert.Single(host.Projects);

            // Returning to foreground automatically reloads dirty connected hosts so no stale project list persists.
            MobileHost.NotifyForegrounded();
            phone.Remote.Workspace.OnAppForegrounded();
            Assert.True(Phone.Until(() => host.Projects.Any(p => p.Name == "Octopus-New"), 8_000),
                "Dirty connected host did not reload new projects after returning from background.");
        }
        finally
        {
            MobileHost.NotifyForegrounded();
            MobilePreferences.Current.ResetToDefaults();
        }
    }

    [AvaloniaFact]
    public async Task Background_stream_suspension_drops_background_bursts_and_resyncs_with_single_snapshot_on_foreground()
    {
        MobilePreferences.Current.ResetToDefaults();
        await using var relay = new FakeRelay();
        await using var studio = await Computer.StartAsync(relay);
        var project = studio.Workspace.AddProject("Octopus", "/home/ada/code/Octopus");
        var gui = studio.Workspace.AddItem(project, "流式防卡死验证", "claude", surface: ItemSurfaces.Gui);

        using var phone = new RealPhone(relay);
        phone.SignIn(relay);
        phone.Pair(studio);

        var host = phone.Remote.Workspace.Hosts.Single(h => h.Id == studio.Identity.Id);
        Assert.True(Phone.Until(() => host.Projects.Count == 1 && host.Projects[0].Sessions.Count == 1));
        phone.Shell.ShowSession(host.Projects[0].Sessions[0]);
        Assert.True(Phone.Until(() => phone.Shell.Top is ConversationPage));
        var convVm = phone.Model<ConversationViewModel>();
        Assert.True(Phone.Until(() => convVm.IsLoaded));

        try
        {
            MobileHost.NotifyBackgrounded();
            phone.Remote.Workspace.OnAppBackgrounded();

            // Simulate a burst of prompts/updates happening on the host while the phone is backgrounded.
            var fakeConv = studio.Workspace.ConversationOf(gui.Id);
            for (var i = 1; i <= 15; i++)
            {
                fakeConv.Prompt(new AcpPromptMessage { ItemId = gui.Id, Text = $"后台消息 {i}" });
            }

            // Return to foreground: recovers via single fresh snapshot without hanging and shows the latest state.
            MobileHost.NotifyForegrounded();
            phone.Remote.Workspace.OnAppForegrounded();

            Assert.True(Phone.Until(() =>
                convVm.IsLoaded
                && !convVm.HasError
                && convVm.Entries.OfType<ConversationUserEntry>().Any(e => e.Text == "后台消息 15"), 10_000),
                $"Conversation did not resync to latest entry after foreground resume. Entries={convVm.Entries.Count}, Error={convVm.ErrorText}");
        }
        finally
        {
            MobileHost.NotifyForegrounded();
            MobilePreferences.Current.ResetToDefaults();
        }
    }

    [AvaloniaFact]
    public async Task Conversation_mounts_windowed_tail_entries_on_entry_and_expands_earlier_on_demand()
    {
        await using var relay = new FakeRelay();
        await using var studio = await Computer.StartAsync(relay);
        var project = studio.Workspace.AddProject("Octopus", "/home/ada/code/Octopus");
        var gui = studio.Workspace.AddItem(project, "长对话窗口化测试", "claude", surface: ItemSurfaces.Gui);
        var fakeConv = studio.Workspace.ConversationOf(gui.Id);
        for (var i = 1; i <= 40; i++)
        {
            fakeConv.Prompt(new AcpPromptMessage { ItemId = gui.Id, Text = $"历史消息 {i}" });
        }

        using var phone = new RealPhone(relay);
        phone.SignIn(relay);
        phone.Pair(studio);

        var host = phone.Remote.Workspace.Hosts.Single(h => h.Id == studio.Identity.Id);
        Assert.True(Phone.Until(() => host.Projects.Count == 1 && host.Projects[0].Sessions.Count == 1));
        phone.Shell.ShowSession(host.Projects[0].Sessions[0]);
        Assert.True(Phone.Until(() => phone.Shell.Top is ConversationPage));
        var convVm = phone.Model<ConversationViewModel>();
        Assert.True(Phone.Until(() => convVm.IsLoaded && convVm.Entries.Count >= 40));

        // Initial mount renders only the latest window (18 entries) so opening long sessions stays fluid.
        Assert.Equal(ConversationViewModel.InitialVisibleEntries, convVm.DisplayedEntries.Count);
        Assert.True(convVm.HasHiddenEarlier);
        Assert.Equal(convVm.Entries.Count - ConversationViewModel.InitialVisibleEntries, convVm.HiddenEarlierCount);
        Assert.Same(convVm.Entries[^1], convVm.DisplayedEntries[^1]);

        // Expanding earlier entries reveals the next batch without dropping the tail.
        convVm.LoadEarlierVisibleCommand.Execute(null);
        Assert.True(convVm.DisplayedEntries.Count > ConversationViewModel.InitialVisibleEntries);
        Assert.Same(convVm.Entries[^1], convVm.DisplayedEntries[^1]);

        while (convVm.HasHiddenEarlier) convVm.LoadEarlierVisibleCommand.Execute(null);
        Assert.Equal(convVm.Entries.Count, convVm.DisplayedEntries.Count);
        Assert.False(convVm.HasHiddenEarlier);
    }

    [AvaloniaFact]
    public void SessionLoadingView_animates_only_while_visible_and_attached()
    {
        var view = new SessionLoadingView
        {
            Mode = SessionLoadingMode.Conversation,
            StatusText = "正在同步对话时间线…",
            LocationText = "Octopus · Mac · 局域网",
        };
        var window = new Window { Width = 390, Height = 640, Content = view };
        window.Show();
        Phone.Pump();

        Assert.True(view.IsSkeletonAnimating);

        view.IsVisible = false;
        Phone.Pump();
        Assert.False(view.IsSkeletonAnimating);

        view.Mode = SessionLoadingMode.Terminal;
        view.IsVisible = true;
        Phone.Pump();
        Assert.True(view.IsSkeletonAnimating);

        window.Close();
        Phone.Pump();
        Assert.False(view.IsSkeletonAnimating);
    }
}
