using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.App.Plugins;
using Octopus.Core.Settings;
using Octopus.Storage;

namespace Octopus.App.Shell;

/// <summary>Descriptor for a sidebar section (built-in or contributed by a plugin) shown in the customizer and Codex sidebar.</summary>
public sealed record SidebarSectionDescriptor(
    string Id,
    string Title,
    string? Icon,
    bool IsPlugin,
    string? PluginName,
    bool IsVisible);

/// <summary>Descriptor for a workbench layout preset (built-in or contributed by a plugin).</summary>
public sealed record LayoutPresetDescriptor(
    string Id,
    string Title,
    string Description,
    bool IsPlugin,
    string? PluginName);

/// <summary>
/// Manages slot-based workbench layout customization (Activity Bar, Primary Sidebar mode, Secondary Sidebar, Status Bar,
/// ordered sidebar sections, project context menu items, and status bar items) persisted in <see cref="WorkbenchLayoutSettings"/>.
/// </summary>
public sealed class WorkbenchLayoutService
{
    public const string SectionProjects = "projects";
    public const string SectionRecent = "recent";
    public const string SectionBots = "bots";

    public const string ProjectMenuOpenFolder = "builtin:openFolder";
    public const string ProjectMenuEdit = "builtin:edit";
    public const string ProjectMenuHide = "builtin:hide";
    public const string ProjectMenuGroup = "builtin:group";
    public const string ProjectMenuRemove = "builtin:remove";

    public const string StatusItemProject = "builtin:project";
    public const string StatusItemMarketplace = "builtin:marketplace";
    public const string StatusItemReady = "builtin:ready";
    public const string StatusItemSettings = "builtin:settings";

    private static readonly string[] BuiltinSectionIds = [SectionProjects, SectionRecent, SectionBots];
    private static readonly JsonSerializerOptions PrettyJson = new() { WriteIndented = true };

    private readonly ISettingsStore _settings;
    private readonly PluginSidebarService? _pluginSidebar;

    public WorkbenchLayoutService(ISettingsStore settings, PluginSidebarService? pluginSidebar = null)
    {
        _settings = settings;
        _pluginSidebar = pluginSidebar;
        _pluginSidebar?.Changed += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
    }

    public WorkbenchLayoutSettings Current => _settings.Current.Layout;

    /// <summary>Raised whenever layout settings or plugin-contributed sidebar/preset options change.</summary>
    public event EventHandler? Changed;

    public string Preset => Current.Preset;
    public bool ShowActivityBar => Current.ShowActivityBar;
    public string SidebarMode => Current.SidebarMode;
    public bool ShowStatusBar => Current.ShowStatusBar;

    public bool IsCodexSidebarMode => string.Equals(SidebarMode, SidebarLayoutModes.CodexTree, StringComparison.OrdinalIgnoreCase);

    public string? ActivePluginSidebarLayoutId =>
        SidebarLayoutModes.TryParsePlugin(SidebarMode, out var id) ? id : null;

    public IReadOnlyList<LayoutPresetDescriptor> GetPresets()
    {
        var list = new List<LayoutPresetDescriptor>
        {
            new(
                WorkbenchLayoutPresets.Classic,
                PluginText.Get("经典双栏", "Classic IDE"),
                PluginText.Get("54px 项目图标轨 + 会话列表 + 右侧辅助栏", "54px project rail + session sidebar + right panel"),
                IsPlugin: false,
                PluginName: null),
            new(
                WorkbenchLayoutPresets.Codex,
                PluginText.Get("Codex 单栏树", "Codex Tree"),
                PluginText.Get("收起图标轨，左侧以项目折叠树直接列出聊天与浮层菜单", "Hide rail; single-column project tree with floating action menu"),
                IsPlugin: false,
                PluginName: null),
            new(
                WorkbenchLayoutPresets.Focus,
                PluginText.Get("专注模式", "Focus"),
                PluginText.Get("隐藏图标轨与两侧边栏，聚焦主对话工作区", "Hide rail and sidebars for distraction-free focus"),
                IsPlugin: false,
                PluginName: null),
        };

        if (_pluginSidebar is not null)
        {
            foreach (var preset in _pluginSidebar.LayoutPresets)
            {
                list.Add(new LayoutPresetDescriptor(
                    preset.Id,
                    preset.DisplayTitle,
                    preset.DisplayDescription ?? "",
                    IsPlugin: true,
                    PluginName: preset.PluginName));
            }
        }
        return list;
    }

    public bool ApplyPreset(string presetId)
    {
        if (string.IsNullOrWhiteSpace(presetId)) return false;

        if (string.Equals(presetId, WorkbenchLayoutPresets.Classic, StringComparison.OrdinalIgnoreCase))
        {
            _settings.Update(s =>
            {
                s.Layout.Preset = WorkbenchLayoutPresets.Classic;
                s.Layout.ShowActivityBar = true;
                s.Layout.SidebarMode = SidebarLayoutModes.Classic;
                s.Layout.ShowStatusBar = false;
                s.Layout.StatusBarDefaultMigrated = true;
                s.Sidebar.IsCollapsed = false;
            });
            Changed?.Invoke(this, EventArgs.Empty);
            return true;
        }

        if (string.Equals(presetId, WorkbenchLayoutPresets.Codex, StringComparison.OrdinalIgnoreCase))
        {
            _settings.Update(s =>
            {
                s.Layout.Preset = WorkbenchLayoutPresets.Codex;
                s.Layout.ShowActivityBar = false;
                s.Layout.SidebarMode = SidebarLayoutModes.CodexTree;
                s.Layout.ShowStatusBar = false;
                s.Layout.StatusBarDefaultMigrated = true;
                s.Sidebar.IsCollapsed = false;
            });
            Changed?.Invoke(this, EventArgs.Empty);
            return true;
        }

        if (string.Equals(presetId, WorkbenchLayoutPresets.Focus, StringComparison.OrdinalIgnoreCase))
        {
            _settings.Update(s =>
            {
                s.Layout.Preset = WorkbenchLayoutPresets.Focus;
                s.Layout.ShowActivityBar = false;
                s.Layout.ShowStatusBar = false;
                s.Layout.StatusBarDefaultMigrated = true;
                s.Sidebar.IsCollapsed = true;
                s.RightPanel.IsOpen = false;
            });
            Changed?.Invoke(this, EventArgs.Empty);
            return true;
        }

        if (_pluginSidebar?.FindLayoutPreset(presetId) is { } pluginPreset)
        {
            var c = pluginPreset.Contribution;
            _settings.Update(s =>
            {
                s.Layout.Preset = c.Id;
                s.Layout.ShowActivityBar = c.ShowActivityBar;
                s.Layout.SidebarMode = string.IsNullOrWhiteSpace(c.SidebarMode) ? SidebarLayoutModes.Classic : c.SidebarMode;
                s.Layout.ShowStatusBar = c.ShowStatusBar;
                s.Layout.StatusBarDefaultMigrated = true;
                s.Sidebar.IsCollapsed = false;
                s.RightPanel.IsOpen = c.ShowRightPanel;
                if (c.SidebarSections is { Count: > 0 })
                {
                    s.Layout.SidebarSectionOrder = [.. c.SidebarSections];
                }
            });
            Changed?.Invoke(this, EventArgs.Empty);
            return true;
        }

        return false;
    }

    public void SetShowActivityBar(bool value)
    {
        if (Current.ShowActivityBar == value) return;
        _settings.Update(s =>
        {
            s.Layout.ShowActivityBar = value;
            s.Layout.Preset = WorkbenchLayoutPresets.Custom;
        });
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetSidebarMode(string mode)
    {
        if (string.IsNullOrWhiteSpace(mode) || string.Equals(Current.SidebarMode, mode, StringComparison.Ordinal)) return;
        _settings.Update(s =>
        {
            s.Layout.SidebarMode = mode;
            s.Layout.Preset = WorkbenchLayoutPresets.Custom;
        });
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetShowStatusBar(bool value)
    {
        if (Current.ShowStatusBar == value) return;
        _settings.Update(s =>
        {
            s.Layout.ShowStatusBar = value;
            s.Layout.StatusBarDefaultMigrated = true;
            s.Layout.Preset = WorkbenchLayoutPresets.Custom;
        });
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyList<SidebarSectionDescriptor> GetOrderedSections()
    {
        var available = new Dictionary<string, (string Title, string? Icon, bool IsPlugin, string? PluginName)>(StringComparer.Ordinal)
        {
            [SectionProjects] = (PluginText.Get("项目", "Projects"), "folder", false, null),
            [SectionRecent] = (PluginText.Get("最近会话", "Recent"), "clock", false, null),
            [SectionBots] = (PluginText.Get("Bots 自动化", "Bots"), "bot", false, null),
        };
        if (_pluginSidebar is not null)
        {
            foreach (var sec in _pluginSidebar.Sections)
            {
                available[sec.Id] = (sec.DisplayTitle, sec.Icon ?? "puzzle", true, sec.PluginName);
            }
        }

        var hidden = new HashSet<string>(Current.HiddenSidebarSections ?? [], StringComparer.Ordinal);
        var orderedIds = new List<string>();
        foreach (var id in Current.SidebarSectionOrder ?? [])
        {
            if (available.ContainsKey(id) && !orderedIds.Contains(id, StringComparer.Ordinal))
            {
                orderedIds.Add(id);
            }
        }
        foreach (var id in BuiltinSectionIds)
        {
            if (!orderedIds.Contains(id, StringComparer.Ordinal)) orderedIds.Add(id);
        }
        foreach (var id in available.Keys)
        {
            if (!orderedIds.Contains(id, StringComparer.Ordinal)) orderedIds.Add(id);
        }

        return orderedIds.Select(id =>
        {
            var meta = available[id];
            return new SidebarSectionDescriptor(id, meta.Title, meta.Icon, meta.IsPlugin, meta.PluginName, !hidden.Contains(id));
        }).ToList();
    }

    public bool IsSectionVisible(string sectionId) =>
        !(Current.HiddenSidebarSections?.Contains(sectionId, StringComparer.Ordinal) ?? false);

    public void SetSectionVisible(string sectionId, bool visible)
    {
        _settings.Update(s =>
        {
            s.Layout.HiddenSidebarSections ??= [];
            s.Layout.HiddenSidebarSections.RemoveAll(x => string.Equals(x, sectionId, StringComparison.Ordinal));
            if (!visible) s.Layout.HiddenSidebarSections.Add(sectionId);
            s.Layout.Preset = WorkbenchLayoutPresets.Custom;
        });
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void MoveSection(string sectionId, int delta)
    {
        var order = GetOrderedSections().Select(s => s.Id).ToList();
        var index = order.FindIndex(id => string.Equals(id, sectionId, StringComparison.Ordinal));
        if (index < 0) return;
        var target = Math.Clamp(index + delta, 0, order.Count - 1);
        if (target == index) return;
        order.RemoveAt(index);
        order.Insert(target, sectionId);
        _settings.Update(s =>
        {
            s.Layout.SidebarSectionOrder = order;
            s.Layout.Preset = WorkbenchLayoutPresets.Custom;
        });
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public bool IsProjectMenuItemVisible(string itemId) =>
        !(Current.HiddenProjectMenuItems?.Contains(itemId, StringComparer.Ordinal) ?? false);

    public void SetProjectMenuItemVisible(string itemId, bool visible)
    {
        _settings.Update(s =>
        {
            s.Layout.HiddenProjectMenuItems ??= [];
            s.Layout.HiddenProjectMenuItems.RemoveAll(x => string.Equals(x, itemId, StringComparison.Ordinal));
            if (!visible) s.Layout.HiddenProjectMenuItems.Add(itemId);
            s.Layout.Preset = WorkbenchLayoutPresets.Custom;
        });
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public bool IsStatusBarItemVisible(string itemId) =>
        !(Current.HiddenStatusBarItems?.Contains(itemId, StringComparer.Ordinal) ?? false);

    public void SetStatusBarItemVisible(string itemId, bool visible)
    {
        _settings.Update(s =>
        {
            s.Layout.HiddenStatusBarItems ??= [];
            s.Layout.HiddenStatusBarItems.RemoveAll(x => string.Equals(x, itemId, StringComparison.Ordinal));
            if (!visible) s.Layout.HiddenStatusBarItems.Add(itemId);
            s.Layout.Preset = WorkbenchLayoutPresets.Custom;
        });
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void ResetToDefault()
    {
        _settings.Update(s =>
        {
            s.Layout = new WorkbenchLayoutSettings();
            s.Sidebar.IsCollapsed = false;
        });
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public JsonObject ToPluginJson()
    {
        var layout = Current;
        var sections = new JsonArray();
        foreach (var id in layout.SidebarSectionOrder ?? []) sections.Add((JsonNode?)JsonValue.Create(id));
        var hiddenSections = new JsonArray();
        foreach (var id in layout.HiddenSidebarSections ?? []) hiddenSections.Add((JsonNode?)JsonValue.Create(id));
        var hiddenMenus = new JsonArray();
        foreach (var id in layout.HiddenProjectMenuItems ?? []) hiddenMenus.Add((JsonNode?)JsonValue.Create(id));
        var hiddenStatus = new JsonArray();
        foreach (var id in layout.HiddenStatusBarItems ?? []) hiddenStatus.Add((JsonNode?)JsonValue.Create(id));

        return new JsonObject
        {
            ["preset"] = layout.Preset,
            ["showActivityBar"] = layout.ShowActivityBar,
            ["sidebarMode"] = layout.SidebarMode,
            ["showPrimarySidebar"] = !_settings.Current.Sidebar.IsCollapsed,
            ["showSecondarySidebar"] = _settings.Current.RightPanel.IsOpen,
            ["showStatusBar"] = layout.ShowStatusBar,
            ["sidebarSectionOrder"] = sections,
            ["hiddenSidebarSections"] = hiddenSections,
            ["hiddenProjectMenuItems"] = hiddenMenus,
            ["hiddenStatusBarItems"] = hiddenStatus,
        };
    }

    public string ExportLayoutJson() => ToPluginJson().ToJsonString(PrettyJson);
}
