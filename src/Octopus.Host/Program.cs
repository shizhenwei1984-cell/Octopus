using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.App;
using Octopus.App.Composition;
using Octopus.App.Remote;
using Octopus.Platform;
using Octopus.Remote.Relay;
using Octopus.Storage;

namespace Octopus.Host;

/// <summary>
/// Headless Octopus host for cloud sandboxes (design/cloud/01 §4): boots the real app services on Avalonia's
/// headless platform (no window, no X11/Wayland), enrolls with <c>OCTOPUS_ENROLL_TOKEN</c> when needed, and keeps
/// the standing relay host connection alive until SIGTERM/SIGINT.
/// </summary>
internal static class Program
{
    public static int Main(string[] args)
    {
        var options = CloudHostOptions.FromEnvironment();

        // Keep the cloud container free of GUI-only background daemons (updater, star prompt, workspace cleanup).
        AppHost.ConfigureOverrides = services =>
        {
            if (!string.IsNullOrWhiteSpace(options.DataDirectory))
            {
                services.Replace(ServiceDescriptor.Singleton<IAppPaths>(_ => new CloudAppPaths(options.DataDirectory)));
            }

            // Containers have no OS keyring (D-Bus/libsecret); use 0600 files under <DataDirectory>/remote/.
            services.Replace(ServiceDescriptor.Singleton<ISecretStore, NoSecretStore>());
            services.Replace(ServiceDescriptor.Singleton(new Octopus.Updates.UpdateOptions { CurrentVersion = null, IsDevelopment = true }));
            services.Replace(ServiceDescriptor.Singleton(new Octopus.App.StarPrompt.StarPromptOptions { AutoStart = false }));
            services.Replace(ServiceDescriptor.Singleton(new Octopus.App.Services.Workspaces.WorkspaceCleanupOptions { AutoStart = false }));
            services.Replace(ServiceDescriptor.Singleton(new Octopus.App.Remote.CloudAutoStartOptions { AutoStart = false }));
        };

        using var cts = new CancellationTokenSource();
        using var sigTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
        {
            ctx.Cancel = true;
            cts.Cancel();
        });
        using var sigInt = PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx =>
        {
            ctx.Cancel = true;
            cts.Cancel();
        });
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        Console.WriteLine("[octopus-host] booting Avalonia headless runtime...");
        AppBuilder.Configure<Octopus.App.App>()
            .UseArcApp()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = true })
            .SetupWithoutStarting();

        using var deviceTrust = new AccountDeviceTrust(AppHost.Get<RelayAccess>());
        var startupTask = Task.Run(() => StartHostAsync(options, deviceTrust, cts.Token), cts.Token);

        try
        {
            Dispatcher.UIThread.MainLoop(cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown via SIGTERM/SIGINT.
        }

        Console.WriteLine("[octopus-host] shutting down...");
        try
        {
            startupTask.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
        }

        ShutdownHost();
        return 0;
    }

    private static async Task StartHostAsync(CloudHostOptions options, AccountDeviceTrust deviceTrust, CancellationToken cancellationToken)
    {
        var settings = AppHost.Get<ISettingsStore>();
        var relay = AppHost.Get<RelayAccess>();
        var hostRuntime = AppHost.Get<RemoteHostRuntime>();
        var projects = AppHost.Get<Octopus.App.Services.IProjectService>();

        // Seed standard shell init files when a fresh persistent volume is mounted over /home/octo so bash login shells
        // source ~/.bashrc (where manual CLI installers typically append PATH exports).
        EnsureShellProfileFiles();

        // Ensure projects are loaded and provision a default ~/workspace project on brand-new cloud machines
        // so desktop & mobile clients can immediately open terminals and run agents without manual setup.
        await EnsureDefaultWorkspaceProjectAsync(projects).ConfigureAwait(false);

        // Wire trust policy and logging before touching relay/settings so background relay activation triggered by
        // RelayAccess.Changed never accepts peers without AutoTrustPeer configured.
        if (options.TrustAccountDevices)
        {
            hostRuntime.AutoTrustPeer = deviceTrust.IsTrustedAsync;
        }

        hostRuntime.RelayDeviceRemoved += deviceId =>
        {
            deviceTrust.Invalidate();
            Console.WriteLine($"[octopus-host] account device removed: revoking {deviceId}");
            if (hostRuntime.Service is { } activeService)
            {
                _ = activeService.RevokeAsync(deviceId);
            }
        };

        hostRuntime.RelayIdleWarning += seconds =>
        {
            Console.WriteLine($"[octopus-host] idle hibernation warning: {seconds}s remaining");
        };

        hostRuntime.Changed += () =>
        {
            Console.WriteLine($"[octopus-host] relay state={hostRuntime.RelayState?.ToString() ?? "off"} error={hostRuntime.RelayError ?? "none"}");
        };

        // Apply cloud host presets before connecting.
        if (!string.IsNullOrWhiteSpace(options.RelayUrl))
        {
            await relay.SetUrlAsync(options.RelayUrl).ConfigureAwait(false);
        }

        settings.Update(s =>
        {
            s.Remote.LanEnabled = options.LanEnabled;
            s.Remote.RelayHostEnabled = true;
            if (!string.IsNullOrWhiteSpace(options.DeviceName))
            {
                s.Remote.DeviceName = options.DeviceName;
            }
        });
        settings.Flush();

        await relay.LoadAsync().ConfigureAwait(false);
        var usable = await EnsureSessionUsableAsync(relay, options, cancellationToken).ConfigureAwait(false);
        if (!usable && !string.IsNullOrWhiteSpace(options.EnrollToken))
        {
            await EnrollWithRetryAsync(relay, options, cancellationToken).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(options.AccessPassword))
        {
            await hostRuntime.ChangeAccessPasswordAsync(options.AccessPassword, revokeOld: false).ConfigureAwait(false);
        }

        var service = await hostRuntime.GetAsync().ConfigureAwait(false);
        await hostRuntime.ApplyAsync().ConfigureAwait(false);

        Console.WriteLine($"[octopus-host] ready deviceId={service.Identity.Id} name=\"{hostRuntime.DeviceName}\" relay={relay.Url} account={relay.Account?.Id ?? "unsigned"} trustAccount={options.TrustAccountDevices}");
        if (options.PrintAccessPassword)
        {
            var password = await hostRuntime.GetAccessPasswordAsync().ConfigureAwait(false);
            Console.WriteLine($"[octopus-host] accessPassword={password}");
        }

        // Install the octopus-preview agent skill (~/.agents/skills & friends) in the background; never blocks startup.
        _ = CloudPreviewSkillWriter.WriteWithRetryAsync(relay, options.MachineId, cancellationToken);

        // Keep the 30-day refresh token rotating and report activity heartbeats while the cloud host stays up.
        using var activityReporter = new CloudActivityReporter(hostRuntime, service);
        await Task.WhenAll(
            relay.KeepFreshAsync(TimeSpan.FromHours(12), cancellationToken),
            activityReporter.RunAsync(cancellationToken)).ConfigureAwait(false);
    }

    private static async Task<bool> EnsureSessionUsableAsync(RelayAccess relay, CloudHostOptions options, CancellationToken cancellationToken)
    {
        if (!await relay.IsUsableAsync().ConfigureAwait(false))
        {
            return false;
        }

        // If a fresh enrollment token was injected (for example after long hibernation), verify whether the existing
        // refresh token is still accepted by the relay; if not, GetAsync clears it and the caller falls through to re-enroll.
        if (!string.IsNullOrWhiteSpace(options.EnrollToken))
        {
            try
            {
                var endpoint = await relay.GetAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                return endpoint is not null;
            }
            catch (RelayException ex)
            {
                Console.WriteLine($"[octopus-host] relay check failed ({ex.Message}); keeping stored session.");
                return true;
            }
        }

        return true;
    }

    private static async Task EnrollWithRetryAsync(RelayAccess relay, CloudHostOptions options, CancellationToken cancellationToken)
    {
        var delay = TimeSpan.FromSeconds(1);
        for (var attempt = 1; attempt <= 5 && !cancellationToken.IsCancellationRequested; attempt++)
        {
            try
            {
                await relay.EnrollCloudAsync(options.EnrollToken!, options.DeviceName, cancellationToken).ConfigureAwait(false);
                Console.WriteLine($"[octopus-host] enrolled successfully as account={relay.Account?.Id}");
                return;
            }
            catch (RelayException ex) when (ex.Failure is RelayFailure.Unreachable or RelayFailure.Busy && attempt < 5)
            {
                Console.WriteLine($"[octopus-host] enroll attempt {attempt} failed ({ex.Message}); retrying in {delay.TotalSeconds:0}s...");
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 10));
            }
            catch (RelayException ex)
            {
                Console.Error.WriteLine($"[octopus-host] enrollment rejected: {ex.Message}");
                return;
            }
        }
    }

    private static void EnsureShellProfileFiles()
    {
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(home)) home = "/home/octo";
            if (!Directory.Exists(home)) return;

            var hasLoginProfile = File.Exists(Path.Combine(home, ".profile"))
                || File.Exists(Path.Combine(home, ".bash_profile"))
                || File.Exists(Path.Combine(home, ".bash_login"));
            if (!hasLoginProfile && File.Exists("/etc/skel/.profile"))
            {
                File.Copy("/etc/skel/.profile", Path.Combine(home, ".profile"), overwrite: false);
            }

            var bashrc = Path.Combine(home, ".bashrc");
            if (!File.Exists(bashrc) && File.Exists("/etc/skel/.bashrc"))
            {
                File.Copy("/etc/skel/.bashrc", bashrc, overwrite: false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[octopus-host] failed to seed shell profile files: {ex.Message}");
        }
    }

    private static async Task EnsureDefaultWorkspaceProjectAsync(Octopus.App.Services.IProjectService projects)
    {
        try
        {
            await projects.LoadAsync().ConfigureAwait(false);
            if (projects.Projects.Count > 0) return;

            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(home)) home = "/home/octo";
            var workspaceDir = Path.Combine(home, "workspace");
            Directory.CreateDirectory(workspaceDir);

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (projects.Projects.Count == 0)
                {
                    projects.AddProject(workspaceDir, "workspace", activate: true);
                }
            });
            await projects.FlushAsync().ConfigureAwait(false);
            Console.WriteLine($"[octopus-host] initialized default workspace project at {workspaceDir}");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[octopus-host] failed to initialize default workspace: {ex.Message}");
        }
    }

    private static void ShutdownHost()
    {
        try
        {
            AppHost.Get<Octopus.App.Services.ITunnelService>().StopAll();
            AppHost.Get<ISettingsStore>().Flush();
            AppHost.Get<IBotStore>().Flush();
            AppHost.Get<RemoteHostRuntime>().Dispose();
        }
        catch (InvalidOperationException)
        {
        }
        finally
        {
            AppHost.Reset();
        }
    }
}
