using Avalonia.Controls;
using Avalonia.Interactivity;
using Octopus.App.Common;
using Octopus.App.Launcher;
using Octopus.App.Localization;
using Octopus.App.RunConfigs;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.Sidebar;

public partial class WorkspaceGroupView : UserControl
{
    private WorkspaceGroupViewModel? _model;

    public WorkspaceGroupView() => InitializeComponent();

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _model = DataContext as WorkspaceGroupViewModel;
        if (_model is null) return;

        var entries = new List<MenuFactory.Entry>();
        if (_model.CanReveal)
        {
            entries.Add(new(AppLangResources.Get(AppLangResourceKind.WorkspaceRevealFolder), _model.RevealCommand, Glyph: ArcIcons.Folder));
        }
        entries.AddRange(
        [
            new(RunConfigText.Get("运行 / 测试配置…", "Run / Test Configurations…"),
                new CommunityToolkit.Mvvm.Input.RelayCommand(() => RunConfigsRequest.Raise(HeaderButton, _model.WorkspaceId)),
                Glyph: Lucide.Geometry(LucideIconKind.Play)),
        ]);
        if (_model.CanFetchBack)
        {
            entries.Add(new(_model.FetchBackLabel, _model.FetchBackCommand, Glyph: Lucide.Geometry(LucideIconKind.Download)));
        }
        if (_model.HasTaskUrl)
        {
            entries.Add(new(_model.OpenTaskLabel, _model.OpenTaskCommand, Glyph: ArcIcons.ExternalLink));
        }
        if (_model.CanPin)
        {
            entries.Add(new(_model.PinLabel, _model.TogglePinCommand, Glyph: Lucide.Geometry(_model.IsPinned ? LucideIconKind.PinOff : LucideIconKind.Pin)));
        }
        if (_model.CanManageSandbox)
        {
            entries.Add(new(_model.StartSandboxLabel, _model.StartSandboxCommand, SeparatorBefore: true, Glyph: Lucide.Geometry(LucideIconKind.Play)));
            entries.Add(new(_model.StopSandboxLabel, _model.StopSandboxCommand, Glyph: Lucide.Geometry(LucideIconKind.Square)));
            entries.Add(new(_model.ResetSandboxLabel, _model.ResetSandboxCommand, Glyph: Lucide.Geometry(LucideIconKind.RotateCcw)));
            if (_model.CanViewSandboxLogs)
            {
                entries.Add(new(_model.ViewSandboxLogsLabel, _model.ViewSandboxLogsCommand, Glyph: Lucide.Geometry(LucideIconKind.FileText)));
            }
            if (_model.CanPushBranch)
            {
                entries.Add(new(_model.PushBranchLabel, _model.PushBranchCommand, Glyph: Lucide.Geometry(LucideIconKind.Upload)));
            }
            foreach (var port in _model.SandboxPorts)
            {
                if (!string.IsNullOrWhiteSpace(port.PreviewUrl))
                {
                    var label = $"Port {port.ContainerPort} → {port.PreviewUrl}";
                    entries.Add(new(label, _model.OpenPreviewUrlCommand, Glyph: ArcIcons.ExternalLink) { CommandParameter = port.PreviewUrl });
                }
            }
        }
        if (_model.CanRemove)
        {
            entries.Add(new(AppLangResources.Get(AppLangResourceKind.WorkspaceRemove), _model.RemoveCommand, SeparatorBefore: true, Glyph: ArcIcons.Trash2));
        }
        MenuFactory.Attach(HeaderButton, entries);
    }

    private void OnAddClick(object? sender, RoutedEventArgs e)
    {
        if (_model is not null)
        {
            LauncherRequest.Raise(AddButton, _model.WorkspaceId);
            e.Handled = true;
        }
    }
}
