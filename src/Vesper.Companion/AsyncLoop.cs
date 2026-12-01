using System.Collections.Concurrent;

namespace Vesper.Companion;

/// <summary>
/// Her own thread with a single-threaded synchronization context, like the Python companion's asyncio loop: every
/// await in her code resumes here, so her state (the HUD, the jobs, the settings) is only ever touched by one
/// thread, and nothing of hers runs on the caller's thread (in the game: never on the game thread). Other threads
/// (keys, the keyboard hook, the voice, the MCP server) hand work over with <see cref="Run"/> or
/// <see cref="InvokeAsync{T}"/>. A callback that throws is reported, never left to crash the process.
/// </summary>
internal sealed class AsyncLoop : SynchronizationContext
{
    readonly BlockingCollection<(SendOrPostCallback Fn, object? State)> _queue = new();
    readonly Action<Exception> _onError;
    readonly string _name;
    Thread? _thread;
    volatile bool _running;

    public AsyncLoop(string name, Action<Exception> onError)
    {
        _name = name;
        _onError = onError;
    }

    /// <summary>True on the loop's thread.</summary>
    public bool OnLoop => _thread is not null && Thread.CurrentThread == _thread;

    /// <summary>The loop is taking work (started, not yet ended).</summary>
    public bool Running => _running;

    /// <summary>Its thread is still alive (a host checks nothing of hers is left after she stops).</summary>
    public bool Alive => _thread?.IsAlive ?? false;

    public override SynchronizationContext CreateCopy() => this;

    public override void Post(SendOrPostCallback d, object? state)
    {
        if (_running)
        {
            try
            {
                _queue.Add((d, state));
                return;
            }
            catch (InvalidOperationException)
            {
                // ended meanwhile
            }
        }
        // After the loop ends nothing may hang waiting for it: late continuations run on the thread pool.
        ThreadPool.UnsafeQueueUserWorkItem(_ => Invoke(d, state), null);
    }

    public override void Send(SendOrPostCallback d, object? state)
    {
        if (OnLoop || !_running)
        {
            Invoke(d, state);
            return;
        }
        using var done = new ManualResetEventSlim();
        Post(s =>
        {
            try
            {
                d(s);
            }
            finally
            {
                done.Set();
            }
        }, state);
        done.Wait();
    }

    void Invoke(SendOrPostCallback d, object? state)
    {
        try
        {
            d(state);
        }
        catch (Exception e)
        {
            Report(e);
        }
    }

    void Report(Exception e)
    {
        try
        {
            _onError(e);
        }
        catch (Exception)
        {
            // the error sink itself failed: nothing left to tell
        }
    }

    /// <summary>Starts the thread and runs <paramref name="main"/> on it; the loop ends when main's task does.
    /// Returns at once.</summary>
    public Task Start(Func<Task> main)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _running = true;
        _thread = new Thread(() =>
        {
            SetSynchronizationContext(this);
            Task t;
            try
            {
                t = main();
            }
            catch (Exception e)
            {
                t = Task.FromException(e);
            }
            t.ContinueWith(_ => _queue.CompleteAdding(), TaskScheduler.Default);
            foreach (var (fn, st) in _queue.GetConsumingEnumerable()) Invoke(fn, st);
            _running = false;
            SetSynchronizationContext(null);
            if (t.IsFaulted) done.TrySetException(t.Exception!.InnerExceptions);
            else if (t.IsCanceled) done.TrySetCanceled();
            else done.TrySetResult();
        })
        { IsBackground = true, Name = _name };
        _thread.Start();
        return done.Task;
    }

    /// <summary>Runs <paramref name="a"/> on the loop: at once when already there (or when the loop is not running,
    /// as in tests that drive her directly), else queued.</summary>
    public void Run(Action a)
    {
        if (OnLoop || !_running) a();
        else Post(_ => a(), null);
    }

    /// <summary>Runs <paramref name="f"/> on the loop and hands back its result.</summary>
    public Task<T> InvokeAsync<T>(Func<Task<T>> f)
    {
        if (OnLoop || !_running) return f();
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(async _ =>
        {
            try
            {
                tcs.TrySetResult(await f());
            }
            catch (OperationCanceledException e)
            {
                tcs.TrySetCanceled(e.CancellationToken);
            }
            catch (Exception e)
            {
                tcs.TrySetException(e);
            }
        }, null);
        return tcs.Task;
    }
}
