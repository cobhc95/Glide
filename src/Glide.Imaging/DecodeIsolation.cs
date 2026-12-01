using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace Glide.Imaging;

/// <summary>
/// 5.2.7 (GitHub issue #7): the native engines whose work Glide can move out of its own process (<see cref="DecodeWorkerClient"/>) or
/// switch off for a while (crash-loop protection).
/// </summary>
public enum DecodeEngine
{
    /// <summary>The Windows PDF engine (Windows.Data.Pdf + WARP Direct3D), <see cref="PdfPageRenderer"/>.</summary>
    Pdf = 0,
    /// <summary>The Windows Shell: thumbnail cache lookups and Shell previews (thumbnail handlers of other programs may run).</summary>
    Shell = 1,
    /// <summary>Windows' built-in image decoders (WIC) and the native thumbnail bridge (TIFF, BMP, JPEG XR, WebP, DDS ...).</summary>
    Wic = 2,
    /// <summary>Glide's bundled codec plug-ins (HEIC, AVIF, JPEG XL, JPEG 2000).</summary>
    Codec = 3,
    /// <summary>SVG thumbnails.</summary>
    Svg = 4,
}

/// <summary>Where a decode of an engine runs now.</summary>
public enum DecodeRoute
{
    InProcess,
    /// <summary>In the separate decode process (<see cref="DecodeWorkerClient"/>): a crash there costs one thumbnail, not Glide.</summary>
    Worker,
    /// <summary>Not at all (the tile keeps its file-type glyph, the viewer shows "can't display").</summary>
    Off,
}

/// <summary>The "Separate process for PDFs and Windows thumbnails" setting (<see cref="DecodeIsolation.SettingId"/>).</summary>
public enum DecodeIsolationMode
{
    /// <summary>The default: PDFs and the Windows Shell in the separate process, plus any engine that was busy when Glide last crashed.</summary>
    Automatic,
    /// <summary>PDFs, the Windows Shell and Windows' image decoders always in the separate process; never in Glide's own.</summary>
    On,
    /// <summary>Everything in Glide's process (5.2.6 behaviour); an engine that was busy when Glide crashed is switched off for a while instead.</summary>
    Off,
}

/// <summary>
/// 5.2.7 (GitHub issue #7): decides for every risky native engine whether its work runs in Glide's process, in the separate decode
/// process, or not at all, and keeps the crash-loop protection.
/// <para>
/// Crash-loop protection: when the previous session ended unexpectedly (no clean exit in its decode journal, <see cref="DecodeCrashGuard"/>)
/// while an engine had work running in Glide's process, that engine is protected for the next <see cref="CleanSessionsToRelax"/> clean
/// sessions: an engine the separate process can run moves there (also with the setting on Automatic), any other one is switched off.
/// Explorer tabs restored at start-up therefore never start that engine in Glide's process again right away. The state lives in
/// <c>%LOCALAPPDATA%\Glide\engine-protection.txt</c>; every change is written to crash.log (<c>engine_protection</c>), the user gets a
/// small notice with a link to the setting (<see cref="TakePendingNotice"/>), and each clean exit relaxes it (<see cref="NoteCleanSession"/>):
/// nothing is switched off for good, and nothing without telling the user.
/// </para>
/// </summary>
public static class DecodeIsolation
{
    public const string SettingId = "performance.separateProcessDecoding";
    public const string Automatic = "Automatic";
    public const string On = "On";
    public const string Off = "Off";

    /// <summary>The choices in the order of the Settings combo box.</summary>
    public static IReadOnlyList<string> Choices { get; } = [Automatic, On, Off];

    /// <summary>Clean sessions after which a protected engine goes back to its normal route.</summary>
    public const int CleanSessionsToRelax = 2;

    internal const string StateFileName = "engine-protection.txt";

    public static string Normalize(string? value) =>
        string.Equals(value, On, StringComparison.OrdinalIgnoreCase) ? On
        : string.Equals(value, Off, StringComparison.OrdinalIgnoreCase) ? Off
        : Automatic;

    public static DecodeIsolationMode ParseMode(string? value) => Normalize(value) switch
    {
        On => DecodeIsolationMode.On,
        Off => DecodeIsolationMode.Off,
        _ => DecodeIsolationMode.Automatic,
    };

    private static DecodeIsolationMode _mode = DecodeIsolationMode.Automatic;

    /// <summary>The setting in effect (published settings; tests set it).</summary>
    public static DecodeIsolationMode Mode => _mode;

    /// <summary>Applies the setting (Settings, start-up). Turning it off stops the separate process.</summary>
    public static void SetMode(string? choice) => SetMode(ParseMode(choice));

    public static void SetMode(DecodeIsolationMode mode)
    {
        var previous = _mode;
        _mode = mode;
        if (mode == DecodeIsolationMode.Off && previous != DecodeIsolationMode.Off) DecodeWorkerClient.Shared.Stop("setting_off");
    }

    /// <summary>The engines the separate process can run.</summary>
    public static bool WorkerCapable(DecodeEngine engine) => engine is DecodeEngine.Pdf or DecodeEngine.Shell or DecodeEngine.Wic;

    /// <summary>Where work of <paramref name="engine"/> runs now (waits once, briefly, for the start-up evaluation).</summary>
    public static DecodeRoute RouteFor(DecodeEngine engine)
    {
        WaitForEvaluation();
        return Decide(engine, _mode, IsProtected(engine), WorkerHealthOverrideForTests?.Invoke() ?? DecodeWorkerClient.Shared.Health);
    }

    /// <summary>Tests: the decode process's health as <see cref="RouteFor"/> sees it (null = the real one).</summary>
    internal static Func<DecodeWorkerHealth>? WorkerHealthOverrideForTests { get; set; }

    /// <summary>The pure decision behind <see cref="RouteFor"/> (tests).</summary>
    internal static DecodeRoute Decide(DecodeEngine engine, DecodeIsolationMode mode, bool isProtected, DecodeWorkerHealth health)
    {
        var wantWorker = WorkerCapable(engine) && mode != DecodeIsolationMode.Off &&
                         (mode == DecodeIsolationMode.On || engine is DecodeEngine.Pdf or DecodeEngine.Shell || isProtected);
        if (wantWorker)
        {
            return health switch
            {
                DecodeWorkerHealth.Unstarted or DecodeWorkerHealth.Starting or DecodeWorkerHealth.Running or DecodeWorkerHealth.BackingOff => DecodeRoute.Worker,
                // The separate process could not be started at all on this PC (blocked, no launcher): Automatic keeps the 5.2.6
                // in-process route for an engine that did not crash; a protected engine, or the setting On, means off.
                DecodeWorkerHealth.LaunchFailed when mode == DecodeIsolationMode.Automatic && !isProtected => DecodeRoute.InProcess,
                _ => DecodeRoute.Off,
            };
        }
        return isProtected ? DecodeRoute.Off : DecodeRoute.InProcess;
    }

    // ------------------------------------------------------------------ crash-loop protection -----------

    private sealed record Protection(DecodeEngine Engine, int CleanSessionsLeft, DateTime SinceUtc, string Reason);

    private static readonly ConcurrentDictionary<DecodeEngine, Protection> Protected = new();
    private static readonly ManualResetEventSlim Evaluated = new(false);
    private static string? _root;
    private static string? _pendingNotice;
    private static int _waitedOnce;

    /// <summary>
    /// Maps a file that was being decoded (kind "thumbnail", "view", "probe" ...) to the engine that decoded it in Glide's process, or
    /// null for Glide's own managed / JPEG decoders. Set by the app (it knows the thumbnail routes). PDFs and Shell work are counted
    /// only through their own journal kinds ("pdf", "shell"), which only in-process engine calls write.
    /// </summary>
    public static Func<string, DecodeEngine?>? Classifier { get; set; }

    /// <summary>True while <paramref name="engine"/> is protected after a crash.</summary>
    public static bool IsProtected(DecodeEngine engine) => Protected.ContainsKey(engine);

    /// <summary>The protected engines (diagnostics, tests).</summary>
    public static IReadOnlyList<DecodeEngine> ProtectedEngines => Protected.Keys.OrderBy(e => e).ToList();

    /// <summary>Marks the start-up evaluation done (also when it could not run): routes stop waiting for it.</summary>
    public static void MarkEvaluated() => Evaluated.Set();

    private static void WaitForEvaluation()
    {
        // No classifier: not the UI process (the decode worker, tests), nothing is evaluated at start-up.
        if (Evaluated.IsSet || Classifier is null || Volatile.Read(ref _waitedOnce) != 0) return;
        // A decode that starts before the journal of the last session was read (an Explorer tab restored at start-up) waits for it,
        // at most once and briefly, so an engine that crashed last time is never started in Glide's process again first.
        if (!Evaluated.Wait(TimeSpan.FromSeconds(3))) Interlocked.Exchange(ref _waitedOnce, 1);
    }

    /// <summary>
    /// Start-up (from <see cref="DecodeCrashGuard.Initialize"/>): loads the protection state and adds the engines that had work in flight
    /// when an earlier session ended unexpectedly. <paramref name="inFlight"/> = (path, journal kind) of those decodes.
    /// </summary>
    internal static void EvaluateStartup(string root, IReadOnlyList<(string Path, string Kind)> inFlight, string? versionTag)
    {
        try
        {
            _root = root;
            LoadState(root);
            var engines = new SortedSet<DecodeEngine>();
            var examples = new Dictionary<DecodeEngine, string>();
            foreach (var (path, kind) in inFlight)
            {
                DecodeEngine? engine = kind switch
                {
                    "pdf" => DecodeEngine.Pdf,
                    "shell" => DecodeEngine.Shell,
                    "svg" => DecodeEngine.Svg,
                    "worker" => null, // ran in the decode process: not an in-process engine
                    _ => SafeClassify(path),
                };
                if (engine is not { } e) continue;
                engines.Add(e);
                examples.TryAdd(e, path);
            }
            if (engines.Count == 0) return;
            var now = DateTime.UtcNow;
            var text = new StringBuilder("Glide ended unexpectedly while these engines had work running in its own process; each is protected for the next ")
                .Append(CleanSessionsToRelax).Append(" clean sessions:");
            foreach (var engine in engines)
            {
                Protected[engine] = new Protection(engine, CleanSessionsToRelax, now, "busy when Glide ended (" + Path.GetFileName(examples[engine]) + ")");
                text.AppendLine().Append("  ").Append(Name(engine)).Append(": ")
                    .Append(WorkerCapable(engine) ? "moved to the separate decode process (switched off if that process cannot run)" : "switched off");
            }
            SaveState(root);
            DecodeCrashGuard.AppendDiagnosticLine("engine_protection", text.ToString());
            Volatile.Write(ref _pendingNotice, NoticeText(engines));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        finally { MarkEvaluated(); }
    }

    private static DecodeEngine? SafeClassify(string path)
    {
        if (PdfPageRenderer.IsPdfPath(path)) return null; // PDFs count through their own journal kind ("pdf") only
        try { return Classifier?.Invoke(path); }
        catch { return null; }
    }

    /// <summary>A clean exit (from the UI process's shutdown): every protection is one clean session closer to ending.</summary>
    public static void NoteCleanSession()
    {
        var root = _root;
        if (root is null || Protected.IsEmpty) return;
        var relaxed = new List<DecodeEngine>();
        foreach (var (engine, protection) in Protected.ToArray())
        {
            if (protection.CleanSessionsLeft <= 1) { Protected.TryRemove(engine, out _); relaxed.Add(engine); }
            else Protected[engine] = protection with { CleanSessionsLeft = protection.CleanSessionsLeft - 1 };
        }
        try { SaveState(root); } catch { /* evidence and comfort only */ }
        if (relaxed.Count > 0)
            DecodeCrashGuard.AppendDiagnosticLine("engine_protection_relaxed",
                "After clean sessions these engines are back on their normal route: " + string.Join(", ", relaxed.Select(Name)));
    }

    /// <summary>The notice for the user once per start (null when nothing new is protected). The UI shows it with a link to the setting.</summary>
    public static string? TakePendingNotice() => Interlocked.Exchange(ref _pendingNotice, null);

    internal static string NoticeText(IEnumerable<DecodeEngine> engines)
    {
        var list = engines.ToList();
        var moved = list.Where(WorkerCapable).Select(Name).ToList();
        var off = list.Where(e => !WorkerCapable(e)).Select(Name).ToList();
        var text = new StringBuilder("Glide closed unexpectedly last time while it was making ");
        text.Append(string.Join(" and ", list.Select(Name))).Append(" thumbnails. To keep that from happening again, ");
        if (moved.Count > 0) text.Append(string.Join(" and ", moved)).Append(" thumbnails are now made in a separate process");
        if (moved.Count > 0 && off.Count > 0) text.Append(" and ");
        if (off.Count > 0) text.Append(string.Join(" and ", off)).Append(" thumbnails are switched off");
        text.Append(" until Glide has closed normally ").Append(CleanSessionsToRelax).Append(" times.");
        return text.ToString();
    }

    /// <summary>The engine as the notice and crash.log name it ("PDF thumbnails", "Windows Shell thumbnails" ...).</summary>
    public static string Name(DecodeEngine engine) => engine switch
    {
        DecodeEngine.Pdf => "PDF",
        DecodeEngine.Shell => "Windows Shell",
        DecodeEngine.Wic => "TIFF / WebP / BMP / JPEG XR",
        DecodeEngine.Codec => "HEIC / AVIF / JPEG XL",
        DecodeEngine.Svg => "SVG",
        _ => engine.ToString(),
    };

    private static void LoadState(string root)
    {
        Protected.Clear();
        var file = Path.Combine(root, StateFileName);
        if (!File.Exists(file)) return;
        foreach (var line in File.ReadAllLines(file))
        {
            var parts = line.Split('\t');
            if (parts.Length < 4 || !Enum.TryParse<DecodeEngine>(parts[0], out var engine) || !Enum.IsDefined(engine) ||
                !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var left) || left <= 0 ||
                !long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks))
                continue;
            Protected[engine] = new Protection(engine, Math.Min(left, CleanSessionsToRelax), new DateTime(Math.Clamp(ticks, 0, DateTime.MaxValue.Ticks), DateTimeKind.Utc), parts[3]);
        }
    }

    private static void SaveState(string root)
    {
        var file = Path.Combine(root, StateFileName);
        if (Protected.IsEmpty) { if (File.Exists(file)) File.Delete(file); return; }
        var lines = Protected.Values.OrderBy(p => p.Engine).Select(p =>
            string.Join('\t', p.Engine.ToString(), p.CleanSessionsLeft.ToString(CultureInfo.InvariantCulture),
                p.SinceUtc.Ticks.ToString(CultureInfo.InvariantCulture), p.Reason.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ')));
        File.WriteAllLines(file, lines);
    }

    /// <summary>Tests: forgets the protection, the mode and the notice.</summary>
    internal static void ResetForTests()
    {
        Protected.Clear();
        _root = null;
        _pendingNotice = null;
        _mode = DecodeIsolationMode.Automatic;
        Classifier = null;
        WorkerHealthOverrideForTests = null;
        Evaluated.Set();
    }

    /// <summary>Tests: loads the state of <paramref name="root"/> as a start would, with no journal.</summary>
    internal static void LoadForTests(string root) => EvaluateStartup(root, [], "test");
}
