using System.Collections.Concurrent;
using Vesper.Companion.Speech;

namespace Vesper.Voice;

/// <summary>Where her voice goes: a stream that pulls mono float samples (the sound card, or nothing in tests).</summary>
internal interface IAudioOutput : IDisposable
{
    /// <summary>Open and playing. False before <see cref="Open"/> and after the device went away.</summary>
    bool IsOpen { get; }

    /// <summary>Opens the device and starts pulling: <paramref name="fill"/> fills the whole span every time (silence
    /// when there is nothing to say). Throws when there is no device.</summary>
    void Open(int sampleRate, AudioFill fill);
}

internal delegate void AudioFill(Span<float> buffer);

/// <summary>
/// Her voice (voice.py Speaker): speaks queued sentences in order.
/// <list type="bullet">
/// <item>One thread synthesizes sentence after sentence as soon as they are queued, so the next one is ready before
/// the current one ends; the sound card pulls from the buffer it fills.</item>
/// <item>The output stays open, playing silence, from the first use on: opening one costs up to a second on some
/// devices, which would come before every reply. A device that goes away is reopened with the next sentence.</item>
/// <item><see cref="Stop"/> bumps a generation counter: queued sentences of the old generation are skipped, audio
/// still being made is refused (the synthesizer gives up), and what was buffered is dropped, all at once.</item>
/// <item>Volume is applied as samples go out, so a change takes effect mid-sentence.</item>
/// <item>Shutdown is safe whatever the timing: its threads are raw threads (a throw there ends the process, the
/// game), so nothing they use is disposed under them. A synthesizer still busy after <see cref="Dispose"/> stops
/// waiting is disposed by its thread when it is done, and the output is never opened again once disposed.</item>
/// </list>
/// </summary>
internal sealed class Speaker : ISpeaker
{
    readonly ISynth _synth;
    readonly IAudioOutput _output;
    readonly Action<string> _log;
    readonly BlockingCollection<(int Gen, string Text)> _queue = new();
    readonly Lock _lock = new();
    readonly Queue<float[]> _buffer = new();
    readonly Thread _synthThread;
    readonly Thread _watchThread;
    readonly ManualResetEventSlim _closed = new();
    readonly Lock _outputLock = new(); // opening and disposing the output never overlap
    int _owners = 2; // the synth thread and Dispose: the last one done with the synthesizer disposes it
    int _head; // samples of _buffer.Peek() already played
    int _gen;
    volatile bool _synthing;
    volatile float _volume;
    volatile float _speed;
    bool _state;
    int _disposed;

    public Speaker(string voice, ISynth synth, IAudioOutput output, string rate = "+0%", float volume = 1f,
        Action<string>? log = null, TimeSpan? watchEvery = null)
    {
        Voice = voice;
        _synth = synth;
        _output = output;
        _log = log ?? (_ => { });
        _speed = SpeechText.Speed(rate);
        Volume = volume;
        var every = watchEvery ?? TimeSpan.FromMilliseconds(50);
        _synthThread = new Thread(SynthLoop) { IsBackground = true, Name = "vesper-voice" };
        _watchThread = new Thread(() => Watch(every)) { IsBackground = true, Name = "vesper-voice-state" };
        _synthThread.Start();
        _watchThread.Start();
    }

    public string Voice { get; }

    /// <summary>How long <see cref="Dispose"/> waits for the sentence being made (tests shorten it).</summary>
    internal TimeSpan JoinTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>The synthesizer has been disposed (tests).</summary>
    internal bool SynthReleased => Volatile.Read(ref _owners) == 0;

    void Log(string line)
    {
        try
        {
            _log(line);
        }
        catch (Exception)
        {
            // the log failing must not take a voice thread (and the process) down with it
        }
    }

    public float Volume
    {
        get => _volume;
        set => _volume = float.IsFinite(value) ? Math.Clamp(value, 0f, 1.5f) : 1f;
    }

    public event Action<bool>? SpeakingChanged;

    public bool Busy
    {
        get
        {
            if (Volatile.Read(ref _disposed) != 0)
                return false;
            lock (_lock)
                return _buffer.Count > 0 || _synthing || _queue.Count > 0;
        }
    }

    public void SetRate(string rate) => _speed = SpeechText.Speed(rate);

    public void Say(string text)
    {
        var t = SpeechText.Speakable(text);
        if (t.Length == 0 || Volatile.Read(ref _disposed) != 0)
            return;
        try
        {
            _queue.Add((Volatile.Read(ref _gen), t));
        }
        catch (InvalidOperationException)
        {
            // disposed meanwhile
        }
    }

    public void Stop()
    {
        if (Volatile.Read(ref _disposed) == 0)
            Drop();
    }

    void Drop()
    {
        lock (_lock)
        {
            _gen++;
            _buffer.Clear();
            _head = 0;
        }
        while (_queue.TryTake(out _))
        {
        }
    }

    /// <summary>Opens the output now, so the first reply does not wait for the device (voice.py warm).</summary>
    internal void Warm() => Open();

    // ---------------------------------------------------------------- synthesis

    void SynthLoop()
    {
        try
        {
            foreach (var (gen, text) in _queue.GetConsumingEnumerable())
            {
                if (gen != Volatile.Read(ref _gen))
                    continue;
                _synthing = true;
                try
                {
                    _synth.Synth(text, _speed, pcm => Push(pcm, gen));
                }
                catch (Exception e)
                {
                    Log($"voice: {e.GetType().Name}: {e.Message}");
                }
                finally
                {
                    _synthing = false;
                }
            }
        }
        catch (Exception e)
        {
            Log($"voice stopped: {e.GetType().Name}: {e.Message}");
        }
        finally
        {
            ReleaseSynth();
        }
    }

    /// <summary>Called once by the synth thread as it ends and once by <see cref="Dispose"/>: the second disposes the
    /// synthesizer, so it is never disposed while a sentence is still being made with it, and never leaked.</summary>
    void ReleaseSynth()
    {
        if (Interlocked.Decrement(ref _owners) != 0)
            return;
        try
        {
            _synth.Dispose();
        }
        catch (Exception e)
        {
            Log($"voice: {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>Adds audio for generation <paramref name="gen"/>; false once <see cref="Stop"/> made it stale.</summary>
    bool Push(float[] pcm, int gen)
    {
        lock (_lock)
        {
            if (gen != _gen)
                return false;
            if (pcm.Length > 0)
                _buffer.Enqueue(pcm);
        }
        if (pcm.Length > 0)
            Open();
        return true;
    }

    // ---------------------------------------------------------------- playback

    void Open()
    {
        // Under the output lock, with the disposed check inside it: a sentence finishing on the synth thread while
        // Dispose runs can never open a new device stream after the output was disposed (an orphaned player).
        lock (_outputLock)
        {
            if (_output.IsOpen || Volatile.Read(ref _disposed) != 0)
                return;
            try
            {
                _output.Open(_synth.SampleRate, Fill);
            }
            catch (Exception e)
            {
                Log($"voice output: {e.GetType().Name}: {e.Message}");
                lock (_lock)
                {
                    _buffer.Clear();
                    _head = 0;
                }
            }
        }
    }

    /// <summary>The sound card's pull: buffered audio at the current volume, then silence.</summary>
    internal void Fill(Span<float> o)
    {
        var i = 0;
        lock (_lock)
        {
            while (i < o.Length && _buffer.Count > 0)
            {
                var a = _buffer.Peek();
                var n = Math.Min(o.Length - i, a.Length - _head);
                a.AsSpan(_head, n).CopyTo(o[i..]);
                i += n;
                _head += n;
                if (_head == a.Length)
                {
                    _buffer.Dequeue();
                    _head = 0;
                }
            }
        }
        o[i..].Clear();
        var v = _volume;
        if (v != 1f)
            for (var k = 0; k < i; k++)
                o[k] = Math.Clamp(o[k] * v, -1f, 1f);
    }

    /// <summary>Reports speaking on and off (for the HUD), polled like voice.py's watcher: playing, or still busy
    /// with a reply already being spoken.</summary>
    void Watch(TimeSpan every)
    {
        try
        {
            while (!_closed.Wait(every))
                Check();
        }
        catch (Exception e)
        {
            Log($"voice state: {e.GetType().Name}: {e.Message}"); // a raw thread: nothing may escape it
        }
    }

    internal void Check()
    {
        bool playing;
        lock (_lock)
            playing = _buffer.Count > 0;
        var speaking = playing || (_state && (_synthing || _queue.Count > 0));
        if (speaking == _state)
            return;
        _state = speaking;
        try
        {
            SpeakingChanged?.Invoke(speaking);
        }
        catch (Exception e)
        {
            Log($"voice state: {e.GetType().Name}: {e.Message}");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        Drop();
        _queue.CompleteAdding();
        _closed.Set();
        // The sentence being made finishes first (it is refused). One that takes longer is not waited for: its thread
        // ends on its own and disposes the synthesizer then (ReleaseSynth).
        _synthThread.Join(JoinTimeout);
        _watchThread.Join(TimeSpan.FromSeconds(1));
        if (_state)
        {
            _state = false;
            try
            {
                SpeakingChanged?.Invoke(false);
            }
            catch (Exception)
            {
            }
        }
        lock (_outputLock)
            _output.Dispose();
        ReleaseSynth();
        // _queue is not disposed: the synth thread may still be in GetConsumingEnumerable, where a disposed queue
        // throws, and a throw on that raw thread ends the process. It holds no native resources.
    }
}
