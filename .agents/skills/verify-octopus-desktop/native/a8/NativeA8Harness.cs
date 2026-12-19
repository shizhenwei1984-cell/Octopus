using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.Agents.Accounts;
using Octopus.Agents.Signals;
using Octopus.App.AgentGui;
using Octopus.App.Appearance;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Settings;
using Octopus.Platform;
using Octopus.Storage;
using Octopus.Terminal;
using TKCode.Arc;
using TKCode.Arc.Localization;

namespace Octopus.App.Tests;

internal static class NativeA8Harness
{
    private const ushort MacKeyCodeW = 13;
    private const double TargetWidth = 1200;
    private const double TargetHeight = 800;

    [STAThread]
    public static int Main(string[] args)
    {
        var launchStartSec = NativeMac.HostTimeSec();
        var opts = ParseArgs(args);
        var mode = opts.GetValueOrDefault("mode", "a8");
        var dataRoot = Environment.GetEnvironmentVariable("OCTOPUS_DATA_DIR");
        if (string.IsNullOrWhiteSpace(dataRoot))
        {
            dataRoot = Directory.CreateTempSubdirectory("octopus-style-a8-").FullName;
            Environment.SetEnvironmentVariable("OCTOPUS_DATA_DIR", dataRoot);
        }
        Directory.CreateDirectory(dataRoot);

        ConfigureIsolatedServices(dataRoot);
        Octopus.App.Program.BuildAvaloniaApp().SetupWithoutStarting();

        var theme = AppHost.Get<ThemeService>();
        ArcLanguage.Set(Octopus.App.Localization.AppLanguages.Initial);
        ArcTheme.Apply(theme.ApplyStartupTheme);

        var exitCode = 0;
        using var cts = new CancellationTokenSource();

        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                exitCode = mode switch
                {
                    "a8" => await RunA8Async(opts, launchStartSec),
                    _ => throw new ArgumentException($"Unknown mode: {mode}"),
                };
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[NativeA8Harness] FATAL: {ex}");
                exitCode = 2;
            }
            finally
            {
                NativeMac.StopCapture();
                try
                {
                    var registry = AppHost.Get<ITabContentRegistry>();
                    await registry.ReleaseAllAsync();
                }
                catch
                {
                    // Ignore teardown errors during exit.
                }
                AppHost.Reset();
                cts.Cancel();
            }
        }, DispatcherPriority.Background);

        Dispatcher.UIThread.MainLoop(cts.Token);
        return exitCode;
    }

    private sealed record MetalInfo(string DeviceName, bool IsLowPower, bool IsHeadless, bool HardwareMetal);

    private static MetalInfo QueryMetalInfo()
    {
        var sb = new StringBuilder(256);
        var ok = NativeMac.GetMetalDeviceInfo(sb, sb.Capacity, out var lowPower, out var headless);
        var name = ok != 0 ? sb.ToString() : "unavailable";
        return new MetalInfo(name, lowPower != 0, headless != 0, ok != 0 && headless == 0);
    }

    private static async Task<(IntPtr Handle, NativeMac.E2EWindowGeometry Geo, string PlatformName, MetalInfo Metal)>
        InitializeNativeWindowAsync(Window window)
    {
        window.Width = TargetWidth;
        window.Height = TargetHeight;
        window.Show();
        var platformName = window.PlatformImpl?.GetType().FullName ?? "unknown";
        await PumpUiAsync(300);

        var handle = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle == IntPtr.Zero || platformName != "Avalonia.Native.WindowImpl")
        {
            throw new InvalidOperationException($"Expected Avalonia.Native.WindowImpl, got {platformName}");
        }
        if (NativeMac.ActivateWindow(handle, out var geo) == 0)
        {
            throw new InvalidOperationException("NativeMac.ActivateWindow failed.");
        }
        await PumpUiAsync(300);

        var errBuf = new StringBuilder(512);
        if (NativeMac.StartCapture(geo.WindowId, 1.0, 120, errBuf, errBuf.Capacity) == 0)
        {
            throw new InvalidOperationException($"SCStream start failed: {errBuf}");
        }
        await WaitForCaptureFramesAsync(minSeq: 3, timeoutMs: 3000);
        return (handle, geo, platformName, QueryMetalInfo());
    }

    private static async Task<int> RunA8Async(Dictionary<string, string> opts, double launchStartSec)
    {
        var fixturesDir = opts["fixtures"];
        var output = opts["output"];
        var side = opts.GetValueOrDefault("side", "unknown");
        var runId = int.Parse(opts.GetValueOrDefault("run", "1"), CultureInfo.InvariantCulture);
        var screenshotDir = opts.GetValueOrDefault("screenshots", "");

        var texts = Enumerable.Range(1, 5).Select(i =>
        {
            using var json = JsonDocument.Parse(File.ReadLines(Path.Combine(fixturesDir, $"stream-{i}.jsonl")).Last());
            return json.RootElement.GetProperty("blocks")[0].GetProperty("text").GetString() ?? "";
        }).ToArray();

        var workRoot = Directory.CreateTempSubdirectory("octopus-a8-proj-");
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        var projects = AppHost.Get<IProjectService>();
        var window = new MainWindow();
        var models = new List<AgentGuiTabViewModel>();
        var sessions = new List<FakeAcpSession>();
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            var (handle, geo, platformName, metal) = await InitializeNativeWindowAsync(window);
            var project = projects.AddProject(workRoot.FullName, "typing-a8");
            TextBox? input = null;

            for (var index = 0; index < texts.Length; index++)
            {
                factory.ConfigureNext = session => session.PromptHandler = async (s, _, _, ct) =>
                {
                    sessions.Add(s);
                    await finish.Task.WaitAsync(ct);
                    return new AcpPromptResult { StopReason = "end_turn" };
                };
                var item = AppHost.Get<IItemOpener>().OpenAgent("claude", new AgentLaunchOptions { Surface = AgentSurface.Gui })
                    ?? throw new InvalidOperationException("OpenAgent returned null.");
                var view = (AgentGuiTabView)AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item);
                var model = (AgentGuiTabViewModel)view.DataContext!;
                models.Add(model);
                if (!await WaitUntilAsync(() => model.State == AgentGuiState.Ready, 10000))
                {
                    throw new InvalidOperationException($"Stream tab {index} did not become Ready.");
                }
                model.InputText = "Explain pagination";
                _ = model.SendPromptAsync();
                if (!await WaitUntilAsync(() => sessions.Count == models.Count, 10000))
                {
                    throw new InvalidOperationException($"Stream session {index} did not start prompt.");
                }
                input = view.FindControl<TextBox>("ComposerInput");
            }

            if (input is null) throw new InvalidOperationException("No ComposerInput on active tab.");
            await PumpUiAsync(250);

            var inputCenter = input.TranslatePoint(new Point(Math.Min(40, input.Bounds.Width / 2), input.Bounds.Height / 2), window)
                ?? throw new InvalidOperationException("Could not translate ComposerInput center.");
            NativeMac.SendMouseClick(handle, inputCenter.X, inputCenter.Y, out _);
            if (!await WaitUntilAsync(() => input.IsFocused, 3000))
            {
                throw new InvalidOperationException("ComposerInput did not gain focus after native click.");
            }

            // Subscribe focus/deactivation listeners BEFORE pre-probe pause so any external deactivation is captured faithfully.
            var focusEvents = new List<string>();
            var tFocusOrigin = NativeMac.HostTimeSec();
            var tStart = 0d;
            window.Deactivated += (_, _) =>
            {
                var rel = tStart > 0 ? (NativeMac.HostTimeSec() - tStart) * 1000.0 : -((NativeMac.HostTimeSec() - tFocusOrigin) * 1000.0);
                focusEvents.Add($"window_deactivated@{rel:F1}ms");
            };
            input.LostFocus += (_, _) =>
            {
                var rel = tStart > 0 ? (NativeMac.HostTimeSec() - tStart) * 1000.0 : -((NativeMac.HostTimeSec() - tFocusOrigin) * 1000.0);
                var cur = TopLevel.GetTopLevel(window)?.FocusManager?.GetFocusedElement();
                focusEvents.Add($"input_lost_focus@{rel:F1}ms(winActive={window.IsActive},newFocus={cur?.GetType().Name ?? "null"})");
            };

            await PumpUiAsync(200);

            var presenter = input.GetVisualDescendants().OfType<TextPresenter>().Single(p => p.Name == "PART_TextPresenter");
            var composerRoi = ToCaptureRect(input, window, geo, 1.0, pad: 4);

            if (!string.IsNullOrEmpty(screenshotDir))
            {
                Directory.CreateDirectory(screenshotDir);
                NativeMac.SavePng(Path.Combine(screenshotDir, $"a8-{side}-r{runId}-01-before-typing.png"));
            }

            var actions = 0;
            var suggestions = 0;
            models[^1].SendPromptCommand.CanExecuteChanged += (_, _) => actions++;
            models[^1].PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(AgentGuiTabViewModel.ShowPromptSuggestion)) suggestions++;
            };

            const int totalProbes = 60;
            const int ticksPerProbe = 5;
            const int totalStreamTicks = totalProbes * ticksPerProbe; // 300 ticks * 16 chars = 4800 chars/stream
            const int chunkLen = 16;

            tStart = NativeMac.HostTimeSec();
            var launchElapsedMs = (tStart - launchStartSec) * 1000.0;
            var preProbeWindowActive = window.IsActive;
            var preProbeInputFocused = input.IsFocused;
            var streamTicksEmitted = 0;

            var emitterTask = Task.Run(() =>
            {
                var pos = 0;
                for (var tick = 0; tick < totalStreamTicks; tick++)
                {
                    var target = tStart + tick * 0.050;
                    while (NativeMac.HostTimeSec() < target)
                    {
                        var remMs = (target - NativeMac.HostTimeSec()) * 1000.0;
                        if (remMs > 2.0) Thread.Sleep(1);
                        else Thread.SpinWait(50);
                    }
                    for (var i = 0; i < sessions.Count; i++)
                    {
                        sessions[i].Emit(new AcpTextDeltaEvent("assistant", texts[i].Substring(pos, chunkLen), "stream"));
                    }
                    pos += chunkLen;
                    Interlocked.Increment(ref streamTicksEmitted);
                }
            });

            var samples = new List<object>();
            var pixelPtsDelays = new List<double>();
            var pixelCbDelays = new List<double>();
            var dispatchDelays = new List<double>();
            var missed = 0;
            var errors = 0;
            var errorMessages = new List<string>();

            for (var probe = 0; probe < totalProbes; probe++)
            {
                var scheduled = tStart + (probe + 1) * 0.250;
                while (NativeMac.HostTimeSec() < scheduled)
                {
                    var remMs = (scheduled - NativeMac.HostTimeSec()) * 1000.0;
                    if (remMs > 3.0) await Task.Delay(1);
                    else await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Input);
                }

                if (!input.IsFocused)
                {
                    errors++;
                    errorMessages.Add($"probe{probe}:lost_focus");
                }

                var expectedLen = probe + 1;
                var actionBefore = actions;
                var suggestionBefore = suggestions;
                var textChangedAt = 0d;

                void OnProp(object? s, AvaloniaPropertyChangedEventArgs e)
                {
                    if (e.Property == TextBox.TextProperty && input.Text?.Length == expectedLen && textChangedAt == 0d)
                    {
                        textChangedAt = NativeMac.HostTimeSec();
                    }
                }

                input.PropertyChanged += OnProp;
                var tArm = NativeMac.HostTimeSec();
                NativeMac.ArmWatch(composerRoi.X, composerRoi.Y, composerRoi.W, composerRoi.H, tArm, 10, 6);
                NativeMac.SendKeyChar(handle, MacKeyCodeW, "w", out var tSend);
                var tRet = NativeMac.HostTimeSec();

                if (textChangedAt == 0d && input.Text?.Length == expectedLen)
                {
                    textChangedAt = tRet;
                }
                NativeMac.SetWatchMinPts(textChangedAt > 0d ? textChangedAt : tSend);

                var textOk = input.Text == new string('w', expectedLen);
                if (!textOk)
                {
                    textOk = await WaitUntilAsync(() => input.Text == new string('w', expectedLen), 200);
                    if (textOk && textChangedAt == 0d)
                    {
                        textChangedAt = NativeMac.HostTimeSec();
                        NativeMac.SetWatchMinPts(textChangedAt);
                    }
                }

                var watchRes = await WaitForWatchAsync(220);
                input.PropertyChanged -= OnProp;

                var notifications = (actions - actionBefore) + (suggestions - suggestionBefore);
                var dispatchMs = (tRet - tSend) * 1000.0;
                var textChangedMs = textChangedAt > 0d ? (textChangedAt - tSend) * 1000.0 : -1.0;
                var pixelOk = watchRes.Triggered != 0;
                var pixelPtsMs = pixelOk ? (watchRes.TriggerPtsSec - tSend) * 1000.0 : -1.0;
                var pixelCbMs = pixelOk ? (watchRes.TriggerCbSec - tSend) * 1000.0 : -1.0;

                if (!textOk)
                {
                    errors++;
                    errorMessages.Add($"probe{probe}:text_mismatch(len={input.Text?.Length ?? 0},exp={expectedLen})");
                }
                if (!pixelOk)
                {
                    missed++;
                    errorMessages.Add($"probe{probe}:pixel_watch_timeout");
                }
                else
                {
                    pixelPtsDelays.Add(pixelPtsMs);
                    pixelCbDelays.Add(pixelCbMs);
                }
                dispatchDelays.Add(dispatchMs);

                var presenterVisible = presenter.IsEffectivelyVisible && presenter.Bounds.Height > 0;
                if (!presenterVisible)
                {
                    errors++;
                    errorMessages.Add($"probe{probe}:presenter_not_visible");
                }

                samples.Add(new
                {
                    probe,
                    atMs = (tSend - tStart) * 1000.0,
                    dispatchMs,
                    textChangedMs,
                    pixelPtsMs,
                    pixelCbMs,
                    changedPixels = watchRes.ChangedPixels,
                    notifications,
                    textOk,
                    pixelOk,
                    presenterVisible,
                    streamTicksSoFar = Volatile.Read(ref streamTicksEmitted),
                });
            }

            await emitterTask;
            var expectedStreamChars = totalStreamTicks * chunkLen;
            var allStreamsArrived = await WaitUntilAsync(() => models.All(m => ReceivedText(m).Length == expectedStreamChars), 10000);
            await PumpUiAsync(250);

            var streamChecks = new List<object>();
            for (var i = 0; i < models.Count; i++)
            {
                var received = ReceivedText(models[i]);
                var exactMatch = received == texts[i][..expectedStreamChars];
                var working = models[i].State == AgentGuiState.Working;
                if (!exactMatch || !working)
                {
                    errors++;
                    errorMessages.Add($"stream{i}:match={exactMatch},len={received.Length},state={models[i].State}");
                }
                streamChecks.Add(new { stream = i + 1, receivedLen = received.Length, exactMatch, state = models[i].State.ToString() });
            }

            var finalTextOk = presenter.Text == new string('w', totalProbes) && models[^1].InputText == new string('w', totalProbes);
            if (!finalTextOk)
            {
                errors++;
                errorMessages.Add($"final_text_mismatch(presenter={presenter.Text?.Length ?? 0},vm={models[^1].InputText.Length})");
            }

            if (!string.IsNullOrEmpty(screenshotDir))
            {
                NativeMac.SavePng(Path.Combine(screenshotDir, $"a8-{side}-r{runId}-02-after-typing.png"));
            }

            var result = new
            {
                mode = "a8",
                side,
                runId,
                platformName,
                renderScaling = window.RenderScaling,
                metal,
                geometry = new { geo.WindowId, geo.Scale, geo.WinWidth, geo.WinHeight },
                captureMethod = "ScreenCaptureKit-desktopIndependentWindow-120fps-BGRA",
                launchElapsedMs,
                preProbeWindowActive,
                preProbeInputFocused,
                totalProbes,
                intervalMs = 250,
                streamCadenceMs = 50,
                streamChunkChars = chunkLen,
                streamCount = sessions.Count,
                expectedStreamChars,
                allStreamsArrived,
                finalTextOk,
                totalNotifications = actions + suggestions,
                actionNotifications = actions,
                suggestionNotifications = suggestions,
                missed,
                errors,
                errorMessages,
                focusEvents,
                composerRoi = new { composerRoi.X, composerRoi.Y, composerRoi.W, composerRoi.H },
                pixelPts = Summarize(pixelPtsDelays),
                pixelCb = Summarize(pixelCbDelays),
                dispatch = Summarize(dispatchDelays),
                streamChecks,
                samples,
            };
            File.WriteAllText(output, JsonSerializer.Serialize(result, PrettyJson));
            return (errors == 0 && missed == 0 && finalTextOk && allStreamsArrived) ? 0 : 1;
        }
        finally
        {
            finish.TrySetResult();
            factory.ConfigureNext = null;
            await PumpUiAsync(100);
            window.Content = null;
            window.Close();
            foreach (var m in models) m.Dispose();
            await PumpUiAsync(100);
            SafeDeleteDir(workRoot.FullName);
        }
    }

    private static object Summarize(List<double> values)
    {
        if (values.Count == 0)
        {
            return new { count = 0, min = -1.0, p50 = -1.0, p95 = -1.0, max = -1.0, mean = -1.0 };
        }
        var sorted = values.Order().ToArray();
        var p50 = sorted[(int)Math.Floor((sorted.Length - 1) * 0.50)];
        var p95 = sorted[(int)Math.Ceiling(sorted.Length * 0.95) - 1];
        return new
        {
            count = sorted.Length,
            min = sorted[0],
            p50,
            p95,
            max = sorted[^1],
            mean = sorted.Average(),
        };
    }

    private static string ReceivedText(AgentGuiTabViewModel model) =>
        string.Concat(model.Timeline.OfType<AssistantTurnItem>()
            .SelectMany(t => t.Segments).OfType<MarkdownSegment>().Select(s => s.Block.Text));

    private static (int X, int Y, int W, int H) ToCaptureRect(Control control, Window window, NativeMac.E2EWindowGeometry geo, double captureScale, int pad)
    {
        var origin = control.TranslatePoint(default, window) ?? default;
        var x = (int)Math.Floor((geo.ContentOffsetX + origin.X - pad) * captureScale);
        var y = (int)Math.Floor((geo.ContentOffsetY + origin.Y - pad) * captureScale);
        var w = (int)Math.Ceiling((control.Bounds.Width + pad * 2) * captureScale);
        var h = (int)Math.Ceiling((control.Bounds.Height + pad * 2) * captureScale);
        return (Math.Max(0, x), Math.Max(0, y), Math.Max(1, w), Math.Max(1, h));
    }

    private static async Task PumpUiAsync(int ms)
    {
        var end = NativeMac.HostTimeSec() + ms / 1000.0;
        while (NativeMac.HostTimeSec() < end) await Task.Delay(10);
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> predicate, int timeoutMs)
    {
        var deadline = NativeMac.HostTimeSec() + timeoutMs / 1000.0;
        while (NativeMac.HostTimeSec() < deadline)
        {
            if (predicate()) return true;
            await Task.Delay(2);
        }
        return predicate();
    }

    private static async Task WaitForCaptureFramesAsync(long minSeq, int timeoutMs)
    {
        var deadline = NativeMac.HostTimeSec() + timeoutMs / 1000.0;
        while (NativeMac.HostTimeSec() < deadline)
        {
            if (NativeMac.GetFrameSeq(out _, out _, out _) >= minSeq) return;
            await Task.Delay(10);
        }
        throw new TimeoutException($"SCStream did not produce {minSeq} frames within {timeoutMs} ms.");
    }

    private static async Task<NativeMac.E2EWatchResult> WaitForWatchAsync(int timeoutMs)
    {
        var deadline = NativeMac.HostTimeSec() + timeoutMs / 1000.0;
        NativeMac.E2EWatchResult res = default;
        while (NativeMac.HostTimeSec() < deadline)
        {
            if (NativeMac.PollWatch(out res) != 0) return res;
            await Task.Delay(1);
        }
        NativeMac.PollWatch(out res);
        NativeMac.CancelWatch();
        return res;
    }

    private static void ConfigureIsolatedServices(string dataRoot)
    {
        AppHost.Reset();
        Octopus.App.Plugins.PluginStartup.AutoStart = false;
        AppHost.ConfigureOverrides = services =>
        {
            var paths = new IsolatedAppPaths(dataRoot);
            services.Replace(ServiceDescriptor.Singleton<IProjectStore, RecordingProjectStore>());
            services.AddSingleton(p => (RecordingProjectStore)p.GetRequiredService<IProjectStore>());
            services.Replace(ServiceDescriptor.Singleton<ISettingsStore, InMemorySettingsStore>());
            services.Replace(ServiceDescriptor.Singleton<IAccountStore, InMemoryAccountStore>());
            services.Replace(ServiceDescriptor.Singleton<IBotStore, InMemoryBotStore>());
            services.Replace(ServiceDescriptor.Singleton<IProjectScheduleStore, InMemoryProjectScheduleStore>());
            services.Replace(ServiceDescriptor.Singleton<IAppPaths>(paths));
            services.Replace(ServiceDescriptor.Singleton<IExternalToolPaths>(_ => FixedExternalToolPaths.UnderRoot(paths.Home)));
            services.Replace(ServiceDescriptor.Singleton<ISecretStore, MemorySecretStore>());
            services.Replace(ServiceDescriptor.Singleton<IAgentAccountService>(p => new AgentAccountService(
                p.GetRequiredService<IAccountStore>(),
                p.GetRequiredService<IAppPaths>(),
                p.GetRequiredService<ISecretStore>(),
                p.GetRequiredService<IShellCommandBuilder>(),
                p.GetService<ISignalHub>(),
                paths.Home)));
            services.Replace(ServiceDescriptor.Singleton(new Octopus.Plugins.Security.UserHome(paths.Home)));
            services.Replace(ServiceDescriptor.Singleton(new Octopus.App.Services.Workspaces.WorkspaceRootOptions(paths.Home)));
            services.Replace(ServiceDescriptor.Singleton(new Octopus.App.Bots.BotRootOptions(paths.Home)));
            services.Replace(ServiceDescriptor.Singleton(new Octopus.App.Services.Workspaces.WorkspaceCleanupOptions { AutoStart = false }));
            services.Replace(ServiceDescriptor.Singleton(new Octopus.App.StarPrompt.StarPromptOptions { AutoStart = false }));
            services.Replace(ServiceDescriptor.Singleton(new Octopus.App.CoWorkPrompt.CoWorkPromptOptions { AutoStart = false }));
            services.Replace(ServiceDescriptor.Singleton<ITerminalConnectionFactory, FakeTerminalConnectionFactory>());
            services.AddSingleton(p => (FakeTerminalConnectionFactory)p.GetRequiredService<ITerminalConnectionFactory>());
            services.Replace(ServiceDescriptor.Singleton<IAcpSessionFactory, FakeAcpSessionFactory>());
            services.AddSingleton(p => (FakeAcpSessionFactory)p.GetRequiredService<IAcpSessionFactory>());
            services.Replace(ServiceDescriptor.Singleton(p => new AcpRegistryClient(
                p.GetRequiredService<IAppPaths>(),
                new HttpClient(new OfflineHandler()))));
            services.Replace(ServiceDescriptor.Singleton(p => new AcpAdapterInstaller(
                p.GetRequiredService<IAppPaths>(),
                p.GetRequiredService<AcpRegistryClient>(),
                new HttpClient(new OfflineHandler()))));
            services.Replace(ServiceDescriptor.Singleton(p => new AcpLaunchResolver(
                new OfflineAcpExecutableLocator(
                    p.GetRequiredService<IAppPaths>(),
                    p.GetRequiredService<IAgentCatalog>(),
                    p.GetRequiredService<AcpAdapterInstaller>()),
                new StaticLoginEnvironment(p.GetRequiredService<IAppPaths>().CacheDirectory),
                systemProxy: null,
                adapterInstaller: p.GetRequiredService<AcpAdapterInstaller>(),
                shellCommandBuilder: p.GetService<IShellCommandBuilder>(),
                dialects: p.GetRequiredService<AcpDialectRegistry>())));
            services.Replace(ServiceDescriptor.Singleton<IAgentScanner>(new FakeAgentScanner("claude", "opencode", "codex")));
            services.Replace(ServiceDescriptor.Singleton<IAgentInstaller, FakeAgentInstaller>());
            services.AddSingleton(p => (FakeAgentInstaller)p.GetRequiredService<IAgentInstaller>());
            services.Replace(ServiceDescriptor.Singleton<IModelDiscovery, FakeModelDiscovery>());
            services.AddSingleton(p => (FakeModelDiscovery)p.GetRequiredService<IModelDiscovery>());
            services.Replace(ServiceDescriptor.Singleton<Octopus.Agents.Sessions.IAgentSessionService, FakeAgentSessionService>());
            services.AddSingleton(p => (FakeAgentSessionService)p.GetRequiredService<Octopus.Agents.Sessions.IAgentSessionService>());
            services.Replace(ServiceDescriptor.Singleton<Octopus.App.Files.Lsp.ILanguageServerManager, FakeLanguageServerManager>());
            services.AddSingleton(p => (FakeLanguageServerManager)p.GetRequiredService<Octopus.App.Files.Lsp.ILanguageServerManager>());
            services.Replace(ServiceDescriptor.Singleton<IDialogService, FakeDialogService>());
            services.AddSingleton(p => (FakeDialogService)p.GetRequiredService<IDialogService>());
            services.Replace(ServiceDescriptor.Singleton<IAppIcon, NoAppIcon>());
            services.Replace(ServiceDescriptor.Singleton<IWindowGlass, NoWindowGlass>());
            services.Replace(ServiceDescriptor.Singleton<ISystemNotificationService, NoSystemNotificationService>());
            services.Replace(ServiceDescriptor.Singleton<IAutoStartService, FakeAutoStartService>());
            services.AddSingleton(p => (FakeAutoStartService)p.GetRequiredService<IAutoStartService>());
            services.Replace(ServiceDescriptor.Singleton<ISleepInhibitor, FakeSleepInhibitor>());
            services.AddSingleton(p => (FakeSleepInhibitor)p.GetRequiredService<ISleepInhibitor>());
            services.Replace(ServiceDescriptor.Singleton<IPickerService, FakePickerService>());
            services.AddSingleton(p => (FakePickerService)p.GetRequiredService<IPickerService>());
            services.Replace(ServiceDescriptor.Singleton(p => new Octopus.Plugins.Usage.ModelPriceCatalog(
                p.GetRequiredService<Octopus.Plugins.PluginPaths>(), _ => Task.FromResult<Stream>(new MemoryStream("{}"u8.ToArray())))));
            services.Replace(ServiceDescriptor.Singleton(new Octopus.Updates.UpdateOptions { CurrentVersion = null, IsDevelopment = true }));
        };
    }

    private static Dictionary<string, string> ParseArgs(string[] args)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith("--", StringComparison.Ordinal) && i + 1 < args.Length)
            {
                map[args[i][2..]] = args[i + 1];
                i++;
            }
        }
        return map;
    }

    private static void SafeDeleteDir(string path)
    {
        try { Directory.Delete(path, true); } catch (IOException) { }
    }

    private static readonly JsonSerializerOptions PrettyJson = new() { WriteIndented = true };

    private sealed class IsolatedAppPaths : IAppPaths
    {
        public IsolatedAppPaths(string root)
        {
            DataDirectory = Path.Combine(root, "data");
            CacheDirectory = Path.Combine(root, "cache");
            Home = Path.Combine(root, "home");
            Directory.CreateDirectory(DataDirectory);
            Directory.CreateDirectory(CacheDirectory);
            Directory.CreateDirectory(Home);
        }

        public string DataDirectory { get; }
        public string CacheDirectory { get; }
        public string Home { get; }
    }

    private sealed class OfflineHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException($"External network disabled ({request.RequestUri}).");
    }

    private sealed class OfflineAcpExecutableLocator : IExecutableLocator
    {
        private readonly string _adapterDir;
        private readonly AcpAdapterInstaller _installer;
        private readonly Dictionary<string, (string AgentId, AgentAcpAdapterSpec Adapter)> _catalogAdapters;

        public OfflineAcpExecutableLocator(IAppPaths paths, IAgentCatalog catalog, AcpAdapterInstaller installer)
        {
            _adapterDir = Path.Combine(paths.CacheDirectory, "test-acp-adapters");
            _installer = installer;
            _catalogAdapters = new Dictionary<string, (string, AgentAcpAdapterSpec)>(StringComparer.Ordinal);
            foreach (var definition in catalog.Definitions)
            {
                if (definition.Acp is not { Adapter: { } adapter }
                    || !string.Equals(definition.Acp.Mode, "adapter", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                foreach (var executable in adapter.Executables)
                {
                    if (!string.IsNullOrWhiteSpace(executable))
                    {
                        _catalogAdapters.TryAdd(executable, (definition.Id, adapter));
                    }
                }
            }
        }

        public IReadOnlyList<string> FindAll(string name, string? pathOverride = null)
        {
            if (string.IsNullOrWhiteSpace(name) || !_catalogAdapters.TryGetValue(name, out var entry)) return [];
            if (_installer.FindCachedExecutable(entry.AgentId, entry.Adapter) is not null) return [];
            return [Path.Combine(_adapterDir, name)];
        }
    }

    private sealed class StaticLoginEnvironment(string cacheDirectory) : ILoginEnvironment
    {
        private readonly IReadOnlyDictionary<string, string> _env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PATH"] = Path.Combine(cacheDirectory, "test-acp-adapters"),
        };

        public Task<IReadOnlyDictionary<string, string>> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(_env);
    }

    private static class NativeMac
    {
        private const string Lib = "libnative_mac_e2e.dylib";

        [StructLayout(LayoutKind.Sequential)]
        public struct E2EWindowGeometry
        {
            public uint WindowId;
            public double Scale;
            public double WinWidth;
            public double WinHeight;
            public double ContentOffsetX;
            public double ContentOffsetY;
            public double ContentWidth;
            public double ContentHeight;
            public int ContentFlipped;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct E2EWatchResult
        {
            public int Triggered;
            public double TriggerPtsSec;
            public double TriggerCbSec;
            public int ChangedPixels;
            public double MeanAbsDiff;
            public long FrameSeq;
            public int FramesChecked;
        }

        [DllImport(Lib, EntryPoint = "e2e_host_time_sec")]
        public static extern double HostTimeSec();

        [DllImport(Lib, EntryPoint = "e2e_metal_device_info", CharSet = CharSet.Ansi)]
        public static extern int GetMetalDeviceInfo(StringBuilder nameBuf, int nameBufLen, out int isLowPower, out int isHeadless);

        [DllImport(Lib, EntryPoint = "e2e_activate_window")]
        public static extern int ActivateWindow(IntPtr handle, out E2EWindowGeometry geo);

        [DllImport(Lib, EntryPoint = "e2e_send_mouse_click")]
        public static extern int SendMouseClick(IntPtr handle, double dipX, double dipY, out double sendHostSec);

        [DllImport(Lib, EntryPoint = "e2e_send_key_char", CharSet = CharSet.Ansi)]
        public static extern int SendKeyChar(IntPtr handle, ushort keyCode, string utf8Char, out double sendHostSec);

        [DllImport(Lib, EntryPoint = "e2e_sck_start", CharSet = CharSet.Ansi)]
        public static extern int StartCapture(uint windowId, double captureScale, int targetFps, StringBuilder errBuf, int errBufLen);

        [DllImport(Lib, EntryPoint = "e2e_sck_stop")]
        public static extern void StopCapture();

        [DllImport(Lib, EntryPoint = "e2e_sck_get_frame_seq")]
        public static extern long GetFrameSeq(out int w, out int h, out double pts);

        [DllImport(Lib, EntryPoint = "e2e_sck_arm_watch")]
        public static extern int ArmWatch(int rx, int ry, int rw, int rh, double minPtsSec, int chanThresh, int minChangedPixels);

        [DllImport(Lib, EntryPoint = "e2e_sck_set_watch_min_pts")]
        public static extern void SetWatchMinPts(double minPtsSec);

        [DllImport(Lib, EntryPoint = "e2e_sck_poll_watch")]
        public static extern int PollWatch(out E2EWatchResult result);

        [DllImport(Lib, EntryPoint = "e2e_sck_cancel_watch")]
        public static extern void CancelWatch();

        [DllImport(Lib, EntryPoint = "e2e_sck_save_png", CharSet = CharSet.Ansi)]
        public static extern int SavePng(string path);
    }
}
