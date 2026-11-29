using System.Xml;

namespace Glide.Imaging;

/// <summary>
/// 5.2.4 (GitHub issue #7, fuzz run in <c>docs/audits/crash-issue-7.md</c>): Svg.Skia walks the element tree, <c>&lt;use&gt;</c>
/// references, filter chains and paint servers recursively. About 1,600 nested groups, 1,000 nested <c>&lt;tspan&gt;</c>, 750 chained
/// <c>&lt;use&gt;</c>, 400 chained filter primitives or one pattern that paints with itself overflowed a 1 MB stack, and a stack
/// overflow in managed code ends the process whatever handler is installed. Two hostile shapes did not crash but never finished
/// (200,000 nested groups; <c>&lt;use&gt;</c> nesting that doubles at each level).
/// <para>
/// Two defences: <see cref="Check"/> reads the document once with an <see cref="XmlReader"/> (no recursion) and refuses the shapes
/// above with limits far beyond real drawings, and <see cref="RunOnLargeStack{T}"/> runs Svg.Skia on a thread with a
/// <see cref="LargeStackBytes"/> stack (only what is touched is committed), so a deep but legitimate drawing still renders.
/// </para>
/// </summary>
public static class SvgSafety
{
    /// <summary>Element nesting refused beyond this (real drawings stay under 100).</summary>
    internal const int MaxDepth = 2000;

    /// <summary>Filter primitives in one <c>&lt;filter&gt;</c> refused beyond this (real filters use a handful).</summary>
    internal const int MaxFilterPrimitives = 1000;

    /// <summary>Longest chain of references (use -> symbol -> use ...) refused beyond this (750 took Svg.Skia over 30 s).</summary>
    internal const int MaxReferenceChain = 128;

    /// <summary>Elements after every reference is expanded; beyond this the drawing would not finish.</summary>
    internal const long MaxExpandedElements = 2_000_000;

    /// <summary>Characters an entity may expand to (the parser's own limit is far larger).</summary>
    internal const long MaxEntityCharacters = 16L * 1024 * 1024;

    /// <summary>Stack of the thread that runs Svg.Skia (reserved; committed only as far as it is used).</summary>
    internal const int LargeStackBytes = 64 * 1024 * 1024;

    /// <summary>
    /// True when the document can be handed to an SVG renderer. False with a reason for a document that is too deep, references
    /// itself, expands beyond <see cref="MaxExpandedElements"/> or is not readable XML at all. Leaves the stream where it was.
    /// </summary>
    public static bool Check(Stream document, out string reason)
    {
        var start = document.CanSeek ? document.Position : 0;
        try { return CheckCore(document, out reason); }
        finally { if (document.CanSeek) document.Position = start; }
    }

    /// <summary><see cref="Check(Stream, out string)"/> for a document in memory.</summary>
    public static bool Check(byte[] document, out string reason)
    {
        using var stream = new MemoryStream(document, writable: false);
        return CheckCore(stream, out reason);
    }

    private sealed class Frame
    {
        public string? Id;
        public bool IsFilter;
        public int FilterPrimitives;
        public long Size = 1;
        public List<string>? Refs;
    }

    private static bool CheckCore(Stream document, out string reason)
    {
        reason = "";
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Parse, // SVG files use entities; their expansion is bounded below
            MaxCharactersFromEntities = MaxEntityCharacters,
            XmlResolver = null,                  // never fetch an external DTD or entity
            IgnoreComments = true,
            IgnoreWhitespace = true,
            IgnoreProcessingInstructions = true,
        };
        var ids = new Dictionary<string, (long Size, List<string>? Refs)>(StringComparer.Ordinal);
        var stack = new Stack<Frame>();
        long totalRefs = 0;
        List<string>? rootRefs = null;
        long rootSize = 0;
        try
        {
            using var reader = XmlReader.Create(document, settings);
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element)
                {
                    if (stack.Count >= MaxDepth) { reason = $"nested more than {MaxDepth} levels deep"; return false; }
                    var frame = new Frame { IsFilter = reader.LocalName == "filter" };
                    if (stack.Count > 0 && stack.Peek().IsFilter && reader.LocalName.StartsWith("fe", StringComparison.Ordinal) &&
                        ++stack.Peek().FilterPrimitives > MaxFilterPrimitives)
                    {
                        reason = $"a filter with more than {MaxFilterPrimitives} steps";
                        return false;
                    }
                    if (reader.HasAttributes)
                    {
                        while (reader.MoveToNextAttribute())
                        {
                            if (reader.LocalName == "id" && reader.Prefix.Length == 0) frame.Id = reader.Value;
                            else if (CollectReferences(reader.LocalName, reader.Value, ref frame.Refs, ref totalRefs) && totalRefs > MaxExpandedElements)
                            {
                                reason = "too many references";
                                return false;
                            }
                        }
                        reader.MoveToElement();
                    }
                    if (reader.IsEmptyElement) Close(frame);
                    else stack.Push(frame);
                }
                else if (reader.NodeType == XmlNodeType.EndElement && stack.Count > 0)
                {
                    Close(stack.Pop());
                }
            }
        }
        catch (XmlException ex)
        {
            reason = "not readable XML: " + ex.Message;
            return false;
        }

        // Expand the references: cycles are refused, chains and the expanded size are bounded (no recursion).
        var expanded = new Dictionary<string, long>(StringComparer.Ordinal);
        var chain = new Dictionary<string, int>(StringComparer.Ordinal);
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ids.Keys)
        {
            if (!Expand(id, ids, expanded, chain, visiting, out reason)) return false;
        }
        var total = rootSize;
        if (rootRefs is not null)
        {
            foreach (var target in rootRefs)
            {
                if (!expanded.TryGetValue(target, out var size)) continue;
                total = SaturatingAdd(total, size);
                if (total > MaxExpandedElements) { reason = $"expands to more than {MaxExpandedElements:N0} elements"; return false; }
            }
        }
        return true;

        void Close(Frame frame)
        {
            if (frame.Id is { Length: > 0 } id) ids[id] = (frame.Size, frame.Refs is null ? null : [.. frame.Refs]);
            if (stack.Count == 0)
            {
                rootSize = SaturatingAdd(rootSize, frame.Size);
                if (frame.Refs is not null) (rootRefs ??= []).AddRange(frame.Refs);
                return;
            }
            var parent = stack.Peek();
            parent.Size = SaturatingAdd(parent.Size, frame.Size);
            if (frame.Refs is not null) (parent.Refs ??= []).AddRange(frame.Refs);
        }
    }

    private static bool Expand(string start, Dictionary<string, (long Size, List<string>? Refs)> ids, Dictionary<string, long> expanded,
        Dictionary<string, int> chain, HashSet<string> visiting, out string reason)
    {
        reason = "";
        if (expanded.ContainsKey(start)) return true;
        // Iterative post-order over the reference graph.
        var work = new Stack<(string Id, bool Children)>();
        work.Push((start, false));
        while (work.Count > 0)
        {
            var (id, childrenDone) = work.Pop();
            if (expanded.ContainsKey(id)) continue;
            var refs = ids[id].Refs;
            if (!childrenDone)
            {
                if (!visiting.Add(id)) { reason = "refers to itself"; return false; }
                work.Push((id, true));
                if (refs is not null)
                    foreach (var target in refs)
                    {
                        if (!ids.ContainsKey(target) || expanded.ContainsKey(target)) continue;
                        if (visiting.Contains(target)) { reason = "refers to itself"; return false; }
                        work.Push((target, false));
                    }
                continue;
            }
            var size = ids[id].Size;
            var longest = 0;
            if (refs is not null)
                foreach (var target in refs)
                {
                    if (!expanded.TryGetValue(target, out var targetSize)) continue;
                    size = SaturatingAdd(size, targetSize);
                    longest = Math.Max(longest, chain[target]);
                }
            visiting.Remove(id);
            if (size > MaxExpandedElements) { reason = $"expands to more than {MaxExpandedElements:N0} elements"; return false; }
            if (longest + 1 > MaxReferenceChain) { reason = $"a chain of more than {MaxReferenceChain} references"; return false; }
            expanded[id] = size;
            chain[id] = longest + 1;
        }
        return true;
    }

    /// <summary>Adds the local references in one attribute value (<c>#id</c> in href, <c>url(#id)</c> anywhere) to <paramref name="refs"/>.</summary>
    private static bool CollectReferences(string name, string value, ref List<string>? refs, ref long total)
    {
        var found = false;
        if (name == "href" && value.Length > 1 && value[0] == '#')
        {
            (refs ??= []).Add(value[1..].Trim());
            total++;
            found = true;
        }
        var at = 0;
        while ((at = value.IndexOf("url(", at, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            at += 4;
            while (at < value.Length && (value[at] is ' ' or '"' or '\'')) at++;
            if (at >= value.Length || value[at] != '#') continue;
            var end = value.IndexOfAny([')', '"', '\'', ' '], at);
            if (end < 0) end = value.Length;
            if (end - at > 1)
            {
                (refs ??= []).Add(value[(at + 1)..end]);
                total++;
                found = true;
            }
            at = end;
        }
        return found;
    }

    private static long SaturatingAdd(long a, long b) => a > long.MaxValue - b ? long.MaxValue : a + b;

    /// <summary>
    /// Runs <paramref name="work"/> on a fresh thread with a <see cref="LargeStackBytes"/> stack and waits for it; exceptions are
    /// passed on. Used for everything that hands a document to Svg.Skia.
    /// </summary>
    public static T RunOnLargeStack<T>(Func<T> work)
    {
        T result = default!;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { result = work(); }
            catch (Exception ex) { failure = ex; }
        }, LargeStackBytes)
        { IsBackground = true, Name = "Glide SVG" };
        thread.Start();
        thread.Join();
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return result;
    }
}
