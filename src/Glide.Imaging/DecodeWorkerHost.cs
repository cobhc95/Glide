using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.InteropServices;

namespace Glide.Imaging;

/// <summary>What an engine of the decode process produced: a status, PDF page facts and native BGRA pixels (freed by <see cref="Free"/>).</summary>
public readonly record struct DecodeWorkerOutput(int Status, int PageCount, float WidthDips, float HeightDips, int Width, int Height, long Stride,
    IntPtr Pixels, Action<IntPtr>? Free)
{
    public static DecodeWorkerOutput Failed(int status = 0) => new(status, 0, 0, 0, 0, 0, 0, IntPtr.Zero, null);
}

/// <summary>The engines a decode process runs (the real ones: <see cref="NativeDecodeWorkerEngines"/>; tests: their own).</summary>
public interface IDecodeWorkerEngines
{
    /// <summary>Which queue a request goes to, and how many threads (and which apartment) serve that queue.</summary>
    (string Lane, int Threads, ApartmentState Apartment) LaneFor(DecodeWorkerEngine engine);

    DecodeWorkerOutput Decode(DecodeWorkerRequest request);
}

/// <summary>
/// 5.2.7 (GitHub issue #7): the decode process's side (<see cref="DecodeWorkerClient"/>). Glide.exe started with <see cref="Switch"/>
/// connects to the pipe it was given, checks that the process at the other end is its parent, and serves requests on a few threads per
/// engine (PDF: the render limit, MTA; Shell: STA; the thumbnail bridge: MTA) until the pipe ends. It shows no window, touches no
/// settings, never writes the decode journal, and ends itself with TerminateProcess the moment the pipe breaks: nothing is torn down
/// while an engine may still run, and a stuck engine never keeps it alive.
/// </summary>
public static partial class DecodeWorkerHost
{
    /// <summary>The hidden command-line switch: <c>Glide.exe --glide-decode-worker &lt;pipe name&gt; &lt;parent process id&gt;</c>.</summary>
    public const string Switch = "--glide-decode-worker";

    /// <summary>Parses the switch; true with the pipe and the parent's process id.</summary>
    public static bool TryParse(string[] args, out string pipeName, out int parentPid)
    {
        pipeName = "";
        parentPid = 0;
        if (args.Length != 3 || !string.Equals(args[0], Switch, StringComparison.Ordinal)) return false;
        if (!args[1].StartsWith("glide-decode-", StringComparison.Ordinal) || args[1].Length > 128) return false;
        if (!int.TryParse(args[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out parentPid) || parentPid <= 0) return false;
        pipeName = args[1];
        return true;
    }

    /// <summary>
    /// Serves requests until the pipe ends, then ends the process (exit code 0) without returning, unless
    /// <paramref name="endProcess"/> is false (tests run it inside their own host). Returns 2 when it could not connect.
    /// </summary>
    public static int Run(string pipeName, int parentPid, IDecodeWorkerEngines engines, bool endProcess = true)
    {
        if (OperatingSystem.IsWindows())
        {
            // No Windows Error Reporting dialog for a crash in here (Glide restarts the process), no "insert a disk" boxes.
            try { _ = SetErrorMode(SemFailCriticalErrors | SemNoGpFaultErrorBox | SemNoOpenFileErrorBox); } catch { }
            // A GUI-subsystem process that never reads its message queue keeps the "app starting" cursor spinning for seconds after
            // it was started; one look at the (empty) queue tells Windows this process is idle and the cursor goes back at once.
            if (endProcess) { try { _ = PeekMessageW(out _, IntPtr.Zero, 0, 0, 0); } catch { } }
        }
        NamedPipeClientStream pipe;
        try
        {
            // Asynchronous (overlapped) handle: the reader thread waits in a read while the engine threads write their answers; on a
            // synchronous handle Windows serialises the two and the write would wait for the next request (a deadlock).
            pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
            pipe.Connect(15_000);
            if (OperatingSystem.IsWindows() && (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var server) || server != (uint)parentPid))
                return End(2, endProcess);
            DecodeWorkerProtocol.WriteHello(pipe, Environment.ProcessId);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
        {
            return End(2, endProcess);
        }

        var writeLock = new object();
        // 5.2.7 (review): requests Glide no longer waits for. One that has not started yet is answered "skipped" without running.
        var cancelled = new ConcurrentDictionary<int, byte>();
        var lanes = new ConcurrentDictionary<string, BlockingCollection<DecodeWorkerRequest>>(StringComparer.Ordinal);
        BlockingCollection<DecodeWorkerRequest> LaneQueue(DecodeWorkerEngine engine)
        {
            var (name, threads, apartment) = engines.LaneFor(engine);
            return lanes.GetOrAdd(name, _ =>
            {
                var queue = new BlockingCollection<DecodeWorkerRequest>();
                for (var i = 0; i < Math.Clamp(threads, 1, 8); i++)
                {
                    var thread = new Thread(() => Serve(queue, engines, pipe, writeLock, cancelled, endProcess)) { IsBackground = true, Name = "Glide decode " + name };
                    if (OperatingSystem.IsWindows()) thread.SetApartmentState(apartment);
                    thread.Start();
                }
                return queue;
            });
        }

        try
        {
            while (true)
            {
                ReaderGateForTests.Wait();
                var frame = DecodeWorkerProtocol.Read(pipe);
                if (frame is null or DecodeWorkerProtocol.Quit) break;
                if (frame is DecodeWorkerProtocol.Request { Value: var request }) LaneQueue(request.Engine).Add(request);
                else if (frame is DecodeWorkerProtocol.Cancel { Id: var id }) cancelled[id] = 0;
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidDataException or InvalidOperationException) { }
        return End(0, endProcess);
    }

    /// <summary>Tests: the read loop waits here before every frame (reset = Glide's writes pile up as if the helper stopped reading).</summary>
    internal static ManualResetEventSlim ReaderGateForTests { get; } = new(true);

    private static unsafe void Serve(BlockingCollection<DecodeWorkerRequest> queue, IDecodeWorkerEngines engines, Stream pipe, object writeLock,
        ConcurrentDictionary<int, byte> cancelled, bool endProcess)
    {
        foreach (var request in queue.GetConsumingEnumerable())
        {
            DecodeWorkerOutput output;
            try
            {
                // Cancelled while queued: answered at once, no engine runs. Otherwise Glide learns that it started (its time limit and any
                // hang verdict count from here, so time spent queued behind other files is never held against this one).
                var skip = cancelled.TryRemove(request.Id, out _);
                lock (writeLock)
                {
                    if (skip) DecodeWorkerProtocol.WriteResponse(pipe, request.Id, DecodeWorkerProtocol.StatusSkipped, 0, 0, 0, 0, 0, (byte*)null, 0);
                    else { pipe.Write(DecodeWorkerProtocol.BuildIdFrame(DecodeWorkerProtocol.StartedFrame, request.Id)); pipe.Flush(); }
                }
                if (skip) continue;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                if (endProcess) End(0, endProcess: true); // Glide is gone
                return;
            }
            try { output = engines.Decode(request); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { output = DecodeWorkerOutput.Failed(); }
            catch (OutOfMemoryException) { output = DecodeWorkerOutput.Failed(); }
            try
            {
                lock (writeLock)
                    DecodeWorkerProtocol.WriteResponse(pipe, request.Id, output.Status, output.PageCount, output.WidthDips, output.HeightDips,
                        output.Width, output.Height, (byte*)output.Pixels, output.Stride);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                if (endProcess) End(0, endProcess: true); // Glide is gone
                return;
            }
            finally
            {
                if (output.Pixels != IntPtr.Zero) output.Free?.Invoke(output.Pixels);
                cancelled.TryRemove(request.Id, out _); // a cancel that came after it started
            }
        }
    }

    private static int End(int exitCode, bool endProcess)
    {
        if (endProcess && OperatingSystem.IsWindows())
        {
            // Never a normal exit: no DLL of an engine that may still run on a pool thread is told to tear down.
            TerminateProcess(GetCurrentProcess(), (uint)exitCode);
        }
        if (endProcess) Environment.Exit(exitCode);
        return exitCode;
    }

    private const uint SemFailCriticalErrors = 0x0001, SemNoGpFaultErrorBox = 0x0002, SemNoOpenFileErrorBox = 0x8000;

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr Hwnd;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int X;
        public int Y;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PeekMessageW(out Msg message, IntPtr window, uint filterMin, uint filterMax, uint remove);

    [LibraryImport("kernel32.dll")]
    private static partial uint SetErrorMode(uint mode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint serverProcessId);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GetCurrentProcess();

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateProcess(IntPtr process, uint exitCode);
}

/// <summary>
/// 5.2.7: the real engines of the decode process: the Windows PDF engine (<see cref="PdfPageRenderer.RenderRaw"/>), the Windows Shell
/// (thumbnail cache, Shell preview) and the native thumbnail bridge. Each produces native pixels that are written to the pipe and freed.
/// </summary>
public sealed class NativeDecodeWorkerEngines : IDecodeWorkerEngines
{
    /// <summary>Threads of the thumbnail-bridge queue (the client's gate for that engine has the same size).</summary>
    public const int ThumbnailThreads = 4;

    public (string Lane, int Threads, ApartmentState Apartment) LaneFor(DecodeWorkerEngine engine) => engine switch
    {
        DecodeWorkerEngine.Pdf => ("pdf", PdfPageRenderer.MaxConcurrentRenders, ApartmentState.MTA),
        DecodeWorkerEngine.ShellCached or DecodeWorkerEngine.ShellPreview => ("shell", ShellPreviewGuard.MaxLiveShellCalls, ApartmentState.STA),
        _ => ("thumbnail", ThumbnailThreads, ApartmentState.MTA),
    };

    public DecodeWorkerOutput Decode(DecodeWorkerRequest request)
    {
        switch (request.Engine)
        {
            case DecodeWorkerEngine.Pdf:
            {
                var status = PdfPageRenderer.RenderRaw(request.Path, request.Page, request.Width, request.Height, request.Fit, out var image, out var info);
                return Output(status, image, info.PageCount, info.WidthDips, info.HeightDips);
            }
            case DecodeWorkerEngine.ShellCached:
            {
                var status = NativeImageDecoder.RawShellCached(request.Path, request.Width, request.Height, out var image);
                return Output(status, image);
            }
            case DecodeWorkerEngine.ShellPreview:
            {
                var status = NativeImageDecoder.RawShellPreview(request.Path, request.Width, out var image);
                return Output(status, image);
            }
            case DecodeWorkerEngine.NativeThumbnail:
            {
                // 5.2.7 (review): out of Glide's process, so Microsoft's Store codecs may run too (built-in decoders first).
                var status = NativeImageDecoder.RawThumbnail(request.Path, request.Width, request.Height, out var image, allowStoreCodecs: true);
                return Output(status, image);
            }
            default:
                return DecodeWorkerOutput.Failed();
        }
    }

    private static DecodeWorkerOutput Output(int status, NativeImageDecoder.NativeDecodedImage image, int pageCount = 0, float widthDips = 0, float heightDips = 0)
    {
        if (image.Data == IntPtr.Zero || status != 1 || image.Width == 0 || image.Height == 0 || image.Width > 65536 || image.Height > 65536 ||
            image.Stride < image.Width * 4u || image.BufferBytes < (ulong)image.Stride * image.Height)
        {
            if (image.Data != IntPtr.Zero) NativeImageDecoder.RawGlideFreeBuffer(image.Data);
            return new DecodeWorkerOutput(status == 1 ? 0 : status, pageCount, widthDips, heightDips, 0, 0, 0, IntPtr.Zero, null);
        }
        return new DecodeWorkerOutput(status, pageCount, widthDips, heightDips, (int)image.Width, (int)image.Height, image.Stride, image.Data,
            NativeImageDecoder.RawGlideFreeBuffer);
    }
}
