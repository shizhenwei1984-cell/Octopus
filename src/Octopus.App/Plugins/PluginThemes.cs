using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Logging;
using Avalonia.Threading;
using Octopus.App.Appearance;
using Octopus.Core.Plugins;
using Octopus.Plugins.Catalog;
using Octopus.Plugins.Themes;
using Octopus.Storage;
using Octopus.Terminal.Avalonia;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;
using TKCode.Arc.Themes.Corners;

namespace Octopus.App.Plugins;

/// <summary>A color theme a plugin offers: from its manifest, or registered at run time.</summary>
public sealed record PluginThemeOption(string Key, string PluginId, string Label, ThemeAppearance Appearance, Func<ThemeDefinition?> Load);

/// <summary>
/// Applies plugin color themes (design/plugins/07-主题.md): the theme chosen for light and the one for dark, then the
/// runtime overrides plugins set, are composed (<see cref="ThemeComposer"/>) into one Arc preset with a light and a
/// dark half, so switching appearance needs nothing from here. A theme whose text would be unreadable is refused and
/// the previous colors stay. Accent, density and corners stay the user's (the appearance page), unless a theme declares
/// an explicit corner scale.
/// </summary>
public sealed class PluginThemes : IDisposable
{
    public const string PresetName = "octopus.plugin-theme";
    /// <summary>Sentinel value for <see cref="PluginThemeChoice.TerminalLight"/> / <see cref="PluginThemeChoice.TerminalDark"/> forcing Octopus's built-in terminal palette regardless of the active UI theme.</summary>
    public const string BuiltinDefaultTerminalKey = "__default__";

    private static ComposedTheme? s_lightTheme;
    private static ComposedTheme? s_darkTheme;
    private static readonly ConditionalWeakTable<MascotEffect, ThemeMascotAsset> Mascots = new();

    internal static ThemeMascotAsset? CurrentMascotAsset => CurrentEffects?.Mascot is { } mascot
        && Mascots.TryGetValue(mascot, out var asset) ? asset : null;
    private static double? s_appliedCornerScale;
    private static bool s_isNativeGlassBackdropActive;
    private static bool s_isWindowActive = true;
    private static bool s_reduceTransparency;
    private static bool s_reduceMotion;

    /// <summary>Raised on the UI thread whenever the active theme's visual effects, glass state, or appearance change.</summary>
    public static event EventHandler? ActiveEffectsChanged;

    /// <summary>The composed theme currently matching the app's active light/dark appearance.</summary>
    public static ComposedTheme? ActiveComposed => ArcTheme.Manager.IsDark ? s_darkTheme : s_lightTheme;

    /// <summary>Declarative chrome geometry (floating islands, capsule tabs, composer radius) for the active theme, or null.</summary>
    public static ThemeChrome? CurrentChrome => ActiveComposed?.Chrome;

    /// <summary>Declarative visual effects (input glow, ambient grid, HUD corners, glass) for the active theme, or null.</summary>
    public static ThemeEffects? CurrentEffects => ActiveComposed?.Effects;

    /// <summary>Declarative Apple-style glass settings for the active theme, or null.</summary>
    public static GlassEffect? CurrentGlass => CurrentEffects?.Glass;

    /// <summary>True when the active theme requests glass rendering.</summary>
    public static bool IsGlassActive => CurrentGlass is not null;

    /// <summary>True when the OS compositor actively grants native blur/vibrancy to the main window.</summary>
    public static bool IsNativeGlassBackdropActive => s_isNativeGlassBackdropActive;

    /// <summary>True when the main window currently has OS focus (used for macOS inactive-window breathing).</summary>
    public static bool IsWindowActive => s_isWindowActive;

    /// <summary>True when OS accessibility Reduce Transparency is enabled.</summary>
    public static bool IsReduceTransparencyEnabled => s_reduceTransparency;

    /// <summary>True when OS accessibility Reduce Motion is enabled.</summary>
    public static bool IsReduceMotionEnabled => s_reduceMotion;

    /// <summary>Primary accent color hex from the active plugin theme, if any.</summary>
    public static string? CurrentAccentHex => ActiveComposed?.Colors.GetValueOrDefault("Accent") ?? ActiveComposed?.Accent;

    /// <summary>Updates runtime window glass telemetry from <c>MainWindow</c> and notifies overlays on change.</summary>
    public static void UpdateWindowGlassRuntime(bool nativeBackdropActive, bool windowActive, bool reduceTransparency, bool reduceMotion)
    {
        if (s_isNativeGlassBackdropActive == nativeBackdropActive
            && s_isWindowActive == windowActive
            && s_reduceTransparency == reduceTransparency
            && s_reduceMotion == reduceMotion)
        {
            return;
        }
        s_isNativeGlassBackdropActive = nativeBackdropActive;
        s_isWindowActive = windowActive;
        s_reduceTransparency = reduceTransparency;
        s_reduceMotion = reduceMotion;
        // Skip resource walks and global overlay invalidation when no plugin theme is active.
        if (ActiveComposed is null) return;
        WorkbenchThemeResources.Apply(Application.Current, ActiveComposed);
        ActiveEffectsChanged?.Invoke(null, EventArgs.Empty);
    }

    private readonly IPluginCatalog _catalog;
    private readonly IPluginStateStore _state;
    private readonly ConcurrentDictionary<string, PluginThemeOption> _registered = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ThemeDefinition> _overrides = new(StringComparer.Ordinal);
    private bool _applyQueued;
    private bool _disposed;
    private readonly ArcThemeManager _appearanceManager;
    private readonly List<string> _mascotWarnings = [];

    public PluginThemes(IPluginCatalog catalog, IPluginStateStore state)
    {
        _catalog = catalog;
        _state = state;
        _catalog.Changed += OnContributionsChanged;
        _state.Changed += OnContributionsChanged;
        _appearanceManager = ArcTheme.Manager;
        _appearanceManager.StateChanged += OnAppearanceChanged;
    }

    private void OnAppearanceChanged(object? sender, ArcThemeChangedEventArgs e) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            SyncCornerScale();
            WorkbenchThemeResources.Apply(Application.Current, ActiveComposed);
            ActiveEffectsChanged?.Invoke(null, EventArgs.Empty);
        });

    private void OnContributionsChanged(object? sender, EventArgs e) => QueueApply();

    /// <summary>Release this host's subscriptions and discard its queued theme work.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _catalog.Changed -= OnContributionsChanged;
        _state.Changed -= OnContributionsChanged;
        _appearanceManager.StateChanged -= OnAppearanceChanged;
        s_lightTheme = null;
        s_darkTheme = null;
        s_appliedCornerScale = null;
    }

    /// <summary>Why the last theme was refused or partly applied; null when it applied cleanly.</summary>
    public string? Problem { get; private set; }

    public event EventHandler? Changed;

    public IReadOnlyList<PluginThemeOption> Available
    {
        get
        {
            var list = new List<PluginThemeOption>();
            foreach (var package in _catalog.Packages.Where(p => p.Status == PluginStatus.Enabled && p.Manifest is not null))
            {
                foreach (var theme in package.Manifest!.Contributes.Themes)
                {
                    var path = Path.Combine(package.Directory, theme.Path);
                    list.Add(new PluginThemeOption($"{package.Id}/{theme.Id}", package.Id,
                        theme.Localized.Pick(PluginText.Language, "label") ?? theme.Label, theme.Appearance,
                        () => LoadPackageTheme(path, package.Directory)));
                }
            }
            list.AddRange(_registered.Values);
            return list;
        }
    }

    private ThemeDefinition? LoadPackageTheme(string path, string packageDirectory)
    {
        var result = ThemeReader.ReadFile(path);
        foreach (var issue in result.Issues.Where(i => i.Path.StartsWith("$.effects.mascot", StringComparison.Ordinal)))
        {
            _mascotWarnings.Add(issue.Message);
            Logger.TryGet(LogEventLevel.Warning, "Theme")?.Log(null, "{Path}: {Message}", path, issue.Message);
        }
        if (result.Theme?.Effects?.Mascot is { } mascot)
        {
            var asset = ThemeMascotAsset.Resolve(packageDirectory, path, mascot.Lottie, out var warning);
            if (asset is not null)
            {
                Mascots.Add(mascot, asset);
            }
            else
            {
                _mascotWarnings.Add("Mascot ignored: " + warning);
                Logger.TryGet(LogEventLevel.Warning, "Theme")?.Log(null, "Mascot ignored: {Message}", warning);
            }
        }
        return result.Theme;
    }

    public PluginThemeChoice Choice => _state.Current.Themes;

    public void Choose(ThemeAppearance appearance, string? key) => _state.Update(d =>
    {
        if (appearance == ThemeAppearance.Light) d.Themes.Light = key;
        else d.Themes.Dark = key;
    });

    /// <summary>
    /// Chooses an independent terminal palette for <paramref name="appearance"/>.
    /// Pass <c>null</c> to follow the active UI theme, <see cref="BuiltinDefaultTerminalKey"/> to force Octopus's
    /// built-in terminal palette, or a plugin theme key (<c>&lt;plugin&gt;/&lt;theme&gt;</c>).
    /// </summary>
    public void ChooseTerminal(ThemeAppearance appearance, string? key) => _state.Update(d =>
    {
        if (appearance == ThemeAppearance.Light) d.Themes.TerminalLight = key;
        else d.Themes.TerminalDark = key;
    });

    // ---------------------------------------------------------------- run-time themes from plugins

    public void Register(string pluginId, string id, JsonNode? definition, string? label)
    {
        if (ParseDefinition(definition) is not { } theme) return;
        var key = $"{pluginId}/{id}";
        _registered[key] = new PluginThemeOption(key, pluginId, label ?? theme.Name ?? id, theme.Appearance ?? ThemeAppearance.Dark, () => theme);
        QueueApply();
    }

    public void Unregister(string pluginId, string id)
    {
        if (_registered.TryRemove($"{pluginId}/{id}", out _)) QueueApply();
    }

    public void SetOverride(string pluginId, string key, JsonNode? definition)
    {
        if (ParseDefinition(definition) is not { } theme) return;
        _overrides[$"{pluginId}#{key}"] = theme;
        QueueApply();
    }

    public void RemoveOverride(string pluginId, string key)
    {
        if (_overrides.TryRemove($"{pluginId}#{key}", out _)) QueueApply();
    }

    /// <summary>A plugin stopped: its run-time themes and overrides go with it.</summary>
    public void Forget(string pluginId)
    {
        var changed = false;
        foreach (var key in _registered.Keys.Where(k => k.StartsWith(pluginId + "/", StringComparison.Ordinal))) changed |= _registered.TryRemove(key, out _);
        foreach (var key in _overrides.Keys.Where(k => k.StartsWith(pluginId + "#", StringComparison.Ordinal))) changed |= _overrides.TryRemove(key, out _);
        if (changed) QueueApply();
    }

    private static ThemeDefinition? ParseDefinition(JsonNode? definition) =>
        definition is null ? null : ThemeReader.Parse(definition.ToJsonString()).Theme;

    // ---------------------------------------------------------------- applying

    private void QueueApply()
    {
        if (_disposed || _applyQueued) return;
        _applyQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _applyQueued = false;
            Apply();
        });
    }

    /// <summary>Composes and applies the chosen themes now (UI thread).</summary>
    public void Apply()
    {
        if (_disposed) return;
        _mascotWarnings.Clear();
        var available = Available;
        ThemeDefinition? Load(string? key) => key is null ? null : available.FirstOrDefault(o => o.Key == key)?.Load();
        var light = ThemeComposer.Compose(ThemeAppearance.Light, Load(Choice.Light), UserAppearance.FollowTheme, [.. _overrides.Values], BaseColors(false));
        var dark = ThemeComposer.Compose(ThemeAppearance.Dark, Load(Choice.Dark), UserAppearance.FollowTheme, [.. _overrides.Values], BaseColors(true));
        var refused = new[] { light, dark }.Where(c => !c.IsAcceptable).ToList();
        if (refused.Count > 0)
        {
            Problem = string.Join("; ", refused.SelectMany(c => c.Problems.Where(p => p.Blocking))
                .Select(p => PluginText.Get($"{p.Foreground} 与 {p.Background} 的对比度只有 {p.Ratio}:1（至少 {p.Required}:1）", $"{p.Foreground} on {p.Background} is only {p.Ratio}:1 (at least {p.Required}:1)")));
            Changed?.Invoke(this, EventArgs.Empty);
            return;
        }
        var empty = light.Colors.Count == 0 && dark.Colors.Count == 0
            && light.Controls.Count == 0 && dark.Controls.Count == 0
            && string.IsNullOrWhiteSpace(light.UiFont) && string.IsNullOrWhiteSpace(dark.UiFont)
            && string.IsNullOrWhiteSpace(light.MonoFont) && string.IsNullOrWhiteSpace(dark.MonoFont);
        s_lightTheme = light;
        s_darkTheme = dark;
        var desiredCorners = ResolveCornerScale();
        s_appliedCornerScale = desiredCorners;
        try
        {
            ArcTheme.Apply(b =>
            {
                b.RemovePreset(PresetName);
                if (!empty) b.Preset(Preset(light, dark, withControls: true));
                b.Corners(ArcCornerStyle.Scale(desiredCorners));
            });
            Problem = _mascotWarnings.Count == 0 ? null : string.Join("; ", _mascotWarnings);
        }
        catch (ArcThemeException e)
        {
            // A control token Arc does not know: keep the colors, drop the per-control part.
            try
            {
                ArcTheme.Apply(b =>
                {
                    b.RemovePreset(PresetName).Preset(Preset(light, dark, withControls: false));
                    b.Corners(ArcCornerStyle.Scale(desiredCorners));
                });
                Problem = PluginText.Get("主题里有 Arc 不认识的控件设置，已忽略：", "The theme has control settings Arc does not know; they were ignored: ") + e.Message;
            }
            catch (ArcThemeException inner)
            {
                ArcTheme.Apply(b =>
                {
                    b.RemovePreset(PresetName);
                    b.Corners(ArcCornerStyle.Scale(desiredCorners));
                });
                Problem = inner.Message;
            }
        }
        var (lightTermPalette, lightTermOpacity, lightTermSelection) = ResolveTerminalOverride(
            Choice.TerminalLight, light, dark: false, available);
        var (darkTermPalette, darkTermOpacity, darkTermSelection) = ResolveTerminalOverride(
            Choice.TerminalDark, dark, dark: true, available);
        TerminalPalettes.SetCustomOverrides(
            lightTermPalette,
            darkTermPalette,
            lightTermOpacity,
            darkTermOpacity,
            lightTermSelection,
            darkTermSelection);
        WorkbenchThemeResources.Apply(Application.Current, ActiveComposed);
        ActiveEffectsChanged?.Invoke(null, EventArgs.Empty);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private (TKCode.Terminal.Core.TerminalPalette? Palette, double Opacity, Avalonia.Media.Color? Selection) ResolveTerminalOverride(
        string? terminalChoiceKey,
        ComposedTheme uiTheme,
        bool dark,
        IReadOnlyList<PluginThemeOption> available)
    {
        if (string.Equals(terminalChoiceKey, BuiltinDefaultTerminalKey, StringComparison.Ordinal))
        {
            return (null, 1.0, null);
        }

        if (!string.IsNullOrWhiteSpace(terminalChoiceKey)
            && available.FirstOrDefault(o => string.Equals(o.Key, terminalChoiceKey, StringComparison.Ordinal)) is { } opt
            && opt.Load() is { } def)
        {
            var termAppearance = def.Appearance ?? opt.Appearance;
            var termDark = termAppearance == ThemeAppearance.Dark;
            var composed = ThemeComposer.Compose(termAppearance, def, UserAppearance.FollowTheme, [.. _overrides.Values], BaseColors(termDark));
            if (composed.IsAcceptable)
            {
                var opacity = s_reduceTransparency ? 1.0 : (composed.Effects?.Glass?.TerminalOpacity ?? 1.0);
                return (BuildTerminalPalette(composed, termDark), opacity, BuildSelectionColor(composed));
            }
        }

        var fallbackOpacity = s_reduceTransparency ? 1.0 : (uiTheme.Effects?.Glass?.TerminalOpacity ?? 1.0);
        return (BuildTerminalPalette(uiTheme, dark), fallbackOpacity, BuildSelectionColor(uiTheme));
    }

    private static Avalonia.Media.Color? BuildSelectionColor(ComposedTheme theme)
    {
        var raw = theme.Terminal?.Selection;
        if (!ThemeColor.TryParse(raw, out var c)) return null;
        return Avalonia.Media.Color.FromArgb(c.A, c.R, c.G, c.B);
    }

    private static double ResolveCornerScale() =>
        ActiveComposed?.ExplicitCorners ?? ThemeService.CurrentMetrics.CornerScale;

    private static void SyncCornerScale()
    {
        var desired = ResolveCornerScale();
        if (s_appliedCornerScale is { } current && Math.Abs(current - desired) < 0.001) return;
        s_appliedCornerScale = desired;
        ArcTheme.Apply(b => b.Corners(ArcCornerStyle.Scale(desired)));
    }

    private static TKCode.Terminal.Core.TerminalPalette? BuildTerminalPalette(ComposedTheme theme, bool dark)
    {
        var t = theme.Terminal;
        if (t is null) return null;
        int? ParseRgb(string? hex) => ThemeColor.TryParse(hex, out var c) ? (c.R << 16) | (c.G << 8) | c.B : null;
        IReadOnlyList<int>? ansi = null;
        if (t.Ansi is { Count: 16 })
        {
            var list = new int[16];
            var ok = true;
            for (var i = 0; i < 16; i++)
            {
                if (ParseRgb(t.Ansi[i]) is { } rgb)
                {
                    list[i] = rgb;
                }
                else
                {
                    ok = false;
                    break;
                }
            }
            if (ok) ansi = list;
        }
        var fg = ParseRgb(t.Foreground);
        var bg = ParseRgb(t.Background) ?? ParseRgb(theme.Colors.GetValueOrDefault("Surface"));
        var cur = ParseRgb(t.Cursor);
        if (fg is null && bg is null && cur is null && ansi is null) return null;
        return TerminalPalettes.BuildCustom(dark, fg, bg, cur, ansi);
    }

    private static ArcThemePreset Preset(ComposedTheme light, ComposedTheme dark, bool withControls) =>
        ArcThemePreset.Create(PresetName, p =>
        {
            p.ForLight(l => Fill(l, light, withControls));
            p.ForDark(d => Fill(d, dark, withControls));
        }, slot: PresetName); // its own slot: RemovePreset goes by slot

    private static void Fill(ArcThemePresetBuilder builder, ComposedTheme theme, bool withControls)
    {
        foreach (var (name, value) in theme.Colors)
        {
            // Only names Arc has: the reader already warned about the others.
            if (Enum.TryParse<ArcDesignTokenKind>(name, ignoreCase: false, out _)) builder.Token(name, ToAvaloniaColorValue(value));
        }
        if (!string.IsNullOrWhiteSpace(theme.UiFont))
        {
            builder.Token(nameof(ArcDesignTokenKind.BodyFontFamily), theme.UiFont);
            builder.Token(nameof(ArcDesignTokenKind.DisplayFontFamily), theme.UiFont);
        }
        if (!string.IsNullOrWhiteSpace(theme.MonoFont))
        {
            builder.Token(nameof(ArcDesignTokenKind.MonoFontFamily), theme.MonoFont);
        }
        if (!withControls) return;
        foreach (var (control, tokens) in theme.Controls)
        {
            foreach (var (name, value) in tokens) builder.Token(control, name, ToAvaloniaColorValue(value));
        }
    }

    private static string ToAvaloniaColorValue(string value) =>
        ThemeColor.TryParse(value, out var tc) ? tc.ToAvaloniaHex() : value;

    private static string Hex(Avalonia.Media.Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    /// <summary>Arc's colors for an appearance as they are now, for the contrast check of unset tokens.</summary>
    private static IReadOnlyDictionary<string, string>? BaseColors(bool dark)
    {
        if (Application.Current is not { } app || ArcTheme.Manager.IsDark != dark) return null;
        var colors = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var kind in new[] { ArcDesignTokenKind.Foreground, ArcDesignTokenKind.Background, ArcDesignTokenKind.Surface, ArcDesignTokenKind.TextSecondary, ArcDesignTokenKind.Accent, ArcDesignTokenKind.AccentForeground })
        {
            if (!app.TryGetResource(ArcDesignTokens.Key(kind), app.ActualThemeVariant, out var value)) continue;
            // #RRGGBB: Avalonia writes #AARRGGBB, which a theme file would read as #RRGGBBAA.
            if (value is Avalonia.Media.ISolidColorBrush brush) colors[kind.ToString()] = Hex(brush.Color);
            else if (value is Avalonia.Media.Color color) colors[kind.ToString()] = Hex(color);
        }
        return colors;
    }
}
