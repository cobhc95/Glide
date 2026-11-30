using System.Collections.Concurrent;

namespace Glide.Imaging;

/// <summary>
/// 5.2.6 (GitHub issue #7): a small set of long-lived worker threads of one apartment, for the PDF renders
/// (<see cref="ShellPreviewGuard"/>). Before, every render started a new short-lived thread: about 100 thread starts and exits for a
/// folder of 100 PDFs, each entering and leaving the COM apartment and the Windows Runtime around a native engine whose own threads
/// were still working.
/// <para>
/// A worker runs one job at a time and only returns to the idle set when its job has returned, so a render the caller abandoned
/// (time limit, cancellation) keeps its thread until the native call comes back, exactly like a dedicated thread. When every worker
/// is busy (renders stuck inside the engine) <see cref="TryRun"/> answers false and the caller starts a fresh thread for that one
/// job, so the pool can never deadlock. The workers are background threads and live as long as the process.
/// </para>
/// </summary>
internal sealed class LongLivedWorkerPool
{
    private readonly ConcurrentStack<Worker> _idle = new();
    private readonly string _name;
    private readonly ApartmentState _apartment;
    private int _created;
    private int _jobs;

    public LongLivedWorkerPool(string name, ApartmentState apartment, int maxWorkers)
    {
        _name = name;
        _apartment = apartment;
        MaxWorkers = Math.Max(1, maxWorkers);
    }

    /// <summary>The most threads the pool ever starts.</summary>
    public int MaxWorkers { get; }

    /// <summary>Threads started so far (they never end).</summary>
    public int Created => Volatile.Read(ref _created);

    /// <summary>Workers waiting for a job.</summary>
    public int IdleCount => _idle.Count;

    /// <summary>Jobs handed to a pool worker so far (tests, diagnostics).</summary>
    public int JobsRun => Volatile.Read(ref _jobs);

    /// <summary>Runs <paramref name="work"/> on an idle worker, or on a new one while fewer than <see cref="MaxWorkers"/> exist. False when every worker is busy or no thread could be started: the caller runs the job on a fresh thread of its own.</summary>
    public bool TryRun(Action work)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (_idle.TryPop(out var worker))
        {
            Interlocked.Increment(ref _jobs);
            worker.Assign(work);
            return true;
        }
        if (Interlocked.Increment(ref _created) > MaxWorkers)
        {
            Interlocked.Decrement(ref _created);
            return false;
        }
        try { worker = new Worker(this); }
        catch (Exception ex) when (ex is OutOfMemoryException or ThreadStartException)
        {
            Interlocked.Decrement(ref _created);
            return false;
        }
        Interlocked.Increment(ref _jobs);
        worker.Assign(work);
        return true;
    }

    private sealed class Worker
    {
        private readonly LongLivedWorkerPool _pool;
        private readonly SemaphoreSlim _signal = new(0, 1);
        private Action? _work;

        public Worker(LongLivedWorkerPool pool)
        {
            _pool = pool;
            var thread = new Thread(Loop) { IsBackground = true, Name = pool._name };
            thread.SetApartmentState(pool._apartment);
            thread.Start();
        }

        public void Assign(Action work)
        {
            Volatile.Write(ref _work, work);
            _signal.Release();
        }

        private void Loop()
        {
            for (;;)
            {
                _signal.Wait();
                var work = Interlocked.Exchange(ref _work, null);
                try { work?.Invoke(); }
                catch { /* the job reports its own failures (ShellPreviewGuard.Job); the worker stays */ }
                _pool._idle.Push(this); // only now, when the job (and its native call) has returned, may it take another
            }
        }
    }
}
