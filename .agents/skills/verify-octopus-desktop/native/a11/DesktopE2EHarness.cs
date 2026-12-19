using System.Globalization;
using System.Reflection;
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
using Octopus.App.Sidebar;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Storage;
using Octopus.Terminal;
using StreamMark.Avalonia;
using TKCode.Arc;
using TKCode.Arc.Localization;

namespace Octopus.App.Tests;

public static class DesktopE2EHarness
{
    private const ushort MacKeyCodeW = 13;

    [STAThread]
    public static int Main(string[] args)
    {
        var opts = ParseArgs(args);
        var mode = opts.GetValueOrDefault("mode", "a11");
        var dataRoot = Environment.GetEnvironmentVariable("OCTOPUS_DATA_DIR");
        if (string.IsNullOrWhiteSpace(dataRoot))
        {
            dataRoot = Directory.CreateTempSubdirectory("octopus-desktop-e2e-").FullName;
            Environment.SetEnvironmentVariable("OCTOPUS_DATA_DIR", dataRoot);
        }
        Directory.CreateDirectory(dataRoot);

        ConfigureIsolatedServices(dataRoot);
        Octopus.App.Program.BuildAvaloniaApp().SetupWithoutStarting();

        var theme = AppHost.Get<ThemeService>();
        ArcLanguage.Set(Octopus.App.Localization.AppLanguages.Initial);
        ArcTheme.Apply(theme.ApplyStartupTheme);

        var platformName = "native-pending";
        var exitCode = 0;
        using var cts = new CancellationTokenSource();

        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                exitCode = mode switch
                {
                    "a11" => await RunA11Async(opts, platformName),
                    _ => throw new ArgumentException($"Unknown mode: {mode}"),
                };
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[DesktopE2EHarness] FATAL: {ex}");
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

    private static async Task<int> RunA11Async(Dictionary<string, string> opts, string platformName)
    {
        var fixture = opts["fixture"];
        var output = opts["output"];
        var side = opts.GetValueOrDefault("side", "unknown");
        var runId = int.Parse(opts.GetValueOrDefault("run", "1"), CultureInfo.InvariantCulture);
        var reps = int.Parse(opts.GetValueOrDefault("reps", "5"), CultureInfo.InvariantCulture);
        var screenshotDir = opts.GetValueOrDefault("screenshots", "");

        var messages = File.ReadLines(fixture).Skip(1).Select(line =>
        {
            using var json = JsonDocument.Parse(line);
            return json.RootElement.GetProperty("blocks")[0].GetProperty("text").GetString() ?? "";
        }).ToArray();
        if (messages.Length != 1001 || !messages[^1].StartsWith("LONGTHREAD-END", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Unexpected long-thread fixture: count={messages.Length}");
        }

        var workRoot = Directory.CreateTempSubdirectory("octopus-a11-proj-");
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        var projects = AppHost.Get<IProjectService>();
        var window = new MainWindow { Width = 1600, Height = 1000 };
        var models = new List<AgentGuiTabViewModel>();

        try
        {
            window.Show();
            platformName = window.PlatformImpl?.GetType().FullName ?? "unknown";
            await PumpUiAsync(300);

            var handle = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (handle == IntPtr.Zero) throw new InvalidOperationException("No native window handle.");
            if (NativeMac.ActivateWindow(handle, out var geo) == 0)
            {
                throw new InvalidOperationException("Failed to activate own NSWindow.");
            }
            await PumpUiAsync(300);

            var errBuf = new StringBuilder(512);
            if (NativeMac.StartCapture(geo.WindowId, 1.0, 120, errBuf, errBuf.Capacity) == 0)
            {
                throw new InvalidOperationException($"SCStream start failed: {errBuf}");
            }
            await WaitForCaptureFramesAsync(minSeq: 3, timeoutMs: 3000);

            var project = projects.AddProject(workRoot.FullName, "long-thread");
            var small = await OpenAgentTabAsync(factory, project, models, ["Seeded"]);
            var tLoadStart = NativeMac.HostTimeSec();
            var large = await OpenAgentTabAsync(factory, project, models, messages);
            var initialLoadMs = (NativeMac.HostTimeSec() - tLoadStart) * 1000.0;

            var turn = large.Model.Timeline.OfType<AssistantTurnItem>().Single();
            if (turn.ToolCallCount != 1000 || turn.Segments.Count != 2001)
            {
                throw new InvalidOperationException($"Expected 1000 tools / 2001 segments, got {turn.ToolCallCount} / {turn.Segments.Count}");
            }

            var timeline = large.View.GetVisualDescendants().OfType<AgentTimelineView>().First();
            var scroll = timeline.GetVisualDescendants().OfType<ScrollArea>().First(a => a.Name == "PART_ScrollViewer");
            var timelineRoi = ToCaptureRect(timeline, window, geo, 1.0, pad: 0);
            var markerBandH = Math.Min(220, timelineRoi.H);
            var markerBandRoi = (X: timelineRoi.X, Y: timelineRoi.Y + timelineRoi.H - markerBandH, W: timelineRoi.W, H: markerBandH);

            // Switch to small tab first using real native click
            var smallTarget = FindClickTarget(window, small.ItemId)
                ?? throw new InvalidOperationException("Cannot locate small tab/sidebar target.");
            var largeTarget = FindClickTarget(window, large.ItemId)
                ?? throw new InvalidOperationException("Cannot locate large tab/sidebar target.");

            NativeMac.SendMouseClick(handle, smallTarget.Point.X, smallTarget.Point.Y, out _);
            if (!await WaitUntilAsync(() => CheckMarker(small.View, window, "Seeded"), 5000))
            {
                throw new InvalidOperationException("Failed to activate initial small tab.");
            }
            await PumpUiAsync(250);
            if (!string.IsNullOrEmpty(screenshotDir))
            {
                Directory.CreateDirectory(screenshotDir);
                NativeMac.SavePng(Path.Combine(screenshotDir, $"a11-{side}-r{runId}-01-small.png"));
            }

            var repSamples = new List<object>();
            var allErrors = new List<string>();
            if (!window.IsActive) allErrors.Add("window_inactive");
            window.Deactivated += (_, _) => allErrors.Add("window_deactivated");

            for (var rep = 0; rep < reps; rep++)
            {
                // Re-query click target in case layout shifted
                largeTarget = FindClickTarget(window, large.ItemId)
                    ?? throw new InvalidOperationException("Missing large tab target.");
                var preSwitchSeq = NativeMac.GetFrameSeq(out _, out _, out _);
                var allocBefore = GC.GetTotalAllocatedBytes();

                var tArm = NativeMac.HostTimeSec();
                NativeMac.ArmWatch(markerBandRoi.X, markerBandRoi.Y, markerBandRoi.W, markerBandRoi.H, tArm, 12, 80);
                NativeMac.SendMouseClick(handle, largeTarget.Point.X, largeTarget.Point.Y, out var tClickSend);
                var tClickRet = NativeMac.HostTimeSec();
                NativeMac.SetWatchMinPts(tClickSend);

                var markerOk = CheckMarker(large.View, window, "LONGTHREAD-END")
                    || await WaitUntilAsync(() => CheckMarker(large.View, window, "LONGTHREAD-END"), 15000);
                var tMarkerReady = NativeMac.HostTimeSec();
                var allocAfter = GC.GetTotalAllocatedBytes();

                // Wait for SCStream pixel change in bottom marker band AND first frame at/after tMarkerReady.
                var firstPixelWatch = await WaitForWatchAsync(2000);
                var postReadyPts = await WaitForFrameAfterAsync(tMarkerReady, 1500);
                var postReadyCb = NativeMac.HostTimeSec();

                if (!markerOk) allErrors.Add($"rep{rep}:marker_not_visible_after_switch");

                var realizedMarkdowns = timeline.GetVisualDescendants().OfType<BoundMarkdown>().Count();

                if (rep == 0 && !string.IsNullOrEmpty(screenshotDir))
                {
                    await PumpUiAsync(100);
                    NativeMac.SavePng(Path.Combine(screenshotDir, $"a11-{side}-r{runId}-02-long-opened.png"));
                }

                // 20 wheel steps of 5 lines at 60 Hz cadence (~16.67 ms)
                var scrollCenter = scroll.TranslatePoint(new Point(scroll.Bounds.Width / 2, scroll.Bounds.Height / 2), window)
                    ?? throw new InvalidOperationException("Could not translate scroll center.");
                var bottomY = scroll.Offset.Y;
                var wheelSteps = new List<object>();
                NativeMac.StartMotionLog(timelineRoi.X, timelineRoi.Y, timelineRoi.W, timelineRoi.H, 10);
                var tWheelStart = NativeMac.HostTimeSec();
                var prevSend = tWheelStart;

                for (var step = 0; step < 20; step++)
                {
                    var targetTime = tWheelStart + step * (1.0 / 60.0);
                    while (NativeMac.HostTimeSec() < targetTime)
                    {
                        var remMs = (targetTime - NativeMac.HostTimeSec()) * 1000.0;
                        if (remMs > 2.0)
                        {
                            await Task.Delay(1);
                        }
                        else
                        {
                            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
                        }
                    }

                    var offBefore = scroll.Offset.Y;
                    NativeMac.SendScrollWheel(handle, scrollCenter.X, scrollCenter.Y, 5, out var tStepSend);
                    var tStepRet = NativeMac.HostTimeSec();
                    // Allow one UI layout/render pass between steps without forcing headless frames
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
                    var tStepPostLayout = NativeMac.HostTimeSec();
                    var offAfter = scroll.Offset.Y;

                    wheelSteps.Add(new
                    {
                        step,
                        offsetMs = (tStepSend - tWheelStart) * 1000.0,
                        intervalMs = step == 0 ? 0.0 : (tStepSend - prevSend) * 1000.0,
                        dispatchMs = (tStepRet - tStepSend) * 1000.0,
                        postRenderPassMs = (tStepPostLayout - tStepSend) * 1000.0,
                        offBefore,
                        offAfter,
                        deltaY = offBefore - offAfter,
                    });
                    prevSend = tStepSend;
                }

                var tWheelEnd = NativeMac.HostTimeSec();
                await PumpUiAsync(150);
                var motionBuf = new NativeMac.E2EMotionFrame[2048];
                var motionCount = NativeMac.StopMotionLog(motionBuf, motionBuf.Length);
                var movedUpPx = bottomY - scroll.Offset.Y;
                if (movedUpPx <= 0) allErrors.Add($"rep{rep}:no_scroll_motion");

                var motionFrames = motionBuf.Take(Math.Min(motionCount, motionBuf.Length))
                    .Select(f => new
                    {
                        ptsOffsetMs = (f.PtsSec - tWheelStart) * 1000.0,
                        cbOffsetMs = (f.CbSec - tWheelStart) * 1000.0,
                        f.ChangedPixels,
                        f.MeanAbsDiff,
                        f.FrameSeq,
                    }).ToArray();

                if (rep == 0 && !string.IsNullOrEmpty(screenshotDir))
                {
                    NativeMac.SavePng(Path.Combine(screenshotDir, $"a11-{side}-r{runId}-03-scrolled-up.png"));
                }

                // Return to bottom via native wheel events
                var returnSteps = 0;
                for (var s = 0; s < 80 && scroll.Offset.Y < bottomY - 2.0; s++)
                {
                    NativeMac.SendScrollWheel(handle, scrollCenter.X, scrollCenter.Y, -5, out _);
                    returnSteps++;
                    await Task.Delay(10);
                }
                // Extra downward nudge to ensure bottom pin
                for (var s = 0; s < 5; s++)
                {
                    NativeMac.SendScrollWheel(handle, scrollCenter.X, scrollCenter.Y, -5, out _);
                    await Task.Delay(15);
                }
                await PumpUiAsync(200);
                var returnedMarkerOk = await WaitUntilAsync(() => CheckMarker(large.View, window, "LONGTHREAD-END"), 3000);
                var returnedOffsetY = scroll.Offset.Y;
                var returnedExtentY = scroll.Extent.Height;
                var returnedViewportY = scroll.Viewport.Height;
                var returnedDistFromBottom = Math.Max(0, returnedExtentY - returnedViewportY - returnedOffsetY);
                if (!returnedMarkerOk) allErrors.Add($"rep{rep}:marker_missing_after_return_bottom");

                if (rep == 0 && !string.IsNullOrEmpty(screenshotDir))
                {
                    NativeMac.SavePng(Path.Combine(screenshotDir, $"a11-{side}-r{runId}-04-returned-bottom.png"));
                }

                // Switch back to small tab via real native mouse click
                smallTarget = FindClickTarget(window, small.ItemId)
                    ?? throw new InvalidOperationException("Missing small tab target.");
                NativeMac.ArmWatch(markerBandRoi.X, markerBandRoi.Y, markerBandRoi.W, markerBandRoi.H, NativeMac.HostTimeSec(), 12, 80);
                NativeMac.SendMouseClick(handle, smallTarget.Point.X, smallTarget.Point.Y, out var tBackSend);
                var tBackRet = NativeMac.HostTimeSec();
                NativeMac.SetWatchMinPts(tBackSend);
                var backOk = CheckMarker(small.View, window, "Seeded")
                    || await WaitUntilAsync(() => CheckMarker(small.View, window, "Seeded"), 10000);
                var tBackReady = NativeMac.HostTimeSec();
                var backPostPts = await WaitForFrameAfterAsync(tBackReady, 1500);
                var backWatch = await WaitForWatchAsync(500);
                if (!backOk) allErrors.Add($"rep{rep}:small_marker_missing_after_back");

                await PumpUiAsync(150);

                repSamples.Add(new
                {
                    rep,
                    clickTargetKind = largeTarget.Kind,
                    preSwitchSeq,
                    clickDispatchMs = (tClickRet - tClickSend) * 1000.0,
                    markerUiReadyMs = (tMarkerReady - tClickSend) * 1000.0,
                    firstPixelPtsMs = firstPixelWatch.Triggered != 0 ? (firstPixelWatch.TriggerPtsSec - tClickSend) * 1000.0 : -1.0,
                    firstPixelCbMs = firstPixelWatch.Triggered != 0 ? (firstPixelWatch.TriggerCbSec - tClickSend) * 1000.0 : -1.0,
                    visibleMarkerPtsMs = postReadyPts > 0 ? (postReadyPts - tClickSend) * 1000.0 : -1.0,
                    visibleMarkerCbMs = (postReadyCb - tClickSend) * 1000.0,
                    allocatedBytes = allocAfter - allocBefore,
                    realizedMarkdowns,
                    markerOk,
                    bottomY,
                    scrolledEndY = scroll.Offset.Y,
                    movedUpPx,
                    wheelWallMs = (tWheelEnd - tWheelStart) * 1000.0,
                    wheelSteps,
                    motionFrameCount = motionFrames.Length,
                    motionFrames,
                    returnSteps,
                    returnedMarkerOk,
                    returnedOffsetY,
                    returnedDistFromBottom,
                    backClickDispatchMs = (tBackRet - tBackSend) * 1000.0,
                    backUiReadyMs = (tBackReady - tBackSend) * 1000.0,
                    backFirstPixelPtsMs = backWatch.Triggered != 0 ? (backWatch.TriggerPtsSec - tBackSend) * 1000.0 : -1.0,
                    backVisiblePtsMs = backPostPts > 0 ? (backPostPts - tBackSend) * 1000.0 : -1.0,
                    backOk,
                });
            }

            // Resize verification on long thread
            largeTarget = FindClickTarget(window, large.ItemId)
                ?? throw new InvalidOperationException("Missing large tab target before resize.");
            NativeMac.SendMouseClick(handle, largeTarget.Point.X, largeTarget.Point.Y, out _);
            var preResizeOk = await WaitUntilAsync(() => CheckMarker(large.View, window, "LONGTHREAD-END"), 10000);
            await PumpUiAsync(200);

            var tResizeStart = NativeMac.HostTimeSec();
            NativeMac.ResizeWindow(handle, 1200, 800);
            NativeMac.UpdateCaptureSize(1200, 800, 1.0, 120);
            await PumpUiAsync(450);
            var resizeSmallOk = await WaitUntilAsync(() => CheckMarker(large.View, window, "LONGTHREAD-END"), 5000);
            var resizeSmallMs = (NativeMac.HostTimeSec() - tResizeStart) * 1000.0;
            var resizeSmallRealized = timeline.GetVisualDescendants().OfType<BoundMarkdown>().Count();
            if (!resizeSmallOk) allErrors.Add("resize_1200x800_marker_missing");
            if (!string.IsNullOrEmpty(screenshotDir))
            {
                NativeMac.SavePng(Path.Combine(screenshotDir, $"a11-{side}-r{runId}-05-resized-1200x800.png"));
            }

            var tResizeBackStart = NativeMac.HostTimeSec();
            NativeMac.ResizeWindow(handle, 1600, 1000);
            NativeMac.UpdateCaptureSize(1600, 1000, 1.0, 120);
            await PumpUiAsync(450);
            var resizeBackOk = await WaitUntilAsync(() => CheckMarker(large.View, window, "LONGTHREAD-END"), 5000);
            var resizeBackMs = (NativeMac.HostTimeSec() - tResizeBackStart) * 1000.0;
            var resizeBackRealized = timeline.GetVisualDescendants().OfType<BoundMarkdown>().Count();
            if (!resizeBackOk) allErrors.Add("resize_1600x1000_marker_missing");
            if (!string.IsNullOrEmpty(screenshotDir))
            {
                NativeMac.SavePng(Path.Combine(screenshotDir, $"a11-{side}-r{runId}-06-resized-back.png"));
            }

            // Input validation runs only after all timed click, scroll and resize observations.
            var composer = large.View.FindControl<TextBox>("ComposerInput") ?? throw new InvalidOperationException("Missing composer");
            var composerPoint = composer.TranslatePoint(new Point(28, composer.Bounds.Height / 2), window)
                ?? throw new InvalidOperationException("No composer coordinates");
            NativeMac.SendMouseClick(handle, composerPoint.X, composerPoint.Y, out _);
            var focusOk = await WaitUntilAsync(() => composer.IsFocused, 2000);
            var inputOk = false;
            if (focusOk)
            {
                NativeMac.SendKeyChar(handle, MacKeyCodeW, "w", out _);
                inputOk = await WaitUntilAsync(() => composer.IsFocused && composer.Text == "w" && large.Model.InputText == "w", 2000);
                await PumpUiAsync(150);
            }
            if (!focusOk || !inputOk) allErrors.Add("post_resize_composer_input_failed");
            if (!string.IsNullOrEmpty(screenshotDir))
            {
                NativeMac.SavePng(Path.Combine(screenshotDir, $"a11-{side}-r{runId}-07-input.png"));
            }

            var result = new
            {
                mode = "a11",
                focusOk,
                inputOk,
                side,
                runId,
                platformName,
                renderScaling = window.RenderScaling,
                geometry = new
                {
                    geo.WindowId,
                    geo.Scale,
                    geo.WinWidth,
                    geo.WinHeight,
                    geo.ContentOffsetX,
                    geo.ContentOffsetY,
                },
                fixtureMessages = messages.Length,
                toolCallCount = turn.ToolCallCount,
                segmentCount = turn.Segments.Count,
                initialLoadMs,
                timelineRoi = new { timelineRoi.X, timelineRoi.Y, timelineRoi.W, timelineRoi.H },
                markerBandRoi = new { markerBandRoi.X, markerBandRoi.Y, markerBandRoi.W, markerBandRoi.H },
                reps = repSamples,
                resize = new
                {
                    preResizeOk,
                    resizeSmallOk,
                    resizeSmallMs,
                    resizeSmallRealized,
                    resizeBackOk,
                    resizeBackMs,
                    resizeBackRealized,
                },
                errors = allErrors,
            };
            File.WriteAllText(output, JsonSerializer.Serialize(result, PrettyJson));
            return allErrors.Count == 0 ? 0 : 1;
        }
        finally
        {
            factory.ConfigureNext = null;
            window.Content = null;
            window.Close();
            foreach (var m in models) m.Dispose();
            await PumpUiAsync(100);
            SafeDeleteDir(workRoot.FullName);
        }
    }

    private static async Task<(AgentGuiTabView View, AgentGuiTabViewModel Model, string ItemId)> OpenAgentTabAsync(
        FakeAcpSessionFactory factory,
        Octopus.Core.Projects.Project project,
        List<AgentGuiTabViewModel> models,
        string[] texts)
    {
        factory.ConfigureNext = session => session.StartHandler = (s, _) =>
        {
            s.Emit(new AcpUserMessageEvent("Read invoices", "request") { IsReplay = true });
            for (var i = 0; i < texts.Length; i++)
            {
                s.Emit(new AcpTextDeltaEvent("assistant", texts[i], $"m{i}") { IsReplay = true });
                if (i == texts.Length - 1) break;
                s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                {
                    ToolCallId = $"read{i}",
                    Kind = "read",
                    Title = "Read src/invoices.ts",
                    Status = "completed",
                })
                { IsReplay = true });
            }
        };
        var item = AppHost.Get<IItemOpener>().OpenAgent("claude", new AgentLaunchOptions { Surface = AgentSurface.Gui })
            ?? throw new InvalidOperationException("OpenAgent returned null.");
        var view = (AgentGuiTabView)AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item);
        var model = (AgentGuiTabViewModel)view.DataContext!;
        models.Add(model);
        if (!await WaitUntilAsync(() => model.State == AgentGuiState.Ready, 30000))
        {
            throw new InvalidOperationException("Agent tab did not reach Ready state.");
        }
        await PumpUiAsync(150);
        return (view, model, item.Id);
    }

    private static (string Kind, Point Point)? FindClickTarget(Window window, string itemId)
    {
        // Prefer real DockTab in the top tab strip
        foreach (var control in window.GetVisualDescendants().OfType<Control>())
        {
            if (control.GetType().Name == "DockTab" && control.IsEffectivelyVisible && control.Bounds.Width > 4 && control.Bounds.Height > 4)
            {
                var pane = control.GetType().GetProperty("Pane", BindingFlags.Public | BindingFlags.Instance)?.GetValue(control);
                var paneId = pane?.GetType().GetProperty("Id", BindingFlags.Public | BindingFlags.Instance)?.GetValue(pane) as string;
                if (paneId == itemId)
                {
                    var pt = control.TranslatePoint(new Point(control.Bounds.Width / 2.0, control.Bounds.Height / 2.0), window);
                    if (pt is { } p) return ("DockTab", p);
                }
            }
        }
        // Fallback: real sidebar session row button
        foreach (var btn in window.GetVisualDescendants().OfType<Avalonia.Controls.Button>())
        {
            if (btn.DataContext is CodexSessionItemViewModel vm && vm.ItemId == itemId
                && btn.IsEffectivelyVisible && btn.Bounds.Width > 4 && btn.Bounds.Height > 4)
            {
                var pt = btn.TranslatePoint(new Point(btn.Bounds.Width / 2.0, btn.Bounds.Height / 2.0), window);
                if (pt is { } p) return ("SidebarRow", p);
            }
        }
        return null;
    }

    private static bool CheckMarker(AgentGuiTabView view, Window window, string marker)
    {
        if (!view.IsEffectivelyVisible || !view.IsAttachedToVisualTree()) return false;
        var last = view.GetVisualDescendants().OfType<BoundMarkdown>().LastOrDefault();
        if (last is null || last.Block?.StaticText is not { } staticText || !staticText.StartsWith(marker, StringComparison.Ordinal))
        {
            return false;
        }
        var md = last.GetVisualDescendants().OfType<MarkdownView>().FirstOrDefault();
        if (md is null || md.Snapshot is not { Count: > 0 } || md.Bounds.Height <= 0) return false;
        var point = md.TranslatePoint(default, window);
        return point is { } p && p.Y >= 0 && p.Y <= window.Bounds.Height;
    }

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
        while (NativeMac.HostTimeSec() < end)
        {
            await Task.Delay(10);
        }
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
            if (NativeMac.PollWatch(out res) != 0)
            {
                return res;
            }
            await Task.Delay(1);
        }
        NativeMac.PollWatch(out res);
        NativeMac.CancelWatch();
        return res;
    }

    private static async Task<double> WaitForFrameAfterAsync(double minPtsSec, int timeoutMs)
    {
        var deadline = NativeMac.HostTimeSec() + timeoutMs / 1000.0;
        while (NativeMac.HostTimeSec() < deadline)
        {
            NativeMac.GetFrameSeq(out _, out _, out var pts);
            if (pts >= minPtsSec) return pts;
            await Task.Delay(1);
        }
        return -1.0;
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
            throw new HttpRequestException($"External network disabled in DesktopE2EHarness ({request.RequestUri}).");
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
            if (string.IsNullOrWhiteSpace(name) || !_catalogAdapters.TryGetValue(name, out var entry))
            {
                return [];
            }
            if (_installer.FindCachedExecutable(entry.AgentId, entry.Adapter) is not null)
            {
                return [];
            }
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

        [StructLayout(LayoutKind.Sequential)]
        public struct E2EMotionFrame
        {
            public double PtsSec;
            public double CbSec;
            public int ChangedPixels;
            public double MeanAbsDiff;
            public long FrameSeq;
        }

        [DllImport(Lib, EntryPoint = "e2e_host_time_sec")]
        public static extern double HostTimeSec();

        [DllImport(Lib, EntryPoint = "e2e_activate_window")]
        public static extern int ActivateWindow(IntPtr handle, out E2EWindowGeometry geo);

        [DllImport(Lib, EntryPoint = "e2e_resize_window")]
        public static extern int ResizeWindow(IntPtr handle, double width, double height);

        [DllImport(Lib, EntryPoint = "e2e_send_mouse_click")]
        public static extern int SendMouseClick(IntPtr handle, double dipX, double dipY, out double sendHostSec);

        [DllImport(Lib, EntryPoint = "e2e_send_key_char", CharSet = CharSet.Ansi)]
        public static extern int SendKeyChar(IntPtr handle, ushort keyCode, string utf8Char, out double sendHostSec);

        [DllImport(Lib, EntryPoint = "e2e_send_scroll_wheel")]
        public static extern int SendScrollWheel(IntPtr handle, double dipX, double dipY, int linesY, out double sendHostSec);

        [DllImport(Lib, EntryPoint = "e2e_sck_start", CharSet = CharSet.Ansi)]
        public static extern int StartCapture(uint windowId, double captureScale, int targetFps, StringBuilder errBuf, int errBufLen);

        [DllImport(Lib, EntryPoint = "e2e_sck_update_size")]
        public static extern int UpdateCaptureSize(double winWidth, double winHeight, double captureScale, int targetFps);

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

        [DllImport(Lib, EntryPoint = "e2e_sck_start_motion_log")]
        public static extern int StartMotionLog(int rx, int ry, int rw, int rh, int chanThresh);

        [DllImport(Lib, EntryPoint = "e2e_sck_stop_motion_log")]
        public static extern int StopMotionLog([Out] E2EMotionFrame[] outFrames, int maxFrames);

        [DllImport(Lib, EntryPoint = "e2e_sck_save_png", CharSet = CharSet.Ansi)]
        public static extern int SavePng(string path);
    }
}
