using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Octopus.App.Appearance;
using Octopus.App.Composition;
using Octopus.App.Plugins;
using Octopus.App.Services;
using Octopus.App.Shell.Keymap;
using Octopus.Core.Plugins;
using Octopus.Platform;
using Octopus.Storage;
using SkiaSharp;
using TKCode.Arc;

namespace Octopus.App.Shell;

/// <summary>
/// The desktop window. There is no title bar of its own: the client area starts at the top edge (the system's window
/// buttons float over it on macOS, caption buttons sit at the top right elsewhere) and the top 40 px row, made of the
/// sidebar head, the dock's tab strips and the right panel's tab row, is what moves the window. Closing it runs the
/// shutdown of <see cref="ShellViewModel"/> first (confirm, save, end the terminals).
/// </summary>
public class MainWindow : ArcWindow
{
    private static readonly WindowTransparencyLevel[] OpaqueHint = [WindowTransparencyLevel.None];
    private static readonly WindowTransparencyLevel[] VibrancyHint = [WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Blur, WindowTransparencyLevel.None];
    private static readonly WindowTransparencyLevel[] MicaHint = [WindowTransparencyLevel.Mica, WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Blur, WindowTransparencyLevel.None];
    private static readonly SolidColorBrush FallbackDarkBackground = new(Color.FromRgb(0x0E, 0x14, 0x24));
    private static readonly SolidColorBrush FallbackLightBackground = new(Color.FromRgb(0xDD, 0xE6, 0xF2));

    private readonly ThemeService _theme;
    private readonly IWindowGlass _windowGlass;
    private readonly ShellViewModel _shell;
    private readonly IAppKeymap _keymap;
    private bool _closing;
    private bool _shutDown;
    private bool _userCloseRequested;
    private bool _updatingGlass;
    private (bool Native, bool Active, bool ReduceTransparency, bool ReduceMotion)? _pushedGlassRuntime;

    public MainWindow()
    {
        Title = "Octopus";
        // The window and taskbar icon on Windows and Linux (the exe's own icon is in the csproj). macOS has no window
        // icon: its Dock icon is set by the platform service.
        Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://Octopus/Assets/Icon/octopus.png")));
        using (var dock = AssetLoader.Open(new Uri("avares://Octopus/Assets/Icon/dock.png")))
        using (var png = new MemoryStream())
        {
            dock.CopyTo(png);
            AppHost.Get<IAppIcon>().Set(png.ToArray());
        }
        Width = 1280;
        Height = 800;
        MinWidth = 720;
        MinHeight = 460;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _theme = AppHost.Get<ThemeService>();
        _windowGlass = AppHost.Get<IWindowGlass>();
        // No Arc title bar: the content reaches the window's top edge. The system buttons are centered in the top row band.
        IsTitleBarVisible = false;
        ExtendClientAreaTitleBarHeightHint = _theme.Metrics.TopRowHeight;
        _theme.DensityChanged += OnDensityChanged;
        PluginThemes.ActiveEffectsChanged += OnThemeEffectsChanged;
        Closed += (_, _) =>
        {
            StartupTrace.Log("window:closed");
            _theme.DensityChanged -= OnDensityChanged;
            PluginThemes.ActiveEffectsChanged -= OnThemeEffectsChanged;
            Workspace.ProjectDockController.SetWindowSpinState(visible: true, active: true);
            Common.CalmActivityIndicator.SetWindowState(visible: true, active: true);
        };

        AppHost.Get<IWindowAccessor>().Window = this;
        _shell = AppHost.Get<ShellViewModel>();
        _keymap = AppHost.Get<IAppKeymap>();
        Content = new ShellView { DataContext = _shell };

        // Tunnel phase: the shortcuts work while a terminal has the focus.
        AddHandler(KeyDownEvent, OnKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, OnAnyPointerPressed, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        // A press in the top row that no tab, button or field took moves the window.
        AddHandler(PointerPressedEvent, OnTopRowPressed, Avalonia.Interactivity.RoutingStrategies.Bubble);
        Opened += (_, _) =>
        {
            StartupTrace.Log("window:opened");
            ApplyWindowGlass();
            SyncWindowSpinState();
        };
        Activated += (_, _) =>
        {
            CrashBreadcrumbs.Record("window:activated");
            _shell.StarPrompt.SetWindowState(true, Bounds.Width);
            _shell.CoWorkPrompt.SetWindowState(true, Bounds.Width);
            ApplyWindowGlass();
            SyncWindowSpinState();
        };
        Deactivated += (_, _) =>
        {
            CrashBreadcrumbs.Record("window:deactivated");
            _shell.StarPrompt.SetWindowState(false, Bounds.Width);
            _shell.CoWorkPrompt.SetWindowState(false, Bounds.Width);
            ApplyWindowGlass();
            SyncWindowSpinState();
        };
        SizeChanged += (_, e) =>
        {
            _shell.StarPrompt.SetWindowState(IsActive, e.NewSize.Width);
            _shell.CoWorkPrompt.SetWindowState(IsActive, e.NewSize.Width);
        };
        PropertyChanged += OnWindowPropertyChanged;
        WindowPlacementTracker.Track(this, AppHost.Get<ISettingsStore>());
        _shell.SetFullScreen(WindowState == WindowState.FullScreen);
        WindowsImeGuard.Attach(this);
        ApplyWindowGlass();
    }

    private bool _hasAppliedCustomChrome;

    private void OnThemeEffectsChanged(object? sender, EventArgs e) => ApplyWindowGlass();

    private void ApplyWindowGlass()
    {
        if (_updatingGlass) return;
        var glass = PluginThemes.CurrentGlass;
        var chrome = PluginThemes.CurrentChrome;
        var effects = PluginThemes.CurrentEffects;
        // Fast path: when no plugin glass/chrome/effects theme is active and we are already in clean default state,
        // skip ObjC P/Invokes, NSWindow updates, resource walks, and global ActiveEffectsChanged broadcasts on every Alt-Tab / Cmd-Tab.
        if (glass is null && chrome is null && effects is null && !_hasAppliedCustomChrome && _pushedGlassRuntime is not null)
        {
            var isActive = IsActive;
            if (_pushedGlassRuntime.Value.Active != isActive)
            {
                _pushedGlassRuntime = (_pushedGlassRuntime.Value.Native, isActive, _pushedGlassRuntime.Value.ReduceTransparency, _pushedGlassRuntime.Value.ReduceMotion);
                PluginThemes.UpdateWindowGlassRuntime(false, isActive, _pushedGlassRuntime.Value.ReduceTransparency, _pushedGlassRuntime.Value.ReduceMotion);
            }
            return;
        }
        _updatingGlass = true;
        try
        {
            _hasAppliedCustomChrome = glass is not null || chrome is not null || effects is not null;
            var isDark = ArcTheme.Manager.IsDark;
            var a11y = _windowGlass.GetAccessibilityState();
            var wantsNativeBackdrop = glass is not null
                && !a11y.ReduceTransparency
                && glass.Backdrop is not (GlassBackdropKind.None or GlassBackdropKind.Simulated);

            if (wantsNativeBackdrop)
            {
                TransparencyLevelHint = glass!.Backdrop == GlassBackdropKind.Mica ? MicaHint : VibrancyHint;
            }
            else
            {
                TransparencyLevelHint = OpaqueHint;
            }

            var actualNative = wantsNativeBackdrop && ActualTransparencyLevel != WindowTransparencyLevel.None;
            if (glass is not null)
            {
                // Cross-platform safety invariant: only make the window surface transparent when the OS compositor
                // actually granted native blur; otherwise paint an opaque theme-matched base so Linux/X11 never halos.
                Background = actualNative
                    ? Brushes.Transparent
                    : (isDark ? FallbackDarkBackground : FallbackLightBackground);
            }
            else
            {
                ClearValue(BackgroundProperty);
            }

            var hasSpecularRim = glass?.SpecularRim is { Enabled: true, Intensity: > 0.001 };
            Classes.Set("glass-theme", glass is not null);
            Classes.Set("glass-dark", glass is not null && isDark);
            Classes.Set("glass-light", glass is not null && !isDark);
            Classes.Set("glass-inactive", glass is not null && !IsActive);
            Classes.Set("glass-specular-rim", hasSpecularRim);
            Classes.Set("chrome-floating-islands", chrome?.Layout == ThemeChromeLayout.FloatingIslands);
            Classes.Set("chrome-tab-pill", chrome?.TabStyle == ThemeTabStyle.Pill);
            Classes.Set("chrome-input-pill", chrome?.InputStyle == ThemeInputStyle.Pill);
            Classes.Set("chrome-status-floating", chrome?.StatusBarStyle == ThemeStatusBarStyle.Floating);

            var handle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            var nativeMaterial = actualNative ? ToWindowGlassMaterial(glass!.Material) : WindowGlassMaterial.None;
            _windowGlass.Apply(handle, nativeMaterial, isDark);

            var runtime = (actualNative, IsActive, a11y.ReduceTransparency, a11y.ReduceMotion);
            if (_pushedGlassRuntime != runtime)
            {
                _pushedGlassRuntime = runtime;
                CrashBreadcrumbs.Record("window:glass", $"native={actualNative} active={IsActive} dark={isDark}");
                PluginThemes.UpdateWindowGlassRuntime(actualNative, IsActive, a11y.ReduceTransparency, a11y.ReduceMotion);
            }
        }
        finally
        {
            _updatingGlass = false;
        }
    }

    private static WindowGlassMaterial ToWindowGlassMaterial(GlassMaterialKind material) => material switch
    {
        GlassMaterialKind.Sidebar => WindowGlassMaterial.Sidebar,
        GlassMaterialKind.UnderWindow => WindowGlassMaterial.UnderWindow,
        GlassMaterialKind.Hud => WindowGlassMaterial.Hud,
        GlassMaterialKind.Liquid => WindowGlassMaterial.Liquid,
        _ => WindowGlassMaterial.Liquid,
    };

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == ActualTransparencyLevelProperty)
        {
            ApplyWindowGlass();
            return;
        }
        if (e.Property == IsVisibleProperty)
        {
            SyncWindowSpinState();
            return;
        }
        if (e.Property == WindowStateProperty)
        {
            StartupTrace.Log("window:state", WindowState.ToString());
            _shell.SetFullScreen(WindowState == WindowState.FullScreen);
            SyncWindowSpinState();
            if (WindowState == WindowState.Minimized)
            {
                TrimGraphicsCaches();
            }
        }
    }

    private void SyncWindowSpinState()
    {
        var visible = IsVisible && WindowState != WindowState.Minimized;
        Workspace.ProjectDockController.SetWindowSpinState(visible: visible, active: IsActive);
        Common.CalmActivityIndicator.SetWindowState(visible: visible, active: IsActive);
    }

    private static void TrimGraphicsCaches()
    {
        try
        {
            StartupTrace.Log("skia:purge-resource-cache:begin");
            // Release GPU/bitmap resource cache while hidden/minimized, but preserve the Skia font cache
            // so restoring the window never hitches re-rasterizing every UI/terminal glyph.
            SKGraphics.PurgeResourceCache();
            StartupTrace.Log("skia:purge-resource-cache:end");
        }
        catch (Exception)
        {
            // Non-critical hint; ignore on environments without Skia initialized.
        }
    }

    private void OnDensityChanged(object? sender, UiDensityMetrics metrics) =>
        ExtendClientAreaTitleBarHeightHint = metrics.TopRowHeight;

    private void OnAnyPointerPressed(object? sender, PointerPressedEventArgs e) =>
        _shell.StarPrompt.NotifyUserInput();

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        _shell.StarPrompt.NotifyUserInput();
        if (e.Key == Key.Escape && _shell.QuickJump.IsOpen)
        {
            _shell.QuickJump.Close();
            _shell.Workspace.FocusActive();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && _shell.Account.IsSignInDialogOpen)
        {
            _shell.Account.CloseSignInDialogCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (!_keymap.IsCaptureSuspended && _keymap.Match(e) is { } command)
        {
            e.Handled = true;
            _shell.Execute(command);
        }
    }

    private void OnTopRowPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Handled || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || e.GetPosition(this).Y >= _theme.Metrics.TopRowHeight)
        {
            return;
        }
        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }
        else if (WindowState != WindowState.FullScreen)
        {
            BeginMoveDrag(e);
        }
        e.Handled = true;
    }

    /// <summary>
    /// Invoked by the custom titlebar close button (Windows/Linux). Calling <see cref="Window.Close()"/> directly sets
    /// <see cref="WindowClosingEventArgs.IsProgrammatic"/> to true, which would otherwise bypass the close-to-tray flow.
    /// </summary>
    internal void RequestUserClose()
    {
        _userCloseRequested = true;
        try
        {
            Close();
        }
        finally
        {
            _userCloseRequested = false;
        }
    }

    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        StartupTrace.Log("window:closing", $"reason={e.CloseReason} programmatic={e.IsProgrammatic}");
        if (_shutDown)
        {
            return;
        }
        // The close button with "close to tray" or "ask" on: hide directly, or prompt the user to minimize vs quit.
        // Quitting from the tray menu, the updater's restart, and the system ending the app close the window
        // programmatically (without RequestUserClose) or for another reason, and bypass this prompt.
        var isUserClose = _userCloseRequested || !e.IsProgrammatic;
        if (isUserClose && e.CloseReason == WindowCloseReason.WindowClosing)
        {
            var tray = AppHost.Get<TrayService>();
            if (tray.HidesOnClose || tray.AsksOnClose)
            {
                e.Cancel = true;
                await HandleTrayCloseAsync(tray);
                return;
            }
        }
        // The first close request only starts the shutdown (it may ask, and ending terminals takes a moment); the window
        // closes for real once everything is saved and ended. Further requests meanwhile change nothing.
        e.Cancel = true;
        if (_closing)
        {
            return;
        }
        _closing = true;
        await FinishShutDownAsync();
    }

    internal async Task HandleTrayCloseAsync(TrayService tray)
    {
        if (tray.HidesOnClose)
        {
            Hide();
            TrimGraphicsCaches();
            return;
        }
        if (!tray.AsksOnClose || _closing)
        {
            return;
        }
        _closing = true;
        CloseWindowPromptResult choice;
        try
        {
            choice = await AppHost.Get<IDialogService>().AskCloseWindowActionAsync();
        }
        catch (Exception)
        {
            _closing = false;
            return;
        }
        if (choice.Decision == CloseWindowDecision.Cancel)
        {
            _closing = false;
            return;
        }
        if (choice.RememberChoice)
        {
            var action = choice.Decision == CloseWindowDecision.MinimizeToTray
                ? Octopus.Core.Settings.TrayCloseActions.MinimizeToTray
                : Octopus.Core.Settings.TrayCloseActions.Quit;
            AppHost.Get<ISettingsStore>().Update(s =>
            {
                s.Tray.CloseAction = action;
                s.Tray.CloseToTray = action == Octopus.Core.Settings.TrayCloseActions.MinimizeToTray;
            });
        }
        if (choice.Decision == CloseWindowDecision.MinimizeToTray)
        {
            _closing = false;
            Hide();
            TrimGraphicsCaches();
            return;
        }
        await FinishShutDownAsync();
    }

    private async Task FinishShutDownAsync()
    {
        var quit = true;
        try
        {
            // Once the user confirms quitting on desktop, hide the window immediately so closing feels instant (<16 ms)
            // while project flush, child process teardown, and plugin host shutdown finish cleanly in the background.
            Action? onConfirmed = null;
            if (Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)
            {
                onConfirmed = HideOnConfirmedQuit;
            }
            quit = await _shell.ShutDownAsync(onConfirmed);
        }
        catch (Exception)
        {
            // Closing must not be blocked by a failing shutdown step.
        }
        _closing = false;
        if (!quit)
        {
            // "Restart and update" was answered with "keep the app open": a later quit must not relaunch.
            AppHost.Get<Octopus.Updates.IUpdateService>().RelaunchAfterInstall = false;
        }
        if (quit)
        {
            _shutDown = true;
            Close();
        }
    }

    private void HideOnConfirmedQuit()
    {
        if (IsVisible) Hide();
    }
}
