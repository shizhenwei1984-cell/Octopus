using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Acp.Dialects;
using Octopus.Acp.Protocol;
using Octopus.App.Common;
using Octopus.App.Launcher;
using Octopus.App.Localization;
using Octopus.App.Plugins;
using Octopus.App.Settings;
using Octopus.Core.Agents;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.AgentGui;

/// <summary>One selectable slash command shown in the composer's <c>/</c> popup.</summary>
public sealed partial class SlashCommandSuggestion(string name, string description, string? inputHint, bool isSkill) : ObservableObject
{
    public string Name { get; } = name;
    public string Description { get; } = description;
    public string? InputHint { get; } = inputHint;
    public bool IsSkill { get; } = isSkill;
    public string DisplayName => $"/{Name}";

    [ObservableProperty] public partial bool IsSelected { get; set; }
}

/// <summary>One selectable item shown in the composer's unified <c>@</c> mention popup (active session, installed agent, or workspace file).</summary>
public sealed partial class FileMentionSuggestion : ObservableObject
{
    public FileMentionSuggestion(string relativePath, string fullPath)
        : this("file", fullPath, relativePath, null, ExtractDirectory(relativePath), null)
    {
    }

    public FileMentionSuggestion(
        string kind,
        string targetId,
        string displayName,
        string? agentId = null,
        string? subtitle = null,
        string? status = null)
    {
        Kind = kind;
        TargetId = targetId;
        RelativePath = displayName;
        FullPath = targetId;
        AgentId = agentId;
        Subtitle = subtitle;
        Status = status;
    }

    /// <summary><c>session</c>, <c>agent</c>, <c>device-agent</c>, or <c>file</c>.</summary>
    public string Kind { get; }
    public string TargetId { get; }
    public string RelativePath { get; }
    public string FullPath { get; }
    public string? AgentId { get; }
    public string? Subtitle { get; }
    public string? Status { get; }

    public bool IsSession => Kind == "session";
    /// <summary>An agent to start, of this computer or (<c>device-agent</c>) of another one.</summary>
    public bool IsAgent => Octopus.Core.Agents.CollabMentionKinds.IsAgentLike(Kind);
    public bool IsDeviceAgent => Kind == Octopus.Core.Agents.CollabMentionKinds.DeviceAgent;
    public bool IsFile => Kind == "file";
    public bool HasAgentIcon => !string.IsNullOrWhiteSpace(AgentId);
    public bool HasSubtitle => !string.IsNullOrWhiteSpace(Subtitle);
    public string DisplayName => IsSession
        ? $"@{RelativePath}"
        : IsAgent
            ? $"@{RelativePath}"
            : ExtractFileName(RelativePath);
    public string KindBadge => Kind switch
    {
        "session" => "会话",
        "agent" => "智能体",
        Octopus.Core.Agents.CollabMentionKinds.DeviceAgent => "设备",
        _ => "",
    };
    public bool HasKindBadge => KindBadge.Length > 0;

    [ObservableProperty] public partial bool IsSelected { get; set; }

    private static string ExtractFileName(string relativePath)
    {
        var slash = relativePath.LastIndexOf('/');
        return slash >= 0 && slash + 1 < relativePath.Length ? relativePath[(slash + 1)..] : relativePath;
    }

    private static string? ExtractDirectory(string relativePath)
    {
        var slash = relativePath.LastIndexOf('/');
        return slash > 0 ? relativePath[..slash] : null;
    }
}

/// <summary>One selectable item displayed inside a composer popover picker (Mode, Permission, Model, or Effort).</summary>
public sealed partial class ComposerChoiceItem : ObservableObject
{
    private readonly Action<string> _select;
    private readonly Action<string>? _togglePin;

    public ComposerChoiceItem(
        string id,
        string label,
        Action<string> select,
        string? description = null,
        string? meta = null,
        LucideIconKind? icon = null,
        bool isDanger = false,
        string? modelIconKey = null,
        string? providerTag = null,
        Action<string>? togglePin = null)
    {
        Id = id;
        Label = label;
        Description = description;
        Meta = meta;
        Icon = icon;
        IsDanger = isDanger;
        ModelIconKey = modelIconKey;
        ProviderTag = providerTag;
        _select = select;
        _togglePin = togglePin;
    }

    public string Id { get; }
    public string Label { get; }
    public string? Description { get; }
    public string? Meta { get; }
    public LucideIconKind? Icon { get; }
    public string? ModelIconKey { get; }
    public string? ProviderTag { get; }
    public bool HasIcon => Icon.HasValue;
    public LucideIconKind DisplayIcon => Icon ?? LucideIconKind.Circle;
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
    public bool HasMeta => !string.IsNullOrWhiteSpace(Meta);
    public bool HasProviderTag => !string.IsNullOrWhiteSpace(ProviderTag);
    public string DisplayTag => !string.IsNullOrWhiteSpace(Meta) ? Meta! : (ProviderTag ?? "");
    public bool HasDisplayTag => !string.IsNullOrEmpty(DisplayTag);
    public bool IsDanger { get; }
    public bool CanPin => _togglePin is not null;

    [ObservableProperty] public partial bool IsSelected { get; set; }
    [ObservableProperty] public partial bool IsKeyboardFocused { get; set; }
    [ObservableProperty] public partial bool IsPinned { get; set; }

    [RelayCommand]
    private void Select() => _select(Id);

    [RelayCommand]
    private void TogglePin() => _togglePin?.Invoke(Id);
}

/// <summary>One provider filter pill displayed in the composer Model Picker popover (#48).</summary>
public sealed partial class ModelProviderTagItem : ObservableObject
{
    private readonly Action<string?> _select;

    public ModelProviderTagItem(string? tag, string label, int count, Action<string?> select)
    {
        Tag = tag;
        Label = label;
        Count = count;
        _select = select;
    }

    /// <summary>Provider tag value to filter by, or <c>null</c> for the "All" pill.</summary>
    public string? Tag { get; }
    public string Label { get; }
    public int Count { get; }
    public string CountText => Count.ToString();

    [ObservableProperty] public partial bool IsSelected { get; set; }

    [RelayCommand]
    private void Select() => _select(Tag);
}

/// <summary>Generic custom ACP <c>session/configOptions</c> item rendered inside the Composer Options popover.</summary>
public sealed partial class CustomConfigOptionViewModel : ObservableObject
{
    private readonly Func<string, string, Task>? _onSelectChanged;
    private readonly Func<string, bool, Task>? _onBoolChanged;

    public CustomConfigOptionViewModel(
        AcpSessionConfigOption option,
        Func<string, string, Task>? onSelectChanged,
        Func<string, bool, Task>? onBoolChanged)
    {
        Id = option.Id;
        Name = string.IsNullOrWhiteSpace(option.Name) ? option.Id : option.Name;
        Description = option.Description;
        IsBoolean = string.Equals(option.Type, "boolean", StringComparison.OrdinalIgnoreCase);

        // Assign initial values before wiring callbacks so seeding does not emit outbound RPCs.
        BoolValue = option.CurrentBoolValue ?? string.Equals(option.CurrentValue, "true", StringComparison.OrdinalIgnoreCase);
        SelectedValue = option.CurrentValue ?? option.Options.FirstOrDefault()?.Value ?? "";
        foreach (var opt in option.Options)
        {
            Choices.Add(new ComposerChoiceItem(opt.Value, opt.Name, ChooseValue, opt.Description, opt.GroupName)
            {
                IsSelected = opt.Value == SelectedValue,
            });
        }

        _onSelectChanged = onSelectChanged;
        _onBoolChanged = onBoolChanged;
    }

    public string Id { get; }
    public string Name { get; }
    public string? Description { get; }
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
    public bool IsBoolean { get; }
    public bool IsSelect => !IsBoolean && Choices.Count > 0;
    public ObservableCollection<ComposerChoiceItem> Choices { get; } = [];

    [ObservableProperty] public partial bool BoolValue { get; set; }
    [ObservableProperty] public partial string SelectedValue { get; set; } = "";

    public string SelectedLabel =>
        Choices.FirstOrDefault(c => c.Id == SelectedValue)?.Label ?? SelectedValue;

    private void ChooseValue(string value)
    {
        if (SelectedValue == value) return;
        SelectedValue = value;
    }

    partial void OnBoolValueChanged(bool value)
    {
        if (!IsBoolean) return;
        if (_onBoolChanged is not null) _ = _onBoolChanged(Id, value);
    }

    partial void OnSelectedValueChanged(string value)
    {
        foreach (var c in Choices) c.IsSelected = c.Id == value;
        OnPropertyChanged(nameof(SelectedLabel));
        if (IsBoolean || string.IsNullOrEmpty(value)) return;
        if (_onSelectChanged is not null) _ = _onSelectChanged(Id, value);
    }
}

/// <summary>
/// Reactive capability model for the compact Style A composer.
/// Every button, selector, and toggle in the input box is dynamically computed from the current agent's catalog
/// definition (<see cref="AgentDefinition"/>) combined with live ACP session capabilities and config options.
/// Once an ACP session completes <c>initialize</c>, only controls genuinely backed by the live session remain shown.
/// </summary>
public sealed partial class AgentComposerCapabilities : ObservableObject
{
    private static readonly Dictionary<string, List<string>> PinnedModelIdsByAgent = new(StringComparer.OrdinalIgnoreCase);

    private readonly AgentDefinition _definition;
    private readonly IAcpDialect _dialect;
    private readonly Func<string, Task>? _onModeChanged;
    private readonly Func<string, Task>? _onPermissionChanged;
    private readonly Func<string, Task>? _onModelChanged;
    private readonly Func<string, string, Task>? _onConfigSelectChanged;
    private readonly Func<string, bool, Task>? _onConfigBoolChanged;

    private string? _modeConfigId;
    private string? _modelConfigId;
    private string? _effortConfigId;
    private string? _fastConfigId;
    private bool _fastConfigIsBoolean = true;
    private string? _thinkingConfigId;
    private bool _sessionInitialized;
    private bool _hasLiveEffort;
    private bool _hasSessionModels;
    private bool _syncing;
    private int _highlightedModelIndex = -1;
    private IReadOnlyList<string> _effortStepLabels = [];
    private List<(string Id, string Label, string? Description, string? Meta)> _sessionModelItems = [];
    private List<(string Id, string Label, string? Description, string? Meta)> _discoveredModelItems = [];
    private readonly List<(string Id, string Label, string? Description, string? Meta)> _customModelItems = [];

    public AgentComposerCapabilities(
        AgentDefinition definition,
        IAcpDialect dialect,
        string initialPermissionMode,
        string? initialModelId,
        string? initialEffortId,
        bool? initialFast,
        Func<string, Task>? onModeChanged = null,
        Func<string, Task>? onPermissionChanged = null,
        Func<string, Task>? onModelChanged = null,
        Func<string, string, Task>? onConfigSelectChanged = null,
        Func<string, bool, Task>? onConfigBoolChanged = null)
    {
        _definition = definition;
        _dialect = dialect;
        _onModeChanged = onModeChanged;
        _onPermissionChanged = onPermissionChanged;
        _onModelChanged = onModelChanged;
        _onConfigSelectChanged = onConfigSelectChanged;
        _onConfigBoolChanged = onConfigBoolChanged;

        _syncing = true;
        SelectedPermissionId = initialPermissionMode;
        SelectedModelId = initialModelId;
        SelectedEffortId = initialEffortId;
        FastMode = initialFast ?? false;
        InitializeFromCatalog();
        _syncing = false;
    }

    // Dynamic input-action capabilities
    [ObservableProperty] public partial bool SupportsSlashCommands { get; private set; }
    [ObservableProperty] public partial bool SupportsFileMentions { get; private set; } = true;
    [ObservableProperty] public partial bool SupportsImageAttachments { get; private set; }

    // Dynamic toolbar selectors (shown ONLY when the active agent supports them)
    [ObservableProperty] public partial bool ShowModeSelector { get; private set; }
    [ObservableProperty] public partial bool ShowPermissionSelector { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSplitEffortInCapsule), nameof(ShowStandaloneEffortSelector))]
    public partial bool ShowModelSelector { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSplitEffortInCapsule), nameof(ShowStandaloneEffortSelector), nameof(EffortCycleTip))]
    public partial bool ShowEffortSelector { get; private set; }
    [ObservableProperty] public partial bool ShowFastToggle { get; private set; }
    [ObservableProperty] public partial bool ShowThinkingToggle { get; private set; }
    [ObservableProperty] public partial bool ShowCustomOptionsButton { get; private set; }

    // Option collections (kept as SelectOption for API/test compatibility alongside rich popover choices)
    [ObservableProperty] public partial IReadOnlyList<SelectOption> ModeOptions { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<SelectOption> PermissionOptions { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<SelectOption> ModelOptions { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<SelectOption> EffortOptions { get; private set; } = [];

    // Rich popover choice lists
    public ObservableCollection<ComposerChoiceItem> ModeChoices { get; } = [];
    public ObservableCollection<ComposerChoiceItem> PermissionChoices { get; } = [];
    public ObservableCollection<ComposerChoiceItem> ModelChoices { get; } = [];
    public ObservableCollection<ComposerChoiceItem> FilteredModelChoices { get; } = [];
    public ObservableCollection<ComposerChoiceItem> PinnedModelChoices { get; } = [];
    public ObservableCollection<ModelProviderTagItem> ModelProviderTags { get; } = [];
    public ObservableCollection<ComposerChoiceItem> EffortChoices { get; } = [];
    public ObservableCollection<CustomConfigOptionViewModel> CustomConfigOptions { get; } = [];

    // Popover open states & model filter query
    [ObservableProperty] public partial bool IsModePickerOpen { get; set; }
    [ObservableProperty] public partial bool IsPermissionPickerOpen { get; set; }
    [ObservableProperty] public partial bool IsModelPickerOpen { get; set; }
    [ObservableProperty] public partial bool IsEffortPickerOpen { get; set; }
    [ObservableProperty] public partial bool IsCustomOptionsPickerOpen { get; set; }
    [ObservableProperty] public partial string ModelSearchQuery { get; set; } = "";
    [ObservableProperty] public partial string? SelectedModelProviderTag { get; set; }

    // Selected values
    [ObservableProperty] public partial string? SelectedModeId { get; set; }
    [ObservableProperty] public partial string? SelectedPermissionId { get; set; }
    [ObservableProperty] public partial string? SelectedModelId { get; set; }
    [ObservableProperty] public partial string? SelectedEffortId { get; set; }
    [ObservableProperty] public partial bool FastMode { get; set; }
    [ObservableProperty] public partial bool ThinkingEnabled { get; set; } = true;

    public ObservableCollection<SlashCommandSuggestion> AllCommands { get; } = [];
    public ObservableCollection<string> CapabilityBadges { get; } = [];

    public bool LinksFileMentions => _dialect.LinksFileMentions;
    public bool AllowCustomModel => _definition.Capabilities.Model?.AllowCustom == true;
    public bool ShowModelSearch => ModelChoices.Count >= 4 || AllowCustomModel;
    public bool ShowModelProviderTags => ModelProviderTags.Count > 2;
    public bool HasFilteredModels => FilteredModelChoices.Count > 0;
    public bool CanUseCustomModelQuery =>
        AllowCustomModel
        && ModelSearchQuery.Trim().Length > 0
        && ModelChoices.All(c => !string.Equals(c.Id, ModelSearchQuery.Trim(), StringComparison.OrdinalIgnoreCase));
    public string CustomModelOptionLabel =>
        CanUseCustomModelQuery
            ? AppLangResources.Format(AppLangResourceKind.UseCustomModel, ModelSearchQuery.Trim())
            : "";
    public bool ShowNoModelMatches => !HasFilteredModels && !CanUseCustomModelQuery;
    public string? ModelConfigId => _modelConfigId;
    public string? EffortConfigId => _effortConfigId;
    public string? FastConfigId => _fastConfigId;
    public bool FastConfigIsBoolean => _fastConfigIsBoolean;

    public string SelectedModeLabel =>
        ModeChoices.FirstOrDefault(c => c.Id == SelectedModeId)?.Label
        ?? AppLangResources.Get(AppLangResourceKind.AgentGuiModeLabel);

    public string SelectedPermissionLabel =>
        PermissionChoices.FirstOrDefault(c => c.Id == SelectedPermissionId)?.Label
        ?? AppLangResources.Get(AppLangResourceKind.AgentGuiPermissionLabel);

    public bool IsPermissionDanger => string.Equals(SelectedPermissionId, PermissionModes.Full, StringComparison.OrdinalIgnoreCase);

    public LucideIconKind PermissionIcon => PermissionIconFor(SelectedPermissionId);

    public string SelectedModelLabel =>
        ModelChoices.FirstOrDefault(c => c.Id == SelectedModelId)?.Label
        ?? (!string.IsNullOrWhiteSpace(SelectedModelId) ? SelectedModelId! : AppLangResources.Get(AppLangResourceKind.AgentGuiModelLabel));

    public string? SelectedModelIconKey
    {
        get
        {
            var chosen = ModelChoices.FirstOrDefault(c => c.Id == SelectedModelId);
            return chosen is not null
                ? chosen.ModelIconKey
                : ModelIcons.KeyFor(SelectedModelId, fallbackAgentId: _definition.Id);
        }
    }

    public string SelectedEffortLabel =>
        EffortChoices.FirstOrDefault(c => c.Id == SelectedEffortId)?.Label
        ?? AppLangResources.Get(AppLangResourceKind.AgentGuiEffortLabel);

    /// <summary>When both model and effort selectors are active, combine them into the sleek split capsule.</summary>
    public bool ShowSplitEffortInCapsule => ShowModelSelector && ShowEffortSelector;

    /// <summary>Fallback standalone effort trigger when an agent exposes reasoning effort without a model picker.</summary>
    public bool ShowStandaloneEffortSelector => !ShowModelSelector && ShowEffortSelector;

    public string? SelectedModelProviderTagBadge
    {
        get
        {
            var chosen = ModelChoices.FirstOrDefault(c => c.Id == SelectedModelId);
            var tag = chosen?.ProviderTag ?? chosen?.Meta;
            return !string.IsNullOrWhiteSpace(tag) && !string.Equals(tag, chosen?.Label, StringComparison.OrdinalIgnoreCase)
                ? tag
                : null;
        }
    }

    public bool HasSelectedModelProviderTag => !string.IsNullOrEmpty(SelectedModelProviderTagBadge);

    public bool HasPinnedModels => PinnedModelChoices.Count > 0;

    public IReadOnlyList<string> EffortStepLabels => _effortStepLabels;

    public int SelectedEffortIndex
    {
        get
        {
            if (EffortChoices.Count == 0) return 0;
            for (var i = 0; i < EffortChoices.Count; i++)
            {
                if (string.Equals(EffortChoices[i].Id, SelectedEffortId, StringComparison.Ordinal))
                {
                    return i;
                }
            }
            return 0;
        }
        set
        {
            if (EffortChoices.Count == 0) return;
            var clamped = Math.Clamp(value, 0, EffortChoices.Count - 1);
            var nextId = EffortChoices[clamped].Id;
            if (!string.Equals(SelectedEffortId, nextId, StringComparison.Ordinal))
            {
                SelectedEffortId = nextId;
            }
        }
    }

    /// <summary>1..4 visual bar level for the compact reasoning-effort meter inside the split capsule.</summary>
    public int EffortBarLevel => ComputeEffortBarLevel(SelectedEffortIndex, EffortChoices.Count);

    public bool IsEffortBar1On => EffortBarLevel >= 1;
    public bool IsEffortBar2On => EffortBarLevel >= 2;
    public bool IsEffortBar3On => EffortBarLevel >= 3;
    public bool IsEffortBar4On => EffortBarLevel >= 4;

    public string EffortSliderHint => PluginText.Get("· 拖拽或左右键", "· Drag or ←/→");
    public string PinnedModelsLabel => PluginText.Get("常用", "Pinned");
    public string ModelPopoverShortcutHint => OperatingSystem.IsMacOS() ? "⌘M · ↑↓ · ⏎" : "Ctrl+M · ↑↓ · ⏎";
    public string EffortCycleTip => ShowEffortSelector
        ? PluginText.Get($"推理深度：{SelectedEffortLabel}（点击快速切换）", $"Reasoning Effort: {SelectedEffortLabel} (click to cycle)")
        : AppLangResources.Get(AppLangResourceKind.AgentGuiEffortLabel);

    internal static int ComputeEffortBarLevel(int index, int count)
    {
        if (count <= 0) return 0;
        if (count == 1) return 2;
        var ratio = Math.Clamp(index / (double)(count - 1), 0.0, 1.0);
        return Math.Clamp((int)Math.Round(1 + ratio * 3), 1, 4);
    }

    [RelayCommand]
    private void CycleEffort()
    {
        if (EffortChoices.Count <= 1) return;
        SelectedEffortIndex = (SelectedEffortIndex + 1) % EffortChoices.Count;
    }

    /// <summary>Steps reasoning effort left/right by <paramref name="delta"/> (clamped); returns true if changed.</summary>
    public bool StepEffort(int delta)
    {
        if (!ShowEffortSelector || EffortChoices.Count <= 1 || delta == 0) return false;
        var next = Math.Clamp(SelectedEffortIndex + Math.Sign(delta), 0, EffortChoices.Count - 1);
        if (next == SelectedEffortIndex) return false;
        SelectedEffortIndex = next;
        return true;
    }

    /// <summary>Moves keyboard focus highlight up/down through <see cref="FilteredModelChoices"/>.</summary>
    public bool MoveModelHighlight(int delta)
    {
        if (FilteredModelChoices.Count == 0 || delta == 0) return false;
        var count = FilteredModelChoices.Count;
        var current = _highlightedModelIndex;
        if (current < 0 || current >= count)
        {
            current = -1;
            for (var i = 0; i < count; i++)
            {
                if (FilteredModelChoices[i].IsSelected)
                {
                    current = i;
                    break;
                }
            }
            if (current < 0) current = delta > 0 ? -1 : 0;
        }
        var next = (current + Math.Sign(delta) + count) % count;
        SetHighlightedModelIndex(next);
        return true;
    }

    /// <summary>Commits the keyboard-highlighted model row if active, otherwise falls back to <see cref="CommitModelSearch"/>.</summary>
    public bool CommitHighlightedOrSearchModel()
    {
        if (_highlightedModelIndex >= 0 && _highlightedModelIndex < FilteredModelChoices.Count)
        {
            SelectModel(FilteredModelChoices[_highlightedModelIndex].Id);
            return true;
        }
        return CommitModelSearch();
    }

    public void TogglePinModel(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        bool nowPinned;
        lock (PinnedModelIdsByAgent)
        {
            if (!PinnedModelIdsByAgent.TryGetValue(_definition.Id, out var list))
            {
                list = [];
                PinnedModelIdsByAgent[_definition.Id] = list;
            }
            var existingIdx = list.FindIndex(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
            if (existingIdx >= 0)
            {
                list.RemoveAt(existingIdx);
                nowPinned = false;
            }
            else
            {
                list.Insert(0, id);
                if (list.Count > 6) list.RemoveRange(6, list.Count - 6);
                nowPinned = true;
            }
        }
        foreach (var c in ModelChoices)
        {
            if (string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase))
            {
                c.IsPinned = nowPinned;
            }
        }
        RebuildPinnedModelChoices();
    }

    private bool IsModelPinned(string id)
    {
        lock (PinnedModelIdsByAgent)
        {
            return PinnedModelIdsByAgent.TryGetValue(_definition.Id, out var list)
                && list.Any(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
        }
    }

    private void RebuildPinnedModelChoices()
    {
        List<string> pinnedIds;
        lock (PinnedModelIdsByAgent)
        {
            pinnedIds = PinnedModelIdsByAgent.TryGetValue(_definition.Id, out var list) ? [.. list] : [];
        }
        var desired = new List<ComposerChoiceItem>(pinnedIds.Count);
        foreach (var id in pinnedIds)
        {
            var match = ModelChoices.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                match.IsPinned = true;
                desired.Add(match);
            }
        }
        var unchanged = PinnedModelChoices.Count == desired.Count;
        if (unchanged)
        {
            for (var i = 0; i < desired.Count; i++)
            {
                if (!ReferenceEquals(PinnedModelChoices[i], desired[i]))
                {
                    unchanged = false;
                    break;
                }
            }
        }
        if (!unchanged)
        {
            PinnedModelChoices.Clear();
            foreach (var item in desired) PinnedModelChoices.Add(item);
        }
        OnPropertyChanged(nameof(HasPinnedModels));
    }

    private void SetHighlightedModelIndex(int index)
    {
        _highlightedModelIndex = index;
        for (var i = 0; i < FilteredModelChoices.Count; i++)
        {
            FilteredModelChoices[i].IsKeyboardFocused = i == index;
        }
    }

    private void ClearModelHighlight()
    {
        _highlightedModelIndex = -1;
        foreach (var item in ModelChoices) item.IsKeyboardFocused = false;
    }

    [RelayCommand]
    private void ToggleFast() => FastMode = !FastMode;

    [RelayCommand]
    private void ToggleThinking() => ThinkingEnabled = !ThinkingEnabled;

    [RelayCommand]
    private void UseCustomModelQuery()
    {
        var id = ModelSearchQuery.Trim();
        if (id.Length == 0 || !AllowCustomModel) return;
        SelectCustomModel(id);
    }

    /// <summary>Filters the Model Picker list to a specific provider tag, or <c>null</c> to show all providers (#48).</summary>
    public void SelectModelProviderTag(string? tag) => SelectedModelProviderTag = tag;

    /// <summary>Enter in the model search box: chooses an exact match, sole filtered match, or typed custom model id.</summary>
    public bool CommitModelSearch()
    {
        var query = ModelSearchQuery.Trim();
        if (query.Length == 0) return false;
        var exact = FilteredModelChoices.FirstOrDefault(c => string.Equals(c.Id, query, StringComparison.OrdinalIgnoreCase))
            ?? FilteredModelChoices.FirstOrDefault(c => string.Equals(c.Label, query, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
        {
            SelectModel(exact.Id);
            return true;
        }
        if (FilteredModelChoices.Count == 1 && !CanUseCustomModelQuery)
        {
            SelectModel(FilteredModelChoices[0].Id);
            return true;
        }
        if (CanUseCustomModelQuery)
        {
            SelectCustomModel(query);
            return true;
        }
        if (FilteredModelChoices.Count > 0)
        {
            SelectModel(FilteredModelChoices[0].Id);
            return true;
        }
        return false;
    }

    /// <summary>Updates <see cref="SelectedModelId"/> without firing the outbound model-change callback (e.g. rollback on RPC error).</summary>
    public void SyncModelSelectionSilently(string? modelId)
    {
        _syncing = true;
        try
        {
            SelectedModelId = modelId;
            SyncAllSelectionStates();
        }
        finally
        {
            _syncing = false;
        }
    }

    /// <summary>
    /// Merges models discovered from third-party gateways / local agent config alongside live ACP session models
    /// so custom API models appear directly in the GUI model picker.
    /// </summary>
    public void MergeSupplementalModels(IReadOnlyList<AgentOption> discovered)
    {
        if (discovered.Count == 0) return;
        _syncing = true;
        try
        {
            var lang = AgentLanguage.Current;
            _discoveredModelItems = discovered
                .Where(o => !string.IsNullOrWhiteSpace(o.Id))
                .Select(o => (o.Id, o.LabelFor(lang), (string?)null, o.NoteFor(lang)))
                .ToList();
            if (_sessionInitialized)
            {
                RebuildEffectiveSessionModels();
                SyncAllSelectionStates();
                RebuildCapabilityBadges();
            }
            else if (ModelChoices.Count == 0 || _definition.Capabilities.Model is not null)
            {
                var combined = new List<(string Id, string Label, string? Description, string? Meta)>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in _discoveredModelItems)
                {
                    if (seen.Add(item.Id)) combined.Add(item);
                }
                foreach (var c in ModelChoices)
                {
                    if (seen.Add(c.Id)) combined.Add((c.Id, c.Label, c.Description, c.Meta));
                }
                ModelOptions = [.. combined.Select(m => new SelectOption(m.Id, m.Label))];
                ShowModelSelector = ModelOptions.Count > 0;
                RebuildModelChoices(combined);
                SyncAllSelectionStates();
                RebuildCapabilityBadges();
            }
        }
        finally
        {
            _syncing = false;
        }
    }

    private void SelectCustomModel(string id)
    {
        if (_customModelItems.All(c => !string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase))
            && _sessionModelItems.All(c => !string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase))
            && _discoveredModelItems.All(c => !string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase)))
        {
            _customModelItems.Insert(0, (id, id, null, null));
        }
        if (_sessionInitialized)
        {
            _syncing = true;
            try { RebuildEffectiveSessionModels(); }
            finally { _syncing = false; }
        }
        else if (ModelChoices.All(c => !string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase)))
        {
            var iconKey = ModelIcons.KeyFor(id, id, null, _definition.Id);
            var tag = ResolveModelProviderTag(id, id, null, null, iconKey);
            ModelChoices.Insert(0, new ComposerChoiceItem(id, id, SelectModel, modelIconKey: iconKey, providerTag: tag, togglePin: TogglePinModel)
            {
                IsPinned = IsModelPinned(id),
            });
            ModelOptions = [.. ModelChoices.Select(c => new SelectOption(c.Id, c.Label))];
            ShowModelSelector = true;
            RebuildModelProviderTags();
            RebuildPinnedModelChoices();
            ApplyModelFilter();
            OnPropertyChanged(nameof(ShowModelSearch));
        }
        ModelSearchQuery = "";
        SelectedModelProviderTag = null;
        SelectedModelId = id;
        IsModelPickerOpen = false;
    }

    /// <summary>Seeds composer controls from static catalog metadata before the ACP handshake completes.</summary>
    private void InitializeFromCatalog()
    {
        var permModes = new List<(string Id, string Label)>();
        if (_definition.Acp?.PermissionModes is { Count: > 0 } acpPerms)
        {
            foreach (var key in PermissionModes.All)
            {
                if (acpPerms.ContainsKey(key))
                {
                    permModes.Add((key, AgentLaunchViewModel.PermissionLabel(key)));
                }
            }
        }
        else if (_definition.Capabilities.Permission is { Modes.Count: > 0 } capPerm)
        {
            foreach (var key in PermissionModes.All)
            {
                if (capPerm.Modes.TryGetValue(key, out var spec))
                {
                    var label = spec.LabelFor(AgentLanguage.Current);
                    permModes.Add((key, string.IsNullOrWhiteSpace(label) ? AgentLaunchViewModel.PermissionLabel(key) : label));
                }
            }
        }
        else
        {
            permModes.Add((PermissionModes.Default, AgentLaunchViewModel.PermissionLabel(PermissionModes.Default)));
            permModes.Add((PermissionModes.AcceptEdits, AgentLaunchViewModel.PermissionLabel(PermissionModes.AcceptEdits)));
            permModes.Add((PermissionModes.Full, AgentLaunchViewModel.PermissionLabel(PermissionModes.Full)));
        }

        PermissionOptions = [.. permModes.Select(p => new SelectOption(p.Id, p.Label))];
        ShowPermissionSelector = permModes.Count > 1;
        if (permModes.Count > 0 && permModes.All(o => o.Id != SelectedPermissionId))
        {
            SelectedPermissionId = permModes[0].Id;
        }
        RebuildPermissionChoices(permModes);

        if (_definition.Capabilities.Model is { Options.Count: > 0 } catModel)
        {
            var lang = AgentLanguage.Current;
            ModelOptions = [.. catModel.Options.Select(o => new SelectOption(o.Id, o.LabelFor(lang)))];
            ShowModelSelector = ModelOptions.Count > 0;
            if (string.IsNullOrEmpty(SelectedModelId) && ModelOptions.Count > 0)
            {
                SelectedModelId = ModelOptions[0].Value?.ToString();
            }
            RebuildModelChoices(catModel.Options.Select(o => (o.Id, o.LabelFor(lang), (string?)null, o.Note)));
        }

        RebuildCatalogEffortsForModel(SelectedModelId);
        ShowFastToggle = _definition.Capabilities.Fast is not null;
        RebuildCapabilityBadges();
    }

    private void RebuildCatalogEffortsForModel(string? modelId)
    {
        if (_hasLiveEffort || _definition.Capabilities.Effort is not { Options.Count: > 0 } catEffort)
        {
            return;
        }
        IEnumerable<AgentOption> filtered = catEffort.Options;
        if (!string.IsNullOrWhiteSpace(modelId) && catEffort.PerModel is { Count: > 0 } perModel)
        {
            if (perModel.TryGetValue(modelId, out var allowed))
            {
                var set = allowed.ToHashSet(StringComparer.OrdinalIgnoreCase);
                filtered = catEffort.Options.Where(o => set.Contains(o.Id));
            }
        }
        var items = filtered.ToList();
        EffortOptions = [.. items.Select(o => new SelectOption(o.Id, o.DisplayLabel))];
        ShowEffortSelector = EffortOptions.Count > 0;
        if (ShowEffortSelector && !string.IsNullOrEmpty(SelectedEffortId)
            && EffortOptions.All(o => o.Value?.ToString() != SelectedEffortId))
        {
            SelectedEffortId = EffortOptions[0].Value?.ToString();
        }
        RebuildEffortChoices(items.Select(o => (o.Id, o.DisplayLabel, (string?)null)));
    }

    /// <summary>Updates all dynamic composer controls from live ACP session state.</summary>
    public void UpdateFromSession(
        AcpInitializeResult? initialized,
        AcpSessionModeState? modes,
        AcpSessionModelState? models,
        IReadOnlyList<AcpSessionConfigOption> configOptions,
        IReadOnlyList<AcpAvailableCommand> commands,
        bool preserveConfiguredPermission = false)
    {
        _syncing = true;
        try
        {
            if (initialized is not null) _sessionInitialized = true;
            var configuredPerm = SelectedPermissionId;
            SupportsImageAttachments = initialized?.AgentCapabilities.PromptCapabilities.Image == true
                && !_dialect.DropsPromptImages;

            var commandsUnchanged = AllCommands.Count == commands.Count;
            if (commandsUnchanged)
            {
                for (var i = 0; i < commands.Count; i++)
                {
                    if (!string.Equals(AllCommands[i].Name, commands[i].Name, StringComparison.Ordinal)
                        || !string.Equals(AllCommands[i].Description, commands[i].Description, StringComparison.Ordinal)
                        || !string.Equals(AllCommands[i].InputHint, commands[i].InputHint, StringComparison.Ordinal)
                        || AllCommands[i].IsSkill != commands[i].IsSkill)
                    {
                        commandsUnchanged = false;
                        break;
                    }
                }
            }
            if (!commandsUnchanged)
            {
                AllCommands.Clear();
                foreach (var cmd in commands)
                {
                    AllCommands.Add(new SlashCommandSuggestion(cmd.Name, cmd.Description, cmd.InputHint, cmd.IsSkill));
                }
            }
            SupportsSlashCommands = AllCommands.Count > 0;

            _modeConfigId = null;
            _modelConfigId = null;
            _effortConfigId = null;
            _fastConfigId = null;
            _thinkingConfigId = null;

            AcpSessionConfigOption? modeOpt = null;
            AcpSessionConfigOption? modelOpt = null;
            AcpSessionConfigOption? effortOpt = null;
            AcpSessionConfigOption? fastOpt = null;
            AcpSessionConfigOption? thinkingOpt = null;

            foreach (var opt in configOptions)
            {
                if (string.Equals(opt.Category, "mode", StringComparison.OrdinalIgnoreCase))
                {
                    modeOpt ??= opt;
                }
                else if (string.Equals(opt.Category, "model", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(opt.Category, "model_config", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(opt.Id, "model", StringComparison.OrdinalIgnoreCase))
                {
                    modelOpt ??= opt;
                }
                else if (IsEffortOption(opt))
                {
                    effortOpt ??= opt;
                }
                if (_dialect.FastConfigId is { } fastId && string.Equals(opt.Id, fastId, StringComparison.OrdinalIgnoreCase))
                {
                    fastOpt = opt;
                }
                if (_dialect.ThinkingConfigId is { } thinkId && string.Equals(opt.Id, thinkId, StringComparison.OrdinalIgnoreCase))
                {
                    thinkingOpt = opt;
                }
            }

            var permValues = _definition.Acp?.PermissionModes?.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (modeOpt is { Options.Count: > 1 })
            {
                var allModesArePermission = permValues is { Count: > 0 }
                    && modeOpt.Options.All(m => permValues.Contains(m.Value));
                if (allModesArePermission)
                {
                    ShowModeSelector = false;
                    ModeOptions = [];
                    ModeChoices.Clear();
                    if (!preserveConfiguredPermission || string.IsNullOrEmpty(configuredPerm))
                    {
                        var matched = _definition.Acp!.PermissionModes!
                            .FirstOrDefault(kv => string.Equals(kv.Value, modeOpt.CurrentValue, StringComparison.OrdinalIgnoreCase)).Key;
                        if (!string.IsNullOrEmpty(matched)) SelectedPermissionId = matched;
                    }
                }
                else
                {
                    _modeConfigId = modeOpt.Id;
                    ModeOptions = [.. modeOpt.Options.Select(o => new SelectOption(o.Value, o.Name))];
                    SelectedModeId = modeOpt.CurrentValue ?? modeOpt.Options[0].Value;
                    ShowModeSelector = true;
                    RebuildModeChoices(modeOpt.Options.Select(o => (o.Value, o.Name, o.Description)));
                }
            }
            else if (modes is { AvailableModes.Count: > 1 })
            {
                var allModesArePermission = permValues is { Count: > 0 }
                    && modes.AvailableModes.All(m => permValues.Contains(m.Id));
                if (allModesArePermission)
                {
                    ShowModeSelector = false;
                    ModeOptions = [];
                    ModeChoices.Clear();
                    if (!preserveConfiguredPermission || string.IsNullOrEmpty(configuredPerm))
                    {
                        var matched = _definition.Acp!.PermissionModes!
                            .FirstOrDefault(kv => string.Equals(kv.Value, modes.CurrentModeId, StringComparison.OrdinalIgnoreCase)).Key;
                        if (!string.IsNullOrEmpty(matched)) SelectedPermissionId = matched;
                    }
                }
                else
                {
                    ModeOptions = [.. modes.AvailableModes.Select(m => new SelectOption(m.Id, m.Name))];
                    SelectedModeId = string.IsNullOrEmpty(modes.CurrentModeId) ? modes.AvailableModes[0].Id : modes.CurrentModeId;
                    ShowModeSelector = true;
                    RebuildModeChoices(modes.AvailableModes.Select(m => (m.Id, m.Name, m.Description)));
                }
            }
            else
            {
                ShowModeSelector = false;
                ModeOptions = [];
                ModeChoices.Clear();
            }

            if (modelOpt is { Options.Count: > 0 })
            {
                _modelConfigId = modelOpt.Id;
                _hasSessionModels = true;
                _sessionModelItems = modelOpt.Options.Select(o => (o.Value, o.Name, o.Description, o.GroupName)).ToList();
                SelectedModelId = modelOpt.CurrentValue ?? modelOpt.Options[0].Value;
                RebuildEffectiveSessionModels();
            }
            else if (models is { AvailableModels.Count: > 0 })
            {
                _hasSessionModels = true;
                _sessionModelItems = models.AvailableModels.Select(m => (m.ModelId, m.Name, m.Description, (string?)null)).ToList();
                SelectedModelId = string.IsNullOrEmpty(models.CurrentModelId) ? models.AvailableModels[0].ModelId : models.CurrentModelId;
                RebuildEffectiveSessionModels();
            }
            else if (initialized is not null)
            {
                _hasSessionModels = false;
                _sessionModelItems = [];
                RebuildEffectiveSessionModels();
            }

            if (effortOpt is not null)
            {
                _hasLiveEffort = true;
                _effortConfigId = effortOpt.Id;
                if (effortOpt.Options.Count > 0)
                {
                    EffortOptions = [.. effortOpt.Options.Select(o => new SelectOption(o.Value, o.Name))];
                    SelectedEffortId = effortOpt.CurrentValue ?? effortOpt.Options[0].Value;
                    ShowEffortSelector = true;
                    RebuildEffortChoices(effortOpt.Options.Select(o => (o.Value, o.Name, o.Description)));
                }
                else
                {
                    EffortOptions = [];
                    EffortChoices.Clear();
                    if (_effortStepLabels.Count > 0)
                    {
                        _effortStepLabels = [];
                        OnPropertyChanged(nameof(EffortStepLabels));
                    }
                    SelectedEffortId = effortOpt.CurrentValue;
                    ShowEffortSelector = false;
                    NotifyEffortPresentationChanged();
                }
            }
            else if (initialized is not null)
            {
                // Connected ACP server has no live effort/thought_level option (e.g. agy encodes effort in model variants).
                _hasLiveEffort = false;
                EffortOptions = [];
                EffortChoices.Clear();
                if (_effortStepLabels.Count > 0)
                {
                    _effortStepLabels = [];
                    OnPropertyChanged(nameof(EffortStepLabels));
                }
                ShowEffortSelector = false;
                NotifyEffortPresentationChanged();
            }
            else
            {
                _hasLiveEffort = false;
                RebuildCatalogEffortsForModel(SelectedModelId);
            }

            if (fastOpt is not null)
            {
                _fastConfigId = fastOpt.Id;
                _fastConfigIsBoolean = string.Equals(fastOpt.Type, "boolean", StringComparison.OrdinalIgnoreCase);
                FastMode = fastOpt.CurrentBoolValue
                    ?? (string.Equals(fastOpt.CurrentValue, "true", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(fastOpt.CurrentValue, "on", StringComparison.OrdinalIgnoreCase));
                ShowFastToggle = true;
            }
            else if (initialized is not null)
            {
                ShowFastToggle = false;
            }
            else
            {
                ShowFastToggle = _definition.Capabilities.Fast is not null;
            }

            if (thinkingOpt is not null)
            {
                _thinkingConfigId = thinkingOpt.Id;
                ThinkingEnabled = thinkingOpt.CurrentBoolValue ?? !string.Equals(thinkingOpt.CurrentValue, "false", StringComparison.OrdinalIgnoreCase);
                ShowThinkingToggle = true;
            }
            else
            {
                ShowThinkingToggle = false;
            }

            // Expose any remaining ACP session configOptions not bound to dedicated composer slots.
            CustomConfigOptions.Clear();
            foreach (var opt in configOptions)
            {
                if (ReferenceEquals(opt, modeOpt)
                    || ReferenceEquals(opt, modelOpt)
                    || ReferenceEquals(opt, effortOpt)
                    || ReferenceEquals(opt, fastOpt)
                    || ReferenceEquals(opt, thinkingOpt))
                {
                    continue;
                }
                if (string.Equals(opt.Type, "boolean", StringComparison.OrdinalIgnoreCase) || opt.Options.Count > 0)
                {
                    CustomConfigOptions.Add(new CustomConfigOptionViewModel(opt, _onConfigSelectChanged, _onConfigBoolChanged));
                }
            }
            ShowCustomOptionsButton = CustomConfigOptions.Count > 0;

            SyncAllSelectionStates();
            RebuildCapabilityBadges();
        }
        finally
        {
            _syncing = false;
        }
    }

    internal static bool IsEffortOption(AcpSessionConfigOption opt) =>
        string.Equals(opt.Category, "thought_level", StringComparison.OrdinalIgnoreCase)
        || string.Equals(opt.Category, "reasoning_effort", StringComparison.OrdinalIgnoreCase)
        || string.Equals(opt.Category, "effort", StringComparison.OrdinalIgnoreCase)
        || string.Equals(opt.Id, "thought_level", StringComparison.OrdinalIgnoreCase)
        || string.Equals(opt.Id, "reasoning_effort", StringComparison.OrdinalIgnoreCase)
        || string.Equals(opt.Id, "effort", StringComparison.OrdinalIgnoreCase);

    private void RebuildModeChoices(IEnumerable<(string Id, string Label, string? Description)> items)
    {
        var list = items.ToList();
        var unchanged = ModeChoices.Count == list.Count;
        if (unchanged)
        {
            for (var i = 0; i < list.Count; i++)
            {
                if (!string.Equals(ModeChoices[i].Id, list[i].Id, StringComparison.Ordinal)
                    || !string.Equals(ModeChoices[i].Label, list[i].Label, StringComparison.Ordinal)
                    || !string.Equals(ModeChoices[i].Description, list[i].Description, StringComparison.Ordinal))
                {
                    unchanged = false;
                    break;
                }
            }
        }
        if (unchanged)
        {
            foreach (var c in ModeChoices) c.IsSelected = c.Id == SelectedModeId;
        }
        else
        {
            ModeChoices.Clear();
            foreach (var (id, label, desc) in list)
            {
                ModeChoices.Add(new ComposerChoiceItem(id, label, SelectMode, desc) { IsSelected = id == SelectedModeId });
            }
        }
        OnPropertyChanged(nameof(SelectedModeLabel));
    }

    private void RebuildPermissionChoices(IEnumerable<(string Id, string Label)> items)
    {
        var list = items.ToList();
        var unchanged = PermissionChoices.Count == list.Count;
        if (unchanged)
        {
            for (var i = 0; i < list.Count; i++)
            {
                if (!string.Equals(PermissionChoices[i].Id, list[i].Id, StringComparison.Ordinal)
                    || !string.Equals(PermissionChoices[i].Label, list[i].Label, StringComparison.Ordinal))
                {
                    unchanged = false;
                    break;
                }
            }
        }
        if (unchanged)
        {
            foreach (var c in PermissionChoices) c.IsSelected = c.Id == SelectedPermissionId;
        }
        else
        {
            PermissionChoices.Clear();
            foreach (var (id, label) in list)
            {
                var danger = string.Equals(id, PermissionModes.Full, StringComparison.OrdinalIgnoreCase);
                PermissionChoices.Add(new ComposerChoiceItem(id, label, SelectPermission, icon: PermissionIconFor(id), isDanger: danger)
                {
                    IsSelected = id == SelectedPermissionId,
                });
            }
        }
        OnPropertyChanged(nameof(SelectedPermissionLabel));
        OnPropertyChanged(nameof(PermissionIcon));
        OnPropertyChanged(nameof(IsPermissionDanger));
    }

    private void RebuildEffectiveSessionModels()
    {
        if (!_hasSessionModels && _discoveredModelItems.Count == 0 && _customModelItems.Count == 0
            && !(_dialect.ReconnectOnCustomModelSwitch && AllowCustomModel))
        {
            // Connected ACP server did not expose live model selection and no third-party models were discovered -> hide dead selector.
            ModelOptions = [];
            ModelChoices.Clear();
            FilteredModelChoices.Clear();
            PinnedModelChoices.Clear();
            ModelProviderTags.Clear();
            SelectedModelProviderTag = null;
            ShowModelSelector = false;
            OnPropertyChanged(nameof(HasPinnedModels));
            OnPropertyChanged(nameof(SelectedModelProviderTagBadge));
            OnPropertyChanged(nameof(HasSelectedModelProviderTag));
            OnPropertyChanged(nameof(ShowModelSearch));
            OnPropertyChanged(nameof(ShowModelProviderTags));
            OnPropertyChanged(nameof(HasFilteredModels));
            OnPropertyChanged(nameof(CanUseCustomModelQuery));
            OnPropertyChanged(nameof(CustomModelOptionLabel));
            OnPropertyChanged(nameof(ShowNoModelMatches));
            return;
        }

        var combined = new List<(string Id, string Label, string? Description, string? Meta)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var sessionIds = _sessionModelItems.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        var staticIds = (_definition.Capabilities.Model?.Options ?? []).Select(o => o.Id).ToHashSet(StringComparer.Ordinal);

        // Put third-party discovered models that the ACP server did not already enumerate first so gateway models
        // (e.g. DeepSeek/Gemini/custom OpenAI-compatible endpoints) are immediately visible at the top of the picker.
        foreach (var item in _discoveredModelItems)
        {
            if (!sessionIds.Contains(item.Id) && !staticIds.Contains(item.Id) && seen.Add(item.Id))
            {
                combined.Add(item);
            }
        }
        foreach (var item in _customModelItems)
        {
            if (!sessionIds.Contains(item.Id) && seen.Add(item.Id))
            {
                combined.Add(item);
            }
        }
        foreach (var item in _sessionModelItems)
        {
            if (seen.Add(item.Id))
            {
                combined.Add(item);
            }
        }
        foreach (var item in _discoveredModelItems)
        {
            if (seen.Add(item.Id))
            {
                combined.Add(item);
            }
        }

        ShowModelSelector = combined.Count > 0 || (_dialect.ReconnectOnCustomModelSwitch && AllowCustomModel);
        RebuildModelChoices(combined);
        ModelOptions = [.. ModelChoices.Select(m => new SelectOption(m.Id, m.Label))];
    }

    private void RebuildModelChoices(IEnumerable<(string Id, string Label, string? Description, string? Meta)> items)
    {
        var prepared = new List<(string Id, string Label, string? Description, string? CleanMeta, string? IconKey, string? ProviderTag, int Order)>();
        var order = 0;
        foreach (var (id, label, desc, meta) in items)
        {
            var cleanMeta = !string.IsNullOrWhiteSpace(meta) && !string.Equals(meta, label, StringComparison.OrdinalIgnoreCase) ? meta.Trim() : null;
            var iconKey = ModelIcons.KeyFor(id, label, desc, _definition.Id);
            var providerTag = ResolveModelProviderTag(id, label, desc, cleanMeta, iconKey);
            prepared.Add((id, label, desc, cleanMeta, iconKey, providerTag, order++));
        }

        // Group and sort models by provider tag alphabetically by default (#48), keeping untagged items at the end in original order.
        prepared.Sort((a, b) =>
        {
            var aHas = a.ProviderTag is not null ? 0 : 1;
            var bHas = b.ProviderTag is not null ? 0 : 1;
            var groupCmp = aHas.CompareTo(bHas);
            if (groupCmp != 0) return groupCmp;
            if (a.ProviderTag is not null && b.ProviderTag is not null)
            {
                var tagCmp = StringComparer.OrdinalIgnoreCase.Compare(a.ProviderTag, b.ProviderTag);
                if (tagCmp != 0) return tagCmp;
            }
            return a.Order.CompareTo(b.Order);
        });

        var unchanged = ModelChoices.Count == prepared.Count;
        if (unchanged)
        {
            for (var i = 0; i < prepared.Count; i++)
            {
                var cur = ModelChoices[i];
                var next = prepared[i];
                if (!string.Equals(cur.Id, next.Id, StringComparison.Ordinal)
                    || !string.Equals(cur.Label, next.Label, StringComparison.Ordinal)
                    || !string.Equals(cur.Description, next.Description, StringComparison.Ordinal)
                    || !string.Equals(cur.Meta, next.CleanMeta, StringComparison.Ordinal)
                    || !string.Equals(cur.ProviderTag, next.ProviderTag, StringComparison.Ordinal)
                    || !string.Equals(cur.ModelIconKey, next.IconKey, StringComparison.Ordinal))
                {
                    unchanged = false;
                    break;
                }
            }
        }

        if (unchanged)
        {
            foreach (var c in ModelChoices) c.IsSelected = c.Id == SelectedModelId;
        }
        else
        {
            ModelChoices.Clear();
            foreach (var item in prepared)
            {
                ModelChoices.Add(new ComposerChoiceItem(
                    item.Id,
                    item.Label,
                    SelectModel,
                    item.Description,
                    item.CleanMeta,
                    modelIconKey: item.IconKey,
                    providerTag: item.ProviderTag,
                    togglePin: TogglePinModel)
                {
                    IsSelected = item.Id == SelectedModelId,
                    IsPinned = IsModelPinned(item.Id),
                });
            }
        }

        RebuildModelProviderTags();
        RebuildPinnedModelChoices();
        ApplyModelFilter();
        OnPropertyChanged(nameof(ShowModelSearch));
        OnPropertyChanged(nameof(SelectedModelLabel));
        OnPropertyChanged(nameof(SelectedModelIconKey));
        OnPropertyChanged(nameof(SelectedModelProviderTagBadge));
        OnPropertyChanged(nameof(HasSelectedModelProviderTag));
    }

    private void RebuildModelProviderTags()
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var displayNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in ModelChoices)
        {
            if (string.IsNullOrWhiteSpace(item.ProviderTag)) continue;
            var tag = item.ProviderTag!;
            if (!counts.TryAdd(tag, 1))
            {
                counts[tag]++;
            }
            else
            {
                displayNames[tag] = tag;
            }
        }

        var desired = new List<(string? Tag, string Label, int Count)>();
        if (counts.Count >= 2)
        {
            desired.Add((null, PluginText.Get("全部", "All"), ModelChoices.Count));
            foreach (var kv in counts.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                desired.Add((displayNames[kv.Key], displayNames[kv.Key], kv.Value));
            }
        }

        if (SelectedModelProviderTag is not null && !counts.ContainsKey(SelectedModelProviderTag))
        {
            SelectedModelProviderTag = null;
        }

        var unchanged = ModelProviderTags.Count == desired.Count;
        if (unchanged)
        {
            for (var i = 0; i < desired.Count; i++)
            {
                if (!string.Equals(ModelProviderTags[i].Tag, desired[i].Tag, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(ModelProviderTags[i].Label, desired[i].Label, StringComparison.Ordinal)
                    || ModelProviderTags[i].Count != desired[i].Count)
                {
                    unchanged = false;
                    break;
                }
            }
        }

        if (unchanged)
        {
            SyncModelProviderTagSelection();
        }
        else
        {
            ModelProviderTags.Clear();
            foreach (var (tag, label, count) in desired)
            {
                ModelProviderTags.Add(new ModelProviderTagItem(tag, label, count, SelectModelProviderTag)
                {
                    IsSelected = string.Equals(tag, SelectedModelProviderTag, StringComparison.OrdinalIgnoreCase),
                });
            }
        }

        OnPropertyChanged(nameof(ShowModelProviderTags));
    }

    private void SyncModelProviderTagSelection()
    {
        foreach (var pill in ModelProviderTags)
        {
            pill.IsSelected = string.Equals(pill.Tag, SelectedModelProviderTag, StringComparison.OrdinalIgnoreCase);
        }
    }

    internal static string? ResolveModelProviderTag(
        string id,
        string label,
        string? description,
        string? meta,
        string? iconKey)
    {
        if (!string.IsNullOrWhiteSpace(meta)
            && !string.Equals(meta, label, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(meta, id, StringComparison.OrdinalIgnoreCase))
        {
            return NormalizeProviderTag(meta);
        }

        // Extract trailing " · Provider" suffix emitted by model discovery (e.g. "Gemini 4 Argon · 4sapi").
        var dotIdx = label.LastIndexOf(" · ", StringComparison.Ordinal);
        if (dotIdx > 0 && dotIdx + 3 < label.Length)
        {
            var suffix = label[(dotIdx + 3)..].Trim();
            if (suffix.Length > 0) return NormalizeProviderTag(suffix);
        }

        // Extract explicit provider prefix from slash-scoped model ids (e.g. "anthropic/claude-sonnet-4").
        var slashIdx = id.IndexOf('/');
        if (slashIdx > 0 && slashIdx + 1 < id.Length)
        {
            var prefix = id[..slashIdx].Trim();
            if (prefix.Length > 0) return NormalizeProviderTag(prefix);
        }

        // Fall back to recognized model family from ModelIcons.
        return iconKey?.ToLowerInvariant() switch
        {
            "claude" or "anthropic" => "Anthropic",
            "openai" or "sora" or "dalle" => "OpenAI",
            "gemini" or "gemma" or "google" or "deepmind" or "vertexai" or "nanobanana" or "palm" => "Google",
            "deepseek" => "DeepSeek",
            "qwen" or "alibaba" => "Qwen",
            "grok" or "xai" => "xAI",
            "kimi" or "moonshot" => "Moonshot",
            "glmv" or "zai" or "chatglm" or "codegeex" or "zhipu" => "Zhipu",
            "mistral" => "Mistral",
            "meta" or "muse" => "Meta",
            "minimax" => "MiniMax",
            "doubao" or "bytedance" => "ByteDance",
            "nvidia" => "NVIDIA",
            "microsoft" => "Microsoft",
            "nova" or "bedrock" or "aws" => "AWS",
            "cohere" or "aya" => "Cohere",
            "perplexity" => "Perplexity",
            "stepfun" => "StepFun",
            "hunyuan" => "Tencent",
            "wenxin" or "baiducloud" => "Baidu",
            "xiaomimimo" => "Xiaomi",
            "githubcopilot" => "Copilot",
            "cursor" => "Cursor",
            "ollama" => "Ollama",
            "openrouter" => "OpenRouter",
            _ => null,
        };
    }

    private static string NormalizeProviderTag(string raw)
    {
        var trimmed = raw.Trim();
        return trimmed.ToLowerInvariant() switch
        {
            "openai" => "OpenAI",
            "anthropic" or "claude" => "Anthropic",
            "google" or "gemini" or "vertex" or "vertexai" => "Google",
            "deepseek" => "DeepSeek",
            "xai" or "x-ai" => "xAI",
            "openrouter" => "OpenRouter",
            "meta" or "meta-llama" => "Meta",
            "mistral" or "mistralai" => "Mistral",
            "moonshot" or "moonshotai" or "kimi" => "Moonshot",
            "qwen" or "alibaba" => "Qwen",
            "zhipu" or "z-ai" or "zai" => "Zhipu",
            "minimax" => "MiniMax",
            "bytedance" or "doubao" => "ByteDance",
            "nvidia" => "NVIDIA",
            "microsoft" or "azure" => "Microsoft",
            "aws" or "amazon" or "bedrock" => "AWS",
            "github" or "copilot" or "github-copilot" => "Copilot",
            "ollama" => "Ollama",
            _ => trimmed,
        };
    }

    private void RebuildEffortChoices(IEnumerable<(string Id, string Label, string? Description)> items)
    {
        var list = items.ToList();
        var unchanged = EffortChoices.Count == list.Count;
        if (unchanged)
        {
            for (var i = 0; i < list.Count; i++)
            {
                if (!string.Equals(EffortChoices[i].Id, list[i].Id, StringComparison.Ordinal)
                    || !string.Equals(EffortChoices[i].Label, list[i].Label, StringComparison.Ordinal)
                    || !string.Equals(EffortChoices[i].Description, list[i].Description, StringComparison.Ordinal))
                {
                    unchanged = false;
                    break;
                }
            }
        }
        if (unchanged)
        {
            foreach (var c in EffortChoices) c.IsSelected = c.Id == SelectedEffortId;
        }
        else
        {
            EffortChoices.Clear();
            foreach (var (id, label, desc) in list)
            {
                EffortChoices.Add(new ComposerChoiceItem(id, label, SelectEffort, desc) { IsSelected = id == SelectedEffortId });
            }
        }
        var nextLabels = EffortChoices.Select(c => c.Label).ToList();
        if (!_effortStepLabels.SequenceEqual(nextLabels, StringComparer.Ordinal))
        {
            _effortStepLabels = nextLabels;
            OnPropertyChanged(nameof(EffortStepLabels));
        }
        NotifyEffortPresentationChanged();
    }

    private void NotifyEffortPresentationChanged()
    {
        OnPropertyChanged(nameof(SelectedEffortLabel));
        OnPropertyChanged(nameof(SelectedEffortIndex));
        OnPropertyChanged(nameof(EffortBarLevel));
        OnPropertyChanged(nameof(IsEffortBar1On));
        OnPropertyChanged(nameof(IsEffortBar2On));
        OnPropertyChanged(nameof(IsEffortBar3On));
        OnPropertyChanged(nameof(IsEffortBar4On));
        OnPropertyChanged(nameof(EffortCycleTip));
    }

    private void ApplyModelFilter()
    {
        var query = ModelSearchQuery.Trim();
        var activeTag = SelectedModelProviderTag;
        var next = new List<ComposerChoiceItem>(ModelChoices.Count);
        foreach (var item in ModelChoices)
        {
            if (activeTag is not null && !string.Equals(item.ProviderTag, activeTag, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (query.Length == 0
                || item.Label.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
                || (item.Meta?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
                || (item.ProviderTag?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
                || (item.Description?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
            {
                next.Add(item);
            }
        }

        var unchanged = FilteredModelChoices.Count == next.Count;
        if (unchanged)
        {
            for (var i = 0; i < next.Count; i++)
            {
                if (!ReferenceEquals(FilteredModelChoices[i], next[i]))
                {
                    unchanged = false;
                    break;
                }
            }
        }
        if (!unchanged)
        {
            FilteredModelChoices.Clear();
            foreach (var item in next) FilteredModelChoices.Add(item);
        }
        ClearModelHighlight();

        OnPropertyChanged(nameof(HasFilteredModels));
        OnPropertyChanged(nameof(CanUseCustomModelQuery));
        OnPropertyChanged(nameof(CustomModelOptionLabel));
        OnPropertyChanged(nameof(ShowNoModelMatches));
    }

    private void SyncAllSelectionStates()
    {
        foreach (var c in ModeChoices) c.IsSelected = c.Id == SelectedModeId;
        foreach (var c in PermissionChoices) c.IsSelected = c.Id == SelectedPermissionId;
        foreach (var c in ModelChoices) c.IsSelected = c.Id == SelectedModelId;
        foreach (var c in EffortChoices) c.IsSelected = c.Id == SelectedEffortId;
        OnPropertyChanged(nameof(SelectedModeLabel));
        OnPropertyChanged(nameof(SelectedPermissionLabel));
        OnPropertyChanged(nameof(PermissionIcon));
        OnPropertyChanged(nameof(IsPermissionDanger));
        OnPropertyChanged(nameof(SelectedModelLabel));
        OnPropertyChanged(nameof(SelectedModelIconKey));
        OnPropertyChanged(nameof(SelectedModelProviderTagBadge));
        OnPropertyChanged(nameof(HasSelectedModelProviderTag));
        NotifyEffortPresentationChanged();
    }

    private void SelectMode(string id)
    {
        SelectedModeId = id;
        IsModePickerOpen = false;
    }

    private void SelectPermission(string id)
    {
        SelectedPermissionId = id;
        IsPermissionPickerOpen = false;
    }

    private void SelectModel(string id)
    {
        SelectedModelId = id;
        IsModelPickerOpen = false;
    }

    private void SelectEffort(string id)
    {
        SelectedEffortId = id;
        IsEffortPickerOpen = false;
    }

    private static LucideIconKind PermissionIconFor(string? id) => id switch
    {
        PermissionModes.Full => LucideIconKind.ShieldAlert,
        PermissionModes.AcceptEdits or PermissionModes.Auto or PermissionModes.DontAsk => LucideIconKind.ShieldCheck,
        _ => LucideIconKind.Shield,
    };

    private void RebuildCapabilityBadges()
    {
        var next = new List<string>(8);
        if (SupportsSlashCommands) next.Add($"/{AllCommands.Count}");
        if (SupportsImageAttachments) next.Add("Images");
        if (ShowModeSelector) next.Add("Modes");
        if (ShowModelSelector) next.Add("Models");
        if (ShowEffortSelector) next.Add("Effort");
        if (ShowFastToggle) next.Add("Fast");
        if (ShowThinkingToggle) next.Add("Thinking");
        if (ShowCustomOptionsButton) next.Add($"+{CustomConfigOptions.Count} opts");

        var unchanged = CapabilityBadges.Count == next.Count;
        if (unchanged)
        {
            for (var i = 0; i < next.Count; i++)
            {
                if (!string.Equals(CapabilityBadges[i], next[i], StringComparison.Ordinal))
                {
                    unchanged = false;
                    break;
                }
            }
        }
        if (unchanged) return;
        CapabilityBadges.Clear();
        foreach (var badge in next) CapabilityBadges.Add(badge);
    }

    partial void OnModelSearchQueryChanged(string value) => ApplyModelFilter();

    partial void OnSelectedModelProviderTagChanged(string? value)
    {
        SyncModelProviderTagSelection();
        ApplyModelFilter();
    }

    partial void OnIsModelPickerOpenChanged(bool value)
    {
        if (value)
        {
            IsModePickerOpen = false;
            IsPermissionPickerOpen = false;
            IsEffortPickerOpen = false;
            IsCustomOptionsPickerOpen = false;
        }
        else
        {
            ClearModelHighlight();
            if (!string.IsNullOrEmpty(ModelSearchQuery)) ModelSearchQuery = "";
            if (SelectedModelProviderTag is not null) SelectedModelProviderTag = null;
        }
    }

    partial void OnIsModePickerOpenChanged(bool value)
    {
        if (!value) return;
        IsPermissionPickerOpen = false;
        IsModelPickerOpen = false;
        IsEffortPickerOpen = false;
        IsCustomOptionsPickerOpen = false;
    }

    partial void OnIsPermissionPickerOpenChanged(bool value)
    {
        if (!value) return;
        IsModePickerOpen = false;
        IsModelPickerOpen = false;
        IsEffortPickerOpen = false;
        IsCustomOptionsPickerOpen = false;
    }

    partial void OnIsEffortPickerOpenChanged(bool value)
    {
        if (!value) return;
        IsModePickerOpen = false;
        IsPermissionPickerOpen = false;
        IsModelPickerOpen = false;
        IsCustomOptionsPickerOpen = false;
    }

    partial void OnIsCustomOptionsPickerOpenChanged(bool value)
    {
        if (!value) return;
        IsModePickerOpen = false;
        IsPermissionPickerOpen = false;
        IsModelPickerOpen = false;
        IsEffortPickerOpen = false;
    }

    partial void OnSelectedModeIdChanged(string? value)
    {
        foreach (var c in ModeChoices) c.IsSelected = c.Id == value;
        OnPropertyChanged(nameof(SelectedModeLabel));
        if (_syncing || string.IsNullOrEmpty(value)) return;
        if (_modeConfigId is not null && _onConfigSelectChanged is not null)
        {
            _ = _onConfigSelectChanged(_modeConfigId, value);
        }
        else if (_onModeChanged is not null)
        {
            _ = _onModeChanged(value);
        }
    }

    partial void OnSelectedPermissionIdChanged(string? value)
    {
        foreach (var c in PermissionChoices) c.IsSelected = c.Id == value;
        OnPropertyChanged(nameof(SelectedPermissionLabel));
        OnPropertyChanged(nameof(PermissionIcon));
        OnPropertyChanged(nameof(IsPermissionDanger));
        if (_syncing || string.IsNullOrEmpty(value)) return;
        if (_onPermissionChanged is not null)
        {
            _ = _onPermissionChanged(value);
        }
    }

    partial void OnSelectedModelIdChanged(string? value)
    {
        foreach (var c in ModelChoices) c.IsSelected = c.Id == value;
        OnPropertyChanged(nameof(SelectedModelLabel));
        OnPropertyChanged(nameof(SelectedModelIconKey));
        OnPropertyChanged(nameof(SelectedModelProviderTagBadge));
        OnPropertyChanged(nameof(HasSelectedModelProviderTag));
        if (_syncing || string.IsNullOrEmpty(value)) return;
        if (!_sessionInitialized && !_hasLiveEffort)
        {
            _syncing = true;
            RebuildCatalogEffortsForModel(value);
            _syncing = false;
        }
        if (_modelConfigId is not null && _onConfigSelectChanged is not null)
        {
            _ = _onConfigSelectChanged(_modelConfigId, value);
        }
        else if (_onModelChanged is not null)
        {
            _ = _onModelChanged(value);
        }
    }

    partial void OnSelectedEffortIdChanged(string? value)
    {
        foreach (var c in EffortChoices) c.IsSelected = c.Id == value;
        NotifyEffortPresentationChanged();
        if (_syncing || string.IsNullOrEmpty(value)) return;
        if (_effortConfigId is not null && _onConfigSelectChanged is not null)
        {
            _ = _onConfigSelectChanged(_effortConfigId, value);
        }
    }

    partial void OnFastModeChanged(bool value)
    {
        if (_syncing) return;
        if (_fastConfigId is null) return;
        if (_fastConfigIsBoolean && _onConfigBoolChanged is not null)
        {
            _ = _onConfigBoolChanged(_fastConfigId, value);
        }
        else if (!_fastConfigIsBoolean && _onConfigSelectChanged is not null)
        {
            _ = _onConfigSelectChanged(_fastConfigId, value ? "on" : "off");
        }
    }

    partial void OnThinkingEnabledChanged(bool value)
    {
        if (_syncing) return;
        if (_thinkingConfigId is not null && _onConfigBoolChanged is not null)
        {
            _ = _onConfigBoolChanged(_thinkingConfigId, value);
        }
    }
}
