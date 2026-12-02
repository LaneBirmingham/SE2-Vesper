using System.Text.Json.Nodes;
using Vesper.Companion.Link;

namespace Vesper.Companion.Hud;

/// <summary>
/// Sends the HUD to the game (<c>hud.set</c>) on its own task, so a busy or closed game never holds up the
/// conversation (Python: <c>hud.HudLink</c>): whenever it changes, at most 20 times a second, and once a second as a
/// heartbeat (the plugin drops the HUD 6 s after the companion stops).
/// </summary>
public sealed class HudLink
{
    readonly ILink _link;
    readonly Func<Func<JsonObject>, Task<JsonObject>> _onLoop;
    readonly Signal _dirty = new();
    readonly CancellationTokenSource _stop = new();
    Task? _task;
    bool _hiddenSent;
    bool _up; // a hud.set went through last time: the game gets a goodbye

    /// <param name="onLoop">Runs the payload on her loop thread, where the state is changed.</param>
    public HudLink(HudState state, ILink link, Func<Func<JsonObject>, Task<JsonObject>>? onLoop = null)
    {
        State = state;
        _link = link;
        _onLoop = onLoop ?? (f => Task.FromResult(f()));
    }

    public HudState State { get; }

    /// <summary>Switched off: the HUD comes down once, then nothing is sent.</summary>
    public volatile bool Paused;

    public bool Connected { get; private set; }
    public string Error { get; private set; } = "";

    /// <summary>How long <see cref="StopAsync"/> waits for the last send and the goodbye (tests shorten it).</summary>
    internal TimeSpan StopWait { get; init; } = TimeSpan.FromSeconds(4);

    public void Start() => _task ??= Task.Run(RunAsync).Observe();

    public async Task StopAsync()
    {
        _stop.Cancel();
        _dirty.Set();
        if (_task is null) return;
        try
        {
            // ContinueWith(_ => { }) here would leave WaitAsync's own TimeoutException unobserved (fatal in game)
            await _task.WaitOrAbandonAsync(StopWait, null);
        }
        catch (Exception)
        {
            // a game that does not answer the goodbye: the task is observed, the HUD drops on its own
        }
    }

    /// <summary>Something changed: send soon. With <paramref name="linger"/> the panel stays open that long.</summary>
    public void Touch(double? linger = null)
    {
        if (linger is { } l) State.ActiveUntil = Math.Max(State.ActiveUntil, Py.Now() + l);
        _dirty.Set();
    }

    internal async Task SendAsync()
    {
        if (Paused && _hiddenSent) return;
        var state = Paused ? new JsonObject { ["visible"] = false } : await _onLoop(() => State.Payload());
        await _link.CallAsync("hud.set", new JsonObject { ["state"] = state }, TimeSpan.FromSeconds(3));
        _hiddenSent = Paused;
        _up = true;
    }

    async Task RunAsync()
    {
        var ct = _stop.Token;
        while (!ct.IsCancellationRequested)
        {
            await _dirty.WaitAsync(TimeSpan.FromSeconds(1));
            if (ct.IsCancellationRequested) break;
            try
            {
                await SendAsync();
                Connected = true;
                Error = "";
            }
            catch (Exception e)
            {
                Connected = false;
                Error = e.Message;
                _up = false;
                await Delay(2000, ct);
            }
            await Delay(50, ct);
        }
        if (_up)
        {
            try
            {
                await _link.CallAsync("hud.set", new JsonObject { ["state"] = new JsonObject { ["visible"] = false } },
                    TimeSpan.FromSeconds(2));
            }
            catch (Exception)
            {
                // the game is gone already
            }
        }
    }

    static Task Delay(int ms, CancellationToken ct) => Task.Delay(ms, ct).ContinueWith(_ => { }, TaskScheduler.Default);
}

/// <summary>An auto-reset event for tasks: <see cref="Set"/> wakes the next (or current) <see cref="WaitAsync"/>.</summary>
internal sealed class Signal
{
    TaskCompletionSource _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly object _gate = new();

    public void Set()
    {
        lock (_gate) _tcs.TrySetResult();
    }

    /// <summary>Waits until set or the timeout, then clears.</summary>
    public async Task WaitAsync(TimeSpan timeout)
    {
        Task t;
        lock (_gate) t = _tcs.Task;
        await Task.WhenAny(t, Task.Delay(timeout));
        lock (_gate)
        {
            if (_tcs.Task.IsCompleted) _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}
