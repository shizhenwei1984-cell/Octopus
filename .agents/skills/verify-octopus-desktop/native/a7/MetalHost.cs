using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Styling;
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
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Storage;
using Octopus.Terminal;
using StreamMark.Avalonia;
using StreamMark.Avalonia.Rendering;
using StreamMark.Avalonia.Transcript;
using TKCode.Arc;
using TKCode.Arc.Localization;

namespace Octopus.App.Tests;

internal static class DesktopE2EHarness
{
    private const long HorizonAfterAllTasksNs = 12_000_000_000L;
    private const int SettleAfterTasksMs = 0;
    private const int PreReturnIdleMs = 0;
    private const int UiSampleIntervalMs = 250;

    private const int PhaseStartup = 0;
    private const int PhaseOpeningStreams = 1;
    private const int PhaseSteadyOverlap = 2;
    private const int PhaseCompleting = 3;
    private const int PhaseReturnLoop = 4;
    private const int PhaseModelVerify = 5;
    private const int PhasePostReturnHorizon = 6;
    private const int PhaseScrollCheck = 7;
    private const int PhaseComposerEcho = 8;

    internal static ulong MonotonicNowNs() => NativeSample.MonotonicNowNs();

    private static string PhaseName(int phaseId) => phaseId switch
    {
        PhaseStartup => "startup",
        PhaseOpeningStreams => "opening_streams",
        PhaseSteadyOverlap => "steady_overlap",
        PhaseCompleting => "completing",
        PhaseReturnLoop => "return_loop",
        PhaseModelVerify => "model_verify",
        PhasePostReturnHorizon => "post_return_horizon",
        PhaseScrollCheck => "scroll_check",
        PhaseComposerEcho => "composer_echo",
        _ => "unknown",
    };

    [STAThread]
    public static int Main(string[] args)
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PROBE_DOUBLE")))
        {
            Console.Error.WriteLine("[DesktopE2EHarness] PROBE_DOUBLE must not be set.");
            return 2;
        }

        var opts = ParseArgs(args);
        var mode = opts.GetValueOrDefault("mode", "a7-style-scope");
        var dataRoot = Environment.GetEnvironmentVariable("OCTOPUS_DATA_DIR");
        if (string.IsNullOrWhiteSpace(dataRoot))
        {
            Console.Error.WriteLine("[DesktopE2EHarness] OCTOPUS_DATA_DIR must be explicitly set to an isolated directory.");
            return 2;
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
                    "a7-production" => await RunStyleScopeAsync(opts, dataRoot, enableSck: false, runScrollAndEchoPass: false),
                    "a7-style-scope" => await RunStyleScopeAsync(opts, dataRoot, enableSck: false, runScrollAndEchoPass: false),
                    "a7-sck-scroll" => await RunStyleScopeAsync(opts, dataRoot, enableSck: true, runScrollAndEchoPass: true),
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
                try
                {
                    NativeMac.ResetMetalDeviceCache();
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

    private static async Task<int> RunStyleScopeAsync(
        Dictionary<string, string> opts,
        string dataRoot,
        bool enableSck,
        bool runScrollAndEchoPass)
    {
        var folder = opts["fixtures"];
        var output = opts["output"];
        var arm = opts.GetValueOrDefault("arm", "unknown").ToUpperInvariant();
        if (arm is not ("A" or "B"))
        {
            throw new ArgumentException($"--arm must be A or B (got {arm}).");
        }
        var ticks = int.Parse(opts["ticks"]);
        var stagger = int.Parse(opts["stagger"]);
        var interval = int.Parse(opts["interval"]);
        var returnOrderName = opts.GetValueOrDefault("return-order", "forward").ToLowerInvariant();
        if (returnOrderName != "forward")
        {
            throw new ArgumentException($"Only forward return-order is valid for A7 style-scope protocol (got {returnOrderName}).");
        }
        int[] returnOrder = [0, 1, 2, 3, 4];
        var lastReturnTabIdx = returnOrder[^1];
        var expectedLen = ticks * 16;

        var texts = Enumerable.Range(1, 5).Select(i =>
        {
            using var doc = JsonDocument.Parse(File.ReadLines(Path.Combine(folder, $"stream-{i}.jsonl")).Last());
            var text = doc.RootElement.GetProperty("blocks")[0].GetProperty("text").GetString()!;
            if (text.Length < expectedLen)
            {
                throw new InvalidOperationException($"Fixture stream-{i}.jsonl too short: {text.Length} < {expectedLen}");
            }
            return text[..expectedLen];
        }).ToArray();

        var projectRoot = Path.Combine(dataRoot, "project-stream-memory");
        Directory.CreateDirectory(projectRoot);
        var window = new MainWindow { Width = 1200, Height = 800 };

        // Strictly probe-only on BOTH Arm A and Arm B: zero Skia purge anywhere in this experiment.
        var gpuState = new GpuProbeState(capacity: 16384);
        var gpuProbe = new GpuProbeControl(gpuState);

        if (window.Content is ShellView shellView && shellView.Content is Grid rootGrid)
        {
            rootGrid.Children.Add(gpuProbe);
        }
        else
        {
            throw new InvalidOperationException("Unable to attach GpuProbeControl to ShellView root Grid.");
        }

        var viewTracker = new WeakViewTracker();
        var models = new List<AgentGuiTabViewModel>();
        var streamModels = new List<AgentGuiTabViewModel>();
        var seedIds = new string[5];
        var originalSeedViewIds = new int[5];
        var ids = new List<string>(5);
        var originalStreamViewIds = new int[5];
        var lastObservedStreamViewIds = new int[5];
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        var projects = AppHost.Get<IProjectService>();
        var tasks = new List<Task>();
        var clock = Stopwatch.StartNew();

        var starts = new double[5];
        var ends = new double[5];
        var startsNs = new ulong[5];
        var lastDeltaNs = new ulong[5];
        var promptReturnedNs = new ulong[5];
        var sendCompletedNs = new ulong[5];
        var modelSealedNs = new ulong[5];
        var counts = new int[5];

        var observedTurns = new AssistantTurnItem?[5];
        var observedBlocks = new MarkdownBlockViewModel?[5];
        var observedTurnNotStreaming = new int[5];
        var observedStaticReady = new int[5];
        var observedStreamReleased = new int[5];
        var observedModelSealed = new int[5];

        var markerLock = new object();
        var markers = new List<PhaseMarker>(256);
        var metalCheckpoints = new List<MetalLayerCheckpoint>(16);
        var samples = new List<UiSample>(1024);
        var weakCheckpoints = new List<WeakSurvivorCheckpoint>(8);
        var lostFocus = 0;
        var currentPhaseId = PhaseStartup;
        var currentActiveTabIdx = -1;
        var completingMarked = 0;

        var procCheckpointBuf = new ProcessAllocCheckpoint[64];
        var procCheckpointCount = 0;
        var tabAttributions = new TabAttributionRecord[5];

        var inProcBuffer = new InProcVmSample[8192];
        var inProcCount = 0;
        var inProcOverflow = 0;
        var sckStarted = false;
        var sckError = "";

        void SetPhase(int phaseId)
        {
            Volatile.Write(ref currentPhaseId, phaseId);
            gpuState.SetPhase(phaseId);
        }

        void SetActiveTab(int tabIdx)
        {
            Volatile.Write(ref currentActiveTabIdx, tabIdx);
            gpuState.SetActiveTab(tabIdx);
        }

        void RecordProcessCheckpoint(string label, int? tabIdx = null)
        {
            if (procCheckpointCount >= procCheckpointBuf.Length) return;
            var tNs = NativeSample.MonotonicNowNs();
            var totAlloc = GC.GetTotalAllocatedBytes(false);
            var uiAlloc = GC.GetAllocatedBytesForCurrentThread();
            var gcInfo = GC.GetGCMemoryInfo();
            NativeSample.SelfVmInfo(out var vm);
            var devOk = NativeMac.GetMetalDeviceCurrentAllocatedSize(out var devAlloc);
            procCheckpointBuf[procCheckpointCount++] = new ProcessAllocCheckpoint
            {
                label = label,
                tabIndex = tabIdx,
                tNs = tNs,
                totalAllocatedBytes = totAlloc,
                uiThreadAllocatedBytes = uiAlloc,
                gcTotalMemory = GC.GetTotalMemory(false),
                gcCommittedBytes = gcInfo.TotalCommittedBytes,
                gcHeapSizeBytes = gcInfo.HeapSizeBytes,
                gcGen0 = GC.CollectionCount(0),
                gcGen1 = GC.CollectionCount(1),
                gcGen2 = GC.CollectionCount(2),
                vmPhysFootprint = vm.PhysFootprint,
                vmInternalBytes = vm.InternalBytes,
                vmGfxFootprint = vm.LedgerTagGraphicsFootprint,
                vmGfxNofootprint = vm.LedgerTagGraphicsNofootprint,
                metalDeviceAllocated = devOk != 0 ? devAlloc : 0UL,
                postDetachCompactionCount = null,
            };
        }

        void AddMarker(
            string kind,
            int? stream = null,
            bool isProxy = false,
            bool? flag = null,
            double? value = null,
            int? count = null,
            string? note = null)
        {
            var tsNs = NativeSample.MonotonicNowNs();
            var m = new PhaseMarker
            {
                kind = kind,
                tNs = tsNs,
                tMs = clock.Elapsed.TotalMilliseconds,
                stream = stream,
                isProxy = isProxy,
                flag = flag,
                value = value,
                count = count,
                note = note,
            };
            lock (markerLock)
            {
                markers.Add(m);
            }
        }

        MetalLayerCheckpoint CaptureMetalCheckpoint(IntPtr handle, string stage, int? tabIndex = null)
        {
            var tNs = NativeSample.MonotonicNowNs();
            var devBuf = new StringBuilder(128);
            var ok = NativeMac.InspectMetalLayer(handle, out var info, devBuf, devBuf.Capacity) != 0;
            var cp = new MetalLayerCheckpoint(
                stage: stage,
                tabIndex: tabIndex,
                tNs: tNs,
                ok: ok && info.Ok != 0,
                found: info.Found != 0,
                metalLayerCount: info.MetalLayerCount,
                isVisible: info.IsVisible != 0,
                maxDrawableCount: info.MaxDrawableCount,
                drawableWidth: info.DrawableW,
                drawableHeight: info.DrawableH,
                backingScale: info.BackingScale,
                layerContentsScale: info.LayerContentsScale,
                pixelFormat: info.PixelFormat,
                framebufferOnly: info.FramebufferOnly != 0,
                deviceRegistryId: info.DeviceRegistryId,
                deviceName: devBuf.ToString(),
                deviceCurrentAllocatedSize: info.DeviceCurrentAllocatedSize,
                deviceRecommendedMaxWorkingSetSize: info.DeviceRecommendedMaxWorkingSetSize,
                deviceHasUnifiedMemory: info.DeviceHasUnifiedMemory != 0);
            metalCheckpoints.Add(cp);
            return cp;
        }

        void TryRecordModelSeal(int streamIdx, string trigger)
        {
            var turn = observedTurns[streamIdx];
            var block = observedBlocks[streamIdx];
            if (block is null) return;
            var hasStatic = block.StaticText is not null;
            var notStreaming = turn is not null && !turn.IsStreaming;
            var len = block.CharLength;
            if ((hasStatic || notStreaming) && len == expectedLen)
            {
                if (Interlocked.CompareExchange(ref observedModelSealed[streamIdx], 1, 0) == 0)
                {
                    var nowNs = NativeSample.MonotonicNowNs();
                    modelSealedNs[streamIdx] = nowNs;
                    lock (markerLock)
                    {
                        markers.Add(new PhaseMarker
                        {
                            kind = "model_sealed",
                            tNs = nowNs,
                            tMs = clock.Elapsed.TotalMilliseconds,
                            stream = streamIdx,
                            isProxy = false,
                            flag = hasStatic,
                            count = len,
                            note = trigger,
                        });
                    }
                }
            }
        }

        void AttachBlockObserver(int streamIdx, MarkdownBlockViewModel block)
        {
            if (ReferenceEquals(observedBlocks[streamIdx], block)) return;
            observedBlocks[streamIdx] = block;
            PropertyChangedEventHandler handler = (_, e) =>
            {
                if (e.PropertyName is nameof(MarkdownBlockViewModel.StaticText) or null && block.StaticText is not null)
                {
                    if (Interlocked.CompareExchange(ref observedStaticReady[streamIdx], 1, 0) == 0)
                    {
                        AddMarker("block_static_text_ready", stream: streamIdx, isProxy: false, flag: block.Stream is not null, count: block.CharLength);
                    }
                    TryRecordModelSeal(streamIdx, "static_text");
                }
                else if (e.PropertyName == nameof(MarkdownBlockViewModel.Stream) && block.Stream is null)
                {
                    if (Interlocked.CompareExchange(ref observedStreamReleased[streamIdx], 1, 0) == 0)
                    {
                        AddMarker("block_stream_released", stream: streamIdx, isProxy: false, flag: block.StaticText is not null, count: block.CharLength);
                    }
                    TryRecordModelSeal(streamIdx, "stream_released");
                }
            };
            block.PropertyChanged += handler;
            if (block.StaticText is not null)
            {
                if (Interlocked.CompareExchange(ref observedStaticReady[streamIdx], 1, 0) == 0)
                {
                    AddMarker("block_static_text_ready", stream: streamIdx, isProxy: false, flag: block.Stream is not null, count: block.CharLength);
                }
                TryRecordModelSeal(streamIdx, "attach_static");
            }
        }

        void AttachTurnObserver(int streamIdx, AssistantTurnItem turn)
        {
            if (ReferenceEquals(observedTurns[streamIdx], turn)) return;
            observedTurns[streamIdx] = turn;
            turn.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(AssistantTurnItem.IsStreaming) or null && !turn.IsStreaming)
                {
                    if (Interlocked.CompareExchange(ref observedTurnNotStreaming[streamIdx], 1, 0) == 0)
                    {
                        var blk = observedBlocks[streamIdx];
                        AddMarker("turn_is_streaming_false", stream: streamIdx, isProxy: false, flag: blk?.StaticText is not null, count: blk?.CharLength ?? 0);
                    }
                    TryRecordModelSeal(streamIdx, "is_streaming_false");
                }
            };
            turn.Segments.CollectionChanged += (_, args) =>
            {
                if (args.NewItems is null) return;
                foreach (var obj in args.NewItems)
                {
                    if (obj is MarkdownSegment seg)
                    {
                        AttachBlockObserver(streamIdx, seg.Block);
                    }
                }
            };
            foreach (var seg in turn.Segments.OfType<MarkdownSegment>())
            {
                AttachBlockObserver(streamIdx, seg.Block);
            }
        }

        void RecordUiSample(Octopus.Core.Projects.Project project)
        {
            var tNs = NativeSample.MonotonicNowNs();
            var gcInfo = GC.GetGCMemoryInfo();
            var lengths = new int[5];
            var parserFlags = new int[5];
            var sealedFlags = new int[5];
            var streamingFlags = new int[5];
            var visibleFlags = new int[5];
            var attachedFlags = new int[5];
            var cachedFlags = new int[5];
            var detachedFlags = new int[5];
            var viewIds = new int[5];
            var activeCount = 0;

            var seedCachedCount = viewTracker.CountWeakAliveByRole("seed");

            for (var i = 0; i < streamModels.Count && i < 5; i++)
            {
                var model = streamModels[i];
                if (model.IsTurnActive) activeCount++;
                var block = observedBlocks[i];
                var turn = observedTurns[i];
                lengths[i] = block?.CharLength ?? 0;
                parserFlags[i] = block?.Stream is not null ? 1 : 0;
                sealedFlags[i] = block is not null && block.StaticText is not null ? 1 : 0;
                streamingFlags[i] = turn is not null && turn.IsStreaming ? 1 : 0;
                if (i < ids.Count)
                {
                    var activeView = FindActiveAgentView(window, model);
                    if (activeView is not null)
                    {
                        var vid = viewTracker.Observe(activeView, "stream", i);
                        lastObservedStreamViewIds[i] = vid;
                        viewIds[i] = vid;
                        visibleFlags[i] = activeView.IsEffectivelyVisible ? 1 : 0;
                        attachedFlags[i] = activeView.IsAttachedToVisualTree() ? 1 : 0;
                        cachedFlags[i] = 1;
                        detachedFlags[i] = 0;
                    }
                    else
                    {
                        var alive = viewTracker.IsLatestWeakAlive("stream", i);
                        viewIds[i] = lastObservedStreamViewIds[i];
                        visibleFlags[i] = 0;
                        attachedFlags[i] = 0;
                        cachedFlags[i] = alive ? 1 : 0;
                        detachedFlags[i] = alive ? 0 : 1;
                    }
                }
            }

            var activeTabIdx = -1;
            var activeId = project.ActiveItemId;
            for (var i = 0; i < ids.Count; i++)
            {
                if (ids[i] == activeId)
                {
                    activeTabIdx = i;
                    break;
                }
            }

            samples.Add(new UiSample
            {
                tNs = tNs,
                tMs = clock.Elapsed.TotalMilliseconds,
                phase = PhaseName(Volatile.Read(ref currentPhaseId)),
                total = GC.GetTotalAllocatedBytes(false),
                heap = GC.GetTotalMemory(false),
                committedBytes = gcInfo.TotalCommittedBytes,
                heapSizeBytes = gcInfo.HeapSizeBytes,
                fragmentedBytes = gcInfo.FragmentedBytes,
                collections = [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)],
                lengths = lengths,
                parsers = parserFlags[0] + parserFlags[1] + parserFlags[2] + parserFlags[3] + parserFlags[4],
                parserFlags = parserFlags,
                sealedFlags = sealedFlags,
                streamingFlags = streamingFlags,
                visibleFlags = visibleFlags,
                attachedFlags = attachedFlags,
                cachedFlags = cachedFlags,
                detachedFlags = detachedFlags,
                viewInstanceIds = viewIds,
                seedCachedCount = seedCachedCount,
                active = activeCount,
                activeTabIndex = activeTabIdx,
                front = ids.Count > 0 && activeId == ids[0],
                isKey = window.IsActive,
            });
        }

        using var observerCts = new CancellationTokenSource();
        Task? observerTask = null;
        using var inProcCts = new CancellationTokenSource();
        Thread? inProcThread = null;

        try
        {
            window.Show();
            await Task.Delay(250);
            var handle = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (window.PlatformImpl is null || NativeMac.ActivateWindow(handle, out var geo) == 0)
            {
                throw new InvalidOperationException("Native window initialization failed.");
            }
            await Task.Delay(150);
            NativeMac.GetWindowGeometry(handle, out geo);

            var metalNameBuf = new StringBuilder(256);
            var hasMetal = NativeMac.GetMetalDeviceInfo(metalNameBuf, metalNameBuf.Capacity, out var isLowPower, out var isHeadless) != 0;
            var metalDevice = hasMetal ? metalNameBuf.ToString() : "";
            var platformImplName = window.PlatformImpl.GetType().FullName ?? "unknown";
            var renderScaling = window.RenderScaling;

            if (!hasMetal || isHeadless != 0)
            {
                throw new InvalidOperationException($"Hardware Metal unavailable or headless (hasMetal={hasMetal}, isHeadless={isHeadless}).");
            }
            if (Math.Abs(geo.Scale - 2.0) > 0.01 || Math.Abs(renderScaling - 2.0) > 0.01)
            {
                throw new InvalidOperationException($"Unexpected scale: geo.Scale={geo.Scale}, renderScaling={renderScaling}.");
            }
            if (Math.Abs(geo.WinWidth - 1200.0) > 1.0 || Math.Abs(geo.WinHeight - 800.0) > 1.0)
            {
                throw new InvalidOperationException($"Unexpected window size: {geo.WinWidth}x{geo.WinHeight}.");
            }

            var startupMetal = CaptureMetalCheckpoint(handle, "startup");
            if (!startupMetal.ok || !startupMetal.found || startupMetal.metalLayerCount < 1)
            {
                throw new InvalidOperationException($"Failed to inspect own window CAMetalLayer (ok={startupMetal.ok}, found={startupMetal.found}, count={startupMetal.metalLayerCount}).");
            }

            var selfStartAbstime = NativeSample.SelfStartAbstime();
            if (selfStartAbstime == 0)
            {
                throw new InvalidOperationException("Failed to read self_start_abstime.");
            }

            if (enableSck)
            {
                var errBuf = new StringBuilder(512);
                sckStarted = NativeMac.SckStart(geo.WindowId, 1.0, 120, errBuf, errBuf.Capacity) != 0;
                sckError = errBuf.ToString();
                if (sckStarted)
                {
                    await WaitUntilAsync(() => NativeMac.SckGetFrameSeq(out _, out _, out _) >= 2, 2000, pollMs: 5);
                }
            }

            var project = projects.AddProject(projectRoot, "stream-memory");
            for (var i = 0; i < 5; i++)
            {
                var (_, seedId, seedVid) = await OpenSeedAgentTabAsync(factory, window, viewTracker, models, i, ["The repository is unchanged."]);
                seedIds[i] = seedId;
                originalSeedViewIds[i] = seedVid;
            }
            await Task.Delay(700);

            long allocAtStart = 0;
            ulong runStartNs = 0;
            var streamExpectedSec = ticks * interval / 1000.0;
            var denseSwitchSec = streamExpectedSec <= 60.0 ? 0.0 : Math.Max(0.0, streamExpectedSec - 10.0);
            SetPhase(PhaseOpeningStreams);

            for (var i = 0; i < 5; i++)
            {
                var n = i;
                factory.ConfigureNext = session =>
                {
                    session.SessionId = $"live-{n}";
                    session.PromptHandler = (s, text, _, ct) => Task.Run(async () =>
                    {
                        if (!text.Contains($"replay:stream-{n + 1}", StringComparison.Ordinal))
                        {
                            throw new InvalidOperationException("Wrong prompt");
                        }
                        var sNs = NativeSample.MonotonicNowNs();
                        startsNs[n] = sNs;
                        starts[n] = clock.Elapsed.TotalMilliseconds;
                        lock (markerLock)
                        {
                            markers.Add(new PhaseMarker
                            {
                                kind = "stream_start",
                                tNs = sNs,
                                tMs = starts[n],
                                stream = n,
                                isProxy = false,
                            });
                        }

                        for (var tick = 0; tick < ticks; tick++)
                        {
                            var targetNs = sNs + (ulong)tick * (ulong)interval * 1_000_000UL;
                            var nowNs = NativeSample.MonotonicNowNs();
                            if (targetNs > nowNs)
                            {
                                var delayMs = (int)((targetNs - nowNs) / 1_000_000UL);
                                if (delayMs > 0) await Task.Delay(delayMs, ct);
                            }
                            s.Emit(new AcpTextDeltaEvent("assistant", texts[n].Substring(tick * 16, 16), "stream"));
                            Interlocked.Increment(ref counts[n]);
                            if (tick == ticks - 1)
                            {
                                var ldNs = NativeSample.MonotonicNowNs();
                                lastDeltaNs[n] = ldNs;
                                if (Interlocked.CompareExchange(ref completingMarked, 1, 0) == 0)
                                {
                                    SetPhase(PhaseCompleting);
                                }
                                lock (markerLock)
                                {
                                    markers.Add(new PhaseMarker
                                    {
                                        kind = "stream_last_delta_emitted",
                                        tNs = ldNs,
                                        tMs = clock.Elapsed.TotalMilliseconds,
                                        stream = n,
                                        isProxy = false,
                                        count = ticks,
                                    });
                                }
                            }
                        }

                        var eNs = NativeSample.MonotonicNowNs();
                        promptReturnedNs[n] = eNs;
                        ends[n] = clock.Elapsed.TotalMilliseconds;
                        lock (markerLock)
                        {
                            markers.Add(new PhaseMarker
                            {
                                kind = "prompt_handler_returned",
                                tNs = eNs,
                                tMs = ends[n],
                                stream = n,
                                isProxy = true,
                            });
                        }
                        return new AcpPromptResult { StopReason = "end_turn" };
                    }, ct);
                };

                var item = AppHost.Get<IItemOpener>().OpenAgent("claude", new AgentLaunchOptions { Surface = AgentSurface.Gui })
                    ?? throw new InvalidOperationException("OpenAgent returned null.");
                ids.Add(item.Id);
                var (model, streamVid) = await WaitForNewlyOpenedAgentViewAsync(window, viewTracker, models, "stream", n);
                originalStreamViewIds[n] = streamVid;
                lastObservedStreamViewIds[n] = streamVid;
                models.Add(model);
                streamModels.Add(model);
                SetActiveTab(n);

                model.Timeline.CollectionChanged += (_, args) =>
                {
                    if (args.NewItems is null) return;
                    foreach (var obj in args.NewItems)
                    {
                        if (obj is AssistantTurnItem turn)
                        {
                            AttachTurnObserver(n, turn);
                        }
                    }
                };

                if (!await WaitUntilAsync(() => model.State == AgentGuiState.Ready, 10000))
                {
                    throw new InvalidOperationException("Agent tab not ready.");
                }
                model.InputText = $"replay:stream-{n + 1}";
                if (n == 0)
                {
                    await File.WriteAllTextAsync(output + ".ready", $"{Environment.ProcessId} {geo.WindowId} {selfStartAbstime}");
                    await Task.Delay(350);
                    window.Deactivated += (_, _) => lostFocus++;
                    allocAtStart = GC.GetTotalAllocatedBytes(false);
                    runStartNs = NativeSample.MonotonicNowNs();
                    RecordProcessCheckpoint("run_start");
                    AddMarker("run_start", isProxy: false);
                    File.WriteAllText(output + ".start", $"{runStartNs} {clock.Elapsed.TotalMilliseconds}");

                    var inProcToken = inProcCts.Token;
                    var startNsCopy = runStartNs;
                    inProcThread = new Thread(() =>
                    {
                        var nextTargetNs = NativeSample.MonotonicNowNs();
                        while (!inProcToken.IsCancellationRequested)
                        {
                            NativeSample.SelfVmInfo(out var vm);
                            var devOk = NativeMac.GetMetalDeviceCurrentAllocatedSize(out var devAlloc);
                            var gcInfo = GC.GetGCMemoryInfo();
                            var idx = Volatile.Read(ref inProcCount);
                            if (idx < inProcBuffer.Length)
                            {
                                inProcBuffer[idx] = new InProcVmSample
                                {
                                    tNs = vm.TNs,
                                    phaseId = Volatile.Read(ref currentPhaseId),
                                    activeTab = Volatile.Read(ref currentActiveTabIdx),
                                    vmKernRc = vm.KernRc,
                                    vmReturnedCount = vm.ReturnedCount,
                                    vmHasRev1 = vm.HasRev1,
                                    vmHasRev3 = vm.HasRev3,
                                    physFootprint = vm.PhysFootprint,
                                    internalBytes = vm.InternalBytes,
                                    externalBytes = vm.ExternalBytes,
                                    reusableBytes = vm.ReusableBytes,
                                    compressedBytes = vm.CompressedBytes,
                                    purgeableVolatileResident = vm.PurgeableVolatileResident,
                                    ledgerPhysFootprintPeak = vm.LedgerPhysFootprintPeak,
                                    ledgerPurgeableNonvolatile = vm.LedgerPurgeableNonvolatile,
                                    ledgerPurgeableVolatile = vm.LedgerPurgeableVolatile,
                                    ledgerGraphicsFootprint = vm.LedgerTagGraphicsFootprint,
                                    ledgerGraphicsFootprintCompressed = vm.LedgerTagGraphicsFootprintCompressed,
                                    ledgerGraphicsNofootprint = vm.LedgerTagGraphicsNofootprint,
                                    ledgerGraphicsNofootprintCompressed = vm.LedgerTagGraphicsNofootprintCompressed,
                                    ledgerMediaFootprint = vm.LedgerTagMediaFootprint,
                                    ledgerNeuralFootprint = vm.LedgerTagNeuralFootprint,
                                    metalDeviceAllocated = devAlloc,
                                    metalDeviceAllocatedValid = devOk != 0 ? 1 : 0,
                                    gcTotalMemory = GC.GetTotalMemory(false),
                                    gcTotalAllocated = GC.GetTotalAllocatedBytes(false),
                                    gcCommittedBytes = gcInfo.TotalCommittedBytes,
                                    gcHeapSizeBytes = gcInfo.HeapSizeBytes,
                                    gcGen0 = GC.CollectionCount(0),
                                    gcGen1 = GC.CollectionCount(1),
                                    gcGen2 = GC.CollectionCount(2),
                                };
                                Volatile.Write(ref inProcCount, idx + 1);
                            }
                            else
                            {
                                Interlocked.Increment(ref inProcOverflow);
                            }

                            var nowNs = NativeSample.MonotonicNowNs();
                            var elapsedSec = nowNs > startNsCopy ? (nowNs - startNsCopy) / 1e9 : 0.0;
                            var stepNs = elapsedSec >= denseSwitchSec ? 50_000_000UL : 250_000_000UL;
                            nextTargetNs += stepNs;
                            if (nextTargetNs <= nowNs)
                            {
                                nextTargetNs = nowNs;
                            }
                            else
                            {
                                var sleepMs = (int)((nextTargetNs - nowNs) / 1_000_000UL);
                                if (sleepMs > 0)
                                {
                                    inProcToken.WaitHandle.WaitOne(sleepMs);
                                }
                            }
                        }
                    })
                    {
                        IsBackground = true,
                        Name = "InProcVmSampler",
                    };
                    inProcThread.Start();

                    observerTask = Task.Run(async () =>
                    {
                        var token = observerCts.Token;
                        while (!token.IsCancellationRequested)
                        {
                            try
                            {
                                await Dispatcher.UIThread.InvokeAsync(() =>
                                {
                                    if (!token.IsCancellationRequested)
                                    {
                                        RecordUiSample(project);
                                    }
                                }, DispatcherPriority.Background);
                                await Task.Delay(UiSampleIntervalMs, token);
                            }
                            catch (OperationCanceledException)
                            {
                                break;
                            }
                        }
                    });
                }

                async Task RunSendAsync(int streamIndex, AgentGuiTabViewModel tabModel)
                {
                    await tabModel.SendPromptAsync();
                    var scNs = NativeSample.MonotonicNowNs();
                    sendCompletedNs[streamIndex] = scNs;
                    lock (markerLock)
                    {
                        markers.Add(new PhaseMarker
                        {
                            kind = "send_completed",
                            tNs = scNs,
                            tMs = clock.Elapsed.TotalMilliseconds,
                            stream = streamIndex,
                            isProxy = false,
                        });
                    }
                    TryRecordModelSeal(streamIndex, "send_completed_fallback");
                }

                tasks.Add(RunSendAsync(n, model));
                if (!await WaitUntilAsync(() => counts[n] > 0, 4000))
                {
                    throw new InvalidOperationException("Stream not emitting.");
                }

                if (n == 2)
                {
                    weakCheckpoints.Add(viewTracker.CaptureWeakCheckpoint("after_stream2_before_stream3"));
                    RecordProcessCheckpoint("after_stream2_opened", 2);
                }
                else if (n == 3)
                {
                    RecordProcessCheckpoint("after_stream3_opened", 3);
                }
                else if (n == 4)
                {
                    RecordProcessCheckpoint("after_stream4_opened", 4);
                }

                if (i < 4) await Task.Delay(stagger);
            }

            // Early return to tab 0 during streaming: BOTH arms have normal cap 2, so BOTH recreate tab 0 here.
            RecordProcessCheckpoint("before_early_return_tab0", 0);
            var earlyVidBefore = lastObservedStreamViewIds[0];
            var earlyProcBefore = GC.GetTotalAllocatedBytes(false);
            var earlyUiBefore = GC.GetAllocatedBytesForCurrentThread();
            var earlyActT0 = NativeSample.MonotonicNowNs();
            projects.ActivateItem(ids[0]);
            var earlyActT1 = NativeSample.MonotonicNowNs();
            var earlyUiAfter = GC.GetAllocatedBytesForCurrentThread();
            var earlyProcAfter = GC.GetTotalAllocatedBytes(false);
            SetActiveTab(0);
            RecordProcessCheckpoint("after_early_return_tab0", 0);

            await Task.Delay(400);
            var earlyViewAfter = FindActiveAgentView(window, streamModels[0]);
            var earlyVidAfter = earlyViewAfter is not null ? viewTracker.Observe(earlyViewAfter, "stream", 0) : 0;
            if (earlyVidAfter > 0) lastObservedStreamViewIds[0] = earlyVidAfter;
            var earlyRecreated = earlyVidAfter > 0 && earlyVidAfter != earlyVidBefore;

            var earlyReturnTab0 = new EarlyTab0ReturnAttribution(
                wasWarmBeforeActivate: !earlyRecreated,
                originalViewInstanceId: originalStreamViewIds[0],
                viewInstanceIdBeforeActivate: earlyVidBefore,
                viewInstanceIdAfterActivate: earlyVidAfter,
                recreatedOnEarlyReturn: earlyRecreated,
                activateNs: earlyActT0,
                activateDurationMs: (earlyActT1 - earlyActT0) / 1e6,
                activateProcAllocBytes: earlyProcAfter - earlyProcBefore,
                activateUiAllocBytes: earlyUiAfter - earlyUiBefore);

            var focused = window.IsActive;
            var tab0ViewportHeight = CaptureTab0ViewportHeightNoCreate(window, streamModels[0]);
            SetPhase(PhaseSteadyOverlap);
            RecordProcessCheckpoint("steady_overlap_start", 0);
            weakCheckpoints.Add(viewTracker.CaptureWeakCheckpoint("steady_overlap_start"));
            AddMarker("front_tab_reselected", stream: 0, isProxy: true, flag: project.ActiveItemId == ids[0], value: tab0ViewportHeight);

            var timeoutLimitSec = Math.Max(90.0, ticks * interval / 1000.0 + 90.0);
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(timeoutLimitSec));

            var allTasksDoneNs = NativeSample.MonotonicNowNs();
            var allocAtEnd = GC.GetTotalAllocatedBytes(false);
            var selected = ids[0] == project.ActiveItemId;
            RecordProcessCheckpoint("all_tasks_done");
            weakCheckpoints.Add(viewTracker.CaptureWeakCheckpoint("all_tasks_done"));
            AddMarker("all_tasks_completed", isProxy: false, flag: selected);

            // Passive probe-only one-shot frame on both Arm A and Arm B (zero GPU purge).
            var oneShotArmedNs = gpuProbe.ArmCompletionOneShot();
            AddMarker("completion_one_shot_armed", isProxy: false, flag: false);

            // Immediately run return loop in forward order 0..4 (0 ms settle, 0 ms idle, ordinary MarkdownView on ALL tabs).
            SetPhase(PhaseReturnLoop);
            RecordProcessCheckpoint("before_return_loop");
            AddMarker("before_return_loop", isProxy: false, flag: selected, note: returnOrderName);

            var views = new List<bool>(5);
            var viewDetails = new List<TabViewCheck>(5);
            var layoutSnapshots = new List<TabLayoutStyleSnapshot>(5);
            ulong firstDifferentTabRequestNs = 0;
            ulong lastViewVerifiedNs = 0;

            for (var step = 0; step < returnOrder.Length; step++)
            {
                var tabIdx = returnOrder[step];

                var sckWatchArmed = false;
                var sckRecArmed = false;
                if (enableSck && sckStarted && step >= 1)
                {
                    var preHostSec = NativeMac.HostTimeSec();
                    sckWatchArmed = NativeMac.SckArmWatch(260, 60, 900, 680, preHostSec, 6, 64) != 0;
                    sckRecArmed = NativeMac.SckBeginSwitchRecord(260, 60, 900, 680, preHostSec) != 0;
                }

                RecordProcessCheckpoint($"tab_{tabIdx}_before_activate", tabIdx);
                var viewIdBefore = lastObservedStreamViewIds[tabIdx];

                var actProcBefore = GC.GetTotalAllocatedBytes(false);
                var actUiBefore = GC.GetAllocatedBytesForCurrentThread();
                var activateNs = NativeSample.MonotonicNowNs();
                var activateHostSec = enableSck ? NativeMac.HostTimeSec() : 0.0;
                if (sckWatchArmed)
                {
                    NativeMac.SckSetWatchMinPts(activateHostSec);
                }
                if (sckRecArmed)
                {
                    NativeMac.SckSetRecordMinPts(activateHostSec);
                }

                if (step == 1)
                {
                    firstDifferentTabRequestNs = activateNs;
                    AddMarker("first_different_tab_request", stream: tabIdx, isProxy: false, value: (activateNs - allTasksDoneNs) / 1e6);
                }

                AddMarker("tab_activate", stream: tabIdx, isProxy: true, count: step);
                SetActiveTab(tabIdx);
                gpuState.BeginTabReturnWatch(tabIdx, activateNs);
                projects.ActivateItem(ids[tabIdx]);
                var actEndNs = NativeSample.MonotonicNowNs();
                var actUiAfter = GC.GetAllocatedBytesForCurrentThread();
                var actProcAfter = GC.GetTotalAllocatedBytes(false);
                RecordProcessCheckpoint($"tab_{tabIdx}_after_activate", tabIdx);

                // Ordinary MarkdownView verification on ALL 5 tabs (no TranscriptView anywhere).
                var waitProcBefore = GC.GetTotalAllocatedBytes(false);
                var waitStartNs = NativeSample.MonotonicNowNs();

                var pollTotalCalls = 0;
                var pollUnsuccessfulCalls = 0;
                ulong pollSyncNs = 0;
                long pollSyncUiAlloc = 0;
                long pollUnsuccessfulUiAlloc = 0;
                long pollFinalSuccessUiAlloc = 0;
                TabReadySnapshot snap = default;
                var ok = false;
                var deadlineHost = NativeMac.HostTimeSec() + 6.0;

                while (true)
                {
                    var pT0 = NativeSample.MonotonicNowNs();
                    var pU0 = GC.GetAllocatedBytesForCurrentThread();
                    var passed = CheckTabViewReadyNoCreate(window, streamModels[tabIdx], observedBlocks[tabIdx], texts[tabIdx], out snap);
                    var pU1 = GC.GetAllocatedBytesForCurrentThread();
                    var pT1 = NativeSample.MonotonicNowNs();

                    pollTotalCalls++;
                    pollSyncNs += (pT1 >= pT0 ? pT1 - pT0 : 0UL);
                    var dU = pU1 - pU0;
                    pollSyncUiAlloc += dU;

                    if (passed)
                    {
                        pollFinalSuccessUiAlloc = dU;
                        ok = true;
                        break;
                    }

                    pollUnsuccessfulCalls++;
                    pollUnsuccessfulUiAlloc += dU;

                    if (NativeMac.HostTimeSec() >= deadlineHost)
                    {
                        break;
                    }
                    await Task.Delay(1);
                }

                var verifiedNs = NativeSample.MonotonicNowNs();
                var waitProcAfter = GC.GetTotalAllocatedBytes(false);
                var verifiedHostSec = enableSck ? NativeMac.HostTimeSec() : 0.0;
                var obsT0 = NativeSample.MonotonicNowNs();
                var obsU0 = GC.GetAllocatedBytesForCurrentThread();
                var activeAfter = FindActiveAgentView(window, streamModels[tabIdx]);
                var viewIdAfter = activeAfter is not null ? viewTracker.Observe(activeAfter, "stream", tabIdx) : 0;
                var obsU1 = GC.GetAllocatedBytesForCurrentThread();
                var obsT1 = NativeSample.MonotonicNowNs();
                if (viewIdAfter <= 0)
                {
                    throw new InvalidOperationException($"Tab {tabIdx} view missing from visual tree after ActivateItem.");
                }
                lastObservedStreamViewIds[tabIdx] = viewIdAfter;
                var recreatedThisReturn = viewIdAfter != viewIdBefore;
                lastViewVerifiedNs = verifiedNs;
                views.Add(ok);
                RecordProcessCheckpoint($"tab_{tabIdx}_verified", tabIdx);

                var sckTriggered = false;
                double? sckLatencyPtsMs = null;
                double? sckLatencyCbMs = null;
                var sckChangedPixels = 0;
                var sckMeanAbsDiff = 0.0;
                long sckFrameSeq = 0;
                var sckRoiNonBgPixels = 0;
                var sckRoiLumaStdDev = 0.0;
                var sckTailMatchFound = false;
                double? sckFirstTailChangedPtsMs = null;
                double? sckFirstTargetContentPtsMs = null;
                double? sckFirstTargetContentCbMs = null;
                var sckIntermediateFrames = 0;
                var sckRecordedFrames = 0;
                var sckBufferOverflow = 0;
                var sckSettledTailNonBgPx = 0;
                var sckSettledTailDiffPrePx = 0;
                var sckTargetDiffSettledPx = 0;
                var sckTargetDiffPrePx = 0;
                var sckSavedPpmPath = "";

                if (enableSck && sckStarted)
                {
                    if (sckWatchArmed && step >= 1)
                    {
                        NativeMac.E2EWatchResult wr = default;
                        var gotSck = await WaitUntilAsync(() => NativeMac.SckPollWatch(out wr) != 0, 2000, pollMs: 1);
                        NativeMac.SckCancelWatch();
                        if (gotSck && wr.Triggered != 0)
                        {
                            sckTriggered = true;
                            sckLatencyPtsMs = (wr.TriggerPtsSec - activateHostSec) * 1000.0;
                            sckLatencyCbMs = (wr.TriggerCbSec - activateHostSec) * 1000.0;
                            sckChangedPixels = wr.ChangedPixels;
                            sckMeanAbsDiff = wr.MeanAbsDiff;
                            sckFrameSeq = wr.FrameSeq;
                        }
                        if (gpuState.GetTabFirstRenderNs(tabIdx) == 0)
                        {
                            await WaitUntilAsync(() => gpuState.GetTabFirstRenderNs(tabIdx) > 0, 250, pollMs: 2);
                        }
                    }

                    // Wait 140 ms in SCK mode ONLY (outside memory cohorts) so final Metal target tail settles on screen.
                    await Task.Delay(140);
                    if (NativeMac.SckInspectRoi(260, 60, 900, 680, 8, out var roiStats) != 0 && roiStats.Ok != 0)
                    {
                        sckRoiNonBgPixels = roiStats.NonBgPixels;
                        sckRoiLumaStdDev = roiStats.LumaStdDev;
                    }
                    if (sckRecArmed && step >= 1)
                    {
                        var (tx, ty, tw, th) = ResolveVisibleTimelineTailRectNoCreate(window, streamModels[tabIdx], observedBlocks[tabIdx]);
                        if (NativeMac.SckFinishSwitchMatch(tx, ty, tw, th, 8, 0.005, 128, out var tm) != 0 && tm.Ok != 0)
                        {
                            sckRecordedFrames = tm.RecordedFrames;
                            sckBufferOverflow = tm.BufferOverflow;
                            sckSettledTailNonBgPx = tm.SettledTailNonBgPixels;
                            sckSettledTailDiffPrePx = tm.SettledTailDiffFromPrePixels;
                            if (tm.FirstTailChangedFound != 0)
                            {
                                sckFirstTailChangedPtsMs = (tm.FirstTailChangedPtsSec - activateHostSec) * 1000.0;
                            }
                            if (tm.FirstTargetMatchFound != 0)
                            {
                                sckTailMatchFound = true;
                                sckFirstTargetContentPtsMs = (tm.FirstTargetMatchPtsSec - activateHostSec) * 1000.0;
                                sckFirstTargetContentCbMs = (tm.FirstTargetMatchCbSec - activateHostSec) * 1000.0;
                                sckTargetDiffSettledPx = tm.FirstTargetMatchDiffVsSettledPx;
                                sckTargetDiffPrePx = tm.FirstTargetMatchDiffVsPrePx;
                                sckIntermediateFrames = tm.IntermediateFramesBeforeTarget;
                            }
                        }
                    }

                    // Save settled own-window SCK frame and capture exact layout geometry & computed styles (SCK pass only).
                    var ppmPath = $"{output}.tab{tabIdx}.ppm";
                    if (NativeMac.SckSaveLatestPpm(ppmPath, out _, out _) != 0)
                    {
                        sckSavedPpmPath = ppmPath;
                    }
                    layoutSnapshots.Add(CaptureLayoutStyleSnapshotNoCreate(window, streamModels[tabIdx], tabIdx, observedBlocks[tabIdx], sckSavedPpmPath));
                }

                var firstRenderNs = gpuState.GetTabFirstRenderNs(tabIdx);
                double? firstRenderDelayMs = firstRenderNs >= activateNs && firstRenderNs > 0
                    ? (firstRenderNs - activateNs) / 1e6
                    : null;

                viewDetails.Add(new TabViewCheck(
                    returnStep: step,
                    tabIndex: tabIdx,
                    presentationKind: snap.PresentationKind ?? "markdown_view",
                    activateNs: activateNs,
                    verifiedNs: verifiedNs,
                    durationMs: (verifiedNs - activateNs) / 1e6,
                    firstRenderNs: firstRenderNs,
                    firstRenderDelayMs: firstRenderDelayMs,
                    verified: ok,
                    hasMarkdownView: snap.HasMarkdownView,
                    hasTranscriptView: snap.HasTranscriptView,
                    hasStream: snap.HasStream,
                    sourceLength: snap.SourceLength,
                    sourceMatchesExact: snap.SourceMatchesExact,
                    snapshotBlocks: snap.SnapshotBlocks,
                    snapshotIsComplete: snap.SnapshotIsComplete,
                    totalRowCount: snap.TotalRowCount,
                    realizedRowCount: snap.RealizedRowCount,
                    boundsWidth: snap.BoundsWidth,
                    boundsHeight: snap.BoundsHeight,
                    viewportHeight: snap.ViewportHeight,
                    extentHeight: snap.ExtentHeight,
                    offsetY: snap.OffsetY,
                    isPinnedToBottom: snap.IsPinnedToBottom,
                    tailRealizedNonEmpty: snap.TailRealizedNonEmpty,
                    tailMaxBlockKey: snap.TailMaxBlockKey,
                    tailRealizedCodeBlocks: snap.TailRealizedCodeBlocks,
                    tailRealizedTextSample: snap.TailRealizedTextSample ?? "",
                    sckWatchArmed: sckWatchArmed,
                    sckTriggered: sckTriggered,
                    sckLatencyPtsMs: sckLatencyPtsMs,
                    sckLatencyCbMs: sckLatencyCbMs,
                    sckChangedPixels: sckChangedPixels,
                    sckMeanAbsDiff: sckMeanAbsDiff,
                    sckFrameSeq: sckFrameSeq,
                    layoutVerifiedHostDelayMs: enableSck ? (verifiedHostSec - activateHostSec) * 1000.0 : null,
                    sckRoiNonBgPixels: sckRoiNonBgPixels,
                    sckRoiLumaStdDev: sckRoiLumaStdDev,
                    sckTailMatchFound: sckTailMatchFound,
                    sckFirstTailChangedPtsMs: sckFirstTailChangedPtsMs,
                    sckFirstTargetContentPtsMs: sckFirstTargetContentPtsMs,
                    sckFirstTargetContentCbMs: sckFirstTargetContentCbMs,
                    sckIntermediateFramesBeforeTarget: sckIntermediateFrames,
                    sckRecordedFrames: sckRecordedFrames,
                    sckBufferOverflow: sckBufferOverflow,
                    sckSettledTailNonBgPixels: sckSettledTailNonBgPx,
                    sckSettledTailDiffFromPrePixels: sckSettledTailDiffPrePx,
                    sckTargetDiffVsSettledPx: sckTargetDiffSettledPx,
                    sckTargetDiffVsPrePx: sckTargetDiffPrePx,
                    sckSavedPpmPath: sckSavedPpmPath));

                AddMarker(
                    "tab_view_verified",
                    stream: tabIdx,
                    isProxy: false,
                    flag: ok,
                    value: snap.BoundsHeight,
                    count: snap.SnapshotBlocks,
                    note: snap.PresentationKind ?? "missing");

                var mcpT0 = NativeSample.MonotonicNowNs();
                var mcpU0 = GC.GetAllocatedBytesForCurrentThread();
                CaptureMetalCheckpoint(handle, $"tab_{tabIdx}_verified", tabIndex: tabIdx);
                var mcpU1 = GC.GetAllocatedBytesForCurrentThread();
                var mcpT1 = NativeSample.MonotonicNowNs();

                tabAttributions[step] = new TabAttributionRecord
                {
                    returnStep = step,
                    tabIndex = tabIdx,
                    presentationKind = snap.PresentationKind ?? "markdown_view",
                    wasWarmBeforeActivate = !recreatedThisReturn,
                    originalViewInstanceId = originalStreamViewIds[tabIdx],
                    viewInstanceIdBeforeActivate = viewIdBefore,
                    viewInstanceIdAfterActivate = viewIdAfter,
                    wasRecreatedOnThisReturn = recreatedThisReturn,
                    wasDifferentFromOriginalInstance = viewIdAfter != originalStreamViewIds[tabIdx],
                    activateDurationMs = (actEndNs - activateNs) / 1e6,
                    activateProcAllocBytes = actProcAfter - actProcBefore,
                    activateUiAllocBytes = actUiAfter - actUiBefore,
                    observerLookupDurationMs = (obsT1 - obsT0) / 1e6,
                    observerLookupUiAllocBytes = obsU1 - obsU0,
                    waitDurationMs = (verifiedNs - waitStartNs) / 1e6,
                    waitProcAllocBytes = waitProcAfter - waitProcBefore,
                    pollTotalCalls = pollTotalCalls,
                    pollUnsuccessfulCalls = pollUnsuccessfulCalls,
                    pollSyncDurationMs = pollSyncNs / 1e6,
                    pollSyncUiAllocBytes = pollSyncUiAlloc,
                    pollUnsuccessfulUiAllocBytes = pollUnsuccessfulUiAlloc,
                    pollFinalSuccessUiAllocBytes = pollFinalSuccessUiAlloc,
                    metalCpSyncDurationMs = (mcpT1 - mcpT0) / 1e6,
                    metalCpSyncUiAllocBytes = mcpU1 - mcpU0,
                };
            }

            RecordProcessCheckpoint("after_return_loop");
            weakCheckpoints.Add(viewTracker.CaptureWeakCheckpoint("after_return_loop"));
            AddMarker("after_return_loop", isProxy: false, flag: views.All(x => x));

            // Final model text verification across all 5 streams (never before the first switch!).
            SetPhase(PhaseModelVerify);
            RecordProcessCheckpoint("before_model_verify");
            AddMarker("before_model_verify", isProxy: false);

            var mvProcBefore = GC.GetTotalAllocatedBytes(false);
            var mvUiBefore = GC.GetAllocatedBytesForCurrentThread();
            var mvT0 = NativeSample.MonotonicNowNs();
            var matches = streamModels.Select((m, n) => ReceivedText(m) == texts[n] && m.State == AgentGuiState.Ready).ToArray();
            var mvT1 = NativeSample.MonotonicNowNs();
            var mvUiAfter = GC.GetAllocatedBytesForCurrentThread();
            var mvProcAfter = GC.GetTotalAllocatedBytes(false);

            var modelVerifyAttr = new ModelVerifyAttribution(
                durationMs: (mvT1 - mvT0) / 1e6,
                procAllocBytes: mvProcAfter - mvProcBefore,
                uiAllocBytes: mvUiAfter - mvUiBefore);

            RecordProcessCheckpoint("after_model_verify");
            AddMarker("after_model_verify", isProxy: false, flag: matches.All(x => x) && selected);
            AddMarker("after_verify", isProxy: false, flag: views.All(x => x) && matches.All(x => x) && selected);

            for (var step = 0; step < viewDetails.Count; step++)
            {
                var vd = viewDetails[step];
                var fr = gpuState.GetTabFirstRenderNs(vd.tabIndex);
                if (vd.firstRenderNs == 0 && fr > 0)
                {
                    viewDetails[step] = vd with
                    {
                        firstRenderNs = fr,
                        firstRenderDelayMs = fr >= vd.activateNs ? (fr - vd.activateNs) / 1e6 : null,
                    };
                }
            }

            var scrollChecks = new List<ScrollTabCheck>();
            if (runScrollAndEchoPass)
            {
                SetPhase(PhaseScrollCheck);
                scrollChecks = await RunMarkdownScrollCorrectnessPassAsync(
                    projects, window, streamModels, ids, returnOrder, observedBlocks, texts, enableSck && sckStarted);
                projects.ActivateItem(ids[lastReturnTabIdx]);
                SetActiveTab(lastReturnTabIdx);
                await Task.Delay(120);
            }

            SetPhase(PhasePostReturnHorizon);
            gpuState.MarkPostReturnHorizonStart();

            // Common 12 s tail from task completion in memory mode (or 1.5 s in separate SCK/scroll pass).
            var tailNs = enableSck ? 1_500_000_000UL : (ulong)HorizonAfterAllTasksNs;
            var targetHorizonNs = allTasksDoneNs + tailNs;
            while (true)
            {
                var nowNs = NativeSample.MonotonicNowNs();
                if (nowNs >= targetHorizonNs) break;
                var remMs = (int)Math.Min(100, Math.Max(5, (long)((targetHorizonNs - nowNs) / 1_000_000UL)));
                await Task.Delay(remMs);
            }

            var horizonNs = NativeSample.MonotonicNowNs();
            var activeIsLastAtHorizon = project.ActiveItemId == ids[lastReturnTabIdx];
            var focusedAtHorizon = window.IsActive;
            var postVerifyMarginMs = (horizonNs - lastViewVerifiedNs) / 1e6;
            RecordProcessCheckpoint("horizon_reached");
            weakCheckpoints.Add(viewTracker.CaptureWeakCheckpoint("horizon_reached"));
            CaptureMetalCheckpoint(handle, "horizon_reached", tabIndex: lastReturnTabIdx);
            AddMarker(
                "horizon_reached",
                isProxy: false,
                flag: activeIsLastAtHorizon && focusedAtHorizon,
                value: postVerifyMarginMs,
                note: $"activeLast={activeIsLastAtHorizon},lastTab={lastReturnTabIdx},focused={focusedAtHorizon}");

            RecordUiSample(project);

            // Capture horizon control counts on the active last tab (after horizon_reached, outside primary window).
            var (horizonLogicalCount, horizonVisualCount) = CaptureControlCountsNoCreate(window, streamModels[lastReturnTabIdx]);

            await inProcCts.CancelAsync();
            inProcThread?.Join(timeout: TimeSpan.FromSeconds(5));

            await observerCts.CancelAsync();
            if (observerTask is not null)
            {
                try { await observerTask; } catch (OperationCanceledException) { }
            }

            // Separate functional composer focus + visible text echo check AFTER horizon in SCK pass ONLY (own window only).
            ComposerEchoCheck? composerEchoCheck = null;
            if (runScrollAndEchoPass)
            {
                SetPhase(PhaseComposerEcho);
                composerEchoCheck = await RunComposerFocusAndEchoCheckAsync(
                    window, streamModels[lastReturnTabIdx], enableSck && sckStarted, $"{output}.composer_echo.ppm");
            }

            if (sckStarted)
            {
                NativeMac.SckStop();
                sckStarted = false;
            }

            for (var step = 0; step < viewDetails.Count; step++)
            {
                var vd = viewDetails[step];
                var fr = gpuState.GetTabFirstRenderNs(vd.tabIndex);
                if (vd.firstRenderNs == 0 && fr > 0)
                {
                    viewDetails[step] = vd with
                    {
                        firstRenderNs = fr,
                        firstRenderDelayMs = fr >= vd.activateNs ? (fr - vd.activateNs) / 1e6 : null,
                    };
                }
            }

            var recordedInProc = Volatile.Read(ref inProcCount);
            using (var sw = new StreamWriter(output + ".inproc.jsonl", append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                for (var idx = 0; idx < recordedInProc; idx++)
                {
                    sw.WriteLine(JsonSerializer.Serialize(inProcBuffer[idx], OutputContext.Default.InProcVmSample));
                }
            }

            var gpuSnapshot = gpuState.SnapshotFrames();
            using (var sw = new StreamWriter(output + ".gpuframes.jsonl", append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                for (var idx = 0; idx < gpuSnapshot.Frames.Length; idx++)
                {
                    sw.WriteLine(JsonSerializer.Serialize(gpuSnapshot.Frames[idx], OutputContext.Default.GpuFrameRecord));
                }
            }

            var allocAtHorizon = GC.GetTotalAllocatedBytes(false);
            var renderer = new RendererInfo(
                platformImplName,
                metalDevice,
                isLowPower != 0,
                isHeadless != 0,
                geo.Scale,
                renderScaling,
                geo.WinWidth,
                geo.WinHeight,
                geo.WindowId,
                selfStartAbstime);

            List<PhaseMarker> snapshotMarkers;
            lock (markerLock)
            {
                snapshotMarkers = [.. markers];
            }

            var procCheckpoints = new ProcessAllocCheckpoint[procCheckpointCount];
            Array.Copy(procCheckpointBuf, procCheckpoints, procCheckpointCount);

            var gpuSummary = new GpuProbeSummary(
                purgePolicyEnabled: false,
                oneShotArmedNs: oneShotArmedNs,
                oneShotExecutedCount: gpuSnapshot.OneShotExecutedCount,
                purgeAttemptedCount: gpuSnapshot.PurgeAttemptedCount,
                totalFramesObserved: gpuSnapshot.TotalFramesObserved,
                framesDroppedOverflow: gpuSnapshot.OverflowCount,
                postReturnHorizonFrames: gpuSnapshot.PostReturnHorizonFrames,
                leaseMissingCount: gpuSnapshot.LeaseMissingCount,
                grContextMissingCount: gpuSnapshot.GrContextMissingCount,
                oneShotFrame: gpuSnapshot.OneShotFrame,
                lastStreamFrameNs: gpuSnapshot.LastStreamFrameNs,
                tabFirstRenderNs: gpuSnapshot.TabFirstRenderNs,
                inProcVmSamplesRecorded: recordedInProc,
                inProcVmSamplesOverflow: Volatile.Read(ref inProcOverflow),
                drawableIdentityDisclosedLimit: "CAMetalLayer does not expose live CAMetalDrawable or IOSurface identity without calling nextDrawable (forbidden) or private swizzling (forbidden); SkSurface.Handle is recorded as a Skia-surface proxy only.");

            var observedViews = viewTracker.SnapshotRecords();
            var productionStyleSummary = new ProductionStyleSummary(
                declaredArm: arm,
                uniqueViewsObserved: observedViews.Length,
                seedViewsObserved: observedViews.Count(r => r.role == "seed"),
                streamViewsObserved: observedViews.Count(r => r.role == "stream"),
                horizonActiveLogicalDescendantCount: horizonLogicalCount,
                horizonActiveVisualDescendantCount: horizonVisualCount,
                records: observedViews);

            var registrySummary = new WeakViewSummary(
                warmHiddenCap: 2,
                originalSeedViewIds: originalSeedViewIds,
                originalStreamViewIds: originalStreamViewIds,
                earlyTab0Return: earlyReturnTab0,
                weakCheckpoints: weakCheckpoints);

            var report = new StyleScopeReport(
                mode: enableSck ? "a7-sck-scroll" : "a7-production",
                arm: arm,
                returnOrderName: returnOrderName,
                returnOrder: returnOrder,
                warmHiddenCap: 2,
                useBoundedTranscript: false,
                purgeUnlockedOnCompletion: false,
                preReturnIdleMs: PreReturnIdleMs,
                settleAfterTasksMs: SettleAfterTasksMs,
                horizonAfterAllTasksMs: (int)(tailNs / 1_000_000UL),
                ticks: ticks,
                intervalMs: interval,
                staggerMs: stagger,
                sckEnabled: enableSck,
                sckStarted: enableSck && string.IsNullOrEmpty(sckError),
                sckError: sckError,
                tab0ViewportHeight: tab0ViewportHeight,
                runStartNs: runStartNs,
                starts: starts,
                ends: ends,
                startsNs: startsNs,
                lastDeltaNs: lastDeltaNs,
                promptReturnedNs: promptReturnedNs,
                sendCompletedNs: sendCompletedNs,
                modelSealedNs: modelSealedNs,
                allTasksDoneNs: allTasksDoneNs,
                oneShotArmedNs: oneShotArmedNs,
                firstDifferentTabRequestNs: firstDifferentTabRequestNs,
                horizonNs: horizonNs,
                postVerifyMarginMs: postVerifyMarginMs,
                counts: counts,
                matches: matches,
                views: views,
                viewDetails: viewDetails,
                tabAttributions: tabAttributions,
                modelVerifyAttribution: modelVerifyAttr,
                processCheckpoints: procCheckpoints,
                productionStyleSummary: productionStyleSummary,
                weakViewSummary: registrySummary,
                layoutSnapshots: layoutSnapshots,
                scrollChecks: scrollChecks,
                composerEchoCheck: composerEchoCheck,
                selected: selected,
                activeIsLastAtHorizon: activeIsLastAtHorizon,
                lastReturnTabIndex: lastReturnTabIdx,
                focused: focused,
                focusedAtHorizon: focusedAtHorizon,
                lostFocus: lostFocus,
                allocAtStart: allocAtStart,
                allocAtEnd: allocAtEnd,
                allocAtHorizon: allocAtHorizon,
                renderer: renderer,
                metalCheckpoints: metalCheckpoints,
                gpuProbe: gpuSummary,
                markers: snapshotMarkers,
                samples: samples);

            await File.WriteAllTextAsync(
                output + ".json",
                JsonSerializer.Serialize(report, OutputContext.Default.StyleScopeReport),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            var scrollOk = !runScrollAndEchoPass || (scrollChecks.Count == 4 && scrollChecks.All(s => s.passed));
            var echoOk = !runScrollAndEchoPass || (composerEchoCheck is not null && composerEchoCheck.passed);
            var okAll = selected
                && activeIsLastAtHorizon
                && focused
                && focusedAtHorizon
                && lostFocus == 0
                && views.All(x => x)
                && matches.All(x => x)
                && counts.All(x => x == ticks)
                && modelSealedNs.All(x => x > 0)
                && gpuSnapshot.OneShotExecutedCount == 1
                && gpuSnapshot.PurgeAttemptedCount == 0
                && gpuSnapshot.GrContextMissingCount == 0
                && gpuSnapshot.LeaseMissingCount == 0
                && scrollOk
                && echoOk;
            return okAll ? 0 : 1;
        }
        finally
        {
            if (sckStarted)
            {
                try { NativeMac.SckStop(); } catch { }
            }
            await inProcCts.CancelAsync();
            inProcThread?.Join(timeout: TimeSpan.FromSeconds(5));
            await observerCts.CancelAsync();
            if (observerTask is not null)
            {
                try { await observerTask; } catch { }
            }
            factory.ConfigureNext = null;
            await PumpUiAsync(250);
            window.Content = null;
            window.Close();
            foreach (var model in models) model.Dispose();
            await PumpUiAsync(150);
            SafeDeleteDir(projectRoot);
        }
    }

    private sealed class ViewIdBox(int id)
    {
        public int Id { get; } = id;
    }

    private sealed class WeakViewTracker
    {
        private readonly ConditionalWeakTable<AgentGuiTabView, ViewIdBox> _ids = new();
        private readonly List<(int ViewId, string Role, int Index, WeakReference<AgentGuiTabView> WeakRef)> _weakRefs = [];
        private readonly Dictionary<int, ObservedViewStyleRecord> _records = new();
        private readonly Dictionary<(string Role, int Index), WeakReference<AgentGuiTabView>> _latestBySlot = new();
        private int _nextId;

        public int Observe(AgentGuiTabView view, string role, int index)
        {
            if (!_ids.TryGetValue(view, out var box))
            {
                var id = Interlocked.Increment(ref _nextId);
                box = new ViewIdBox(id);
                _ids.Add(view, box);
                var wr = new WeakReference<AgentGuiTabView>(view);
                _weakRefs.Add((id, role, index, wr));
                _records[id] = CaptureStyleRecord(id, role, index, view);
            }
            _latestBySlot[(role, index)] = new WeakReference<AgentGuiTabView>(view);
            return box.Id;
        }

        public bool IsLatestWeakAlive(string role, int index) =>
            _latestBySlot.TryGetValue((role, index), out var wr) && wr.TryGetTarget(out _);

        public int CountWeakAliveByRole(string role)
        {
            var alive = 0;
            for (var i = 0; i < _weakRefs.Count; i++)
            {
                if (_weakRefs[i].Role == role && _weakRefs[i].WeakRef.TryGetTarget(out _))
                {
                    alive++;
                }
            }
            return alive;
        }

        public WeakSurvivorCheckpoint CaptureWeakCheckpoint(string stage)
        {
            var aliveSeeds = new List<int>();
            var aliveStreams = new List<int>();
            var totalAlive = 0;
            for (var i = 0; i < _weakRefs.Count; i++)
            {
                var (vid, role, idx, wr) = _weakRefs[i];
                if (!wr.TryGetTarget(out _)) continue;
                totalAlive++;
                if (role == "seed") aliveSeeds.Add(vid);
                else if (role == "stream") aliveStreams.Add(vid);
            }
            return new WeakSurvivorCheckpoint(
                stage: stage,
                tNs: NativeSample.MonotonicNowNs(),
                totalTrackedViews: _weakRefs.Count,
                totalWeakAliveViews: totalAlive,
                weakAliveSeedViewIds: [.. aliveSeeds],
                weakAliveStreamViewIds: [.. aliveStreams]);
        }

        public ObservedViewStyleRecord[] SnapshotRecords() =>
            _records.Values.OrderBy(r => r.viewInstanceId).ToArray();

        private static int CountStyleEntries(IStyle style) => style switch
        {
            Styles s => s.Count,
            StyleInclude inc when inc.Loaded is Styles ls => ls.Count,
            _ => -1,
        };

        private static ObservedViewStyleRecord CaptureStyleRecord(int id, string role, int index, AgentGuiTabView v)
        {
            var header = v.GetLogicalDescendants().OfType<AgentConversationHeaderView>().FirstOrDefault();
            var tray = v.GetLogicalDescendants().OfType<Border>().FirstOrDefault(b => b.Name == "ActivityTray");
            var composerCard = v.GetLogicalDescendants().OfType<Border>().FirstOrDefault(b => b.Name == "ComposerCard");
            var compose = composerCard?.Parent as Control;
            var caption = v.GetLogicalDescendants().OfType<Grid>().FirstOrDefault(g => g.Name == "ComposerFooterCaption");
            var sharedCount = v.Styles.Count > 0 ? CountStyleEntries(v.Styles[0]) : -1;

            return new ObservedViewStyleRecord(
                viewInstanceId: id,
                role: role,
                slotIndex: index,
                viewStylesCount: v.Styles.Count,
                sharedStylesCount: sharedCount,
                headerStylesCount: header?.Styles.Count ?? -1,
                trayStylesCount: tray?.Styles.Count ?? -1,
                composeStylesCount: compose?.Styles.Count ?? -1,
                captionStylesCount: caption?.Styles.Count ?? -1);
        }
    }

    private static AgentGuiTabView? FindActiveAgentView(Window window, AgentGuiTabViewModel model) =>
        window.GetVisualDescendants().OfType<AgentGuiTabView>()
            .FirstOrDefault(v => ReferenceEquals(v.DataContext, model) && v.IsAttachedToVisualTree());

    private static async Task<(AgentGuiTabViewModel Model, int ViewInstanceId)> WaitForNewlyOpenedAgentViewAsync(
        Window window,
        WeakViewTracker tracker,
        List<AgentGuiTabViewModel> existingModels,
        string role,
        int slotIndex)
    {
        AgentGuiTabViewModel? foundModel = null;
        var foundVid = 0;
        var ok = await WaitUntilAsync(() =>
        {
            foreach (var v in window.GetVisualDescendants().OfType<AgentGuiTabView>())
            {
                if (!v.IsAttachedToVisualTree()) continue;
                if (v.DataContext is AgentGuiTabViewModel m && !existingModels.Contains(m))
                {
                    foundModel = m;
                    foundVid = tracker.Observe(v, role, slotIndex);
                    return true;
                }
            }
            return false;
        }, 10000, pollMs: 2);
        if (!ok || foundModel is null || foundVid <= 0)
        {
            throw new InvalidOperationException($"Newly opened {role}[{slotIndex}] AgentGuiTabView did not attach.");
        }
        return (foundModel, foundVid);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double CaptureTab0ViewportHeightNoCreate(Window window, AgentGuiTabViewModel model)
    {
        var v = FindActiveAgentView(window, model)
            ?? throw new InvalidOperationException("Tab 0 view is not active in visual tree when measuring viewport height.");
        return MeasureTimelineViewportHeight(v);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (int LogicalCount, int VisualCount) CaptureControlCountsNoCreate(Window window, AgentGuiTabViewModel model)
    {
        var v = FindActiveAgentView(window, model);
        return v is not null ? (v.GetLogicalDescendants().Count(), v.GetVisualDescendants().Count()) : (-1, -1);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool CheckTabViewReadyNoCreate(
        Window window,
        AgentGuiTabViewModel model,
        MarkdownBlockViewModel? targetBlock,
        string expectedText,
        out TabReadySnapshot snap)
    {
        var v = FindActiveAgentView(window, model);
        if (v is null)
        {
            snap = default;
            return false;
        }
        return CheckTabViewReady(v, targetBlock, expectedText, out snap);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (int X, int Y, int W, int H) ResolveVisibleTimelineTailRectNoCreate(
        Window window,
        AgentGuiTabViewModel model,
        MarkdownBlockViewModel? targetBlock)
    {
        var v = FindActiveAgentView(window, model);
        if (v is not null)
        {
            var bm = v.GetVisualDescendants().OfType<BoundMarkdown>()
                .FirstOrDefault(x => targetBlock is null || ReferenceEquals(x.Block, targetBlock));
            // For ordinary MarkdownView, the visible timeline viewport is the ancestor ScrollViewer (NOT bm.Bounds.Height which is ~26,000 pt).
            Visual? target = bm is not null ? (Visual?)FindAncestorScrollViewer(bm) ?? bm : null;
            if (target is not null && target.Bounds.Width > 60 && target.Bounds.Height > 80)
            {
                var pt = target.TranslatePoint(new Point(0, 0), window);
                if (pt is { } p)
                {
                    var x = (int)Math.Round(p.X) + 8;
                    var w = (int)Math.Round(target.Bounds.Width) - 24;
                    var totalH = (int)Math.Round(target.Bounds.Height);
                    var bandH = Math.Min(220, Math.Max(80, totalH / 2));
                    var y = (int)Math.Round(p.Y) + Math.Max(0, totalH - bandH - 8);
                    if (w > 60 && bandH > 40)
                    {
                        return (x, y, w, bandH);
                    }
                }
            }
        }
        return (280, 420, 840, 200);
    }

    private static RectInfo MeasureControlRect(Visual? v, Window window)
    {
        if (v is null || !v.IsAttachedToVisualTree())
        {
            return new RectInfo(false, false, 0, 0, 0, 0);
        }
        var pt = v.TranslatePoint(new Point(0, 0), window);
        return new RectInfo(
            found: true,
            isEffectivelyVisible: v.IsEffectivelyVisible,
            x: pt?.X ?? 0,
            y: pt?.Y ?? 0,
            width: v.Bounds.Width,
            height: v.Bounds.Height);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static TabLayoutStyleSnapshot CaptureLayoutStyleSnapshotNoCreate(
        Window window,
        AgentGuiTabViewModel model,
        int tabIdx,
        MarkdownBlockViewModel? targetBlock,
        string ppmPath)
    {
        var v = FindActiveAgentView(window, model)
            ?? throw new InvalidOperationException($"Tab {tabIdx} missing from visual tree when capturing layout/style snapshot.");
        var logicalCount = v.GetLogicalDescendants().Count();
        var visualCount = v.GetVisualDescendants().Count();
        var header = v.GetLogicalDescendants().OfType<AgentConversationHeaderView>().FirstOrDefault();
        var tray = v.GetLogicalDescendants().OfType<Border>().FirstOrDefault(b => b.Name == "ActivityTray");
        var composerCard = v.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Name == "ComposerCard");
        var compose = composerCard?.Parent as Control;
        var captionControl = v.GetVisualDescendants().OfType<Grid>().FirstOrDefault(g => g.Name == "ComposerFooterCaption");

        var timelineView = v.GetVisualDescendants().OfType<AgentTimelineView>().FirstOrDefault();
        var bm = v.GetVisualDescendants().OfType<BoundMarkdown>()
            .FirstOrDefault(x => targetBlock is null || ReferenceEquals(x.Block, targetBlock));
        var timelineSv = bm is not null ? FindAncestorScrollViewer(bm) : null;
        var composerInput = v.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(t => t.Name == "ComposerInput");
        var sendButton = v.GetVisualDescendants().OfType<Control>().FirstOrDefault(c => c.Name == "SendButton");

        var sharedCount = v.Styles.Count > 0
            ? (v.Styles[0] is Styles sh ? sh.Count : (v.Styles[0] is StyleInclude inc && inc.Loaded is Styles ls ? ls.Count : -1))
            : -1;

        return new TabLayoutStyleSnapshot(
            tabIndex: tabIdx,
            logicalDescendantCount: logicalCount,
            visualDescendantCount: visualCount,
            viewStylesCount: v.Styles.Count,
            sharedStylesCount: sharedCount,
            headerStylesCount: header?.Styles.Count ?? -1,
            trayStylesCount: tray?.Styles.Count ?? -1,
            composeStylesCount: compose?.Styles.Count ?? -1,
            captionStylesCount: captionControl?.Styles.Count ?? -1,
            headerRect: MeasureControlRect(header, window),
            timelineRect: MeasureControlRect(timelineView, window),
            timelineScrollViewerRect: MeasureControlRect(timelineSv, window),
            composerCardRect: MeasureControlRect(composerCard, window),
            composerInputRect: MeasureControlRect(composerInput, window),
            sendButtonRect: MeasureControlRect(sendButton, window),
            composerFooterCaptionRect: MeasureControlRect(captionControl, window),
            composerCardBackground: composerCard?.Background?.ToString() ?? "",
            composerCardBorderBrush: composerCard?.BorderBrush?.ToString() ?? "",
            composerCardBorderThickness: composerCard?.BorderThickness.ToString() ?? "",
            composerCardCornerRadius: composerCard?.CornerRadius.ToString() ?? "",
            composerInputFontSize: composerInput?.FontSize ?? 0,
            composerInputLineHeight: composerInput?.LineHeight ?? 0,
            composerInputForeground: composerInput?.Foreground?.ToString() ?? "",
            sendButtonWidth: sendButton?.Width ?? 0,
            sendButtonHeight: sendButton?.Height ?? 0,
            sckSavedPpmPath: ppmPath);
    }

    private static async Task<ComposerEchoCheck> RunComposerFocusAndEchoCheckAsync(
        Window window,
        AgentGuiTabViewModel model,
        bool sckActive,
        string echoPpmPath)
    {
        const string probeText = "style-scope-echo-check";

        // 1. Capture unfocused ComposerCard border & ComposerInput rect.
        var (foundBefore, unfocusedBorder, rect) = FindActiveAgentView(window, model) is { } v0
            ? (
                v0.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Name == "ComposerCard") is { } card0
                && v0.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(t => t.Name == "ComposerInput") is { } input0
                    ? (true, card0.BorderBrush?.ToString() ?? "", MeasureControlRect(input0, window))
                    : (false, "", new RectInfo(false, false, 0, 0, 0, 0))
              )
            : (false, "", new RectInfo(false, false, 0, 0, 0, 0));

        if (!foundBefore || !rect.found || rect.width < 20 || rect.height < 10)
        {
            return new ComposerEchoCheck(false, probeText, "", "", "", false, false, unfocusedBorder, "", 0, "", false);
        }

        // 2. Focus ComposerInput via ITabContent.FocusContent() on our own window.
        FindActiveAgentView(window, model)?.FocusContent();
        await Task.Delay(100);

        // 3. Arm SCK watch strictly on ComposerInput's own window rect before dispatching in-process TextInputEvent.
        var rx = Math.Max(0, (int)Math.Floor(rect.x) - 2);
        var ry = Math.Max(0, (int)Math.Floor(rect.y) - 2);
        var rw = Math.Max(16, (int)Math.Ceiling(rect.width) + 4);
        var rh = Math.Max(12, (int)Math.Ceiling(rect.height) + 4);

        var watchArmed = false;
        if (sckActive)
        {
            var preSec = NativeMac.HostTimeSec();
            watchArmed = NativeMac.SckArmWatch(rx, ry, rw, rh, preSec, 6, 8) != 0;
        }

        // Dispatch Avalonia TextInputEvent strictly to our own ComposerInput control (zero OS global input).
        var input1 = FindActiveAgentView(window, model)?.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(t => t.Name == "ComposerInput");
        if (input1 is not null)
        {
            input1.RaiseEvent(new TextInputEventArgs
            {
                RoutedEvent = InputElement.TextInputEvent,
                Text = probeText,
                Source = input1,
            });
        }

        await Task.Delay(180);

        var changedPx = 0;
        if (watchArmed)
        {
            NativeMac.E2EWatchResult wr = default;
            var got = await WaitUntilAsync(() => NativeMac.SckPollWatch(out wr) != 0, 1000, pollMs: 5);
            NativeMac.SckCancelWatch();
            if (got && wr.Triggered != 0)
            {
                changedPx = wr.ChangedPixels;
            }
        }

        var savedPpm = "";
        if (sckActive && NativeMac.SckSaveLatestPpm(echoPpmPath, out _, out _) != 0)
        {
            savedPpm = echoPpmPath;
        }

        var v2 = FindActiveAgentView(window, model);
        var card2 = v2?.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Name == "ComposerCard");
        var input2 = v2?.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(t => t.Name == "ComposerInput");
        var presenter2 = input2?.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault(p => p.Name == "PART_TextPresenter");
        var isFocused = input2?.IsFocused ?? false;
        var isFocusWithin = card2?.IsKeyboardFocusWithin ?? false;
        var focusedBorder = card2?.BorderBrush?.ToString() ?? "";
        var boxText = input2?.Text ?? "";
        var presenterText = presenter2?.Text ?? "";

        var modelText = model.InputText ?? "";

        // Clear synthetic probe text.
        if (input2 is not null) input2.Text = "";

        var passed = isFocused
            && isFocusWithin
            && string.Equals(boxText, probeText, StringComparison.Ordinal)
            && string.Equals(modelText, probeText, StringComparison.Ordinal)
            && string.Equals(presenterText, probeText, StringComparison.Ordinal)
            && (!sckActive || changedPx >= 8);

        return new ComposerEchoCheck(
            foundComposer: true,
            probeText: probeText,
            textBoxText: boxText,
            modelInputText: modelText,
            presenterText: presenterText,
            composerInputFocused: isFocused,
            composerCardFocusWithin: isFocusWithin,
            unfocusedCardBorderBrush: unfocusedBorder,
            focusedCardBorderBrush: focusedBorder,
            sckComposerChangedPixels: changedPx,
            sckSavedPpmPath: savedPpm,
            passed: passed);
    }

    private struct TabReadySnapshot
    {
        public string? PresentationKind;
        public bool HasMarkdownView;
        public bool HasTranscriptView;
        public bool HasStream;
        public int SourceLength;
        public bool SourceMatchesExact;
        public int SnapshotBlocks;
        public bool SnapshotIsComplete;
        public int TotalRowCount;
        public int RealizedRowCount;
        public double BoundsWidth;
        public double BoundsHeight;
        public double ViewportHeight;
        public double ExtentHeight;
        public double OffsetY;
        public bool IsPinnedToBottom;
        public bool TailRealizedNonEmpty;
        public int TailMaxBlockKey;
        public int TailRealizedCodeBlocks;
        public string? TailRealizedTextSample;
    }

    private static bool CheckTabViewReady(
        AgentGuiTabView view,
        MarkdownBlockViewModel? targetBlock,
        string expectedText,
        out TabReadySnapshot snap)
    {
        snap = default;
        if (!view.IsEffectivelyVisible || !view.IsAttachedToVisualTree()) return false;

        foreach (var bm in view.GetVisualDescendants().OfType<BoundMarkdown>())
        {
            if (targetBlock is not null && !ReferenceEquals(bm.Block, targetBlock)) continue;
            if (bm.Block is null || bm.Block.Stream is not null) continue;
            if (!string.Equals(bm.Block.StaticText, expectedText, StringComparison.Ordinal)) continue;
            if (bm.Bounds.Height <= 0 || bm.Bounds.Width <= 0) continue;

            // Strictly ordinary MarkdownView on BOTH arms — fail if TranscriptView ever appears.
            if (bm.Child is TranscriptView) continue;
            if (bm.GetVisualDescendants().OfType<TranscriptView>().Any()) continue;

            var mv = bm.GetVisualDescendants().OfType<MarkdownView>().FirstOrDefault();
            if (mv is null || !mv.IsAttachedToVisualTree() || !mv.IsEffectivelyVisible || mv.Bounds.Height <= 0) continue;
            var docSnap = mv.Snapshot;
            if (docSnap is null || !docSnap.IsComplete || docSnap.Count < 240) continue;

            var realized = mv.GetVisualChildren().Count();
            if (realized < 240) continue;

            double vpH = 0, extH = 0, offY = 0;
            var pinned = false;
            var outerSv = FindAncestorScrollViewer(bm);
            if (outerSv is not null)
            {
                vpH = outerSv.Viewport.Height;
                extH = outerSv.Extent.Height;
                offY = outerSv.Offset.Y;
                pinned = extH <= vpH + 4.0 || Math.Abs(extH - vpH - offY) <= 12.0;
            }
            if (!pinned || vpH <= 100.0 || extH <= vpH) continue;

            InspectRealizedBlocks(mv, out var maxKey, out var codeBlocks, out var tailSample, out var nonEmpty);
            if (!nonEmpty || maxKey < expectedText.Length - 4000) continue;

            snap = new TabReadySnapshot
            {
                PresentationKind = "markdown_view",
                HasMarkdownView = true,
                HasTranscriptView = false,
                HasStream = bm.Block.Stream is not null,
                SourceLength = bm.Block.StaticText?.Length ?? 0,
                SourceMatchesExact = true,
                SnapshotBlocks = docSnap.Count,
                SnapshotIsComplete = docSnap.IsComplete,
                TotalRowCount = docSnap.Count,
                RealizedRowCount = realized,
                BoundsWidth = bm.Bounds.Width,
                BoundsHeight = bm.Bounds.Height,
                ViewportHeight = vpH,
                ExtentHeight = extH,
                OffsetY = offY,
                IsPinnedToBottom = pinned,
                TailRealizedNonEmpty = nonEmpty,
                TailMaxBlockKey = maxKey,
                TailRealizedCodeBlocks = codeBlocks,
                TailRealizedTextSample = tailSample,
            };
            return true;
        }
        return false;
    }

    private static void InspectRealizedBlocks(
        Visual root,
        out int maxBlockKey,
        out int codeBlockViews,
        out string sampleText,
        out bool hasNonEmptyVisibleBlock)
    {
        maxBlockKey = -1;
        codeBlockViews = 0;
        hasNonEmptyVisibleBlock = false;
        string? lastText = null;

        foreach (var bv in root.GetVisualDescendants().OfType<BlockView>())
        {
            if (bv.Bounds.Height <= 0 || bv.Bounds.Width <= 0) continue;
            if (bv.TopKey > maxBlockKey) maxBlockKey = bv.TopKey;
            if (bv is CodeBlockView or DiffBlockView) codeBlockViews++;

            if (bv is CodeBlockView cb && !string.IsNullOrWhiteSpace(cb.Code))
            {
                hasNonEmptyVisibleBlock = true;
                lastText = cb.Code;
            }
            else if (bv is DiffBlockView db && !string.IsNullOrWhiteSpace(db.Code))
            {
                hasNonEmptyVisibleBlock = true;
                lastText = db.Code;
            }
            else
            {
                foreach (var seg in bv.Segments())
                {
                    if (!string.IsNullOrWhiteSpace(seg.Text))
                    {
                        hasNonEmptyVisibleBlock = true;
                        lastText = seg.Text;
                    }
                }
            }
        }

        if (string.IsNullOrEmpty(lastText))
        {
            sampleText = "";
        }
        else
        {
            var trimmed = lastText.Trim().Replace("\r", "").Replace("\n", " ");
            sampleText = trimmed.Length <= 80 ? trimmed : trimmed[^80..];
        }
    }

    private static (int MinKey, int MaxKey, int CodeBlocks, string VisibleViewportText) CollectVisibleMarkdownViewportContent(
        MarkdownView mv,
        ScrollViewer scroller)
    {
        var minKey = int.MaxValue;
        var maxKey = -1;
        var codeBlocks = 0;
        var sb = new StringBuilder(2048);
        var vpH = scroller.Bounds.Height;
        var vpW = scroller.Bounds.Width;

        foreach (var bv in mv.GetVisualDescendants().OfType<BlockView>())
        {
            if (bv.Bounds.Height <= 0 || bv.Bounds.Width <= 0) continue;
            if (bv is CodeBlockView or DiffBlockView) codeBlocks++;

            var pt = bv.TranslatePoint(new Point(0, 0), scroller);
            if (pt is not { } p) continue;
            if (p.Y + bv.Bounds.Height < -4.0 || p.Y > vpH + 4.0 || p.X + bv.Bounds.Width < -4.0 || p.X > vpW + 4.0)
            {
                continue;
            }

            if (bv.TopKey < minKey) minKey = bv.TopKey;
            if (bv.TopKey > maxKey) maxKey = bv.TopKey;

            if (sb.Length < 8000)
            {
                if (bv is CodeBlockView cb && !string.IsNullOrEmpty(cb.Code))
                {
                    sb.Append(cb.Code).Append('\n');
                }
                else if (bv is DiffBlockView db && !string.IsNullOrEmpty(db.Code))
                {
                    sb.Append(db.Code).Append('\n');
                }
                else
                {
                    foreach (var seg in bv.Segments())
                    {
                        if (!string.IsNullOrEmpty(seg.Text))
                        {
                            sb.Append(seg.Text).Append('\n');
                        }
                    }
                }
            }
        }

        return (minKey == int.MaxValue ? -1 : minKey, maxKey, codeBlocks, sb.ToString());
    }

    private readonly record struct ScrollInspectResult(
        bool Found,
        double OffsetY,
        double ExtentHeight,
        double ViewportHeight,
        int RowCount,
        int RealizedCount,
        int MinKey,
        int MaxKey,
        int CodeBlocks,
        bool IsPinnedToBottom,
        string VisibleText,
        bool SourceRetained);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ScrollMarkdownActionNoCreate(
        Window window,
        AgentGuiTabViewModel model,
        MarkdownBlockViewModel? block,
        string action)
    {
        var v = FindActiveAgentView(window, model);
        if (v is null) return false;
        var bm = v.GetVisualDescendants().OfType<BoundMarkdown>()
            .FirstOrDefault(x => ReferenceEquals(x.Block, block));
        if (bm is null) return false;
        var scroller = FindAncestorScrollViewer(bm);
        if (scroller is null) return false;
        if (action == "top")
        {
            scroller.Offset = new Vector(0, 0);
        }
        else if (action == "middle")
        {
            var mid = Math.Max(0.0, (scroller.Extent.Height - scroller.Viewport.Height) * 0.5);
            scroller.Offset = new Vector(0, mid);
        }
        else if (action == "end")
        {
            scroller.ScrollToEnd();
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ScrollInspectResult InspectMarkdownScrollStateNoCreate(
        Window window,
        AgentGuiTabViewModel model,
        MarkdownBlockViewModel? block,
        string expectedText)
    {
        var v = FindActiveAgentView(window, model);
        if (v is null)
        {
            return new ScrollInspectResult(false, 0, 0, 0, 0, 0, -1, -1, 0, false, "", false);
        }
        var bm = v.GetVisualDescendants().OfType<BoundMarkdown>()
            .FirstOrDefault(x => ReferenceEquals(x.Block, block));
        if (bm is null || bm.Child is TranscriptView)
        {
            return new ScrollInspectResult(false, 0, 0, 0, 0, 0, -1, -1, 0, false, "", false);
        }
        var mv = bm.GetVisualDescendants().OfType<MarkdownView>().FirstOrDefault();
        var scroller = FindAncestorScrollViewer(bm);
        if (mv is null || scroller is null)
        {
            return new ScrollInspectResult(false, 0, 0, 0, 0, 0, -1, -1, 0, false, "", false);
        }
        var (minKey, maxKey, codeBlocks, visibleText) = CollectVisibleMarkdownViewportContent(mv, scroller);
        var sourceRetained = string.Equals(bm.Block?.StaticText, expectedText, StringComparison.Ordinal);
        var maxOff = Math.Max(0.0, scroller.Extent.Height - scroller.Viewport.Height);
        var atBottom = Math.Abs(maxOff - scroller.Offset.Y) <= 12.0;
        return new ScrollInspectResult(
            true,
            scroller.Offset.Y,
            scroller.Extent.Height,
            scroller.Viewport.Height,
            mv.Snapshot?.Count ?? 0,
            mv.GetVisualChildren().Count(),
            minKey,
            maxKey,
            codeBlocks,
            atBottom,
            visibleText,
            sourceRetained);
    }

    private static async Task<List<ScrollTabCheck>> RunMarkdownScrollCorrectnessPassAsync(
        IProjectService projects,
        Window window,
        List<AgentGuiTabViewModel> streamModels,
        List<string> ids,
        int[] returnOrder,
        MarkdownBlockViewModel?[] observedBlocks,
        string[] texts,
        bool sckActive)
    {
        var results = new List<ScrollTabCheck>(4);

        for (var step = 1; step < returnOrder.Length; step++)
        {
            var tabIdx = returnOrder[step];
            projects.ActivateItem(ids[tabIdx]);
            await WaitUntilAsync(() => CheckTabViewReadyNoCreate(window, streamModels[tabIdx], observedBlocks[tabIdx], texts[tabIdx], out _), 6000, pollMs: 5);
            await Task.Delay(80);

            var headProbe = ExtractCleanToken(texts[tabIdx], 0, 120);
            var tailProbe = ExtractCleanToken(texts[tabIdx], texts[tabIdx].Length - 180, 180);
            var stages = new List<ScrollStageCheck>(4);
            var sourceRetained = false;

            async Task<ScrollStageCheck> CaptureStageAsync(string stageName, string? scrollAction, string? expectedToken, bool expectAtTop, bool expectAtBottom)
            {
                var armed = false;
                if (scrollAction is not null && sckActive)
                {
                    var preSec = NativeMac.HostTimeSec();
                    armed = NativeMac.SckArmWatch(260, 60, 900, 680, preSec, 6, 32) != 0;
                }

                if (scrollAction is not null)
                {
                    ScrollMarkdownActionNoCreate(window, streamModels[tabIdx], observedBlocks[tabIdx], scrollAction);
                }
                await Task.Delay(160);

                var changedPx = 0;
                if (armed)
                {
                    NativeMac.E2EWatchResult wr = default;
                    var got = await WaitUntilAsync(() => NativeMac.SckPollWatch(out wr) != 0, 800, pollMs: 5);
                    NativeMac.SckCancelWatch();
                    if (got && wr.Triggered != 0) changedPx = wr.ChangedPixels;
                }

                var nonBg = 0;
                var lumaStd = 0.0;
                if (sckActive && NativeMac.SckInspectRoi(260, 60, 900, 680, 8, out var st) != 0 && st.Ok != 0)
                {
                    nonBg = st.NonBgPixels;
                    lumaStd = st.LumaStdDev;
                }

                var insp = InspectMarkdownScrollStateNoCreate(window, streamModels[tabIdx], observedBlocks[tabIdx], texts[tabIdx]);
                sourceRetained = insp.SourceRetained;
                var maxOff = Math.Max(0.0, insp.ExtentHeight - insp.ViewportHeight);
                var atTop = insp.OffsetY <= 4.0;
                var atBottom = Math.Abs(maxOff - insp.OffsetY) <= 12.0;
                var tokenMatched = string.IsNullOrEmpty(expectedToken) || insp.VisibleText.Contains(expectedToken, StringComparison.Ordinal);
                var sample = insp.VisibleText.Trim().Replace("\r", "").Replace("\n", " ");
                if (sample.Length > 100) sample = sample[..100];

                var stageOk = insp.Found
                    && insp.ExtentHeight > insp.ViewportHeight
                    && insp.RealizedCount >= 240
                    && (!expectAtTop || (atTop && insp.MinKey >= 0 && insp.MinKey <= 250))
                    && (!expectAtBottom || (atBottom && insp.IsPinnedToBottom && insp.MaxKey >= texts[tabIdx].Length - 4000))
                    && (string.IsNullOrEmpty(expectedToken) || tokenMatched)
                    && (!sckActive || nonBg > 200)
                    && (scrollAction is null || !sckActive || changedPx > 0);

                return new ScrollStageCheck(
                    stage: stageName,
                    offsetY: insp.OffsetY,
                    extentHeight: insp.ExtentHeight,
                    viewportHeight: insp.ViewportHeight,
                    rowCount: insp.RowCount,
                    realizedCount: insp.RealizedCount,
                    minBlockKey: insp.MinKey,
                    maxBlockKey: insp.MaxKey,
                    codeBlockViews: insp.CodeBlocks,
                    isPinnedToBottom: insp.IsPinnedToBottom,
                    expectedToken: expectedToken ?? "",
                    tokenMatched: tokenMatched,
                    sckChangedPixels: changedPx,
                    sckRoiNonBgPixels: nonBg,
                    sckRoiLumaStdDev: lumaStd,
                    textSample: sample,
                    passed: stageOk);
            }

            stages.Add(await CaptureStageAsync("initial_bottom", null, tailProbe, expectAtTop: false, expectAtBottom: true));
            stages.Add(await CaptureStageAsync("scroll_top", "top", headProbe, expectAtTop: true, expectAtBottom: false));
            stages.Add(await CaptureStageAsync("scroll_middle", "middle", null, expectAtTop: false, expectAtBottom: false));
            stages.Add(await CaptureStageAsync("scroll_back_to_end", "end", tailProbe, expectAtTop: false, expectAtBottom: true));

            var sawCodeBlocks = stages.Sum(s => s.codeBlockViews) > 0;
            var allStagesPassed = stages.All(s => s.passed) && sourceRetained && sawCodeBlocks;
            results.Add(new ScrollTabCheck(
                tabIndex: tabIdx,
                presentationKind: "markdown_view",
                fullSourceRetained: sourceRetained,
                passed: allStagesPassed,
                note: sawCodeBlocks ? "code_blocks_observed" : "no_code_blocks_observed",
                stages: stages));
        }

        return results;
    }

    private static string ExtractCleanToken(string text, int start, int length)
    {
        start = Math.Clamp(start, 0, Math.Max(0, text.Length - 1));
        length = Math.Min(length, text.Length - start);
        var slice = text.Substring(start, length);
        foreach (var rawLine in slice.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length < 14) continue;
            if (line.StartsWith("```", StringComparison.Ordinal)) continue;
            if (line.StartsWith('#') || line.StartsWith('-') || line.StartsWith('+')) continue;
            return line.Length > 24 ? line[..24] : line;
        }
        return "";
    }

    private static ScrollViewer? FindAncestorScrollViewer(Visual visual)
    {
        foreach (var anc in visual.GetVisualAncestors())
        {
            if (anc is ScrollViewer sv) return sv;
        }
        return null;
    }

    private static double MeasureTimelineViewportHeight(AgentGuiTabView tabView)
    {
        foreach (var sv in tabView.GetVisualDescendants().OfType<ScrollViewer>())
        {
            if (sv.Name == "PART_ScrollViewer" && sv.Viewport.Height > 120.0)
            {
                return Math.Floor(sv.Viewport.Height);
            }
        }
        foreach (var sv in tabView.GetVisualDescendants().OfType<ScrollViewer>())
        {
            if (sv.Viewport.Height > 200.0)
            {
                return Math.Floor(sv.Viewport.Height);
            }
        }
        return 600.0;
    }

    private static string ReceivedText(AgentGuiTabViewModel model) =>
        string.Concat(model.Timeline.OfType<AssistantTurnItem>()
            .SelectMany(t => t.Segments).OfType<MarkdownSegment>().Select(s => s.Block.StaticText ?? s.Block.Text));

    private static async Task<(AgentGuiTabViewModel Model, string ItemId, int ViewInstanceId)> OpenSeedAgentTabAsync(
        FakeAcpSessionFactory factory,
        Window window,
        WeakViewTracker tracker,
        List<AgentGuiTabViewModel> models,
        int seedIndex,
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
        var (model, viewId) = await WaitForNewlyOpenedAgentViewAsync(window, tracker, models, "seed", seedIndex);
        models.Add(model);
        if (!await WaitUntilAsync(() => model.State == AgentGuiState.Ready, 30000))
        {
            throw new InvalidOperationException("Agent tab did not reach Ready state.");
        }
        await PumpUiAsync(150);
        return (model, item.Id, viewId);
    }

    private static async Task PumpUiAsync(int ms)
    {
        var end = NativeMac.HostTimeSec() + ms / 1000.0;
        while (NativeMac.HostTimeSec() < end)
        {
            await Task.Delay(10);
        }
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> predicate, int timeoutMs, int pollMs = 2)
    {
        if (predicate()) return true;
        var deadline = NativeMac.HostTimeSec() + timeoutMs / 1000.0;
        while (NativeMac.HostTimeSec() < deadline)
        {
            if (predicate()) return true;
            await Task.Delay(pollMs);
        }
        return predicate();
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

    internal sealed class GpuProbeState
    {
        private readonly GpuFrameRecord[] _frames;
        private readonly ulong[] _tabActivateNs = new ulong[5];
        private readonly ulong[] _tabFirstRenderNs = new ulong[5];

        private int _phaseId;
        private int _activeTab = -1;
        private int _activeReturnTab = -1;
        private int _oneShotArmed;
        private int _oneShotExecuted;
        private int _frameSeq;
        private int _overflowCount;
        private int _postReturnHorizonStarted;
        private int _postReturnHorizonFrames;
        private int _leaseMissingCount;
        private int _grContextMissingCount;
        private long _lastStreamFrameNs;
        private int _oneShotFrameSlot = -1;
        private GpuFrameRecord _oneShotFrameFallback;
        private int _hasOneShotFrameFallback;

        public GpuProbeState(int capacity)
        {
            _frames = new GpuFrameRecord[capacity];
        }

        public void SetPhase(int phaseId) => Volatile.Write(ref _phaseId, phaseId);
        public void SetActiveTab(int tabIdx) => Volatile.Write(ref _activeTab, tabIdx);

        public ulong ArmOneShot()
        {
            var nowNs = NativeSample.MonotonicNowNs();
            Volatile.Write(ref _oneShotArmed, 1);
            return nowNs;
        }

        public void BeginTabReturnWatch(int tabIdx, ulong activateNs)
        {
            if ((uint)tabIdx < 5)
            {
                Volatile.Write(ref _tabActivateNs[tabIdx], activateNs);
                Volatile.Write(ref _activeReturnTab, tabIdx);
            }
        }

        public ulong GetTabFirstRenderNs(int tabIdx) =>
            (uint)tabIdx < 5 ? Volatile.Read(ref _tabFirstRenderNs[tabIdx]) : 0;

        public void MarkPostReturnHorizonStart() => Volatile.Write(ref _postReturnHorizonStarted, 1);

        public void OnRenderFrame(ImmediateDrawingContext context)
        {
            var tNs = NativeSample.MonotonicNowNs();
            var seq = Interlocked.Increment(ref _frameSeq);
            var phaseId = Volatile.Read(ref _phaseId);
            var activeTab = Volatile.Read(ref _activeTab);
            var returnTab = Volatile.Read(ref _activeReturnTab);

            if (phaseId is PhaseSteadyOverlap or PhaseCompleting)
            {
                Volatile.Write(ref _lastStreamFrameNs, (long)tNs);
            }
            if (Volatile.Read(ref _postReturnHorizonStarted) != 0)
            {
                Interlocked.Increment(ref _postReturnHorizonFrames);
            }
            if ((uint)returnTab < 5)
            {
                var actNs = Volatile.Read(ref _tabActivateNs[returnTab]);
                if (actNs > 0 && tNs >= actNs)
                {
                    Interlocked.CompareExchange(ref _tabFirstRenderNs[returnTab], tNs, 0);
                }
            }

            var isOneShot = false;
            if (Volatile.Read(ref _oneShotArmed) != 0 && Interlocked.CompareExchange(ref _oneShotExecuted, 1, 0) == 0)
            {
                isOneShot = true;
            }

            var hasLease = false;
            var hasGrContext = false;
            var grAbandoned = false;
            var beforeCount = 0;
            long beforeBytes = 0;
            var afterCount = 0;
            long afterBytes = 0;
            long limitBytes = 0;
            long surfaceHandle = 0;

            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature is null)
            {
                Interlocked.Increment(ref _leaseMissingCount);
                Interlocked.Increment(ref _grContextMissingCount);
            }
            else
            {
                using var lease = leaseFeature.Lease();
                hasLease = true;
                surfaceHandle = lease.SkSurface?.Handle.ToInt64() ?? 0;
                var gr = lease.GrContext;
                if (gr is null)
                {
                    Interlocked.Increment(ref _grContextMissingCount);
                }
                else
                {
                    hasGrContext = true;
                    grAbandoned = gr.IsAbandoned;
                    if (grAbandoned)
                    {
                        Interlocked.Increment(ref _grContextMissingCount);
                    }
                    else
                    {
                        gr.GetResourceCacheUsage(out beforeCount, out beforeBytes);
                        limitBytes = gr.GetResourceCacheLimit();
                        afterCount = beforeCount;
                        afterBytes = beforeBytes;
                    }
                }
            }

            var rec = new GpuFrameRecord
            {
                tNs = tNs,
                seq = seq,
                phaseId = phaseId,
                activeTab = activeTab,
                returnTab = returnTab,
                hasLease = hasLease,
                hasGrContext = hasGrContext,
                grAbandoned = grAbandoned,
                isOneShot = isOneShot,
                didAttemptPurge = false,
                beforeCount = beforeCount,
                beforeBytes = beforeBytes,
                afterCount = afterCount,
                afterBytes = afterBytes,
                limitBytes = limitBytes,
                surfaceHandle = surfaceHandle,
            };

            var slot = seq - 1;
            if ((uint)slot < (uint)_frames.Length)
            {
                _frames[slot] = rec;
                if (isOneShot)
                {
                    Volatile.Write(ref _oneShotFrameSlot, slot);
                }
            }
            else
            {
                if (isOneShot)
                {
                    _oneShotFrameFallback = rec;
                    Volatile.Write(ref _hasOneShotFrameFallback, 1);
                }
                Interlocked.Increment(ref _overflowCount);
            }
        }

        public GpuProbeSnapshot SnapshotFrames()
        {
            var total = Volatile.Read(ref _frameSeq);
            var n = Math.Min(total, _frames.Length);
            var copy = new GpuFrameRecord[n];
            for (var i = 0; i < n; i++)
            {
                copy[i] = _frames[i];
            }
            var tabFirst = new ulong[5];
            for (var i = 0; i < 5; i++)
            {
                tabFirst[i] = Volatile.Read(ref _tabFirstRenderNs[i]);
            }
            GpuFrameRecord? oneShotFrame = null;
            var osSlot = Volatile.Read(ref _oneShotFrameSlot);
            if ((uint)osSlot < (uint)copy.Length)
            {
                oneShotFrame = copy[osSlot];
            }
            else if (Volatile.Read(ref _hasOneShotFrameFallback) != 0)
            {
                oneShotFrame = _oneShotFrameFallback;
            }
            return new GpuProbeSnapshot(
                Frames: copy,
                TotalFramesObserved: total,
                OverflowCount: Volatile.Read(ref _overflowCount),
                OneShotExecutedCount: Volatile.Read(ref _oneShotExecuted),
                PurgeAttemptedCount: 0,
                PostReturnHorizonFrames: Volatile.Read(ref _postReturnHorizonFrames),
                LeaseMissingCount: Volatile.Read(ref _leaseMissingCount),
                GrContextMissingCount: Volatile.Read(ref _grContextMissingCount),
                LastStreamFrameNs: (ulong)Math.Max(0L, Volatile.Read(ref _lastStreamFrameNs)),
                OneShotFrame: oneShotFrame,
                TabFirstRenderNs: tabFirst);
        }
    }

    internal sealed record GpuProbeSnapshot(
        GpuFrameRecord[] Frames,
        int TotalFramesObserved,
        int OverflowCount,
        int OneShotExecutedCount,
        int PurgeAttemptedCount,
        int PostReturnHorizonFrames,
        int LeaseMissingCount,
        int GrContextMissingCount,
        ulong LastStreamFrameNs,
        GpuFrameRecord? OneShotFrame,
        ulong[] TabFirstRenderNs);

    internal sealed class GpuProbeControl : Control
    {
        private readonly GpuProbeState _state;

        public GpuProbeControl(GpuProbeState state)
        {
            _state = state;
            HorizontalAlignment = HorizontalAlignment.Stretch;
            VerticalAlignment = VerticalAlignment.Stretch;
            IsHitTestVisible = false;
            Focusable = false;
            ZIndex = 10000;
        }

        public ulong ArmCompletionOneShot()
        {
            var armedNs = _state.ArmOneShot();
            InvalidateVisual();
            return armedNs;
        }

        public override void Render(DrawingContext context)
        {
            var rect = Bounds.Width > 0 && Bounds.Height > 0
                ? new Rect(0, 0, Bounds.Width, Bounds.Height)
                : new Rect(0, 0, 1200, 800);
            context.Custom(new GpuProbeDrawOperation(rect, _state));
        }

        private sealed class GpuProbeDrawOperation(Rect bounds, GpuProbeState state) : ICustomDrawOperation
        {
            public Rect Bounds => bounds;
            public bool Equals(ICustomDrawOperation? other) => false;
            public bool HitTest(Point p) => false;
            public void Dispose() { }
            public void Render(ImmediateDrawingContext context) => state.OnRenderFrame(context);
        }
    }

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

    private static class NativeSample
    {
        private const string Lib = "libsample.dylib";

        [StructLayout(LayoutKind.Sequential)]
        public struct SelfVmInfoStruct
        {
            public ulong TNs;
            public int KernRc;
            public uint ReturnedCount;
            public uint ExpectedRev1Count;
            public uint ExpectedRev3Count;
            public int HasRev1;
            public int HasRev3;
            public ulong PhysFootprint;
            public ulong InternalBytes;
            public ulong ExternalBytes;
            public ulong ReusableBytes;
            public ulong CompressedBytes;
            public ulong PurgeableVolatileResident;
            public ulong PurgeableVolatilePmap;
            public ulong ResidentSize;
            public long LedgerPhysFootprintPeak;
            public long LedgerPurgeableNonvolatile;
            public long LedgerPurgeableVolatile;
            public long LedgerTagGraphicsFootprint;
            public long LedgerTagGraphicsFootprintCompressed;
            public long LedgerTagGraphicsNofootprint;
            public long LedgerTagGraphicsNofootprintCompressed;
            public long LedgerTagMediaFootprint;
            public long LedgerTagNeuralFootprint;
        }

        [DllImport(Lib, EntryPoint = "self_start_abstime")]
        public static extern ulong SelfStartAbstime();

        [DllImport(Lib, EntryPoint = "monotonic_now_ns")]
        public static extern ulong MonotonicNowNs();

        [DllImport(Lib, EntryPoint = "self_vm_info")]
        public static extern int SelfVmInfo(out SelfVmInfoStruct info);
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
        public struct E2EMetalLayerInfo
        {
            public int Ok;
            public int Found;
            public int MetalLayerCount;
            public int IsVisible;
            public ulong MaxDrawableCount;
            public double DrawableW;
            public double DrawableH;
            public double BackingScale;
            public double LayerContentsScale;
            public ulong PixelFormat;
            public int FramebufferOnly;
            public ulong DeviceRegistryId;
            public ulong DeviceCurrentAllocatedSize;
            public ulong DeviceRecommendedMaxWorkingSetSize;
            public int DeviceHasUnifiedMemory;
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
        public struct E2ESckRoiStats
        {
            public int Ok;
            public int Width;
            public int Height;
            public int NonBgPixels;
            public double MeanLuma;
            public double LumaStdDev;
            public long FrameSeq;
            public double PtsSec;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct E2ESckTargetMatchResult
        {
            public int Ok;
            public int RecordedFrames;
            public int BufferOverflow;
            public int TailRectX;
            public int TailRectY;
            public int TailRectW;
            public int TailRectH;
            public int SettledTailNonBgPixels;
            public int SettledTailDiffFromPrePixels;
            public int FirstTailChangedFound;
            public double FirstTailChangedPtsSec;
            public int FirstTailChangedPixels;
            public int FirstTargetMatchFound;
            public double FirstTargetMatchPtsSec;
            public double FirstTargetMatchCbSec;
            public long FirstTargetMatchFrameSeq;
            public int FirstTargetMatchDiffVsSettledPx;
            public int FirstTargetMatchDiffVsPrePx;
            public int IntermediateFramesBeforeTarget;
            public double SettledPtsSec;
            public long SettledFrameSeq;
        }

        [DllImport(Lib, EntryPoint = "e2e_host_time_sec")]
        public static extern double HostTimeSec();

        [DllImport(Lib, EntryPoint = "e2e_metal_device_info", CharSet = CharSet.Ansi)]
        public static extern int GetMetalDeviceInfo(StringBuilder nameBuf, int nameBufLen, out int isLowPower, out int isHeadless);

        [DllImport(Lib, EntryPoint = "e2e_activate_window")]
        public static extern int ActivateWindow(IntPtr handle, out E2EWindowGeometry geo);

        [DllImport(Lib, EntryPoint = "e2e_get_window_geometry")]
        public static extern int GetWindowGeometry(IntPtr handle, out E2EWindowGeometry geo);

        [DllImport(Lib, EntryPoint = "e2e_inspect_metal_layer", CharSet = CharSet.Ansi)]
        public static extern int InspectMetalLayer(IntPtr handle, out E2EMetalLayerInfo info, StringBuilder devNameBuf, int devNameBufLen);

        [DllImport(Lib, EntryPoint = "e2e_metal_device_current_allocated_size")]
        public static extern int GetMetalDeviceCurrentAllocatedSize(out ulong bytes);

        [DllImport(Lib, EntryPoint = "e2e_reset_metal_device_cache")]
        public static extern void ResetMetalDeviceCache();

        [DllImport(Lib, EntryPoint = "e2e_sck_start", CharSet = CharSet.Ansi)]
        public static extern int SckStart(uint windowId, double captureScale, int targetFps, StringBuilder errBuf, int errBufLen);

        [DllImport(Lib, EntryPoint = "e2e_sck_stop")]
        public static extern void SckStop();

        [DllImport(Lib, EntryPoint = "e2e_sck_get_frame_seq")]
        public static extern long SckGetFrameSeq(out int w, out int h, out double pts);

        [DllImport(Lib, EntryPoint = "e2e_sck_arm_watch")]
        public static extern int SckArmWatch(int rx, int ry, int rw, int rh, double minPtsSec, int chanThresh, int minChangedPixels);

        [DllImport(Lib, EntryPoint = "e2e_sck_set_watch_min_pts")]
        public static extern void SckSetWatchMinPts(double minPtsSec);

        [DllImport(Lib, EntryPoint = "e2e_sck_poll_watch")]
        public static extern int SckPollWatch(out E2EWatchResult result);

        [DllImport(Lib, EntryPoint = "e2e_sck_cancel_watch")]
        public static extern void SckCancelWatch();

        [DllImport(Lib, EntryPoint = "e2e_sck_inspect_roi")]
        public static extern int SckInspectRoi(int rx, int ry, int rw, int rh, int bgThresh, out E2ESckRoiStats stats);

        [DllImport(Lib, EntryPoint = "e2e_sck_begin_switch_record")]
        public static extern int SckBeginSwitchRecord(int rx, int ry, int rw, int rh, double minPtsSec);

        [DllImport(Lib, EntryPoint = "e2e_sck_set_record_min_pts")]
        public static extern void SckSetRecordMinPts(double minPtsSec);

        [DllImport(Lib, EntryPoint = "e2e_sck_finish_switch_match")]
        public static extern int SckFinishSwitchMatch(
            int tailX, int tailY, int tailW, int tailH,
            int lumaThresh, double maxMismatchRatio, int minChangeFromPrePixels,
            out E2ESckTargetMatchResult result);

        [DllImport(Lib, EntryPoint = "e2e_sck_save_latest_ppm", CharSet = CharSet.Ansi)]
        public static extern int SckSaveLatestPpm(string path, out int outW, out int outH);
    }
}

internal record RectInfo(
    bool found,
    bool isEffectivelyVisible,
    double x,
    double y,
    double width,
    double height);

internal record TabLayoutStyleSnapshot(
    int tabIndex,
    int logicalDescendantCount,
    int visualDescendantCount,
    int viewStylesCount,
    int sharedStylesCount,
    int headerStylesCount,
    int trayStylesCount,
    int composeStylesCount,
    int captionStylesCount,
    RectInfo headerRect,
    RectInfo timelineRect,
    RectInfo timelineScrollViewerRect,
    RectInfo composerCardRect,
    RectInfo composerInputRect,
    RectInfo sendButtonRect,
    RectInfo composerFooterCaptionRect,
    string composerCardBackground,
    string composerCardBorderBrush,
    string composerCardBorderThickness,
    string composerCardCornerRadius,
    double composerInputFontSize,
    double composerInputLineHeight,
    string composerInputForeground,
    double sendButtonWidth,
    double sendButtonHeight,
    string sckSavedPpmPath);

internal record ComposerEchoCheck(
    bool foundComposer,
    string probeText,
    string textBoxText,
    string modelInputText,
    string presenterText,
    bool composerInputFocused,
    bool composerCardFocusWithin,
    string unfocusedCardBorderBrush,
    string focusedCardBorderBrush,
    int sckComposerChangedPixels,
    string sckSavedPpmPath,
    bool passed);

internal record ObservedViewStyleRecord(
    int viewInstanceId,
    string role,
    int slotIndex,
    int viewStylesCount,
    int sharedStylesCount,
    int headerStylesCount,
    int trayStylesCount,
    int composeStylesCount,
    int captionStylesCount);

internal record ProductionStyleSummary(
    string declaredArm,
    int uniqueViewsObserved,
    int seedViewsObserved,
    int streamViewsObserved,
    int horizonActiveLogicalDescendantCount,
    int horizonActiveVisualDescendantCount,
    ObservedViewStyleRecord[] records);

internal record WeakSurvivorCheckpoint(
    string stage,
    ulong tNs,
    int totalTrackedViews,
    int totalWeakAliveViews,
    int[] weakAliveSeedViewIds,
    int[] weakAliveStreamViewIds);

internal record RendererInfo(
    string platformImpl,
    string metalDevice,
    bool metalIsLowPower,
    bool metalIsHeadless,
    double scale,
    double renderScaling,
    double winWidth,
    double winHeight,
    uint windowId,
    ulong selfStartAbstime);

internal record MetalLayerCheckpoint(
    string stage,
    int? tabIndex,
    ulong tNs,
    bool ok,
    bool found,
    int metalLayerCount,
    bool isVisible,
    ulong maxDrawableCount,
    double drawableWidth,
    double drawableHeight,
    double backingScale,
    double layerContentsScale,
    ulong pixelFormat,
    bool framebufferOnly,
    ulong deviceRegistryId,
    string deviceName,
    ulong deviceCurrentAllocatedSize,
    ulong deviceRecommendedMaxWorkingSetSize,
    bool deviceHasUnifiedMemory);

internal struct ProcessAllocCheckpoint
{
    public string label { get; set; }
    public int? tabIndex { get; set; }
    public ulong tNs { get; set; }
    public long totalAllocatedBytes { get; set; }
    public long uiThreadAllocatedBytes { get; set; }
    public long gcTotalMemory { get; set; }
    public long gcCommittedBytes { get; set; }
    public long gcHeapSizeBytes { get; set; }
    public int gcGen0 { get; set; }
    public int gcGen1 { get; set; }
    public int gcGen2 { get; set; }
    public ulong vmPhysFootprint { get; set; }
    public ulong vmInternalBytes { get; set; }
    public long vmGfxFootprint { get; set; }
    public long vmGfxNofootprint { get; set; }
    public ulong metalDeviceAllocated { get; set; }
    public int? postDetachCompactionCount { get; set; }
}

internal record EarlyTab0ReturnAttribution(
    bool wasWarmBeforeActivate,
    int originalViewInstanceId,
    int viewInstanceIdBeforeActivate,
    int viewInstanceIdAfterActivate,
    bool recreatedOnEarlyReturn,
    ulong activateNs,
    double activateDurationMs,
    long activateProcAllocBytes,
    long activateUiAllocBytes);

internal record WeakViewSummary(
    int warmHiddenCap,
    int[] originalSeedViewIds,
    int[] originalStreamViewIds,
    EarlyTab0ReturnAttribution earlyTab0Return,
    List<WeakSurvivorCheckpoint> weakCheckpoints);

internal struct TabAttributionRecord
{
    public int returnStep { get; set; }
    public int tabIndex { get; set; }
    public string presentationKind { get; set; }
    public bool wasWarmBeforeActivate { get; set; }
    public int originalViewInstanceId { get; set; }
    public int viewInstanceIdBeforeActivate { get; set; }
    public int viewInstanceIdAfterActivate { get; set; }
    public bool wasRecreatedOnThisReturn { get; set; }
    public bool wasDifferentFromOriginalInstance { get; set; }
    public double activateDurationMs { get; set; }
    public long activateProcAllocBytes { get; set; }
    public long activateUiAllocBytes { get; set; }
    public double observerLookupDurationMs { get; set; }
    public long observerLookupUiAllocBytes { get; set; }
    public double waitDurationMs { get; set; }
    public long waitProcAllocBytes { get; set; }
    public int pollTotalCalls { get; set; }
    public int pollUnsuccessfulCalls { get; set; }
    public double pollSyncDurationMs { get; set; }
    public long pollSyncUiAllocBytes { get; set; }
    public long pollUnsuccessfulUiAllocBytes { get; set; }
    public long pollFinalSuccessUiAllocBytes { get; set; }
    public double metalCpSyncDurationMs { get; set; }
    public long metalCpSyncUiAllocBytes { get; set; }
}

internal record ModelVerifyAttribution(
    double durationMs,
    long procAllocBytes,
    long uiAllocBytes);

internal record ScrollStageCheck(
    string stage,
    double offsetY,
    double extentHeight,
    double viewportHeight,
    int rowCount,
    int realizedCount,
    int minBlockKey,
    int maxBlockKey,
    int codeBlockViews,
    bool isPinnedToBottom,
    string expectedToken,
    bool tokenMatched,
    int sckChangedPixels,
    int sckRoiNonBgPixels,
    double sckRoiLumaStdDev,
    string textSample,
    bool passed);

internal record ScrollTabCheck(
    int tabIndex,
    string presentationKind,
    bool fullSourceRetained,
    bool passed,
    string note,
    List<ScrollStageCheck> stages);

internal struct GpuFrameRecord
{
    public ulong tNs { get; set; }
    public int seq { get; set; }
    public int phaseId { get; set; }
    public int activeTab { get; set; }
    public int returnTab { get; set; }
    public bool hasLease { get; set; }
    public bool hasGrContext { get; set; }
    public bool grAbandoned { get; set; }
    public bool isOneShot { get; set; }
    public bool didAttemptPurge { get; set; }
    public int beforeCount { get; set; }
    public long beforeBytes { get; set; }
    public int afterCount { get; set; }
    public long afterBytes { get; set; }
    public long limitBytes { get; set; }
    public long surfaceHandle { get; set; }
}

internal struct InProcVmSample
{
    public ulong tNs { get; set; }
    public int phaseId { get; set; }
    public int activeTab { get; set; }
    public int vmKernRc { get; set; }
    public uint vmReturnedCount { get; set; }
    public int vmHasRev1 { get; set; }
    public int vmHasRev3 { get; set; }
    public ulong physFootprint { get; set; }
    public ulong internalBytes { get; set; }
    public ulong externalBytes { get; set; }
    public ulong reusableBytes { get; set; }
    public ulong compressedBytes { get; set; }
    public ulong purgeableVolatileResident { get; set; }
    public long ledgerPhysFootprintPeak { get; set; }
    public long ledgerPurgeableNonvolatile { get; set; }
    public long ledgerPurgeableVolatile { get; set; }
    public long ledgerGraphicsFootprint { get; set; }
    public long ledgerGraphicsFootprintCompressed { get; set; }
    public long ledgerGraphicsNofootprint { get; set; }
    public long ledgerGraphicsNofootprintCompressed { get; set; }
    public long ledgerMediaFootprint { get; set; }
    public long ledgerNeuralFootprint { get; set; }
    public ulong metalDeviceAllocated { get; set; }
    public int metalDeviceAllocatedValid { get; set; }
    public long gcTotalMemory { get; set; }
    public long gcTotalAllocated { get; set; }
    public long gcCommittedBytes { get; set; }
    public long gcHeapSizeBytes { get; set; }
    public int gcGen0 { get; set; }
    public int gcGen1 { get; set; }
    public int gcGen2 { get; set; }
}

internal record GpuProbeSummary(
    bool purgePolicyEnabled,
    ulong oneShotArmedNs,
    int oneShotExecutedCount,
    int purgeAttemptedCount,
    int totalFramesObserved,
    int framesDroppedOverflow,
    int postReturnHorizonFrames,
    int leaseMissingCount,
    int grContextMissingCount,
    GpuFrameRecord? oneShotFrame,
    ulong lastStreamFrameNs,
    ulong[] tabFirstRenderNs,
    int inProcVmSamplesRecorded,
    int inProcVmSamplesOverflow,
    string drawableIdentityDisclosedLimit);

internal record TabViewCheck(
    int returnStep,
    int tabIndex,
    string presentationKind,
    ulong activateNs,
    ulong verifiedNs,
    double durationMs,
    ulong firstRenderNs,
    double? firstRenderDelayMs,
    bool verified,
    bool hasMarkdownView,
    bool hasTranscriptView,
    bool hasStream,
    int sourceLength,
    bool sourceMatchesExact,
    int snapshotBlocks,
    bool snapshotIsComplete,
    int totalRowCount,
    int realizedRowCount,
    double boundsWidth,
    double boundsHeight,
    double viewportHeight,
    double extentHeight,
    double offsetY,
    bool isPinnedToBottom,
    bool tailRealizedNonEmpty,
    int tailMaxBlockKey,
    int tailRealizedCodeBlocks,
    string tailRealizedTextSample,
    bool sckWatchArmed,
    bool sckTriggered,
    double? sckLatencyPtsMs,
    double? sckLatencyCbMs,
    int sckChangedPixels,
    double sckMeanAbsDiff,
    long sckFrameSeq,
    double? layoutVerifiedHostDelayMs,
    int sckRoiNonBgPixels,
    double sckRoiLumaStdDev,
    bool sckTailMatchFound,
    double? sckFirstTailChangedPtsMs,
    double? sckFirstTargetContentPtsMs,
    double? sckFirstTargetContentCbMs,
    int sckIntermediateFramesBeforeTarget,
    int sckRecordedFrames,
    int sckBufferOverflow,
    int sckSettledTailNonBgPixels,
    int sckSettledTailDiffFromPrePixels,
    int sckTargetDiffVsSettledPx,
    int sckTargetDiffVsPrePx,
    string sckSavedPpmPath);

internal sealed class PhaseMarker
{
    public string kind { get; set; } = "";
    public ulong tNs { get; set; }
    public double tMs { get; set; }
    public int? stream { get; set; }
    public bool isProxy { get; set; }
    public bool? flag { get; set; }
    public double? value { get; set; }
    public int? count { get; set; }
    public string? note { get; set; }
}

internal sealed class UiSample
{
    public ulong tNs { get; set; }
    public double tMs { get; set; }
    public string phase { get; set; } = "";
    public long total { get; set; }
    public long heap { get; set; }
    public long committedBytes { get; set; }
    public long heapSizeBytes { get; set; }
    public long fragmentedBytes { get; set; }
    public int[] collections { get; set; } = [];
    public int[] lengths { get; set; } = [];
    public int parsers { get; set; }
    public int[] parserFlags { get; set; } = [];
    public int[] sealedFlags { get; set; } = [];
    public int[] streamingFlags { get; set; } = [];
    public int[] visibleFlags { get; set; } = [];
    public int[] attachedFlags { get; set; } = [];
    public int[] cachedFlags { get; set; } = [];
    public int[] detachedFlags { get; set; } = [];
    public int[] viewInstanceIds { get; set; } = [];
    public int seedCachedCount { get; set; }
    public int active { get; set; }
    public int activeTabIndex { get; set; }
    public bool front { get; set; }
    public bool isKey { get; set; }
}

internal record StyleScopeReport(
    string mode,
    string arm,
    string returnOrderName,
    int[] returnOrder,
    int warmHiddenCap,
    bool useBoundedTranscript,
    bool purgeUnlockedOnCompletion,
    int preReturnIdleMs,
    int settleAfterTasksMs,
    int horizonAfterAllTasksMs,
    int ticks,
    int intervalMs,
    int staggerMs,
    bool sckEnabled,
    bool sckStarted,
    string sckError,
    double tab0ViewportHeight,
    ulong runStartNs,
    double[] starts,
    double[] ends,
    ulong[] startsNs,
    ulong[] lastDeltaNs,
    ulong[] promptReturnedNs,
    ulong[] sendCompletedNs,
    ulong[] modelSealedNs,
    ulong allTasksDoneNs,
    ulong oneShotArmedNs,
    ulong firstDifferentTabRequestNs,
    ulong horizonNs,
    double postVerifyMarginMs,
    int[] counts,
    bool[] matches,
    List<bool> views,
    List<TabViewCheck> viewDetails,
    TabAttributionRecord[] tabAttributions,
    ModelVerifyAttribution modelVerifyAttribution,
    ProcessAllocCheckpoint[] processCheckpoints,
    ProductionStyleSummary productionStyleSummary,
    WeakViewSummary weakViewSummary,
    List<TabLayoutStyleSnapshot> layoutSnapshots,
    List<ScrollTabCheck> scrollChecks,
    ComposerEchoCheck? composerEchoCheck,
    bool selected,
    bool activeIsLastAtHorizon,
    int lastReturnTabIndex,
    bool focused,
    bool focusedAtHorizon,
    int lostFocus,
    long allocAtStart,
    long allocAtEnd,
    long allocAtHorizon,
    RendererInfo renderer,
    List<MetalLayerCheckpoint> metalCheckpoints,
    GpuProbeSummary gpuProbe,
    List<PhaseMarker> markers,
    List<UiSample> samples);

[System.Text.Json.Serialization.JsonSerializable(typeof(StyleScopeReport))]
[System.Text.Json.Serialization.JsonSerializable(typeof(InProcVmSample))]
[System.Text.Json.Serialization.JsonSerializable(typeof(GpuFrameRecord))]
internal partial class OutputContext : System.Text.Json.Serialization.JsonSerializerContext { }
