namespace Vesper.Core;

/// <summary>
/// Tasks nobody awaits to the end. Inside the game an unobserved faulted task ends the game: VRage's crash handler
/// hooks <see cref="TaskScheduler.UnobservedTaskException"/> and rethrows the fault on the main thread, whatever
/// SetObserved says. So every task Vesper walks away from (a timeout, a fire-and-forget, a read still pending when
/// its stream closes) goes through here: its fault is read the moment it ends, which marks it observed, and logged.
/// </summary>
public static class Background
{
    /// <summary>Reads <paramref name="task"/>'s fault whenever it ends (handing it to <paramref name="log"/>, if
    /// any), so it can never surface as an unobserved exception. Returns the same task; awaiting it still throws.</summary>
    public static Task Observe(this Task task, Action<Exception>? log = null)
    {
        if (task.IsCompleted)
            Seen(task, log);
        else
            task.ContinueWith(static (t, state) => Seen(t, (Action<Exception>?)state), log, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    /// <summary>A task started and not waited for (fire and forget): <see cref="Observe"/>d, its fault logged.</summary>
    public static void Forget(this Task task, Action<Exception>? log = null) => task.Observe(log);

    static void Seen(Task t, Action<Exception>? log)
    {
        if (!t.IsFaulted)
            return;
        var e = t.Exception!; // reading it is what marks it observed
        if (log is null)
            return;
        try
        {
            log(e.InnerExceptions.Count == 1 ? e.InnerException! : e);
        }
        catch (Exception)
        {
            // a log that fails must not fault this continuation in turn
        }
    }

    /// <summary>
    /// Awaits <paramref name="task"/> for at most <paramref name="timeout"/>. When the time is up, or
    /// <paramref name="ct"/> cancels first, the operation is not left running unseen: <paramref name="cancel"/> (the
    /// token source it runs with) is cancelled so it stops, and the task is observed, so whatever it ends with later
    /// (a dropped connection, a disposed stream) is never an unobserved exception. Then throws
    /// <see cref="TimeoutException"/> (or the cancellation).
    /// </summary>
    public static async Task<T> WaitOrAbandonAsync<T>(this Task<T> task, TimeSpan timeout, CancellationTokenSource? cancel,
        CancellationToken ct = default)
    {
        try
        {
            return await task.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException)
        {
            Abandon(task, cancel);
            throw;
        }
    }

    /// <inheritdoc cref="WaitOrAbandonAsync{T}"/>
    public static async Task WaitOrAbandonAsync(this Task task, TimeSpan timeout, CancellationTokenSource? cancel,
        CancellationToken ct = default)
    {
        try
        {
            await task.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException)
        {
            Abandon(task, cancel);
            throw;
        }
    }

    /// <summary>Waits up to <paramref name="timeout"/> for each task to end, without throwing, and observes them all
    /// (for reads that should end once their process is gone, before the process is disposed).</summary>
    public static async Task SettleAsync(TimeSpan timeout, params Task?[] tasks)
    {
        var live = tasks.Where(t => t is not null).Select(t => t!.Observe()).ToArray();
        if (live.Length == 0)
            return;
        // WhenAll is a task of its own that faults with them: observed too, or it is the one that ends the game
        await Task.WhenAny(Task.WhenAll(live).Observe(), Task.Delay(timeout)).ConfigureAwait(false);
    }

    static void Abandon(Task task, CancellationTokenSource? cancel)
    {
        try
        {
            cancel?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // already done with
        }
        catch (AggregateException)
        {
            // a registration on the token threw: the task is observed below either way
        }
        task.Observe();
    }
}
