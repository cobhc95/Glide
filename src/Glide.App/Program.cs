using Avalonia;
using Glide.Core;
using Glide.Diagnostics.Runtime;
using Glide.App.Services;
using Glide.App.Settings;

namespace Glide.App;

internal static partial class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Security (DLL planting): a file-association or command-line launch can run Glide with the opened
        // image's folder (often Downloads) as its current directory. Remove the current directory from
        // the DLL search order so a
        // planted DLL there can never be loaded. Glide's own and Avalonia's natives load from the app folder.
        if (OperatingSystem.IsWindows())
        {
            try { SetDllDirectoryW(string.Empty); } catch { /* DLL search hardening is best effort */ }
        }
        // 5.2.7 (GitHub issue #7): heap corruption ends the process where it is detected; no low-integrity DLLs (ProcessShutdown).
        Glide.Imaging.ProcessShutdown.ApplyHardening();

        // Pre-warm thread pool to eliminate cold-launch worker thread dispatch delays
        ThreadPool.SetMinThreads(Math.Max(8, Environment.ProcessorCount), 8);

        // Installer, build and diagnostics command-line modes run before Avalonia and exit.
        if (CommandLineTools.TryRun(args, out var toolExitCode)) return toolExitCode;

        // Crash breadcrumbs are opt-in only: a consumer install must never drop diagnostic text into
        // the user's Downloads folder. Crash investigations and benchmarks enable the trace with
        // --diagnostic-trace or GLIDE_DIAGNOSTIC_TRACE=1.
        var diagnosticTraceRequested =
            string.Equals(Environment.GetEnvironmentVariable("GLIDE_DIAGNOSTIC_TRACE"), "1", StringComparison.Ordinal);

        // Optional benchmark trace. Strip our private switch before passing arguments to Avalonia.
        // Example: Glide.exe --perf-trace "C:\temp\glide-start.tsv" image.jpg
        var appArgs = new List<string>(args.Length);
        var forceNewInstance = false;
        var safeStartRequested = false;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--diagnostic-trace", StringComparison.OrdinalIgnoreCase))
            {
                diagnosticTraceRequested = true;
                continue;
            }
            // 5.2.9: Glide.exe --safe-start [files or folders]: start without reopening the last tabs (the Welcome tab opens
            // instead; the "Restore tabs" button of the notice brings them back) and without the automatic Overlay layout or
            // start-in-Overlay preference; settings are kept. Files or folders given with it still open. It applies when no Glide
            // is running (a running Glide just receives the files). The same safe start happens by itself after Glide closed
            // while starting twice in a row (Services/StartupHealth.cs).
            if (args[i].Equals(StartupHealth.SafeStartSwitch, StringComparison.OrdinalIgnoreCase))
            {
                safeStartRequested = true;
                continue;
            }
            if (args[i].Equals("--perf-trace", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                GlidePerformanceTrace.Configure(args[++i]);
                continue;
            }
            if (args[i].Equals("--benchmark-exit-after-first-frame", StringComparison.OrdinalIgnoreCase))
            {
                App.BenchmarkExitAfterFirstFrame = true;
                continue;
            }
            if (args[i].Equals("--notify-first-frame", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                App.NotifyFirstFrameEventName = args[++i];
                continue;
            }
            if (args[i].Equals("--background", StringComparison.OrdinalIgnoreCase))
            {
                App.StartHidden = true;
                continue;
            }
            if (args[i].Equals("--force-new-instance", StringComparison.OrdinalIgnoreCase))
            {
                forceNewInstance = true;
                continue;
            }
            if (args[i].Equals("--run-diagnostics-export", StringComparison.OrdinalIgnoreCase))
            {
                App.AutoExportDiagnostics = true;
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    App.AutoExportDiagnosticsFolder = args[++i];
                continue;
            }
            if (args[i].Equals("--capture-print-dialog", StringComparison.OrdinalIgnoreCase) && i + 2 < args.Length)
            {
                App.CapturePrintDialogImage = args[++i];
                App.CapturePrintDialogOutput = args[++i];
                continue;
            }
            appArgs.Add(args[i]);
        }
        GlidePerformanceTrace.Mark("process_entry");
        var exitReason = "unknown";
        try
        {
            StartupTrace.Write("launch", $"args={appArgs.Count} hidden={App.StartHidden} forceNew={forceNewInstance} exe={Environment.ProcessPath}");
            if (App.StartHidden && ExternalLaunchBroker.ExistingProcessPresent())
            {
                exitReason = "hidden_launch_existing_owner";
                return 0;
            }

            App.StartupPaths = appArgs.Where(a => File.Exists(a) || Directory.Exists(a)).ToArray();
            // The compact first-frame policy (a few ms) is read before the preloader starts so the
            // overlapped decode targets the same first-frame box the viewer will ask for.
            var firstFramePolicy = SettingsStore.LoadFirstFramePolicy();
            App.StartupFirstFramePolicy = firstFramePolicy;
            // 5.1: when a warm owner is resident, the launcher is about to forward and exit; decoding the
            // image here only competes for CPU/disk with the owner's decode. Preload only for a cold launch.
            var warmOwnerPresent = !forceNewInstance && ExternalLaunchBroker.ExistingProcessPresent();
            void StartPreloadIfImage()
            {
                if (App.StartupPaths.Count > 0 && File.Exists(App.StartupPaths[0]) && ImageNavigator.IsSupported(App.StartupPaths[0]))
                {
                    var (boxWidth, boxHeight) = StartupPreviewBox(firstFramePolicy);
                    Glide.Imaging.StartupImagePreloader.Start(App.StartupPaths[0], boxWidth, boxHeight);
                }
            }
            if (!warmOwnerPresent) StartPreloadIfImage();
            var launchPolicy = new SettingsStore.LaunchPolicy(firstFramePolicy.ReuseSingleInstance, firstFramePolicy.ExternalOpenBehavior);

            // Image launches prefer an already-running Glide by default. The launch-only parser above
            // reads only the compact scalar first-frame policy, avoiding hotkey/gesture/profile migration on a forwarding
            // process that is about to exit anyway.
            var benchmarkForcesColdProcess = string.Equals(Environment.GetEnvironmentVariable("GLIDE_BENCHMARK_DISABLE_REUSE"), "1", StringComparison.Ordinal);
            // The external-open behavior is handled by the elected UI owner. In particular,
            // "Open new window" still needs to reach that owner so it can create a real child
            // window; starting a helper process here used to make that process lose the broker
            // election and exit before it ever opened the image.
            var shouldReuse = !forceNewInstance && !benchmarkForcesColdProcess && !App.BenchmarkExitAfterFirstFrame && launchPolicy.ReuseSingleInstance;
            // Prepare one immutable request batch for the entire launch attempt. The same request IDs
            // are reused by every forwarding attempt so a lost acknowledgement cannot turn a later
            // attempt into a duplicate open under fresh IDs.
            var forwardBatch = shouldReuse
                ? (App.StartupPaths.Count > 0 ? ExternalLaunchBroker.PrepareForwardBatch(App.StartupPaths) : (!App.StartHidden ? ExternalLaunchBroker.PrepareActivateBatch() : null))
                : null;
            var requestKind = forwardBatch is null ? "none" : new string(forwardBatch.Requests.Select(r => r.Kind).Distinct().ToArray());
            if (forwardBatch is not null) StartupTrace.Write("forward_send", $"warmOwner={warmOwnerPresent}");
            if (forwardBatch is not null && ExternalLaunchBroker.TryForwardToExisting(forwardBatch))
            {
                exitReason = $"forwarded_to_running_owner kind={requestKind}";
                return 0;
            }
            if (warmOwnerPresent) StartPreloadIfImage();

            // Presence is claimed only after the forwarding attempt, so this cold process never
            // mistakes its own kernel object for an already-running Glide instance.
            var electedBrokerOwner = ExternalLaunchBroker.ClaimProcessPresence();
            if (!electedBrokerOwner && !forceNewInstance)
            {
                // Another Glide holds the presence object. Keep forwarding/re-electing for a bounded
                // budget; never exit silently while the user is waiting for a window (5.0.8: the old
                // code returned 0 here whenever the owner was slow, dying or a probe handle lingered).
                var outcome = LaunchElection.Resolve(
                    hasRequest: forwardBatch is not null,
                    startHidden: App.StartHidden,
                    tryForward: timeout => ExternalLaunchBroker.TryForwardToExisting(forwardBatch, timeout),
                    claimPresence: ExternalLaunchBroker.ClaimProcessPresence,
                    budget: LaunchElection.DefaultBudget,
                    trace: line => StartupTrace.Write(line),
                    ownerIncompatible: () => ExternalLaunchBroker.LastOwnerIncompatible);
                switch (outcome)
                {
                    case LaunchElectionOutcome.Forwarded:
                        exitReason = $"forwarded_to_running_owner_after_retry kind={requestKind}";
                        return 0;
                    case LaunchElectionOutcome.ExitHiddenDuplicate:
                        exitReason = "hidden_launch_lost_election";
                        return 0;
                    case LaunchElectionOutcome.Elected:
                        electedBrokerOwner = true;
                        break;
                    default:
                        StartupTrace.Write("starting_follower_ui", forwardBatch is null ? "reason=reuse_disabled" : "reason=owner_unresponsive");
                        break;
                }
            }

            // This process now creates a UI (normally as the elected broker owner). Start the crash
            // breadcrumb file only here so short-lived forwarding helpers cannot overwrite the owner trace.
            StartupTrace.Write("ui_process", $"owner={electedBrokerOwner}");
            // 5.2.9 (GitHub issue #7): the start-up crash-loop breaker. Glide that closed while starting twice in a row (or
            // --safe-start) starts without the last session; synchronous and tiny, before Avalonia. Not for a background start
            // without files (no window, nothing restored) or the benchmark / diagnostics harness modes.
            var startupHarness = App.BenchmarkExitAfterFirstFrame || App.NotifyFirstFrameEventName is not null ||
                                 App.AutoExportDiagnostics || App.CapturePrintDialogImage is not null;
            if (!startupHarness && (!App.StartHidden || App.StartupPaths.Count > 0))
                StartupHealth.Evaluate(safeStartRequested);
            ConfigureDecodeIsolation();
            if (electedBrokerOwner) _ = Task.Run(StartupTrace.TrimIfLarge);
            if (diagnosticTraceRequested)
                LiveDiagnosticTrace.Initialize(AppVersion.DiagnosticTag);
            AppDomain.CurrentDomain.UnhandledException += (_, eventArgs) =>
            {
                AppendCrashLog("unhandled_exception", eventArgs.ExceptionObject?.ToString());
                StartupTrace.Write("unhandled_exception", eventArgs.ExceptionObject?.GetType().Name);
                if (eventArgs.ExceptionObject is Exception fatal)
                    LiveDiagnosticTrace.WriteException("process", "unhandled_exception", fatal, new { eventArgs.IsTerminating });
                else
                    LiveDiagnosticTrace.Write("process", "unhandled_non_exception", new { eventArgs.IsTerminating, value = eventArgs.ExceptionObject?.ToString() });
            };
            TaskScheduler.UnobservedTaskException += (_, eventArgs) =>
                LiveDiagnosticTrace.WriteException("task", "unobserved_exception", eventArgs.Exception);
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                LiveDiagnosticTrace.Write("process", "process_exit_event");
                // 5.2.9: no StartupHealth.MarkSettled here: this event also runs after a fatal start-up failure (Main's catch returns 1),
                // which must count as a failed start. The clean exit settles in EndUiProcess.
                Glide.Imaging.DecodeCrashGuard.Shutdown(); // a clean exit: decodes still running are not held against their files
            };
            // 5.2.4 (GitHub issue #7): files that ended an earlier session are isolated, then skipped; this session's decodes are
            // journaled. Off the startup path: it finishes long before Avalonia has a window.
            // 5.2.5: first the process-wide native set-up: the COM multithreaded apartment is kept alive for the whole process, and a
            // fatal fault on any thread (also one Glide does not own) leaves a line in crash.log and a small minidump.
            _ = Task.Run(() =>
            {
                var glideData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Glide");
                Glide.Imaging.NativeProcessSupport.Start(glideData, AppVersion.DiagnosticTag);
                Glide.Imaging.DecodeCrashGuard.Initialize(glideData, AppVersion.DiagnosticTag);
                // 5.2.6: GLIDE_PDF_MODE / GLIDE_PDF_MAX (diagnostic switches for issue #7) are noted when set.
                if (Glide.Imaging.PdfEngineOptions.AnySet)
                    StartupTrace.Write("pdf_diagnostic_switches", Glide.Imaging.PdfEngineOptions.Describe(Glide.Imaging.PdfEngineOptions.Mode, Glide.Imaging.PdfEngineOptions.MaxOverride));
            });

            // Do not start storage warm-up before Avalonia. The real Glide shell now owns perceived
            // startup latency; file speculation begins only after that shell has had a chance to paint.
            // Only a process that is actually going to create a UI pays for full settings hydration.
            // Forward-only helper processes exit without racing an unnecessary JSON read/deserialise.
            App.StartupSettingsTask = Task.Run(LoadSettingsAndActivateSortOrder);
            GlidePerformanceTrace.Mark("avalonia_build_start");
            var lifetimeExitCode = BuildAvaloniaApp().StartWithClassicDesktopLifetime(appArgs.ToArray());
            // The UI loop has ended: stop acknowledging launches before the process finishes tearing
            // down (background work can keep it alive for a while), so a new launch elects itself
            // instead of handing its request to a process that will never show a window.
            App.BeginApplicationShutdown("lifetime_returned");
            exitReason = $"ui_lifetime_ended code={lifetimeExitCode} windowEverShown={App.AnyWindowEverOpened}";
            LiveDiagnosticTrace.MarkCleanExit(0);
            // 5.2.7 (GitHub issue #7): the process ends here, in a fixed order, with TerminateProcess (ProcessShutdown.EndProcess): no
            // DLL unload code, no CoUninitialize / FreeLibrary, no engine torn down under a Windows pool thread. Does not return.
            EndUiProcess(0, exitReason);
            return 0;
        }
        catch (Exception ex)
        {
            // A GUI-subsystem executable can otherwise disappear without leaving anything the user
            // can copy back to an agent. Always persist fatal startup failures outside the build tree.
            exitReason = "fatal_exception " + ex.GetType().Name + ": " + ex.Message;
            LiveDiagnosticTrace.WriteException("process", "main_catch", ex);
            WriteStartupCrashLog(ex);
            Console.Error.WriteLine(ex);
            return 1;
        }
        finally
        {
            StartupTrace.Write("exit", exitReason);
            GlidePerformanceTrace.Mark("process_exit");
            GlidePerformanceTrace.Flush();
        }
    }


    /// <summary>
    /// 5.2.7 (GitHub issue #7): the UI process's part of decode isolation: the separate decode process is this executable started with
    /// <see cref="Glide.Imaging.DecodeWorkerHost.Switch"/> (no window; it ends itself when this process goes), crash-loop protection
    /// maps a file that was being decoded to its engine through the thumbnail routes, and the Windows Shell is never asked in this
    /// process about a format Glide decodes itself.
    /// </summary>
    internal static void ConfigureDecodeIsolation()
    {
        Glide.Imaging.DecodeIsolation.Classifier = ThumbnailRoutes.EngineFor;
        Glide.Imaging.ShellThumbnailHandlers.GlideDecodesItselfPredicate = ThumbnailRoutes.CanThumbnail;
        Glide.Imaging.DecodeWorkerClient.Launcher = DecodeWorkerStartInfo;
    }

    internal static System.Diagnostics.ProcessStartInfo? DecodeWorkerStartInfo(string pipeName)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) return null;
        var start = new System.Diagnostics.ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory, // never the folder of an opened picture (DLL planting)
        };
        start.ArgumentList.Add(Glide.Imaging.DecodeWorkerHost.Switch);
        start.ArgumentList.Add(pipeName);
        start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return start;
    }

    /// <summary>
    /// 5.2.7: the end of the UI process. The window's close path already saved the session, settings, history and placement; here the
    /// traces and the thumbnail disk cache's queued writes are flushed, then <see cref="Glide.Imaging.ProcessShutdown.EndProcess"/>
    /// stops native work, records the clean exit in the decode journal and ends the process.
    /// </summary>
    private static void EndUiProcess(int exitCode, string exitReason)
    {
        StartupHealth.MarkSettled(); // 5.2.9: a clean exit is not a failed start (never throws)
        var glideData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Glide");
        Glide.Imaging.ProcessShutdown.EndProcess(exitCode, glideData, AppVersion.DiagnosticTag, () =>
        {
            try { Glide.Imaging.ThumbnailDiskCache.Current?.WaitForWrites(TimeSpan.FromMilliseconds(500)); } catch { }
            try { Glide.App.Diagnostics.OverlayNavigationTrace.Export(); } catch { }
            StartupTrace.Write("exit", exitReason + " end=terminate_process");
            GlidePerformanceTrace.Mark("process_exit");
            GlidePerformanceTrace.Flush();
        });
    }

    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);

    [System.Runtime.InteropServices.LibraryImport("kernel32.dll", StringMarshalling = System.Runtime.InteropServices.StringMarshalling.Utf16)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool SetDllDirectoryW(string? pathName);

    /// <summary>
    /// Loads the settings file and activates the chosen image order before any folder is enumerated. (Until Stage B this
    /// was a side effect inside <see cref="SettingsStore"/>; loading settings no longer changes process-wide state.)
    /// </summary>
    internal static Glide.Core.Settings.GlideSettingsState LoadSettingsAndActivateSortOrder()
    {
        var settings = SettingsStore.Load();
        Glide.Imaging.DecodeIsolation.SetMode(settings.SeparateProcessDecoding); // 5.2.7: before the first thumbnail
        Glide.Core.ImageSortOrder.Current = Glide.Core.ImageSortOrder.SpecFor(settings.NavigationSortOrder, settings.NavigationSortDescending);
        Glide.Core.Navigation.NavigationTypeFilter.Current = Glide.Core.Navigation.NavigationTypeFilter.SpecFor(settings.NavigationFileTypeFilterMode, settings.NavigationFileTypeFilterExtensions);
        return settings;
    }

    /// <summary>
    /// First-frame box for the cold-start preloader: the primary screen in physical pixels (the
    /// manifest makes the process DPI aware, so these are device pixels), bounded by the user's preview
    /// size exactly like MainWindow.BuildPerformancePolicy. (0,0) = decode at full resolution, used when
    /// the decoder-scaled first frame is switched off.
    /// </summary>
    internal static (int Width, int Height) StartupPreviewBox(SettingsStore.FirstFramePolicy policy)
    {
        if (!policy.AdaptiveFastPreview || !OperatingSystem.IsWindows()) return (0, 0);
        try
        {
            var width = GetSystemMetrics(0);  // SM_CXSCREEN
            var height = GetSystemMetrics(1); // SM_CYSCREEN
            if (width <= 0 || height <= 0) return (0, 0);
            return Glide.Imaging.ImagePerformanceGovernor.ChoosePreviewBounds(policy.RapidPreviewLongestSide, width, height);
        }
        catch { return (0, 0); }
    }

    internal static void AppendCrashLog(string kind, string? detail)
    {
        try
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Glide");
            Directory.CreateDirectory(root);
            // 5.2.6 (GitHub issue #7): the PDF engine's state (mode, faulted or not, stuck loads) with every crash line.
            string pdf;
            try { pdf = Glide.Imaging.PdfPageRenderer.DiagnosticState(); }
            catch { pdf = "pdf_engine=unknown"; }
            File.AppendAllText(Path.Combine(root, "crash.log"), $"[{DateTime.UtcNow:O}] {kind} v{AppVersion.DiagnosticTag}{Glide.Imaging.NativeProcessSupport.IdentityText}{Environment.NewLine}{detail}{Environment.NewLine}{pdf}{Environment.NewLine}{Environment.NewLine}");
        }
        catch { /* the crash logger cannot log its own failure */ }
    }

    private static void WriteStartupCrashLog(Exception ex)
    {
        try
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Glide");
            Directory.CreateDirectory(root);
            var path = Path.Combine(root, "startup-crash.log");
            File.WriteAllText(path, $"Glide fatal startup failure\nUTC: {DateTime.UtcNow:O}\n\n{ex}");
        }
        catch { /* the crash logger cannot log its own failure */ }
    }

    // Glide routinely displays images whose decoded BGRA textures are far larger than Avalonia's
    // default ~28 MiB Skia GPU resource cache. Once a texture exceeds/pressures that cache, Skia can
    // evict and re-upload it during otherwise lightweight overlay repaints; that makes selection drag
    // latency scale with SOURCE image dimensions. Keep a desktop-class cache so the settled full-size
    // image remains GPU-resident while the selection/compositor layer changes.
    //
    // 512 MiB intentionally covers a ~100 MP 32-bpp frame (~381 MiB) plus normal UI resources. This is
    // a cache ceiling, not an eager allocation. Do not reduce this back to Avalonia's default without
    // re-running the large-image selection benchmark on Windows.
    internal const long GlideGpuResourceCacheBytes = 512L * 1024 * 1024;

    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>()
            .UseWin32()
            .UseSkia()
            .With(new SkiaOptions
            {
                MaxGpuResourceSizeBytes = GlideGpuResourceCacheBytes
            })
            .With(new Win32PlatformOptions
            {
                CompositionMode = new[]
                {
                    Win32CompositionMode.RedirectionSurface
                }
            });
#if DEBUG
        // Release cold launch must not pay trace-listener/log plumbing costs.
        builder = builder.LogToTrace();
#endif
        return builder;
    }
}
