using System.Buffers.Binary;
using System.Text;

namespace Glide.Imaging;

/// <summary>5.2.7 (GitHub issue #7): what the separate decode process is asked to run.</summary>
public enum DecodeWorkerEngine : byte
{
    /// <summary>A PDF page through the Windows PDF engine (width x height box; Fit = measure and fit in one call).</summary>
    Pdf = 1,
    /// <summary>Windows' thumbnail cache only (IShellItemImageFactory, SIIGBF_INCACHEONLY), into a width x height box.</summary>
    ShellCached = 2,
    /// <summary>A Shell thumbnail with extraction (the viewer's last resort); width = longest side.</summary>
    ShellPreview = 3,
    /// <summary>The native thumbnail bridge (GlideDecodeThumbnailW: TIFF, BMP, JPEG XR, WebP, DDS and the other built-in WIC formats).</summary>
    NativeThumbnail = 4,
    /// <summary>Tests only (the test host's engine, one thread: requests queue behind each other).</summary>
    TestSerial = 98,
    /// <summary>Tests only (the test host's engine).</summary>
    Test = 99,
}

/// <summary>
/// 5.2.7 (review): where a response's pixels go instead of a new array: the reader thread writes the rows straight into
/// <see cref="Address"/> (rows of <see cref="RowBytes"/>, e.g. a locked bitmap) and then calls <see cref="Complete"/> (true when every
/// row arrived). <see cref="Result"/> is what the caller takes (the bitmap). Saves one full copy and one large allocation per page.
/// </summary>
public sealed class DecodeWorkerPixelTarget
{
    public required IntPtr Address { get; init; }
    public required int RowBytes { get; init; }
    public required Action<bool> Complete { get; init; }
    public object? Result { get; init; }
}

/// <summary>One request to the decode process.</summary>
public sealed record DecodeWorkerRequest(int Id, DecodeWorkerEngine Engine, string Path, int Page, int Width, int Height, bool Fit);

/// <summary>
/// One answer: the engine's status (the native status codes: 1 = picture, 0 = failed; PDF also 2 = password, 3 = page out of range,
/// 4 = engine busy), the page facts of a PDF, and premultiplied BGRA pixels (stride = width * 4), or none.
/// </summary>
public sealed class DecodeWorkerResponse
{
    public int Id { get; init; }
    public int Status { get; init; }
    public int PageCount { get; init; }
    public float WidthDips { get; init; }
    public float HeightDips { get; init; }
    public int PixelWidth { get; init; }
    public int PixelHeight { get; init; }
    /// <summary>The pixels when no <see cref="DecodeWorkerPixelTarget"/> took them (stride = width * 4).</summary>
    public byte[]? Pixels { get; init; }
    /// <summary>The target's result when the rows went straight into a <see cref="DecodeWorkerPixelTarget"/> (the caller owns it).</summary>
    public object? Target { get; init; }
}

/// <summary>
/// 5.2.7: the wire format between Glide and its decode process: an anonymous-looking, per-session named pipe (current user only),
/// little-endian frames <c>[int32 length][byte type][payload]</c>. Deliberately small: a path and a size go in, BGRA pixels or a status
/// come out. Every length is checked before anything is allocated, so a damaged frame ends the connection, never Glide.
/// </summary>
public static class DecodeWorkerProtocol
{
    public const int Version = 1;
    public const byte HelloFrame = 1, RequestFrame = 2, ResponseFrame = 3, QuitFrame = 4;
    /// <summary>5.2.7 (review): helper to Glide, "request id began to run" (deadlines and hang verdicts count from here, not from the send).</summary>
    public const byte StartedFrame = 5;
    /// <summary>5.2.7 (review): Glide to helper, "drop request id if it has not started" (it is then answered <see cref="StatusSkipped"/>).</summary>
    public const byte CancelFrame = 6;
    /// <summary>The answer to a request that was cancelled before it started (no engine ran).</summary>
    public const int StatusSkipped = -3;
    public const int MaxPathBytes = 64 * 1024;
    /// <summary>Largest picture a response may carry (a 6144 x 6144 PDF page is 37.7 MP).</summary>
    public const long MaxPixels = 48_000_000;
    private const int ResponseHeaderBytes = 4 + 4 + 4 + 4 + 4 + 4 + 4; // id, status, page count, width / height dips, pixel width / height
    private const int RequestHeaderBytes = 4 + 1 + 4 + 4 + 4 + 1 + 4;   // id, engine, page, width, height, fit, path bytes

    public abstract record Frame;
    public sealed record Hello(int ProtocolVersion, int ProcessId) : Frame;
    public sealed record Request(DecodeWorkerRequest Value) : Frame;
    public sealed record Response(DecodeWorkerResponse Value) : Frame;
    public sealed record Quit : Frame;
    public sealed record Started(int Id) : Frame;
    public sealed record Cancel(int Id) : Frame;

    /// <summary>A request as bytes (written in one piece, so a writer with a time limit can give up on it).</summary>
    public static byte[] BuildRequest(DecodeWorkerRequest request)
    {
        var path = Encoding.UTF8.GetBytes(request.Path);
        if (path.Length == 0 || path.Length > MaxPathBytes) throw new ArgumentException("The path is empty or too long.", nameof(request));
        var payload = 1 + RequestHeaderBytes + path.Length;
        var frame = new byte[4 + payload];
        var span = frame.AsSpan();
        BinaryPrimitives.WriteInt32LittleEndian(span, payload);
        span[4] = RequestFrame;
        BinaryPrimitives.WriteInt32LittleEndian(span[5..], request.Id);
        span[9] = (byte)request.Engine;
        BinaryPrimitives.WriteInt32LittleEndian(span[10..], request.Page);
        BinaryPrimitives.WriteInt32LittleEndian(span[14..], request.Width);
        BinaryPrimitives.WriteInt32LittleEndian(span[18..], request.Height);
        span[22] = request.Fit ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt32LittleEndian(span[23..], path.Length);
        path.CopyTo(span[27..]);
        return frame;
    }

    /// <summary>A frame that carries only a request id (<see cref="StartedFrame"/>, <see cref="CancelFrame"/>).</summary>
    public static byte[] BuildIdFrame(byte type, int id)
    {
        var frame = new byte[4 + 1 + 4];
        BinaryPrimitives.WriteInt32LittleEndian(frame, 1 + 4);
        frame[4] = type;
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(5), id);
        return frame;
    }

    public static void WriteHello(Stream stream, int processId)
    {
        Span<byte> frame = stackalloc byte[4 + 1 + 8];
        BinaryPrimitives.WriteInt32LittleEndian(frame, 1 + 8);
        frame[4] = HelloFrame;
        BinaryPrimitives.WriteInt32LittleEndian(frame[5..], Version);
        BinaryPrimitives.WriteInt32LittleEndian(frame[9..], processId);
        stream.Write(frame);
        stream.Flush();
    }

    public static void WriteQuit(Stream stream)
    {
        Span<byte> frame = stackalloc byte[5];
        BinaryPrimitives.WriteInt32LittleEndian(frame, 1);
        frame[4] = QuitFrame;
        stream.Write(frame);
        stream.Flush();
    }

    public static void WriteRequest(Stream stream, DecodeWorkerRequest request)
    {
        stream.Write(BuildRequest(request));
        stream.Flush();
    }

    /// <summary>
    /// Writes a response; <paramref name="pixels"/> (premultiplied BGRA rows of <paramref name="stride"/> bytes) may be null, then the
    /// picture size must be 0. Rows are written straight from native memory.
    /// </summary>
    public static unsafe void WriteResponse(Stream stream, int id, int status, int pageCount, float widthDips, float heightDips,
        int pixelWidth, int pixelHeight, byte* pixels, long stride)
    {
        if (pixels is null || pixelWidth <= 0 || pixelHeight <= 0) { pixelWidth = 0; pixelHeight = 0; }
        var pixelCount = (long)pixelWidth * pixelHeight;
        if (pixelCount > MaxPixels || (pixelWidth > 0 && stride < pixelWidth * 4L)) { pixelWidth = 0; pixelHeight = 0; pixelCount = 0; if (status == 1) status = 0; }
        var payload = 1L + ResponseHeaderBytes + pixelCount * 4;
        Span<byte> head = stackalloc byte[4 + 1 + ResponseHeaderBytes];
        BinaryPrimitives.WriteInt32LittleEndian(head, checked((int)payload));
        head[4] = ResponseFrame;
        BinaryPrimitives.WriteInt32LittleEndian(head[5..], id);
        BinaryPrimitives.WriteInt32LittleEndian(head[9..], status);
        BinaryPrimitives.WriteInt32LittleEndian(head[13..], pageCount);
        BinaryPrimitives.WriteSingleLittleEndian(head[17..], widthDips);
        BinaryPrimitives.WriteSingleLittleEndian(head[21..], heightDips);
        BinaryPrimitives.WriteInt32LittleEndian(head[25..], pixelWidth);
        BinaryPrimitives.WriteInt32LittleEndian(head[29..], pixelHeight);
        stream.Write(head);
        var rowBytes = pixelWidth * 4;
        for (var y = 0; y < pixelHeight; y++)
            stream.Write(new ReadOnlySpan<byte>(pixels + y * stride, rowBytes));
        stream.Flush();
    }

    /// <summary>The same from a managed buffer (tests; <paramref name="pixels"/> null = no picture).</summary>
    public static unsafe void WriteResponse(Stream stream, int id, int status, int pageCount, float widthDips, float heightDips,
        int pixelWidth, int pixelHeight, byte[]? pixels, long stride)
    {
        if (pixels is not null && pixelHeight > 0 && (pixelHeight - 1) * stride + pixelWidth * 4L > pixels.LongLength)
            throw new ArgumentException("The buffer is smaller than the picture.", nameof(pixels));
        fixed (byte* p = pixels)
            WriteResponse(stream, id, status, pageCount, widthDips, heightDips, pixelWidth, pixelHeight, pixels is null ? null : p, stride);
    }

    /// <summary>
    /// Reads one frame; null at the end of the stream (the other side went away). Throws <see cref="InvalidDataException"/> for a
    /// frame that breaks the format (the caller ends the connection).
    /// </summary>
    public static Frame? Read(Stream stream) => Read(stream, null);

    /// <summary>
    /// <see cref="Read(Stream)"/>, with the rows of a response written straight into the target <paramref name="targetFor"/> gives for
    /// (request id, width, height); null from it (or no function) = a new array as before.
    /// </summary>
    public static unsafe Frame? Read(Stream stream, Func<int, int, int, DecodeWorkerPixelTarget?>? targetFor)
    {
        Span<byte> lengthBytes = stackalloc byte[4];
        if (!TryReadExactly(stream, lengthBytes)) return null;
        var length = BinaryPrimitives.ReadInt32LittleEndian(lengthBytes);
        if (length < 1 || length > 1 + ResponseHeaderBytes + MaxPixels * 4) throw new InvalidDataException("Bad frame length.");
        Span<byte> typeByte = stackalloc byte[1];
        if (!TryReadExactly(stream, typeByte)) return null;
        var type = typeByte[0];
        switch (type)
        {
            case HelloFrame:
            {
                if (length != 9) throw new InvalidDataException("Bad hello.");
                Span<byte> body = stackalloc byte[8];
                if (!TryReadExactly(stream, body)) return null;
                return new Hello(BinaryPrimitives.ReadInt32LittleEndian(body), BinaryPrimitives.ReadInt32LittleEndian(body[4..]));
            }
            case QuitFrame:
                if (length != 1) throw new InvalidDataException("Bad quit.");
                return new Quit();
            case StartedFrame:
            case CancelFrame:
            {
                if (length != 5) throw new InvalidDataException("Bad id frame.");
                Span<byte> body = stackalloc byte[4];
                if (!TryReadExactly(stream, body)) return null;
                var id = BinaryPrimitives.ReadInt32LittleEndian(body);
                return type == StartedFrame ? new Started(id) : new Cancel(id);
            }
            case RequestFrame:
            {
                if (length < 1 + RequestHeaderBytes + 1 || length > 1 + RequestHeaderBytes + MaxPathBytes) throw new InvalidDataException("Bad request length.");
                var body = new byte[length - 1];
                if (!TryReadExactly(stream, body)) return null;
                var pathBytes = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(18));
                if (pathBytes <= 0 || pathBytes != body.Length - RequestHeaderBytes) throw new InvalidDataException("Bad request path.");
                var engine = body[4];
                if (!Enum.IsDefined(typeof(DecodeWorkerEngine), engine)) throw new InvalidDataException("Unknown engine.");
                return new Request(new DecodeWorkerRequest(
                    BinaryPrimitives.ReadInt32LittleEndian(body),
                    (DecodeWorkerEngine)engine,
                    Encoding.UTF8.GetString(body, RequestHeaderBytes, pathBytes),
                    BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(5)),
                    BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(9)),
                    BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(13)),
                    body[17] != 0));
            }
            case ResponseFrame:
            {
                if (length < 1 + ResponseHeaderBytes) throw new InvalidDataException("Bad response length.");
                Span<byte> header = stackalloc byte[ResponseHeaderBytes];
                if (!TryReadExactly(stream, header)) return null;
                var width = BinaryPrimitives.ReadInt32LittleEndian(header[20..]);
                var height = BinaryPrimitives.ReadInt32LittleEndian(header[24..]);
                if (width < 0 || height < 0 || (long)width * height > MaxPixels) throw new InvalidDataException("Bad picture size.");
                var pixelBytes = (long)width * height * 4;
                if (length != 1 + ResponseHeaderBytes + pixelBytes) throw new InvalidDataException("Response length does not match its picture.");
                var id = BinaryPrimitives.ReadInt32LittleEndian(header);
                byte[]? pixels = null;
                DecodeWorkerPixelTarget? target = null;
                if (pixelBytes > 0)
                {
                    target = targetFor?.Invoke(id, width, height);
                    if (target is not null && target.RowBytes >= width * 4 && target.Address != IntPtr.Zero)
                    {
                        var complete = false;
                        try
                        {
                            for (var y = 0; y < height; y++)
                                if (!TryReadExactly(stream, new Span<byte>((byte*)target.Address + (long)y * target.RowBytes, width * 4))) return null;
                            complete = true;
                        }
                        finally { target.Complete(complete); }
                    }
                    else
                    {
                        if (target is not null) { target.Complete(false); target = null; }
                        pixels = GC.AllocateUninitializedArray<byte>((int)pixelBytes);
                        if (!TryReadExactly(stream, pixels)) return null;
                    }
                }
                return new Response(new DecodeWorkerResponse
                {
                    Id = id,
                    Target = target?.Result,
                    Status = BinaryPrimitives.ReadInt32LittleEndian(header[4..]),
                    PageCount = BinaryPrimitives.ReadInt32LittleEndian(header[8..]),
                    WidthDips = BinaryPrimitives.ReadSingleLittleEndian(header[12..]),
                    HeightDips = BinaryPrimitives.ReadSingleLittleEndian(header[16..]),
                    PixelWidth = pixels is null && target is null ? 0 : width,
                    PixelHeight = pixels is null && target is null ? 0 : height,
                    Pixels = pixels,
                });
            }
            default:
                throw new InvalidDataException("Unknown frame type.");
        }
    }

    private static bool TryReadExactly(Stream stream, Span<byte> buffer)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = stream.Read(buffer[read..]);
            if (n <= 0) return false;
            read += n;
        }
        return true;
    }
}
