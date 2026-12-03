namespace Glide.App.Services;

/// <summary>
/// 5.2.9 (GitHub issue #7): an exception thrown while a control paints, measures or arranges itself leaves through the window
/// procedure, where no handler can catch it, and ends Glide. These helpers run that work, note any failure other than
/// <see cref="OutOfMemoryException"/> in crash.log (<see cref="RecoveredErrorLog"/>, kind <c>render_recovered</c>) and let the
/// frame go on without that part. Pushed drawing state must be undone with <c>using</c> blocks, which unwind through the catch.
/// </summary>
internal static class RenderGuard
{
    public const string Kind = "render_recovered";

    /// <summary>Runs <paramref name="action"/>; a failure is noted under <paramref name="name"/> and skipped.</summary>
    public static void Run(string name, Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Note(ex, name); }
    }

    /// <summary>Runs <paramref name="action"/>; a failure is noted under <paramref name="name"/> and <paramref name="fallback"/> is returned.</summary>
    public static T Run<T>(string name, Func<T> action, T fallback)
    {
        try { return action(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Note(ex, name);
            return fallback;
        }
    }

    /// <summary>For a catch block of its own (render-thread code that should not allocate a delegate per frame).</summary>
    public static void Note(Exception exception, string name) => RecoveredErrorLog.Note(Kind, exception, name);
}
