using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Common;
using Octopus.App.Services;
using Octopus.App.Services.Workspaces;
using Octopus.Core.Projects;
using TKCode.Arc.Localization;

namespace Octopus.App.RunConfigs;

public sealed partial class RunConfigWorkspaceChoiceViewModel : ObservableObject
{
    public RunConfigWorkspaceChoiceViewModel(
        string? workspaceId,
        string label,
        bool isWorktree,
        bool isSelected,
        Action<string?> select)
    {
        WorkspaceId = workspaceId;
        Label = label;
        IsWorktree = isWorktree;
        IsSelected = isSelected;
        SelectCommand = new RelayCommand(() => select(WorkspaceId));
    }

    public string? WorkspaceId { get; }
    public string Label { get; }
    public bool IsWorktree { get; }
    [ObservableProperty] public partial bool IsSelected { get; set; }
    public IRelayCommand SelectCommand { get; }
}

public sealed partial class RunConfigEnvRowViewModel : ObservableObject
{
    private readonly Action<RunConfigEnvRowViewModel> _remove;

    public RunConfigEnvRowViewModel(
        string key,
        string value,
        bool isSecret,
        bool hasStoredSecret,
        Action<RunConfigEnvRowViewModel> remove)
    {
        Key = key;
        Value = value;
        IsSecret = isSecret;
        HasStoredSecret = hasStoredSecret;
        _remove = remove;
    }

    [ObservableProperty] public partial string Key { get; set; }
    [ObservableProperty] public partial string Value { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EffectivePasswordChar), nameof(ValuePlaceholder), nameof(SecretTip))]
    public partial bool IsSecret { get; set; }
    public bool HasStoredSecret { get; }

    public char EffectivePasswordChar => IsSecret ? '•' : '\0';
    public string KeyPlaceholder => RunConfigText.Get("变量名 (如 PORT)", "KEY (e.g. PORT)");
    public string ValuePlaceholder => IsSecret && HasStoredSecret
        ? RunConfigText.Get("已保存在钥匙串（留空保持不变）", "Saved in keychain (leave blank to keep)")
        : IsSecret
            ? RunConfigText.Get("密钥值（写入系统钥匙串）", "Secret value (stored in keychain)")
            : RunConfigText.Get("变量值", "Value");
    public string SecretTip => IsSecret
        ? RunConfigText.Get("密钥环境变量（仅存于系统钥匙串，不写入 projects.json）", "Secret env var (stored in keychain, never in projects.json)")
        : RunConfigText.Get("普通环境变量（点击切换为密钥）", "Plain env var (click to mark as secret)");
    public string RemoveTip => RunConfigText.Get("移除环境变量", "Remove variable");

    [RelayCommand]
    private void ToggleSecret() => IsSecret = !IsSecret;

    [RelayCommand]
    private void Remove() => _remove(this);
}

public sealed partial class RunConfigRowViewModel : ObservableObject
{
    private readonly Func<RunConfigRowViewModel, Task> _launch;
    private readonly Action<RunConfigRowViewModel> _edit;
    private readonly Func<RunConfigRowViewModel, Task> _delete;

    public RunConfigRowViewModel(
        ProjectRunConfiguration config,
        string effectiveCwdFull,
        string effectiveCwdDisplay,
        string? cwdError,
        Func<RunConfigRowViewModel, Task> launch,
        Action<RunConfigRowViewModel> edit,
        Func<RunConfigRowViewModel, Task> delete)
    {
        Config = config;
        EffectiveCwdFull = effectiveCwdFull;
        EffectiveCwdDisplay = effectiveCwdDisplay;
        CwdError = cwdError;
        _launch = launch;
        _edit = edit;
        _delete = delete;
    }

    public ProjectRunConfiguration Config { get; }
    public string Id => Config.Id;
    public string Name => Config.Name;
    public string Command => Config.Command;
    public string EffectiveCwdFull { get; }
    public string EffectiveCwdDisplay { get; }
    public string? CwdError { get; }
    public bool HasCwdError => !string.IsNullOrWhiteSpace(CwdError);
    public string EffectiveCwdLabel => HasCwdError
        ? CwdError!
        : $"cwd: {EffectiveCwdDisplay}";
    public int EnvCount => Config.Env.Count;
    public int SecretCount => Config.SecretEnvKeys.Count;
    public bool HasEnvBadge => EnvCount > 0;
    public bool HasSecretBadge => SecretCount > 0;
    public string EnvBadgeText => RunConfigText.Get($"{EnvCount} 环境变量", $"{EnvCount} env");
    public string SecretBadgeText => RunConfigText.Get($"{SecretCount} 密钥", SecretCount == 1 ? "1 secret" : $"{SecretCount} secrets");
    public string LaunchTip => RunConfigText.Get("在当前工作区启动", "Run in active workspace");
    public string EditTip => RunConfigText.Get("编辑", "Edit");
    public string DeleteTip => RunConfigText.Get("删除", "Delete");

    [RelayCommand]
    private Task LaunchAsync() => _launch(this);

    [RelayCommand]
    private void Edit() => _edit(this);

    [RelayCommand]
    private Task DeleteAsync() => _delete(this);
}

public sealed partial class RunConfigsViewModel : ObservableObject, IDisposable
{
    private readonly IProjectService _projects;
    private readonly IRunConfigurationService _runConfigs;
    private readonly IWorkspaceManager? _workspaces;
    private string? _explicitWorkspaceId;
    private string? _editingId;

    public RunConfigsViewModel(
        IProjectService projects,
        IRunConfigurationService runConfigs,
        IWorkspaceManager? workspaces = null)
    {
        _projects = projects;
        _runConfigs = runConfigs;
        _workspaces = workspaces;
        _projects.Changed += OnProjectsChanged;
        ArcLanguage.Changed += OnLanguageChanged;
        Refresh();
    }

    public void Dispose()
    {
        _projects.Changed -= OnProjectsChanged;
        ArcLanguage.Changed -= OnLanguageChanged;
    }

    public event EventHandler? CloseRequested;

    public ObservableCollection<RunConfigRowViewModel> Items { get; } = [];
    public ObservableCollection<RunConfigEnvRowViewModel> EnvRows { get; } = [];
    public ObservableCollection<RunConfigWorkspaceChoiceViewModel> WorkspaceChoices { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsListMode))]
    public partial bool IsEditing { get; private set; }

    public bool IsListMode => !IsEditing;

    [ObservableProperty] public partial bool HasProject { get; private set; }
    [ObservableProperty] public partial bool CanManage { get; private set; }
    [ObservableProperty] public partial bool HasItems { get; private set; }
    [ObservableProperty] public partial bool IsEmpty { get; private set; }
    [ObservableProperty] public partial bool IsActiveWorktree { get; private set; }
    [ObservableProperty] public partial bool HasWorktreeChoices { get; private set; }
    [ObservableProperty] public partial string TargetWorkspaceTitle { get; private set; } = "";
    [ObservableProperty] public partial string TargetWorkspacePath { get; private set; } = "";
    [ObservableProperty] public partial string TargetWorkspaceFullPath { get; private set; } = "";
    [ObservableProperty] public partial string? ErrorMessage { get; private set; }
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    // Editor fields
    [ObservableProperty] public partial string EditTitle { get; private set; } = "";
    [ObservableProperty] public partial string EditName { get; set; } = "";
    [ObservableProperty] public partial string EditCommand { get; set; } = "";
    [ObservableProperty] public partial string EditWorkingDirectory { get; set; } = "";
    [ObservableProperty] public partial string EffectiveCwdPreview { get; private set; } = "";
    [ObservableProperty] public partial string? WorkingDirectoryError { get; private set; }
    [ObservableProperty] public partial string? EditorError { get; private set; }
    [ObservableProperty] public partial bool IsSaving { get; private set; }
    public bool HasWorkingDirectoryError => !string.IsNullOrWhiteSpace(WorkingDirectoryError);
    public bool HasEditorError => !string.IsNullOrWhiteSpace(EditorError);
    public bool HasEnvRows => EnvRows.Count > 0;

    // Localized UI labels
    public string HeaderTitle => RunConfigText.Get("运行 / 测试配置", "Run / Test Configurations");
    public string AddButtonLabel => RunConfigText.Get("新建", "Add");
    public string EmptyTitle => RunConfigText.Get("尚未配置运行或测试命令", "No Run / Test commands yet");
    public string EmptyHint => RunConfigText.Get(
        "添加常用启动或测试命令后，可按当前激活的 worktree 一键运行并自动注入密钥环境变量。",
        "Add named commands to launch them in the active worktree with secret env vars from your keychain.");
    public string EmptyAddLabel => RunConfigText.Get("添加命令", "Add Command");
    public string UnsupportedHint => RunConfigText.Get(
        "运行/测试配置仅支持本机项目。",
        "Run / Test configurations are supported on local projects.");
    public string NameLabel => RunConfigText.Get("名称", "Name");
    public string NamePlaceholder => RunConfigText.Get("例如：Dev server 或 Unit tests", "e.g. Dev server or Unit tests");
    public string CommandLabel => RunConfigText.Get("命令", "Command");
    public string CommandPlaceholder => RunConfigText.Get("例如：npm run dev", "e.g. npm run dev");
    public string WorkingDirectoryLabel => RunConfigText.Get("相对工作目录（可选）", "Relative working directory (optional)");
    public string WorkingDirectoryPlaceholder => RunConfigText.Get("留空使用 worktree / 项目根目录", "Empty for active worktree / project root");
    public string EnvSectionLabel => RunConfigText.Get("环境变量", "Environment variables");
    public string AddEnvLabel => RunConfigText.Get("添加变量", "Add Env");
    public string AddSecretEnvLabel => RunConfigText.Get("添加密钥", "Add Secret");
    public string CancelLabel => RunConfigText.Get("取消", "Cancel");
    public string SaveLabel => RunConfigText.Get("保存", "Save");

    partial void OnErrorMessageChanged(string? value) => OnPropertyChanged(nameof(HasError));
    partial void OnWorkingDirectoryErrorChanged(string? value) => OnPropertyChanged(nameof(HasWorkingDirectoryError));
    partial void OnEditorErrorChanged(string? value) => OnPropertyChanged(nameof(HasEditorError));
    partial void OnEditWorkingDirectoryChanged(string value) => UpdateEffectiveCwdPreview();

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e) => UiContext.Run(() =>
    {
        OnPropertyChanged(nameof(HeaderTitle));
        OnPropertyChanged(nameof(AddButtonLabel));
        OnPropertyChanged(nameof(EmptyTitle));
        OnPropertyChanged(nameof(EmptyHint));
        OnPropertyChanged(nameof(EmptyAddLabel));
        OnPropertyChanged(nameof(UnsupportedHint));
        OnPropertyChanged(nameof(NameLabel));
        OnPropertyChanged(nameof(NamePlaceholder));
        OnPropertyChanged(nameof(CommandLabel));
        OnPropertyChanged(nameof(CommandPlaceholder));
        OnPropertyChanged(nameof(WorkingDirectoryLabel));
        OnPropertyChanged(nameof(WorkingDirectoryPlaceholder));
        OnPropertyChanged(nameof(EnvSectionLabel));
        OnPropertyChanged(nameof(AddEnvLabel));
        OnPropertyChanged(nameof(AddSecretEnvLabel));
        OnPropertyChanged(nameof(CancelLabel));
        OnPropertyChanged(nameof(SaveLabel));
        Refresh(_explicitWorkspaceId);
    });

    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e)
    {
        if (e.Kind is ProjectChangeKind.CurrentProject or ProjectChangeKind.Projects or ProjectChangeKind.Active
            or ProjectChangeKind.Workspaces or ProjectChangeKind.RunConfigurations)
        {
            UiContext.Run(() =>
            {
                if (e.Kind == ProjectChangeKind.CurrentProject)
                {
                    IsEditing = false;
                    _explicitWorkspaceId = null;
                }
                if (!_isActive)
                {
                    _dirty = true;
                    return;
                }
                Refresh(_explicitWorkspaceId);
            });
        }
    }

    private bool _isActive = true;
    private bool _dirty;

    /// <summary>When false (popover closed), project-change events only mark the list dirty instead of rebuilding synchronously.</summary>
    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value) return;
            _isActive = value;
            if (value && _dirty)
            {
                _dirty = false;
                Refresh(_explicitWorkspaceId);
            }
        }
    }

    public void Refresh(string? workspaceId = null)
    {
        _dirty = false;
        _explicitWorkspaceId = workspaceId;
        ErrorMessage = null;
        var project = _projects.Current;
        HasProject = project is not null;
        CanManage = project is not null && ProjectLocation.IsOnThisComputer(project);

        Items.Clear();
        WorkspaceChoices.Clear();

        if (project is null || !CanManage)
        {
            IsActiveWorktree = false;
            HasWorktreeChoices = false;
            TargetWorkspaceTitle = "";
            TargetWorkspacePath = "";
            TargetWorkspaceFullPath = "";
            HasItems = false;
            IsEmpty = false;
            return;
        }

        var activeWorkspace = RunConfigurationPaths.ResolveTargetWorkspace(project, _explicitWorkspaceId);
        var baseDir = activeWorkspace?.Path ?? project.Path;
        var home = _workspaces?.HomeDirectory;

        IsActiveWorktree = activeWorkspace is not null;
        TargetWorkspaceTitle = activeWorkspace is not null
            ? RunConfigText.Get($"当前 Worktree · {activeWorkspace.DisplayName}", $"Active worktree · {activeWorkspace.DisplayName}")
            : RunConfigText.Get("主工作区", "Main workspace");
        TargetWorkspaceFullPath = baseDir;
        TargetWorkspacePath = WorkspacePaths.FormatHomePath(baseDir, home);

        // Run configurations run on this computer: worktrees of other computers are not offered (design/27 §5.2).
        var localWorkspaces = project.Workspaces.Where(w => !w.IsOnOtherDevice()).ToList();
        HasWorktreeChoices = localWorkspaces.Count > 0;
        if (HasWorktreeChoices)
        {
            WorkspaceChoices.Add(new RunConfigWorkspaceChoiceViewModel(
                IItemOpener.DefaultWorkspaceId,
                RunConfigText.Get("主目录", "Main"),
                isWorktree: false,
                isSelected: activeWorkspace is null,
                SelectTargetWorkspace));
            foreach (var ws in localWorkspaces)
            {
                WorkspaceChoices.Add(new RunConfigWorkspaceChoiceViewModel(
                    ws.Id,
                    ws.DisplayName,
                    isWorktree: true,
                    isSelected: activeWorkspace is not null && string.Equals(activeWorkspace.Id, ws.Id, StringComparison.Ordinal),
                    SelectTargetWorkspace));
            }
        }

        foreach (var config in project.RunConfigurations)
        {
            var ok = RunConfigurationPaths.TryResolveWorkingDirectory(baseDir, config.WorkingDirectory, out var resolvedCwd, out var cwdError);
            var fullCwd = ok ? resolvedCwd : baseDir;
            var displayCwd = ok ? WorkspacePaths.FormatHomePath(resolvedCwd, home) : "";
            Items.Add(new RunConfigRowViewModel(
                config,
                fullCwd,
                displayCwd,
                ok ? null : cwdError,
                LaunchRowAsync,
                StartEdit,
                DeleteRowAsync));
        }

        HasItems = Items.Count > 0;
        IsEmpty = Items.Count == 0;
        if (IsEditing)
        {
            UpdateEffectiveCwdPreview();
        }
    }

    private void SelectTargetWorkspace(string? workspaceId)
    {
        Refresh(workspaceId);
    }

    [RelayCommand]
    private void StartAdd()
    {
        if (!CanManage) return;
        _editingId = null;
        EditTitle = RunConfigText.Get("新建运行 / 测试配置", "New Run / Test Configuration");
        EditName = "";
        EditCommand = "";
        EditWorkingDirectory = "";
        EditorError = null;
        EnvRows.Clear();
        OnPropertyChanged(nameof(HasEnvRows));
        IsEditing = true;
        UpdateEffectiveCwdPreview();
    }

    private void StartEdit(RunConfigRowViewModel row)
    {
        if (!CanManage) return;
        var config = row.Config;
        _editingId = config.Id;
        EditTitle = RunConfigText.Get("编辑运行 / 测试配置", "Edit Run / Test Configuration");
        EditName = config.Name;
        EditCommand = config.Command;
        EditWorkingDirectory = config.WorkingDirectory ?? "";
        EditorError = null;
        EnvRows.Clear();
        foreach (var (k, v) in config.Env)
        {
            EnvRows.Add(new RunConfigEnvRowViewModel(k, v, isSecret: false, hasStoredSecret: false, RemoveEnvRow));
        }
        foreach (var key in config.SecretEnvKeys)
        {
            EnvRows.Add(new RunConfigEnvRowViewModel(key, "", isSecret: true, hasStoredSecret: true, RemoveEnvRow));
        }
        OnPropertyChanged(nameof(HasEnvRows));
        IsEditing = true;
        UpdateEffectiveCwdPreview();
    }

    [RelayCommand]
    private void CancelEdit()
    {
        EditorError = null;
        IsEditing = false;
    }

    [RelayCommand]
    private void AddEnvRow()
    {
        EnvRows.Add(new RunConfigEnvRowViewModel("", "", isSecret: false, hasStoredSecret: false, RemoveEnvRow));
        OnPropertyChanged(nameof(HasEnvRows));
    }

    [RelayCommand]
    private void AddSecretEnvRow()
    {
        EnvRows.Add(new RunConfigEnvRowViewModel("", "", isSecret: true, hasStoredSecret: false, RemoveEnvRow));
        OnPropertyChanged(nameof(HasEnvRows));
    }

    private void RemoveEnvRow(RunConfigEnvRowViewModel row)
    {
        EnvRows.Remove(row);
        OnPropertyChanged(nameof(HasEnvRows));
    }

    [RelayCommand]
    private async Task SaveEditAsync()
    {
        var project = _projects.Current;
        if (project is null || !CanManage || IsSaving) return;

        var name = EditName?.Trim() ?? "";
        var command = EditCommand?.Trim() ?? "";
        if (name.Length == 0)
        {
            EditorError = RunConfigText.Get("请输入配置名称。", "Please enter a configuration name.");
            return;
        }
        if (command.Length == 0)
        {
            EditorError = RunConfigText.Get("请输入要执行的命令。", "Please enter a command to run.");
            return;
        }

        var workingDir = string.IsNullOrWhiteSpace(EditWorkingDirectory) ? null : EditWorkingDirectory.Trim();
        if (!RunConfigurationPaths.TryResolveWorkingDirectory(project.Path, workingDir, out _, out var pathError))
        {
            EditorError = pathError ?? RunConfigText.Get("工作目录无效。", "Invalid working directory.");
            return;
        }

        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        var secretKeys = new List<string>();
        var secretUpdates = new Dictionary<string, string?>(StringComparer.Ordinal);
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var row in EnvRows)
        {
            var key = row.Key?.Trim() ?? "";
            var val = row.Value ?? "";
            if (key.Length == 0 && val.Length == 0) continue;
            if (key.Length == 0)
            {
                EditorError = RunConfigText.Get("环境变量名称不能为空。", "Environment variable name cannot be empty.");
                return;
            }
            if (!seenKeys.Add(key))
            {
                EditorError = RunConfigText.Get($"环境变量名称重复：{key}", $"Duplicate environment variable key: {key}");
                return;
            }
            if (row.IsSecret)
            {
                if (!row.HasStoredSecret && val.Length == 0)
                {
                    EditorError = RunConfigText.Get($"请为密钥变量 {key} 输入值。", $"Please enter a value for secret variable {key}.");
                    return;
                }
                secretKeys.Add(key);
                secretUpdates[key] = row.HasStoredSecret && val.Length == 0 ? null : val;
            }
            else
            {
                env[key] = val;
            }
        }

        var config = new ProjectRunConfiguration
        {
            Id = _editingId ?? Guid.NewGuid().ToString("N"),
            Name = name,
            Command = command,
            WorkingDirectory = workingDir,
            Env = env,
            SecretEnvKeys = secretKeys,
        };

        IsSaving = true;
        EditorError = null;
        try
        {
            await _runConfigs.SaveAsync(project, config, secretUpdates);
            IsEditing = false;
            Refresh(_explicitWorkspaceId);
        }
        catch (Exception ex)
        {
            EditorError = ex.Message;
        }
        finally
        {
            IsSaving = false;
        }
    }

    private async Task LaunchRowAsync(RunConfigRowViewModel row)
    {
        var project = _projects.Current;
        if (project is null || !CanManage) return;
        ErrorMessage = null;
        try
        {
            await _runConfigs.LaunchAsync(project, row.Config, _explicitWorkspaceId);
            CloseRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    private async Task DeleteRowAsync(RunConfigRowViewModel row)
    {
        var project = _projects.Current;
        if (project is null || !CanManage) return;
        ErrorMessage = null;
        try
        {
            await _runConfigs.DeleteAsync(project, row.Id);
            Refresh(_explicitWorkspaceId);
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    private void UpdateEffectiveCwdPreview()
    {
        var project = _projects.Current;
        if (project is null)
        {
            EffectiveCwdPreview = "";
            WorkingDirectoryError = null;
            return;
        }
        var workspace = RunConfigurationPaths.ResolveTargetWorkspace(project, _explicitWorkspaceId);
        var baseDir = workspace?.Path ?? project.Path;
        if (RunConfigurationPaths.TryResolveWorkingDirectory(baseDir, EditWorkingDirectory, out var resolved, out var err))
        {
            WorkingDirectoryError = null;
            EffectiveCwdPreview = $"cwd: {WorkspacePaths.FormatHomePath(resolved, _workspaces?.HomeDirectory)}";
        }
        else
        {
            WorkingDirectoryError = err;
            EffectiveCwdPreview = "";
        }
    }
}
