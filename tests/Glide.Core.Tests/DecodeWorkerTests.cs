using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Glide.Imaging;

namespace Glide.Core.Tests;

/// <summary>
/// 5.2.7 (GitHub issue #7), plan B: the separate decode process. The protocol is tested on memory streams; the supervision
/// (answers, a crash, a hang, a crash burst, restarts with back-off, a real PDF drawn out of process) with a TEST HOST process: this test
/// assembly started through <c>dotnet exec</c> (<see cref="TestAssemblyEntryPoint.DecodeWorkerSwitch"/>), running Glide's real worker loop
/// with <see cref="TestDecodeWorkerEngines"/>. Glide.exe is never started. Each test uses its own client (never
/// <see cref="DecodeWorkerClient.Shared"/>), so other tests keep their in-process routes.
/// </summary>
[Collection(AvaloniaHeadlessCollection.Name)] // sequential with the other PDF / Shell tests (ShellPreviewGuard's memory is process-wide)
[Trait("Area", "Decode")]
public sealed class DecodeWorkerTests : IDisposable
{
    private readonly List<DecodeWorkerClient> _clients = new();
    private readonly TempDir _dir = new("glide-decode-worker");

    public void Dispose()
    {
        foreach (var client in _clients) client.Stop("test_end");
        _dir.Dispose();
    }

    private static string DotnetHost()
    {
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrEmpty(host) && File.Exists(host)) return host;
        var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var candidate = Path.GetFullPath(Path.Combine(runtime, "..", "..", "..", "dotnet.exe"));
        return File.Exists(candidate) ? candidate : "dotnet";
    }

    private static ProcessStartInfo TestHost(string pipe, string mode = TestAssemblyEntryPoint.DecodeWorkerSwitch)
    {
        var assembly = typeof(TestAssemblyEntryPoint).Assembly.Location;
        var start = new ProcessStartInfo(DotnetHost()) { WorkingDirectory = Path.GetDirectoryName(assembly)! };
        start.ArgumentList.Add("exec");
        start.ArgumentList.Add(assembly);
        start.ArgumentList.Add(mode);
        start.ArgumentList.Add(pipe);
        start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return start;
    }

    private DecodeWorkerClient NewClient()
    {
        var client = new DecodeWorkerClient
        {
            LauncherOverride = pipe => TestHost(pipe),
            BackoffBase = TimeSpan.FromMilliseconds(20),
            BackoffMax = TimeSpan.FromMilliseconds(60),
            ConnectTimeout = TimeSpan.FromSeconds(60),
        };
        _clients.Add(client);
        return client;
    }

    private static DecodeWorkerOutcome Ask(DecodeWorkerClient client, string command, out DecodeWorkerResponse? response, int seconds = 60)
        => client.Call(DecodeWorkerEngine.Test, command, 0, 4, 3, false, TimeSpan.FromSeconds(seconds), CancellationToken.None, out response);

    private static void WaitPastBackoff(DecodeWorkerClient client)
    {
        var until = Environment.TickCount64 + 5000;
        while (client.Health == DecodeWorkerHealth.BackingOff && Environment.TickCount64 < until) Thread.Sleep(20);
    }

    // ---- protocol ------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Requests_and_responses_round_trip_with_their_pixels()
    {
        using var stream = new MemoryStream();
        DecodeWorkerProtocol.WriteHello(stream, 1234);
        DecodeWorkerProtocol.WriteRequest(stream, new DecodeWorkerRequest(7, DecodeWorkerEngine.Pdf, @"C:\docs\Ünïcode file.pdf", 2, 256, 1024, true));
        var pixels = new byte[3 * 2 * 4];
        for (var i = 0; i < pixels.Length; i++) pixels[i] = (byte)i;
        DecodeWorkerProtocol.WriteResponse(stream, 7, 1, 5, 612f, 792f, 3, 2, pixels, 12);
        DecodeWorkerProtocol.WriteResponse(stream, 8, 4, 0, 0, 0, 0, 0, (byte[]?)null, 0);
        DecodeWorkerProtocol.WriteQuit(stream);
        stream.Position = 0;

        Assert.Equal(new DecodeWorkerProtocol.Hello(DecodeWorkerProtocol.Version, 1234), DecodeWorkerProtocol.Read(stream));
        var request = Assert.IsType<DecodeWorkerProtocol.Request>(DecodeWorkerProtocol.Read(stream)).Value;
        Assert.Equal(new DecodeWorkerRequest(7, DecodeWorkerEngine.Pdf, @"C:\docs\Ünïcode file.pdf", 2, 256, 1024, true), request);
        var response = Assert.IsType<DecodeWorkerProtocol.Response>(DecodeWorkerProtocol.Read(stream)).Value;
        Assert.Equal((7, 1, 5, 612f, 792f, 3, 2), (response.Id, response.Status, response.PageCount, response.WidthDips, response.HeightDips, response.PixelWidth, response.PixelHeight));
        Assert.Equal(pixels, response.Pixels);
        var busy = Assert.IsType<DecodeWorkerProtocol.Response>(DecodeWorkerProtocol.Read(stream)).Value;
        Assert.Equal(4, busy.Status);
        Assert.Null(busy.Pixels);
        Assert.IsType<DecodeWorkerProtocol.Quit>(DecodeWorkerProtocol.Read(stream));
        Assert.Null(DecodeWorkerProtocol.Read(stream)); // the end of the stream: the other side went away
    }

    [Fact]
    public void A_response_copies_rows_from_a_padded_native_stride()
    {
        using var stream = new MemoryStream();
        var native = new byte[2 * 16]; // 2 rows, 2 pixels each, stride 16 (8 bytes of padding per row)
        for (var i = 0; i < native.Length; i++) native[i] = (byte)(i + 1);
        DecodeWorkerProtocol.WriteResponse(stream, 1, 1, 0, 0, 0, 2, 2, native, 16);
        stream.Position = 0;
        var response = Assert.IsType<DecodeWorkerProtocol.Response>(DecodeWorkerProtocol.Read(stream)).Value;
        Assert.Equal(native[0..8].Concat(native[16..24]).ToArray(), response.Pixels);
    }

    [Theory]
    [InlineData(new byte[] { 0, 0, 0, 0, 3 })]                    // a zero length
    [InlineData(new byte[] { 0xFF, 0xFF, 0xFF, 0x7F, 3 })]        // a length past any picture
    [InlineData(new byte[] { 1, 0, 0, 0, 77 })]                   // an unknown frame type
    [InlineData(new byte[] { 5, 0, 0, 0, 1, 1, 0, 0, 0 })]        // a hello of the wrong size
    public void A_damaged_frame_is_refused_before_anything_is_allocated(byte[] frame)
    {
        using var stream = new MemoryStream(frame);
        Assert.Throws<InvalidDataException>(() => DecodeWorkerProtocol.Read(stream));
    }

    [Fact]
    public void A_response_whose_picture_does_not_match_its_length_is_refused()
    {
        using var stream = new MemoryStream();
        var header = new byte[4 + 1 + 28];
        BitConverter.GetBytes(1 + 28 + 16).CopyTo(header, 0);  // says 16 bytes of pixels
        header[4] = DecodeWorkerProtocol.ResponseFrame;
        BitConverter.GetBytes(100).CopyTo(header, 5 + 20);    // but 100 x 100
        BitConverter.GetBytes(100).CopyTo(header, 5 + 24);
        stream.Write(header);
        stream.Position = 0;
        Assert.Throws<InvalidDataException>(() => DecodeWorkerProtocol.Read(stream));
    }

    [Fact]
    public void The_hidden_switch_is_parsed_strictly()
    {
        Assert.True(DecodeWorkerHost.TryParse([DecodeWorkerHost.Switch, "glide-decode-1-abc", "42"], out var pipe, out var parent));
        Assert.Equal(("glide-decode-1-abc", 42), (pipe, parent));
        Assert.False(DecodeWorkerHost.TryParse([DecodeWorkerHost.Switch, "other-pipe", "42"], out _, out _));
        Assert.False(DecodeWorkerHost.TryParse([DecodeWorkerHost.Switch, "glide-decode-1", "-1"], out _, out _));
        Assert.False(DecodeWorkerHost.TryParse([DecodeWorkerHost.Switch, "glide-decode-1", "42", "image.jpg"], out _, out _));
        Assert.False(DecodeWorkerHost.TryParse(["image.jpg"], out _, out _));
    }

    [Fact]
    public void The_host_loop_serves_a_request_and_ends_on_quit_or_a_broken_pipe()
    {
        // In this process (endProcess: false): the host checks that the pipe's server is its parent (this process), says hello, answers.
        foreach (var quit in new[] { true, false })
        {
            var name = "glide-decode-" + Guid.NewGuid().ToString("N");
            using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly);
            var host = Task.Run(() => DecodeWorkerHost.Run(name, Environment.ProcessId, new TestDecodeWorkerEngines(), endProcess: false));
            server.WaitForConnection();
            Assert.IsType<DecodeWorkerProtocol.Hello>(DecodeWorkerProtocol.Read(server));
            DecodeWorkerProtocol.WriteRequest(server, new DecodeWorkerRequest(3, DecodeWorkerEngine.Test, "ok", 0, 5, 4, false));
            Assert.Equal(new DecodeWorkerProtocol.Started(3), DecodeWorkerProtocol.Read(server)); // 5.2.7 (review): "it runs now"
            var answer = Assert.IsType<DecodeWorkerProtocol.Response>(DecodeWorkerProtocol.Read(server)).Value;
            Assert.Equal((3, 1, 5, 4), (answer.Id, answer.Status, answer.PixelWidth, answer.PixelHeight));
            if (quit) DecodeWorkerProtocol.WriteQuit(server);
            else server.Disconnect();
            Assert.True(host.Wait(TimeSpan.FromSeconds(30)), "the host must end when Glide says quit or goes away");
            Assert.Equal(0, host.Result);
        }
    }

    [Fact]
    public void The_host_refuses_a_pipe_whose_server_is_not_its_parent()
    {
        var name = "glide-decode-" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly);
        var host = Task.Run(() => DecodeWorkerHost.Run(name, Environment.ProcessId + 1, new TestDecodeWorkerEngines(), endProcess: false));
        server.WaitForConnection();
        Assert.True(host.Wait(TimeSpan.FromSeconds(30)));
        Assert.Equal(2, host.Result);
    }

    // ---- supervision with a test host process ------------------------------------------------------------------------------

    [Fact]
    public void The_decode_process_answers_and_runs_requests_side_by_side()
    {
        var client = NewClient();
        Assert.Equal(DecodeWorkerHealth.Unstarted, client.Health);
        var results = Enumerable.Range(0, 6).AsParallel().WithDegreeOfParallelism(6)
            .Select(i => (Outcome: Ask(client, "slow-150-" + i, out var response), Response: response)).ToList();
        Assert.All(results, r => Assert.Equal(DecodeWorkerOutcome.Answered, r.Outcome));
        Assert.All(results, r => Assert.Equal((1, 4, 3), (r.Response!.Status, r.Response.PixelWidth, r.Response.PixelHeight)));
        Assert.All(results, r => Assert.Equal(new byte[] { 10, 20, 30, 255 }, r.Response!.Pixels![..4]));
        Assert.Equal(1, client.Starts);
        Assert.Equal(DecodeWorkerHealth.Running, client.Health);
        Assert.NotEqual(Environment.ProcessId, client.ProcessId);
    }

    [Fact]
    public void A_crash_costs_one_file_and_the_process_comes_back()
    {
        var client = NewClient();
        Assert.Equal(DecodeWorkerOutcome.Answered, Ask(client, "ok", out _));
        var first = client.ProcessId;

        // Crashing alone: that file is skipped for the session; Glide (this process) is unaffected.
        Assert.Equal(DecodeWorkerOutcome.Refused, Ask(client, "crash-alone", out var none));
        Assert.Null(none);
        Assert.Equal(1, client.Crashes);
        Assert.True(client.IsRefused("crash-alone"));
        Assert.Equal(DecodeWorkerOutcome.Refused, Ask(client, "crash-alone", out _)); // never sent again

        // The next request restarts it after the back-off.
        WaitPastBackoff(client);
        Assert.Equal(DecodeWorkerOutcome.Answered, Ask(client, "ok", out var after));
        Assert.Equal(1, after!.Status);
        Assert.Equal(2, client.Starts);
        Assert.NotEqual(first, client.ProcessId);
    }

    [Fact]
    public void Requests_in_flight_when_another_file_crashes_the_process_are_tried_again_not_blamed()
    {
        var client = NewClient();
        Assert.Equal(DecodeWorkerOutcome.Answered, Ask(client, "ok", out _));
        var slow = Task.Run(() => Ask(client, "slow-4000-innocent", out _));
        Thread.Sleep(300); // the slow request is inside the process
        var crash = Ask(client, "crash-after-200", out _);
        Assert.Equal(DecodeWorkerOutcome.Retry, slow.Result);   // two in flight: nobody is skipped yet
        Assert.Equal(DecodeWorkerOutcome.Retry, crash);
        Assert.False(client.IsRefused("slow-4000-innocent"));
        Assert.False(client.IsRefused("crash-after-200"));
        // The same file crashing it a second time is skipped.
        WaitPastBackoff(client);
        Assert.Equal(DecodeWorkerOutcome.Refused, Ask(client, "crash-after-200", out _));
        Assert.True(client.IsRefused("crash-after-200"));
        Assert.False(client.IsRefused("slow-4000-innocent"));
    }

    [Fact]
    public void A_hanging_request_is_ended_with_its_process_and_its_file_is_skipped()
    {
        var client = NewClient();
        Assert.Equal(DecodeWorkerOutcome.Answered, Ask(client, "ok", out _));
        var first = client.ProcessId;
        using var process = Process.GetProcessById(first);
        var started = Stopwatch.StartNew();
        Assert.Equal(DecodeWorkerOutcome.Refused, Ask(client, "hang", out _, seconds: 2));
        Assert.InRange(started.Elapsed.TotalSeconds, 1.5, 20);
        Assert.True(process.WaitForExit(10_000), "the stuck process is ended, not left running");
        Assert.True(client.IsRefused("hang"));
        Assert.True(ShellPreviewGuard.IsKnownTimedOut("hang"));
        WaitPastBackoff(client);
        Assert.Equal(DecodeWorkerOutcome.Answered, Ask(client, "ok", out _));
        Assert.NotEqual(first, client.ProcessId);
    }

    [Fact]
    public void A_burst_of_crashes_stops_the_process_for_the_session()
    {
        var client = NewClient();
        client.CrashBurstLimitForThis = 2;
        for (var i = 0; i < 3; i++)
        {
            WaitPastBackoff(client);
            Assert.Equal(DecodeWorkerOutcome.Refused, Ask(client, "crash-alone-" + i, out _));
        }
        Assert.Equal(DecodeWorkerHealth.Disabled, client.Health);
        Assert.Equal(DecodeWorkerOutcome.Refused, Ask(client, "ok", out _)); // nothing is started or sent any more
        Assert.Equal(3, client.Starts);
        // Crash-loop protection reads it as "the engine is not available": a protected engine is off, an unprotected one too with On.
        Assert.Equal(DecodeRoute.Off, DecodeIsolation.Decide(DecodeEngine.Pdf, DecodeIsolationMode.Automatic, false, client.Health));
    }

    [Fact]
    public void Stop_ends_the_process_and_the_next_request_starts_it_again()
    {
        var client = NewClient();
        Assert.Equal(DecodeWorkerOutcome.Answered, Ask(client, "ok", out _));
        using var process = Process.GetProcessById(client.ProcessId);
        client.Stop("standby");
        Assert.True(process.WaitForExit(10_000));
        Assert.Equal(DecodeWorkerHealth.Unstarted, client.Health);
        Assert.Equal(DecodeWorkerOutcome.Answered, Ask(client, "ok", out _));
        Assert.Equal(2, client.Starts);
        Assert.Equal(0, client.Crashes); // ended by Glide: not a crash
    }

    [Fact]
    public void A_missing_launcher_or_a_process_that_never_answers_makes_the_helper_unavailable()
    {
        var none = new DecodeWorkerClient();
        Assert.Equal(DecodeWorkerHealth.LaunchFailed, none.Health);
        Assert.Equal(DecodeWorkerOutcome.Refused, none.Call(DecodeWorkerEngine.Test, "ok", 0, 1, 1, false, TimeSpan.FromSeconds(1), default, out _));

        var silent = new DecodeWorkerClient
        {
            LauncherOverride = _ => new ProcessStartInfo("cmd.exe", "/c exit 0"), // starts, never connects
            ConnectTimeout = TimeSpan.FromSeconds(2),
            BackoffBase = TimeSpan.FromMilliseconds(10),
            BackoffMax = TimeSpan.FromMilliseconds(20),
        };
        _clients.Add(silent);
        for (var i = 0; i < 2; i++)
        {
            WaitPastBackoff(silent);
            Assert.NotEqual(DecodeWorkerOutcome.Answered, silent.Call(DecodeWorkerEngine.Test, "ok", 0, 1, 1, false, TimeSpan.FromSeconds(1), default, out _));
        }
        Assert.Equal(DecodeWorkerHealth.LaunchFailed, silent.Health);
        // Automatic keeps an engine that did not crash in Glide's process when the helper cannot run at all; On does not.
        Assert.Equal(DecodeRoute.InProcess, DecodeIsolation.Decide(DecodeEngine.Pdf, DecodeIsolationMode.Automatic, false, DecodeWorkerHealth.LaunchFailed));
        Assert.Equal(DecodeRoute.Off, DecodeIsolation.Decide(DecodeEngine.Pdf, DecodeIsolationMode.On, false, DecodeWorkerHealth.LaunchFailed));
    }

    // ---- 5.2.7 review: start-up, queueing, cancellation, writes, the job ---------------------------------------------------------

    [Fact]
    public void While_a_helper_start_hangs_health_never_blocks_and_a_caller_waits_only_its_own_time()
    {
        var client = new DecodeWorkerClient
        {
            LauncherOverride = pipe => TestHost(pipe, TestAssemblyEntryPoint.DecodeWorkerNeverConnectsSwitch),
            ConnectTimeout = TimeSpan.FromSeconds(20),
            BackoffBase = TimeSpan.FromMilliseconds(20),
            BackoffMax = TimeSpan.FromMilliseconds(40),
        };
        _clients.Add(client);
        var call = Stopwatch.StartNew();
        var caller = Task.Run(() => client.Call(DecodeWorkerEngine.Test, "ok", 0, 1, 1, false, TimeSpan.FromSeconds(1), CancellationToken.None, out _));
        Thread.Sleep(200);
        // The start is under way on a background task; nobody holds the client's lock for it (5.2.7 review: it did, for up to 30 s).
        var worst = 0.0;
        for (var i = 0; i < 50; i++)
        {
            var read = Stopwatch.StartNew();
            Assert.Equal(DecodeWorkerHealth.Starting, client.Health);
            client.Prewarm();
            worst = Math.Max(worst, read.Elapsed.TotalMilliseconds);
        }
        Assert.True(worst < 100, $"Health / Prewarm took {worst:F0} ms during a start");
        Assert.Equal(DecodeWorkerOutcome.Retry, caller.Result);
        Assert.InRange(call.Elapsed.TotalSeconds, 0.5, 5); // its own 1 s, not the 20 s connection limit
        var stop = Stopwatch.StartNew();
        client.Stop("standby");
        Assert.True(stop.ElapsedMilliseconds < 1000, $"Stop took {stop.ElapsedMilliseconds} ms during a start");
    }

    [Fact]
    public void A_helper_that_ends_before_it_connects_fails_at_once_and_repeated_failed_starts_give_up()
    {
        var connectedOnce = false;
        var client = new DecodeWorkerClient
        {
            // The first start is a real helper; every later one ends at once (as if antivirus blocked it from then on).
            LauncherOverride = pipe =>
            {
                if (!connectedOnce) { connectedOnce = true; return TestHost(pipe); }
                return new ProcessStartInfo("cmd.exe", "/c exit 0");
            },
            ConnectTimeout = TimeSpan.FromSeconds(30),
            BackoffBase = TimeSpan.FromMilliseconds(20),
            BackoffMax = TimeSpan.FromMilliseconds(40),
        };
        _clients.Add(client);
        Assert.Equal(DecodeWorkerOutcome.Answered, Ask(client, "ok", out _));
        client.Stop("standby");
        var failures = 0;
        var watch = Stopwatch.StartNew();
        while (client.Health is not (DecodeWorkerHealth.Disabled or DecodeWorkerHealth.LaunchFailed) && watch.Elapsed < TimeSpan.FromSeconds(25))
        {
            var one = Stopwatch.StartNew();
            Assert.NotEqual(DecodeWorkerOutcome.Answered, Ask(client, "ok", out _, seconds: 30));
            Assert.True(one.Elapsed < TimeSpan.FromSeconds(8), $"a start whose process ended took {one.Elapsed.TotalSeconds:F1} s to fail (limit 30 s)");
            failures++;
            WaitPastBackoff(client);
        }
        Assert.Equal(DecodeWorkerHealth.Disabled, client.Health); // it connected once: off for the session, never stalls again
        Assert.InRange(failures, 3, 6);
    }

    [Fact]
    public void Time_spent_queued_behind_other_files_is_never_held_against_a_file()
    {
        var client = NewClient();
        Assert.Equal(DecodeWorkerOutcome.Answered, Ask(client, "ok", out _));
        var first = client.ProcessId;
        // One helper thread: the third request waits about 2.4 s before it starts; each limit is 1.5 s of running time.
        var calls = Enumerable.Range(0, 3).Select(i => Task.Run(() =>
            client.Call(DecodeWorkerEngine.TestSerial, "slow-1200-" + i, 0, 1, 1, false, TimeSpan.FromSeconds(1.5), CancellationToken.None, out _))).ToArray();
        Task.WaitAll(calls);
        Assert.All(calls, c => Assert.Equal(DecodeWorkerOutcome.Answered, c.Result));
        Assert.Equal(first, client.ProcessId); // not ended as "hung"
        Assert.Equal(0, client.Crashes);
        Assert.False(client.IsRefused("slow-1200-2"));
    }

    [Fact]
    public void Requests_whose_callers_gave_up_are_dropped_in_the_helper_and_nobody_is_blamed()
    {
        var client = NewClient();
        Assert.Equal(DecodeWorkerOutcome.Answered, Ask(client, "ok", out _));
        var first = client.ProcessId;
        var running = Task.Run(() => client.Call(DecodeWorkerEngine.TestSerial, "slow-1500-running", 0, 1, 1, false, TimeSpan.FromSeconds(5), CancellationToken.None, out _));
        Thread.Sleep(200);
        var cancelled = Enumerable.Range(0, 4).Select(i => Task.Run(() =>
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
            return client.Call(DecodeWorkerEngine.TestSerial, "slow-1500-queued-" + i, 0, 1, 1, false, TimeSpan.FromSeconds(2), cts.Token, out _);
        })).ToArray();
        foreach (var task in cancelled) Assert.ThrowsAny<OperationCanceledException>(() => task.GetAwaiter().GetResult());
        Assert.Equal(DecodeWorkerOutcome.Answered, running.Result);
        // The four queued ones were skipped, not run (4 x 1.5 s): the next request starts at once.
        var next = Stopwatch.StartNew();
        Assert.Equal(DecodeWorkerOutcome.Answered, client.Call(DecodeWorkerEngine.TestSerial, "ok-after", 0, 1, 1, false, TimeSpan.FromSeconds(5), CancellationToken.None, out _));
        Assert.True(next.Elapsed < TimeSpan.FromSeconds(2), $"the queue still held the cancelled requests ({next.Elapsed.TotalSeconds:F1} s)");
        Thread.Sleep(3000); // the watchdog runs: no false hang verdict
        Assert.Equal(first, client.ProcessId);
        Assert.Equal(0, client.Crashes);
        Assert.All(Enumerable.Range(0, 4), i => Assert.False(client.IsRefused("slow-1500-queued-" + i)));
    }

    [Fact]
    public void A_caller_that_gives_up_keeps_its_engine_slot_until_the_helper_really_finished()
    {
        var client = NewClient();
        var gate = new NativeWorkGate("test", 1);
        Assert.Equal(DecodeWorkerOutcome.Answered, Ask(client, "ok", out _));
        using var cts = new CancellationTokenSource();
        var slot = gate.TryEnter(0, TimeSpan.Zero)!;
        var call = Task.Run(() => client.Call(DecodeWorkerEngine.Test, "slow-1500-slot", 0, 1, 1, false, TimeSpan.FromSeconds(5), cts.Token, out _, slot: slot));
        Thread.Sleep(400);
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => call.GetAwaiter().GetResult());
        Assert.Equal(1, gate.CallsInFlight); // the page is still being drawn in the helper
        var until = Environment.TickCount64 + 10_000;
        while (gate.CallsInFlight != 0 && Environment.TickCount64 < until) Thread.Sleep(20);
        Assert.Equal(0, gate.CallsInFlight); // given back with the helper's answer
    }

    [Fact]
    public void A_helper_that_stops_reading_never_hangs_stop_and_is_ended_as_hung()
    {
        var client = NewClient();
        client.WriteTimeout = TimeSpan.FromSeconds(3);
        Assert.Equal(DecodeWorkerOutcome.Answered, Ask(client, "ok", out _));
        var first = client.ProcessId;
        using var helper = Process.GetProcessById(first);
        Assert.Equal(DecodeWorkerOutcome.Answered, Ask(client, "freeze-reader", out _));
        // Long requests fill the pipe; their writes block (nobody reads).
        var big = "x" + new string('y', 60_000);
        var flood = Enumerable.Range(0, 12).Select(i => Task.Run(() =>
            client.Call(DecodeWorkerEngine.Test, big + i, 0, 1, 1, false, TimeSpan.FromSeconds(30), CancellationToken.None, out _))).ToArray();
        Thread.Sleep(1000);
        var stop = Stopwatch.StartNew();
        client.Stop("standby"); // 5.2.7 (review): never waits for the pipe's writer
        Assert.True(stop.ElapsedMilliseconds < 1000, $"Stop waited {stop.ElapsedMilliseconds} ms for a blocked write");
        Assert.True(helper.WaitForExit(10_000));
        Assert.True(Task.WaitAll(flood, TimeSpan.FromSeconds(20)), "the blocked callers return");
        // The frozen helper still read (and answered) the one request it was already waiting for; every other one was not answered.
        Assert.True(flood.Count(f => f.Result == DecodeWorkerOutcome.Answered) <= 1);

        // Without Stop: a write that does not finish in time ends the helper as hung, and the next request gets a new one.
        WaitPastBackoff(client);
        Assert.Equal(DecodeWorkerOutcome.Answered, Ask(client, "freeze-reader", out _));
        var second = client.ProcessId;
        var blocked = Enumerable.Range(0, 12).Select(i => Task.Run(() =>
            client.Call(DecodeWorkerEngine.Test, big + "b" + i, 0, 1, 1, false, TimeSpan.FromSeconds(30), CancellationToken.None, out _))).ToArray();
        Assert.True(Task.WaitAll(blocked, TimeSpan.FromSeconds(20)), "a blocked write gives up after its limit");
        WaitPastBackoff(client);
        Assert.Equal(DecodeWorkerOutcome.Answered, Ask(client, "ok", out _));
        Assert.NotEqual(second, client.ProcessId);
    }

    [Fact]
    public void The_helper_runs_in_a_kill_on_close_job_and_its_command_line_is_quoted_for_windows()
    {
        var client = NewClient();
        Assert.Equal(DecodeWorkerOutcome.Answered, Ask(client, "ok", out _));
        using var helper = Process.GetProcessById(client.ProcessId);
        Assert.True(HelperProcessLauncher.IsInJob(helper), "the helper is in the job that ends it with Glide");
        Assert.Equal("plain", HelperProcessLauncher.Quote("plain"));
        Assert.Equal("\"C:\\Program Files\\Glide\\Glide.exe\"", HelperProcessLauncher.Quote("C:\\Program Files\\Glide\\Glide.exe"));
        Assert.Equal("\"a \\\"b\\\"\"", HelperProcessLauncher.Quote("a \"b\""));
        Assert.Equal("\"dir with space\\\\\"", HelperProcessLauncher.Quote("dir with space\\"));
    }

    [Fact]
    public void The_shell_and_the_thumbnail_bridge_run_in_the_helper_process()
    {
        var client = NewClient();
        var bmp = _dir.Combine("tile.bmp");
        File.WriteAllBytes(bmp, Bmp(64, 32));
        Assert.Equal(DecodeWorkerOutcome.Answered,
            client.Call(DecodeWorkerEngine.NativeThumbnail, bmp, 0, 32, 32, false, TimeSpan.FromSeconds(30), CancellationToken.None, out var thumb));
        Assert.Equal(1, thumb!.Status);
        Assert.Equal((32, 16), (thumb.PixelWidth, thumb.PixelHeight));
        Assert.Equal(new byte[] { 30, 20, 10 }, thumb.Pixels![..3]); // BGR of the test colour
        // The Shell: the thumbnail cache may or may not hold the file (status 0 or 1), the preview handler draws it; both run in the
        // helper, which answers and lives on.
        Assert.Equal(DecodeWorkerOutcome.Answered,
            client.Call(DecodeWorkerEngine.ShellCached, bmp, 0, 64, 64, false, TimeSpan.FromSeconds(30), CancellationToken.None, out var cached));
        Assert.True(cached!.Status is 0 or 1);
        Assert.Equal(DecodeWorkerOutcome.Answered,
            client.Call(DecodeWorkerEngine.ShellPreview, bmp, 0, 64, 0, false, TimeSpan.FromSeconds(30), CancellationToken.None, out var preview));
        if (preview!.Status == 1) Assert.True(preview.PixelWidth > 0 && preview.Pixels!.Length == preview.PixelWidth * preview.PixelHeight * 4);
        Assert.Equal(1, client.Starts);
        Assert.Equal(0, client.Crashes);
    }

    private static byte[] Bmp(int width, int height)
    {
        var rowBytes = width * 4;
        var bytes = new byte[54 + rowBytes * height];
        "BM"u8.CopyTo(bytes);
        BitConverter.GetBytes(bytes.Length).CopyTo(bytes, 2);
        BitConverter.GetBytes(54).CopyTo(bytes, 10);
        BitConverter.GetBytes(40).CopyTo(bytes, 14);
        BitConverter.GetBytes(width).CopyTo(bytes, 18);
        BitConverter.GetBytes(height).CopyTo(bytes, 22);
        BitConverter.GetBytes((short)1).CopyTo(bytes, 26);
        BitConverter.GetBytes((short)32).CopyTo(bytes, 28);
        for (var i = 54; i < bytes.Length; i += 4) { bytes[i] = 30; bytes[i + 1] = 20; bytes[i + 2] = 10; bytes[i + 3] = 255; }
        return bytes;
    }

    [Fact]
    public void A_response_can_be_read_straight_into_a_caller_buffer()
    {
        using var stream = new MemoryStream();
        DecodeWorkerProtocol.WriteResponse(stream, 5, 1, 0, 0, 0, 2, 2, Enumerable.Range(1, 16).Select(i => (byte)i).ToArray(), 8);
        stream.Write(DecodeWorkerProtocol.BuildIdFrame(DecodeWorkerProtocol.StartedFrame, 9));
        stream.Write(DecodeWorkerProtocol.BuildIdFrame(DecodeWorkerProtocol.CancelFrame, 10));
        stream.Position = 0;
        var target = new byte[2 * 12]; // rows of 12 bytes (4 bytes of padding)
        var handle = System.Runtime.InteropServices.GCHandle.Alloc(target, System.Runtime.InteropServices.GCHandleType.Pinned);
        bool? completed = null;
        try
        {
            var frame = DecodeWorkerProtocol.Read(stream, (id, w, h) => id == 5 && (w, h) == (2, 2)
                ? new DecodeWorkerPixelTarget { Address = handle.AddrOfPinnedObject(), RowBytes = 12, Complete = ok => completed = ok, Result = "bitmap" }
                : null);
            var response = Assert.IsType<DecodeWorkerProtocol.Response>(frame).Value;
            Assert.Null(response.Pixels);
            Assert.Equal("bitmap", response.Target);
            Assert.True(completed);
            Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 0, 0, 0, 0, 9, 10, 11, 12, 13, 14, 15, 16, 0, 0, 0, 0 }, target);
        }
        finally { handle.Free(); }
        Assert.Equal(new DecodeWorkerProtocol.Started(9), DecodeWorkerProtocol.Read(stream));
        Assert.Equal(new DecodeWorkerProtocol.Cancel(10), DecodeWorkerProtocol.Read(stream));
    }

    [Fact]
    public void A_real_pdf_is_drawn_by_the_windows_pdf_engine_in_the_test_host_process()
    {
        var client = NewClient();
        var path = _dir.Combine("red.pdf");
        File.WriteAllBytes(path, TinyPdf.Build((200, 100, 255, 0, 0)));
        var outcome = client.Call(DecodeWorkerEngine.Pdf, path, 0, 200, 800, true, TimeSpan.FromSeconds(60), CancellationToken.None, out var response);
        Assert.Equal(DecodeWorkerOutcome.Answered, outcome);
        Assert.Equal(1, response!.Status);
        Assert.Equal(1, response.PageCount);
        Assert.True(response.WidthDips > 0 && response.HeightDips > 0);
        Assert.Equal(200, response.PixelWidth);
        var centre = ((response.PixelHeight / 2) * response.PixelWidth + response.PixelWidth / 2) * 4;
        Assert.True(response.Pixels![centre + 2] > 200 && response.Pixels[centre + 1] < 60 && response.Pixels[centre] < 60, "the page's red square");
        // This test process never loaded the PDF engine for it.
        Assert.Equal(1, client.Starts);
    }
}

/// <summary>
/// The decode-process engine of the test host: the path of a <see cref="DecodeWorkerEngine.Test"/> request is a command ("ok",
/// "slow-&lt;ms&gt;-...", "crash-...", "crash-after-&lt;ms&gt;", "hang"); PDF requests go to the real engines.
/// </summary>
internal sealed class TestDecodeWorkerEngines : IDecodeWorkerEngines
{
    private readonly NativeDecodeWorkerEngines _real = new();

    public (string Lane, int Threads, ApartmentState Apartment) LaneFor(DecodeWorkerEngine engine) => engine switch
    {
        DecodeWorkerEngine.Test => ("test", 8, ApartmentState.MTA),
        DecodeWorkerEngine.TestSerial => ("serial", 1, ApartmentState.MTA),
        _ => _real.LaneFor(engine),
    };

    public DecodeWorkerOutput Decode(DecodeWorkerRequest request)
    {
        if (request.Engine is not (DecodeWorkerEngine.Test or DecodeWorkerEngine.TestSerial)) return _real.Decode(request);
        var command = request.Path;
        if (command == "freeze-reader") DecodeWorkerHost.ReaderGateForTests.Reset(); // the helper stops reading Glide's requests
        if (command.StartsWith("crash-after-", StringComparison.Ordinal))
        {
            Thread.Sleep(int.Parse(command.Split('-')[2], System.Globalization.CultureInfo.InvariantCulture));
            End();
        }
        if (command.StartsWith("crash", StringComparison.Ordinal)) End();
        if (command == "hang") Thread.Sleep(Timeout.Infinite);
        if (command.StartsWith("slow-", StringComparison.Ordinal))
            Thread.Sleep(int.Parse(command.Split('-')[1], System.Globalization.CultureInfo.InvariantCulture));
        var bytes = request.Width * request.Height * 4;
        var pixels = Marshal.AllocHGlobal(bytes);
        for (var i = 0; i < bytes; i += 4)
        {
            Marshal.WriteByte(pixels, i, 10);
            Marshal.WriteByte(pixels, i + 1, 20);
            Marshal.WriteByte(pixels, i + 2, 30);
            Marshal.WriteByte(pixels, i + 3, 255);
        }
        return new DecodeWorkerOutput(1, 0, 0, 0, request.Width, request.Height, request.Width * 4, pixels, Marshal.FreeHGlobal);
    }

    // A crash as the parent sees it: the process is gone at once (TerminateProcess), without Windows Error Reporting (no report, no
    // Application Error event).
    private static void End()
    {
        using var self = Process.GetCurrentProcess();
        self.Kill();
        Thread.Sleep(Timeout.Infinite);
    }
}
