"""Microphone, speech to text (Parakeet on the CPU, on this PC) and Vesper's voice (Kokoro on the CPU, or edge-tts).

The microphone stream stays open while the companion runs, so the first word is never clipped, but audio is only
kept while push-to-talk is held (plus 0.3 s from before the press); everything else is dropped as it arrives.
"""

from __future__ import annotations

import asyncio
import os
import queue
import re
import threading
import time
from collections import deque
from collections.abc import AsyncIterator, Callable
from pathlib import Path

import numpy as np

RATE = 16000
PREROLL_S = 0.3
MAX_TALK_S = 60


class Microphone:
    def __init__(self, device: str = "", on_level: Callable[[float], None] | None = None):
        import sounddevice as sd
        self._sd = sd
        self._device = self._find(device) if device else None
        self._lock = threading.Lock()
        self._pre: deque[np.ndarray] = deque()
        self._pre_len = 0
        self._chunks: list[np.ndarray] | None = None
        self._on_level = on_level
        self.level = 0.0
        self._stream = sd.InputStream(samplerate=RATE, channels=1, dtype="float32", blocksize=800,
                                      device=self._device, callback=self._callback)

    def _find(self, name: str) -> int:
        for i, d in enumerate(self._sd.query_devices()):
            if d["max_input_channels"] > 0 and name.lower() in d["name"].lower():
                return i
        raise ValueError(f"no microphone matching {name!r}")

    @property
    def name(self) -> str:
        return self._sd.query_devices(self._device if self._device is not None else self._sd.default.device[0])["name"]

    def start(self) -> None:
        self._stream.start()

    def close(self) -> None:
        self._stream.stop()
        self._stream.close()

    def _callback(self, data, frames, t, status) -> None:
        block = data[:, 0].copy()
        self.level = float(np.sqrt(np.mean(block * block)))
        if self._on_level:
            self._on_level(self.level)
        with self._lock:
            if self._chunks is not None:
                if sum(len(c) for c in self._chunks) < MAX_TALK_S * RATE:
                    self._chunks.append(block)
                return
            self._pre.append(block)
            self._pre_len += len(block)
            while self._pre_len - len(self._pre[0]) > PREROLL_S * RATE:
                self._pre_len -= len(self._pre.popleft())

    def begin(self) -> None:
        with self._lock:
            self._chunks = list(self._pre)

    def end(self) -> np.ndarray:
        time.sleep(0.12)  # the last syllable is still in the device buffer
        with self._lock:
            chunks, self._chunks = self._chunks or [], None
            self._pre.clear()
            self._pre_len = 0
        if fake := os.environ.get("SE2_VESPER_MIC_FILE"):
            # Tests: a 16 kHz mono wav stands in for what was said while the key was held.
            return _read_wav(fake)
        return np.concatenate(chunks) if chunks else np.zeros(0, dtype=np.float32)

    @property
    def recording(self) -> bool:
        return self._chunks is not None


def _read_wav(path: str) -> np.ndarray:
    import wave
    with wave.open(path, "rb") as w:
        data = np.frombuffer(w.readframes(w.getnframes()), dtype="<i2").astype(np.float32) / 32768
        if w.getnchannels() > 1:
            data = data.reshape(-1, w.getnchannels()).mean(axis=1)
    return data


class Transcriber:
    """Parakeet TDT 0.6B v3 (int8 ONNX): about 0.3 s for a sentence on the CPU."""

    def __init__(self, model: str, path: str | None, threads: int = 4):
        import onnx_asr
        import onnxruntime as ort
        o = ort.SessionOptions()
        o.intra_op_num_threads = threads  # as fast as all 16 cores (~0.1 s), and the game keeps the rest
        o.inter_op_num_threads = 1
        self._model = onnx_asr.load_model(model, path, quantization="int8", sess_options=o)

    def __call__(self, audio: np.ndarray) -> str:
        if len(audio) < RATE * 0.25 or float(np.max(np.abs(audio))) < 0.01:
            return ""
        text = self._model.recognize(audio, sample_rate=RATE)
        return text.strip() if isinstance(text, str) else str(text).strip()


_SENTENCE = re.compile(r"(?<=[.!?])\s+")


def speakable(text: str) -> str:
    """What the voice should say: no markdown, no ids in brackets, no URLs."""
    t = re.sub(r"`([^`]*)`", r"\1", text)
    t = re.sub(r"[*_#>]+", "", t)
    t = re.sub(r"https?://\S+", "", t)
    t = t.replace(" m/s", " meters per second").replace("km", " kilometers")
    return re.sub(r"\s+", " ", t).strip()


def kokoro_dir() -> Path:
    """Where the Kokoro voice model lives (downloaded once, about 120 MB)."""
    return Path(os.environ.get("LOCALAPPDATA") or Path.home()) / "se2-vesper" / "models" / "kokoro"


KOKORO_FILES = {
    "kokoro-v1.0.int8.onnx": "https://github.com/thewh1teagle/kokoro-onnx/releases/download/model-files-v1.0/kokoro-v1.0.int8.onnx",
    "voices-v1.0.bin": "https://github.com/thewh1teagle/kokoro-onnx/releases/download/model-files-v1.0/voices-v1.0.bin",
}
KOKORO_FALLBACK = "en-US-AvaNeural"  # the edge-tts voice while Kokoro is missing or downloading


def is_kokoro(voice: str) -> bool:
    """Kokoro voices are short ids like ``af_heart``; edge-tts ones look like ``en-US-AvaNeural``."""
    return bool(re.fullmatch(r"[a-z]{2}_[a-z]+", voice or ""))


def kokoro_ready() -> bool:
    return all((kokoro_dir() / f).exists() for f in KOKORO_FILES)


def fetch_kokoro(log: Callable[[str], None] = print) -> bool:
    """Downloads the Kokoro model files that are missing (to a temp name first, so a cut download never counts)."""
    import urllib.request
    d = kokoro_dir()
    d.mkdir(parents=True, exist_ok=True)
    try:
        for name, url in KOKORO_FILES.items():
            if (d / name).exists():
                continue
            log(f"downloading the voice model ({name})...")
            tmp = d / (name + ".part")
            urllib.request.urlretrieve(url, tmp)
            tmp.replace(d / name)
        return True
    except OSError as e:
        log(f"voice model download failed: {e}")
        return False


def _speed(rate: str) -> float:
    """edge-tts style ``+8%`` as a Kokoro speed factor (1.08)."""
    m = re.fullmatch(r"\s*([+-]?\d+(?:\.\d+)?)\s*%\s*", rate or "")
    return max(0.5, min(2.0, 1 + float(m.group(1)) / 100)) if m else 1.0


class KokoroVoice:
    """Kokoro 82M (int8 ONNX) on a few CPU threads: about 0.3 s for a short sentence, no network."""

    rate = 24000

    def __init__(self, voice: str, rate: str = "+0%", threads: int = 4):
        import onnxruntime as ort
        from kokoro_onnx import Kokoro
        o = ort.SessionOptions()
        o.intra_op_num_threads = threads  # leave the game its cores
        o.inter_op_num_threads = 1
        sess = ort.InferenceSession(str(kokoro_dir() / "kokoro-v1.0.int8.onnx"), o, providers=["CPUExecutionProvider"])
        self._k = Kokoro.from_session(sess, str(kokoro_dir() / "voices-v1.0.bin"))
        self.voice = voice
        self._speed = _speed(rate)
        self._lang = "en-gb" if voice.startswith("b") else "en-us"
        self.synth("Ready.", lambda pcm: True)  # the first run pays for graph setup

    def set_rate(self, rate: str) -> None:
        self._speed = _speed(rate)

    def synth(self, text: str, emit: Callable[[np.ndarray], bool]) -> None:
        pcm, _ = self._k.create(text, voice=self.voice, speed=self._speed, lang=self._lang)
        emit(np.asarray(pcm, dtype=np.float32))


class EdgeVoice:
    """Microsoft's online neural voices (edge-tts), decoded while the audio still streams in."""

    rate = 24000

    def __init__(self, voice: str, rate: str = "+0%", pitch: str = "+0Hz"):
        self.voice = voice
        self._rate = rate
        self._pitch = pitch

    def set_rate(self, rate: str) -> None:
        self._rate = rate

    def synth(self, text: str, emit: Callable[[np.ndarray], bool]) -> None:
        asyncio.run(self._synth(text, emit))

    async def _synth(self, text: str, emit: Callable[[np.ndarray], bool]) -> None:
        import edge_tts
        mp3 = b""
        done = 0  # samples already handed on
        last = 0
        async for ch in edge_tts.Communicate(text, self.voice, rate=self._rate, pitch=self._pitch).stream():
            if ch["type"] != "audio":
                continue
            mp3 += ch["data"]
            if len(mp3) - last < 4000:
                continue
            last = len(mp3)
            pcm = _decode_mp3(mp3)
            if pcm is None:
                continue
            # the last frames of a cut stream can still change: hold back two frames until more arrives
            upto = len(pcm) - 2 * 1152
            if upto > done:
                if not emit(pcm[done:upto]):
                    return
                done = upto
        pcm = _decode_mp3(mp3) if mp3 else None
        if pcm is not None and len(pcm) > done:
            emit(pcm[done:])


def _decode_mp3(mp3: bytes) -> np.ndarray | None:
    import miniaudio
    try:
        d = miniaudio.decode(mp3, output_format=miniaudio.SampleFormat.FLOAT32, nchannels=1, sample_rate=24000)
    except miniaudio.DecodeError:
        return None
    return np.frombuffer(d.samples, dtype=np.float32)


def make_voice(voice: str, rate: str, pitch: str, log: Callable[[str], None] = print):
    """The voice engine for a voice name: Kokoro for ``af_heart`` style ids (edge-tts until its model is there),
    edge-tts for the rest."""
    if is_kokoro(voice):
        if kokoro_ready():
            try:
                return KokoroVoice(voice, rate)
            except Exception as e:  # missing package, bad model file
                log(f"Kokoro voice unavailable ({type(e).__name__}: {e}); using {KOKORO_FALLBACK}")
        return EdgeVoice(KOKORO_FALLBACK, rate, pitch)
    return EdgeVoice(voice, rate, pitch)


class Speaker:
    """Speaks queued sentences in order.

    Two threads: one synthesizes sentence after sentence as soon as they are queued (so the next one is ready before
    the current one ends), the other is the sound card pulling from the buffer they fill. ``stop()`` cuts both off at
    once (push-to-talk and the skip key interrupt her). The output stream stays open (playing silence) from the first
    use on: opening one costs up to a second on some devices (MME), which would come before every reply.
    """

    def __init__(self, voice: str, rate: str = "+0%", pitch: str = "+0Hz",
                 on_state: Callable[[bool], None] | None = None, engine=None, log: Callable[[str], None] = print,
                 volume: float = 1.0):
        self.voice = voice
        self._rate, self._pitch, self._log = rate, pitch, log
        self.volume = volume  # 0..1.5, applied as she plays (changes take effect mid-sentence)
        self._engine = engine
        self._engine_lock = threading.Lock()
        self._q: queue.Queue[tuple[int, str] | None] = queue.Queue()
        self._gen = 0
        self._lock = threading.Lock()
        self._buf: deque[np.ndarray] = deque()
        self._synthing = False
        self._stream = None
        self._on_state = on_state
        self._state = False
        self._closed = threading.Event()
        threading.Thread(target=self._synth_loop, name="vesper-voice", daemon=True).start()
        threading.Thread(target=self._watch, name="vesper-voice-state", daemon=True).start()

    @property
    def enabled(self) -> bool:
        return bool(self.voice) and self.voice != "off"

    @property
    def engine(self):
        with self._engine_lock:
            if self._engine is None:
                self._engine = make_voice(self.voice, self._rate, self._pitch, self._log)
            return self._engine

    def warm(self) -> None:
        """Loads the engine now (Kokoro takes about a second), so the first reply does not wait for it."""
        if self.enabled:
            _ = self.engine
            self._open()

    def use(self, engine) -> None:
        """Switches engines (Kokoro once its download finishes)."""
        with self._engine_lock:
            self._engine = engine

    def set_rate(self, rate: str) -> None:
        """Speaking speed (``+20%``), from the next sentence on."""
        self._rate = rate
        with self._engine_lock:
            if self._engine is not None and hasattr(self._engine, "set_rate"):
                self._engine.set_rate(rate)

    def say(self, text: str) -> None:
        if self.enabled and (t := speakable(text)):
            self._q.put((self._gen, t))

    def stop(self) -> None:
        with self._lock:
            self._gen += 1
            self._buf.clear()
        try:
            while True:
                self._q.get_nowait()
        except queue.Empty:
            pass

    def close(self) -> None:
        self.stop()
        self._closed.set()
        self._q.put(None)

    @property
    def busy(self) -> bool:
        with self._lock:
            return bool(self._buf) or self._synthing or not self._q.empty()

    # ---------------------------------------------------------------- synthesis

    def _synth_loop(self) -> None:
        while True:
            item = self._q.get()
            if item is None:
                return
            gen, text = item
            if gen != self._gen:
                continue
            self._synthing = True
            try:
                self.engine.synth(text, lambda pcm, g=gen: self._push(pcm, g))
            except Exception as e:
                self._log(f"voice: {type(e).__name__}: {e}")
            finally:
                self._synthing = False

    def _push(self, pcm: np.ndarray, gen: int) -> bool:
        """Adds audio for generation ``gen``; False once ``stop()`` made it stale (the synth gives up)."""
        with self._lock:
            if gen != self._gen:
                return False
            if len(pcm):
                self._buf.append(pcm)
        if len(pcm):
            self._open()
        return True

    # ---------------------------------------------------------------- playback

    def _open(self) -> None:
        if self._stream is not None and self._stream.active:
            return
        if self._stream is not None:  # the device went away: try a fresh stream
            try:
                self._stream.close()
            except Exception:
                pass
            self._stream = None
        import sounddevice as sd
        try:
            st = sd.OutputStream(samplerate=self.engine.rate, channels=1, dtype="float32", latency="low",
                                 callback=self._fill)
            st.start()
            self._stream = st
        except Exception as e:
            self._log(f"voice output: {type(e).__name__}: {e}")
            with self._lock:
                self._buf.clear()

    def _fill(self, out, frames, t, status) -> None:
        o = out[:, 0]
        i = 0
        with self._lock:
            while i < frames and self._buf:
                a = self._buf[0]
                n = min(frames - i, len(a))
                o[i:i + n] = a[:n]
                i += n
                if n < len(a):
                    self._buf[0] = a[n:]
                else:
                    self._buf.popleft()
        if i < frames:
            o[i:] = 0
        v = self.volume
        if v != 1.0:
            np.clip(o * v, -1.0, 1.0, out=o)

    def _watch(self) -> None:
        """Reports speaking on/off to the HUD."""
        while not self._closed.wait(0.05):
            with self._lock:
                playing = bool(self._buf)
            speaking = playing or (self._state and (self._synthing or not self._q.empty()))
            if speaking != self._state:
                self._state = speaking
                if self._on_state:
                    try:
                        self._on_state(speaking)
                    except Exception:
                        pass
        if self._stream is not None:
            try:
                self._stream.close()
            except Exception:
                pass


async def sentences(chunks: AsyncIterator[str]) -> AsyncIterator[str]:
    """Regroups a token stream into sentences, so the voice can start on the first one."""
    buf = ""
    async for c in chunks:
        buf += c
        parts = _SENTENCE.split(buf)
        for s in parts[:-1]:
            if s.strip():
                yield s.strip()
        buf = parts[-1]
    if buf.strip():
        yield buf.strip()
