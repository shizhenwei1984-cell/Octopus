using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Logging;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.Plugins;
using Octopus.Core.Plugins;
using Octopus.Plugins.Themes;
using SkiaSharp;
using SkiaSharp.Skottie;

namespace Octopus.App.Appearance;

/// <summary>A non-interactive, package-local Lottie perched on the composer's upper edge.</summary>
public sealed class ThemeMascotOverlay : Control
{
    public static readonly StyledProperty<bool> IsAgentWorkingProperty =
        AvaloniaProperty.Register<ThemeMascotOverlay, bool>(nameof(IsAgentWorking));

    private readonly List<Visual> _ancestors = [];
    private DispatcherTimer? _timer;
    private Window? _window;
    private bool _attached;
    private MascotEffect? _effect;
    private ThemeMascotAsset? _cacheKey;
    private AnimationHandle? _animation;
    private double _seconds;
    private double _speed;
    private double _fromSpeed;
    private double _targetSpeed;
    private double _transitionSeconds = 0.3;
    private long _lastTick;

    public ThemeMascotOverlay()
    {
        IsHitTestVisible = false;
        ClipToBounds = false;
    }

    public bool IsAgentWorking
    {
        get => GetValue(IsAgentWorkingProperty);
        set => SetValue(IsAgentWorkingProperty, value);
    }

    internal bool IsTimerRunning => _timer?.IsEnabled == true;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        PluginThemes.ActiveEffectsChanged += OnEffectsChanged;
        _window = TopLevel.GetTopLevel(this) as Window;
        _window?.PropertyChanged += OnWindowChanged;
        Reload();
    }

    private void AttachAncestorsIfNeeded()
    {
        if (_ancestors.Count > 0 || !_attached || _effect is null) return;
        foreach (var ancestor in this.GetVisualAncestors())
        {
            _ancestors.Add(ancestor);
            ancestor.PropertyChanged += OnAncestorChanged;
        }
    }

    private void DetachAncestors()
    {
        if (_ancestors.Count == 0) return;
        foreach (var ancestor in _ancestors) ancestor.PropertyChanged -= OnAncestorChanged;
        _ancestors.Clear();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        PluginThemes.ActiveEffectsChanged -= OnEffectsChanged;
        DetachAncestors();
        _window?.PropertyChanged -= OnWindowChanged;
        _window = null;
        StopTimer();
        ReleaseAnimation();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsAgentWorkingProperty)
        {
            _fromSpeed = _speed;
            _targetSpeed = IsAgentWorking ? _effect?.WorkingSpeed ?? 0 : _effect?.IdleSpeed ?? 0;
            _transitionSeconds = 0;
            UpdateTimer();
        }
        else if (change.Property == IsVisibleProperty)
        {
            UpdateTimer();
        }
    }

    private void OnAncestorChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        // Effective visibility propagates after a parent's visibility notification.
        if (e.Property == IsVisibleProperty) Dispatcher.UIThread.Post(UpdateTimer, DispatcherPriority.Render);
    }

    private void OnWindowChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.IsActiveProperty || e.Property == Window.WindowStateProperty) UpdateTimer();
    }

    private void OnEffectsChanged(object? sender, EventArgs e)
    {
        // Also raised on every window focus change and reduced-motion switch. The same theme keeps its animation loaded
        // and playing where it is: reloading would parse the Lottie file again on the UI thread and restart it.
        if (ReferenceEquals(PluginThemes.CurrentEffects?.Mascot, _effect))
        {
            UpdateTimer();
            InvalidateVisual();
            return;
        }
        // A theme/appearance switch releases the old cache, even if it names the same file.
        ReleaseAnimation();
        Reload();
    }

    private void Reload()
    {
        _effect = PluginThemes.CurrentEffects?.Mascot;
        var asset = PluginThemes.CurrentMascotAsset;
        if (_attached && _effect is not null && asset is not null)
        {
            AttachAncestorsIfNeeded();
            try
            {
                var file = new FileInfo(asset.Path);
                var key = asset with { LastWriteTimeUtc = file.LastWriteTimeUtc };
                if (_cacheKey != key)
                {
                    ReleaseAnimation();
                    if (!file.Exists || file.Length > ThemeMascotAsset.MaxBytes) throw new IOException("invalid mascot file size");
                    // No resource provider or font manager: external images/fonts are never loaded.
                    using var builder = Animation.CreateBuilder();
                    using var stream = File.OpenRead(asset.Path);
                    var animation = builder.Build(stream) ?? throw new IOException("invalid Lottie animation");
                    _animation = new AnimationHandle(animation);
                    _cacheKey = key;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
                or DllNotFoundException or EntryPointNotFoundException or TypeInitializationException)
            {
                Logger.TryGet(LogEventLevel.Warning, "Theme")?.Log(this, "Mascot ignored: {Message}", e.Message);
                ReleaseAnimation();
            }
        }
        else
        {
            DetachAncestors();
            ReleaseAnimation();
        }

        _seconds = 0;
        _speed = _targetSpeed = IsAgentWorking ? _effect?.WorkingSpeed ?? 0 : _effect?.IdleSpeed ?? 0;
        _transitionSeconds = 0.3;
        UpdateTimer();
        InvalidateVisual();
    }

    private void ReleaseAnimation()
    {
        _animation?.Release();
        _animation = null;
        _cacheKey = null;
    }

    private void UpdateTimer()
    {
        if (!_attached || !IsEffectivelyVisible || _window?.WindowState == WindowState.Minimized || PluginThemes.IsReduceMotionEnabled || _animation is null || _effect is not { Opacity: > 0 }
            || (_speed == 0 && _targetSpeed == 0))
        {
            StopTimer();
            return;
        }
        var interval = TimeSpan.FromMilliseconds(_window?.IsActive == false ? 67 : 33);
        if (_timer is null)
        {
            _lastTick = Stopwatch.GetTimestamp();
            _timer = new DispatcherTimer(interval, DispatcherPriority.Render, OnTick);
            _timer.Start();
        }
        else
        {
            _timer.Interval = interval;
        }
    }

    private void StopTimer()
    {
        if (_timer is null) return;
        _timer.Stop();
        _timer.Tick -= OnTick;
        _timer = null;
    }

    private void OnTick(object? sender, EventArgs e)
    {
        UpdateTimer();
        if (_timer is null) return;
        var now = Stopwatch.GetTimestamp();
        var dt = Math.Min(Stopwatch.GetElapsedTime(_lastTick, now).TotalSeconds, 0.15);
        _lastTick = now;
        _transitionSeconds = Math.Min(0.3, _transitionSeconds + dt);
        var t = _transitionSeconds / 0.3;
        // Smoothstep gives a continuous speed and a soft start/end over 300 ms.
        _speed = _fromSpeed + (_targetSpeed - _fromSpeed) * t * t * (3 - 2 * t);
        if (_speed == 0) _seconds = 0;
        else _seconds = (_seconds + dt * _speed) % Math.Max(_animation!.Duration, 0.001);
        InvalidateVisual();
        UpdateTimer();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_animation is null || _effect is not { Opacity: > 0 } effect) return;
        var x = effect.Placement == "composer-top-left" ? 16 : Bounds.Width - effect.Size - 16;
        var rect = new Rect(x, -effect.Size * 0.6, effect.Size, effect.Size);
        context.Custom(new MascotDrawOperation(rect, _animation, PluginThemes.IsReduceMotionEnabled ? 0 : _seconds, effect));
    }

    /// <summary>Draw operations outlive the UI frame. Hold a reference until the compositor retires each one.</summary>
    private sealed class AnimationHandle(Animation animation)
    {
        private int _references = 1;
        internal double Duration { get; } = animation.Duration.TotalSeconds;
        internal object Gate { get; } = new();
        internal Animation Animation { get; } = animation;
        internal void AddReference() => Interlocked.Increment(ref _references);
        internal void Release()
        {
            if (Interlocked.Decrement(ref _references) == 0) Animation.Dispose();
        }
    }

    private sealed class MascotDrawOperation : ICustomDrawOperation
    {
        private readonly AnimationHandle _handle;
        private readonly double _seconds;
        private readonly MascotEffect _effect;
        private bool _disposed;

        internal MascotDrawOperation(Rect bounds, AnimationHandle handle, double seconds, MascotEffect effect)
        {
            Bounds = bounds;
            _handle = handle;
            _seconds = seconds;
            _effect = effect;
            handle.AddReference();
        }

        public Rect Bounds { get; }
        public bool HitTest(Point p) => false;
        public bool Equals(ICustomDrawOperation? other) => false;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _handle.Release();
        }

        public void Render(ImmediateDrawingContext context)
        {
            var feature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (feature is null) return;
            using var lease = feature.Lease();
            var canvas = lease.SkCanvas;
            var rect = new SKRect((float)Bounds.X, (float)Bounds.Y, (float)Bounds.Right, (float)Bounds.Bottom);
            var effectiveOpacity = _effect.Opacity * lease.CurrentOpacity;
            var hasTint = ThemeColor.TryParse(_effect.Tint, out var tint);
            var needsLayer = hasTint || effectiveOpacity < 0.995;
            if (!needsLayer)
            {
                canvas.Save();
                try
                {
                    canvas.ClipRect(rect);
                    lock (_handle.Gate)
                    {
                        _handle.Animation.SeekFrameTime(_seconds);
                        _handle.Animation.Render(canvas, rect);
                    }
                }
                finally { canvas.Restore(); }
                return;
            }
            using var paint = new SKPaint { Color = SKColors.White.WithAlpha((byte)Math.Round(255 * effectiveOpacity)) };
            if (hasTint)
                paint.ColorFilter = SKColorFilter.CreateBlendMode(new SKColor(tint.R, tint.G, tint.B, tint.A), SKBlendMode.SrcIn);
            canvas.SaveLayer(rect, paint);
            try
            {
                lock (_handle.Gate)
                {
                    _handle.Animation.SeekFrameTime(_seconds);
                    _handle.Animation.Render(canvas, rect);
                }
            }
            finally { canvas.Restore(); }
            paint.ColorFilter?.Dispose();
        }
    }
}
