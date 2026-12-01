"""The companion's pieces that run without a microphone, a game or the network."""

from __future__ import annotations

import asyncio
import json

import pytest

httpx = pytest.importorskip("httpx")

from se2_vesper.companion import keys  # noqa: E402
from se2_vesper.companion.brain import ApiBrain  # noqa: E402
from se2_vesper.companion.config import Config  # noqa: E402
from se2_vesper.companion.hud import HudState, _tail  # noqa: E402
from se2_vesper.companion.jobs import WORKER_BRIEF, _short_command, describe_event  # noqa: E402
from se2_vesper.companion.voice import speakable  # noqa: E402


def test_key_names():
    assert keys.vk_code("F3") == 0x72
    assert keys.vk_code("mouse5") == 0x06
    assert keys.vk_code("a") == ord("A")
    assert keys.parse_binding("LCTRL+F8") == (0xA2, 0x77)
    with pytest.raises(ValueError):
        keys.vk_code("hyperspace")


def test_default_keys_are_free_in_game():
    # F3 and F10 are not bound by the game's own controls (F4-F9 are).
    cfg = Config()
    assert cfg.ptt == ["F3"] and cfg.hud == ["F10"]


def test_config_reads_partial_json(tmp_path):
    p = tmp_path / "companion.json"
    p.write_text(json.dumps({"ptt": "MOUSE5", "voice": "off", "unknown": 1}), encoding="utf-8")
    cfg = Config.load(p)
    assert cfg.ptt == ["MOUSE5"] and cfg.voice == "off" and cfg.api_model == "deepseek-flash"


def test_job_activity_lines():
    assert _short_command("cd /e/x && uv run vesper mission check C:/tmp/a.json") == "vesper mission check"
    assert _short_command('uv run vesper --json live grid "Red Ship" | head') == "vesper live grid"
    ev = {"type": "assistant", "message": {"content": [
        {"type": "text", "text": "Let me check."},
        {"type": "tool_use", "name": "Bash", "input": {"command": "uv run vesper holo status"}}]}}
    assert describe_event(ev) == "vesper holo status"
    assert describe_event({"type": "user"}) is None
    assert "{" not in WORKER_BRIEF.format(label="L", task="T", ship_line="", scratch="S", situation="X", age=1,
                                          mission_doc="D").split("Job:")[1]


def test_hud_payload():
    s = HudState(mode="idle", reply="x " * 400, jobs_fn=lambda: [
        {"id": 1, "label": "Orbit Plan", "state": "running", "activity": "vesper mission check", "elapsed": 4}])
    p = s.payload()
    assert p["visible"] and not p["expanded"]
    assert p["reply"].startswith("…") and len(p["reply"]) <= 381
    assert p["jobs"][0]["label"] == "Orbit Plan"
    s.pinned = True
    assert s.payload()["expanded"]
    assert _tail("short", 10) == "short"


def test_speakable_drops_markup():
    assert speakable("**Done** at `12 m/s`, see https://x.y") == "Done at 12 meters per second, see"


def _sse(chunks: list[dict]) -> bytes:
    lines = [f"data: {json.dumps({'choices': [{'delta': c}]})}\n\n" for c in chunks]
    return ("".join(lines) + "data: [DONE]\n\n").encode()


def test_brain_delegates_with_a_tool_call_then_answers():
    calls = []

    def handler(request: httpx.Request) -> httpx.Response:
        body = json.loads(request.content)
        calls.append(body)
        assert body["model"] == "deepseek-flash" and body["thinking"] == {"type": "disabled"}
        if len(calls) == 1:
            return httpx.Response(200, content=_sse([
                {"tool_calls": [{"index": 0, "id": "c1", "function": {"name": "start_job", "arguments": '{"label": "Orbit'}}]},
                {"tool_calls": [{"index": 0, "function": {"arguments": ' Plan", "task": "plan it"}'}}]},
            ]))
        assert body["messages"][-1]["role"] == "tool"
        return httpx.Response(200, content=_sse([{"content": "I've got a job on it: "}, {"content": "Orbit Plan."}]))

    started = []

    async def start_job(label: str, task: str):
        started.append((label, task))
        return {"job": 1}

    async def snapshot() -> str:
        return "missions flying: none"

    async def go():
        brain = ApiBrain("https://example.invalid", "k", "deepseek-flash", {"start_job": start_job}, snapshot,
                         params=Config().request_params(), transport=httpx.MockTransport(handler))
        text: list[str] = []
        tools: list[str] = []
        reply = await brain.turn("plan an orbit", text.append, lambda n, a: tools.append(n))
        await brain.close()
        return reply, "".join(text), tools

    reply, streamed, tools = asyncio.run(go())
    assert started == [("Orbit Plan", "plan it")]
    assert tools == ["start_job"]
    assert reply == "I've got a job on it: Orbit Plan."
    assert "Orbit Plan." in streamed
    assert "missions flying: none" in calls[0]["messages"][0]["content"]


def test_config_chat_modes_and_old_settings(tmp_path, monkeypatch):
    monkeypatch.setattr(Config, "api_key", lambda self: None)
    p = tmp_path / "companion.json"
    p.write_text(json.dumps({"model": "deepseek-pro", "api_key_env": "DEEPSEEK_API_KEY"}), encoding="utf-8")
    cfg = Config.load(p)  # 0.1 settings
    assert cfg.api_model == "deepseek-pro" and cfg.api_key_env == "VESPER_API_KEY"
    assert cfg.chat_mode() == "claude"  # auto, no key: Claude Code
    monkeypatch.setattr(Config, "api_key", lambda self: "k")
    assert cfg.chat_mode() == "api" and Config(mode="claude").chat_mode() == "claude"
    # DeepSeek gets thinking off; other endpoints plain; api_params adds, changes and (with null) removes fields
    assert Config().request_params()["thinking"] == {"type": "disabled"}
    openai = Config(api_base="https://api.openai.com/v1")
    assert openai.request_params() == {"max_tokens": 600, "temperature": 0.7}
    openai.api_params = {"temperature": None, "max_tokens": 900, "top_p": 0.9}
    assert openai.request_params() == {"max_tokens": 900, "top_p": 0.9}


def test_api_brain_adapts_to_refused_fields():
    bodies = []

    def handler(request: httpx.Request) -> httpx.Response:
        body = json.loads(request.content)
        bodies.append(body)
        if "max_tokens" in body:
            return httpx.Response(400, json={"error": {"message": "Unsupported parameter: 'max_tokens' is not "
                                                                  "supported with this model. Use 'max_completion_tokens'."}})
        if "temperature" in body:
            return httpx.Response(400, json={"error": {"message": "Unsupported value: 'temperature' does not support 0.7"}})
        return httpx.Response(200, content=_sse([{"content": "Hello."}]))

    async def snapshot() -> str:
        return ""

    async def go():
        brain = ApiBrain("http://localhost:1234/v1", None, "m", {}, snapshot, transport=httpx.MockTransport(handler))
        first = await brain.turn("hi", lambda t: None, lambda n, a: None)
        second = await brain.turn("again", lambda t: None, lambda n, a: None)
        await brain.close()
        return first, second

    assert asyncio.run(go()) == ("Hello.", "Hello.")
    assert bodies[-1]["max_completion_tokens"] == 4000 and "temperature" not in bodies[-1]  # room for reasoning
    assert len(bodies) == 4  # three tries for the first turn, the second goes straight through


def test_make_brain_explains_what_is_missing(monkeypatch):
    from se2_vesper.companion import brain, claude_brain

    async def snap() -> str:
        return ""

    monkeypatch.setattr(Config, "api_key", lambda self: None)
    with pytest.raises(brain.BrainUnavailable, match="no API key"):
        brain.make_brain(Config(mode="api"), {}, snap)
    assert isinstance(brain.make_brain(Config(mode="api", api_base="http://localhost:11434/v1"), {}, snap),
                      brain.ApiBrain)  # a local server needs no key
    monkeypatch.setattr(claude_brain, "find_claude", lambda agent="claude": None)
    with pytest.raises(brain.BrainUnavailable, match="Claude Code is not installed"):
        brain.make_brain(Config(mode="claude"), {}, snap)


def test_tool_server_speaks_mcp():
    from se2_vesper.companion.claude_brain import ToolServer

    seen = []

    async def look(what: str, name: str | None = None):
        return {"what": what}

    async def go():
        s = ToolServer({"look": look}, lambda n, a: seen.append(n))
        init = await s.rpc({"id": 1, "method": "initialize", "params": {"protocolVersion": "2025-03-26"}})
        assert init["result"]["protocolVersion"] == "2025-03-26" and "tools" in init["result"]["capabilities"]
        assert await s.rpc({"method": "notifications/initialized"}) is None
        tools = (await s.rpc({"id": 2, "method": "tools/list"}))["result"]["tools"]
        assert {t["name"] for t in tools} >= {"start_job", "look", "stop_ship", "go"}
        assert all(t["inputSchema"]["type"] == "object" for t in tools)
        ok = await s.rpc({"id": 3, "method": "tools/call", "params": {"name": "look", "arguments": {"what": "world"}}})
        bad = await s.rpc({"id": 4, "method": "tools/call", "params": {"name": "nope", "arguments": {}}})
        missing = await s.rpc({"id": 5, "method": "resources/list"})
        return ok, bad, missing

    ok, bad, missing = asyncio.run(go())
    assert json.loads(ok["result"]["content"][0]["text"]) == {"what": "world"} and not ok["result"]["isError"]
    assert bad["result"]["isError"] and missing["error"]["code"] == -32601
    assert seen == ["look", "nope"]


def test_claude_brain_streams_and_runs_tools_through_its_mcp_server(tmp_path):
    import sys
    from pathlib import Path

    pytest.importorskip("aiohttp")
    from se2_vesper.companion.claude_brain import ClaudeBrain

    fake = [sys.executable, str(Path(__file__).parent / "fixtures" / "fake_claude.py")]
    started = []

    async def start_job(label: str, task: str, ship: str | None = None):
        started.append(label)
        return {"job": 7}

    async def snapshot() -> str:
        return "missions flying: none"

    async def go():
        brain = ClaudeBrain(fake, "haiku", "low", {"start_job": start_job}, snapshot, turns=3, workdir=tmp_path)
        assert brain.command()[brain.command().index("--model") + 1] == "haiku"
        await brain.start()
        chunks, tools = [], []
        try:
            r1 = await brain.turn("plan an orbit", chunks.append, lambda n, a: tools.append(n))
            r2 = await brain.turn("snapshot?", chunks.append, lambda n, a: None)
            r3 = await brain.turn("hello", chunks.append, lambda n, a: None)
            r4 = await brain.turn("earlier?", chunks.append, lambda n, a: None)  # a fresh session, with the recap
            r5 = await brain.turn("hello", chunks.append, lambda n, a: None)
        finally:
            await brain.close()
        return [r1, r2, r3, r4, r5], tools

    replies, tools = asyncio.run(go())
    assert replies[0] == "On it. Job 7 is on it." and started == ["Orbit Plan"] and tools == ["start_job"]
    assert replies[1] == "Snapshot says: missions flying: none"
    assert replies[2] == "Turn 3." and replies[3] == "Recap: yes" and replies[4] == "Turn 2."
    assert not list(tmp_path.glob("mcp-*.json"))  # its own files go with it


def test_claude_brain_session_files_are_per_process(tmp_path):
    import os

    from se2_vesper.companion.claude_brain import ClaudeBrain

    async def snapshot() -> str:
        return ""

    cmd = ClaudeBrain("claude", "", "", {}, snapshot, workdir=tmp_path).command()
    assert cmd[cmd.index("--mcp-config") + 1].endswith(f"mcp-{os.getpid()}.json")
    assert cmd[cmd.index("--system-prompt-file") + 1].endswith(f"persona-{os.getpid()}.md")


def test_api_brain_splits_side_by_side_calls_without_an_index():
    # Some endpoints (Gemini's compat layer, some local servers) send parallel calls with no index: each new id is a
    # new call, not more of the last one.
    def handler(request: httpx.Request) -> httpx.Response:
        body = json.loads(request.content)
        if body["messages"][-1]["role"] == "tool":
            return httpx.Response(200, content=_sse([{"content": "Both on it."}]))
        return httpx.Response(200, content=_sse([
            {"tool_calls": [{"id": "a", "function": {"name": "start_job", "arguments": '{"label": "Red", "task": "r"}'}}]},
            {"tool_calls": [{"id": "b", "function": {"name": "start_job", "arguments": '{"label": "Blue", "task": "b"}'}}]},
        ]))

    started = []

    async def start_job(label: str, task: str):
        started.append(label)
        return {"job": len(started)}

    async def snapshot() -> str:
        return ""

    async def go():
        brain = ApiBrain("http://localhost:1/v1", None, "m", {"start_job": start_job}, snapshot,
                         transport=httpx.MockTransport(handler))
        reply = await brain.turn("plan both", lambda t: None, lambda n, a: None)
        await brain.close()
        return reply

    assert asyncio.run(go()) == "Both on it." and started == ["Red", "Blue"]


def test_old_deepseek_key_never_goes_to_another_endpoint(monkeypatch):
    import keyring

    store = {("se2-vesper", "deepseek"): "sk-old"}
    monkeypatch.setattr(keyring, "get_password", lambda s, u: store.get((s, u)))
    monkeypatch.delenv("VESPER_API_KEY", raising=False)
    monkeypatch.setenv("DEEPSEEK_API_KEY", "sk-env")
    assert Config().api_key() == "sk-old"
    openrouter = Config(api_base="https://openrouter.ai/api/v1")
    assert openrouter.api_key() is None
    assert Config(api_base="https://deepseek.com.example.net/v1").api_key() is None  # not DeepSeek's host
    # keys are kept per host: one stored for OpenRouter is not sent to OpenAI
    store[("se2-vesper", "chat-api:openrouter.ai")] = "sk-or"
    assert openrouter.api_key() == "sk-or"
    assert Config(api_base="https://api.openai.com/v1").api_key() is None


def test_local_endpoints_need_no_key():
    from se2_vesper.companion.brain import is_local

    for url in ("http://localhost:11434/v1", "http://127.0.0.1:1234/v1", "http://192.168.1.20:8080/v1",
                "http://172.20.0.5/v1", "http://gpu-box:8000/v1", "http://llm.lan/v1"):
        assert is_local(url), url
    for url in ("https://api.deepseek.com", "https://api.openai.com/v1", "https://8.8.8.8/v1"):
        assert not is_local(url), url


def test_tool_server_over_http():
    pytest.importorskip("aiohttp")
    from se2_vesper.companion.claude_brain import ToolServer

    async def go():
        s = ToolServer({}, lambda n, a: None)
        url = await s.start()
        auth = {"Authorization": f"Bearer {s.token}"}
        try:
            async with httpx.AsyncClient() as c:
                no_token = await c.post(url, json={"jsonrpc": "2.0", "id": 1, "method": "ping"})
                wrong = await c.post(url, json={"jsonrpc": "2.0", "id": 1, "method": "ping"},
                                     headers={"Authorization": "Bearer nope"})
                ping = await c.post(url, json={"jsonrpc": "2.0", "id": 1, "method": "ping"}, headers=auth)
                note = await c.post(url, json={"jsonrpc": "2.0", "method": "notifications/initialized"}, headers=auth)
                stream = await c.get(url, headers=auth)
                junk = await c.post(url, content=b"{", headers={**auth, "Content-Type": "application/json"})
        finally:
            await s.close()
        return no_token, wrong, ping, note, stream, junk

    no_token, wrong, ping, note, stream, junk = asyncio.run(go())
    assert no_token.status_code == 401 and wrong.status_code == 401
    assert ping.status_code == 200 and ping.json() == {"jsonrpc": "2.0", "id": 1, "result": {}}
    assert ping.headers["Mcp-Session-Id"]
    assert note.status_code == 202 and stream.status_code == 405 and junk.status_code == 400


def test_claude_brain_stays_in_step_after_errors(tmp_path):
    import sys
    from pathlib import Path

    pytest.importorskip("aiohttp")
    from se2_vesper.companion.claude_brain import ClaudeBrain, TurnFailed

    fake = [sys.executable, str(Path(__file__).parent / "fixtures" / "fake_claude.py")]

    async def snapshot() -> str:
        return "s"

    def broken_voice(chunk: str) -> None:
        raise RuntimeError("speaker gone")

    async def go():
        brain = ClaudeBrain(fake, "", "", {}, snapshot, workdir=tmp_path)
        await brain.start()
        try:
            r1 = await brain.turn("hello", broken_voice, lambda n, a: None)  # a failing callback loses nothing
            with pytest.raises(TurnFailed):
                await brain.turn("fail please", lambda t: None, lambda n, a: None)
            r3 = await brain.turn("hello", lambda t: None, lambda n, a: None)  # still the same session, in step
            with pytest.raises(RuntimeError, match="session stopped"):
                await brain.turn("die please", lambda t: None, lambda n, a: None)
            r5 = await brain.turn("earlier?", lambda t: None, lambda n, a: None)  # a new session, with the recap
        finally:
            await brain.close()
        return r1, r3, r5

    assert asyncio.run(go()) == ("Turn 1.", "Turn 3.", "Recap: yes")


def test_instance_pid_file(tmp_path, monkeypatch):
    import os
    import subprocess
    import sys

    from se2_vesper.companion import instance

    monkeypatch.setenv("SE2_VESPER_HOME", str(tmp_path))
    with instance.Instance():
        assert json.loads(instance.pid_path().read_text())["pid"] == os.getpid()
    assert not instance.pid_path().exists()

    # a live other process blocks a second instance; a dead one is ignored
    child = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(30)"])
    try:
        instance.pid_path().write_text(json.dumps({"pid": child.pid}))
        assert instance.running() == child.pid
        with pytest.raises(instance.AlreadyRunning):
            with instance.Instance():
                pass
    finally:
        child.kill()
        child.wait()
    assert instance.running() is None
    with instance.Instance():
        pass


def test_settings_page_of_the_in_game_companion(tmp_path, monkeypatch):
    import argparse
    import os

    from se2_vesper.companion import commands, instance

    monkeypatch.setenv("SE2_VESPER_HOME", str(tmp_path))
    assert instance.settings_page() is None
    page = tmp_path / "settings_page.json"
    url = "http://127.0.0.1:41987/abc/"
    page.write_text(json.dumps({"url": url, "pid": os.getpid(), "started": 1}))
    assert instance.settings_page() == url
    opened = []
    monkeypatch.setattr("webbrowser.open", opened.append)
    commands.cmd_window(argparse.Namespace(shortcut=False), None)
    assert opened == [url]  # the window opens her page instead of its own
    # the game closed without removing it, or something else wrote it: ignored
    page.write_text(json.dumps({"url": url, "pid": 2 ** 31 - 2}))
    assert instance.settings_page() is None
    page.write_text(json.dumps({"url": "http://example.com/", "pid": os.getpid()}))
    assert instance.settings_page() is None


def test_jobs_pin_model_and_effort(tmp_path, monkeypatch):
    from se2_vesper.companion.config import Config
    from se2_vesper.companion.jobs import Job, JobManager

    async def done(job):
        pass

    monkeypatch.setenv("SE2_VESPER_HOME", str(tmp_path))
    cmd = JobManager(Config(), tmp_path, lambda: None, done)._command(Job(1, "x", "y"))
    assert cmd[cmd.index("--model") + 1] == "claude-opus-5-5"
    assert cmd[cmd.index("--effort") + 1] == "low"
    cmd = JobManager(Config(agent_model="", agent_effort=""), tmp_path, lambda: None, done)._command(Job(1, "x", "y"))
    assert "--model" not in cmd and "--effort" not in cmd


def test_jobs_run_lean_with_the_situation_in_the_brief(tmp_path, monkeypatch):
    from se2_vesper.companion.config import Config
    from se2_vesper.companion.jobs import Job, JobManager

    async def done(job):
        pass

    monkeypatch.setenv("SE2_VESPER_HOME", str(tmp_path))
    jm = JobManager(Config(), tmp_path, lambda: None, done)
    cmd = jm._command(Job(1, "x", "y"))
    # no MCP servers, no user plugins/hooks, only the tools it needs; the prompt goes in on stdin
    assert "--strict-mcp-config" in cmd and cmd[cmd.index("--setting-sources") + 1] == "project,local"
    assert cmd[cmd.index("--tools") + 1] == "Bash,Read,Write,Edit,Grep,Glob,Skill"
    assert cmd[cmd.index("-p") + 1].startswith("--")
    job = Job(2, "Ram Run", "fly into the rock at full speed", situation="ship 'Red Ship' ...")
    prompt = jm.prompt(job)
    assert "ship 'Red Ship' ..." in prompt and "fly into the rock" in prompt
    assert "300 m/s" in prompt and '{"do": "path"' in prompt  # top speed and the mission reference


def test_ship_line_for_jobs():
    from se2_vesper.companion.app import _ship_line

    r = {"ship": {"name": "Red Ship", "id": "g1", "mass": 3_258_000, "radius": 20, "linear_velocity": [0, 0, 3],
                  "dampeners": True, "battery": 0.8, "hydrogen": None, "max_torque": 5e6, "speed_limit": 20,
                  "max_thrust": {"positive": [1e6, 2e6, 4e6], "negative": [1e6, 2e6, 30e6]}},
         "connectors": [{"name": "Dock", "status": "Connected"}], "ore_detectors": [], "max_speed": 300}
    text = _ship_line(r)
    assert "3258 t" in text and "fwd 30000" in text and "battery 80%" in text
    assert "full speed 300 m/s: 33 s and 4.9 km" in text and "limiter on at 20 m/s" in text
    assert "'Dock' connected" in text


def test_hud_full_text_keeps_the_newest_lines():
    from se2_vesper.companion.hud import HudState, fit

    s = HudState()
    assert "transcript" not in s.payload()
    s.transcript = [{"who": "you", "text": "a" * 10}, {"who": "vesper", "text": "b" * 50}]
    s.full = True
    p = s.payload()
    assert p["full"] and p["expanded"] and p["transcript"] == s.transcript
    # a reply still streaming in shows as the last line
    s.mode, s.reply = "speaking", "partial answer"
    assert s.payload()["transcript"][-1] == {"who": "vesper", "text": "partial answer"}
    cut = fit([{"who": "you", "text": "x" * 30}, {"who": "vesper", "text": "y" * 20}], 25)
    assert [e["who"] for e in cut] == ["you", "vesper"] and cut[0]["text"] == "…" + "x" * 5


def test_skip_mutes_the_rest_of_the_reply(tmp_path, monkeypatch):
    from se2_vesper.companion.app import Companion
    from se2_vesper.companion.config import Config

    class FakeSpeaker:
        enabled, busy = True, False

        def __init__(self):
            self.said, self.stops = [], 0

        def say(self, t):
            self.said.append(t)

        def stop(self):
            self.stops += 1

    monkeypatch.setenv("SE2_VESPER_HOME", str(tmp_path))
    c = Companion(Config(), tmp_path, echo=False)
    c.speaker = FakeSpeaker()
    c._on_text("First sentence. Second ")
    assert c.speaker.said == ["First sentence."]
    c.skip()
    c._on_text("part. Third one. ")
    assert c.speaker.said == ["First sentence."] and c.speaker.stops == 1
    assert c.hud.state.reply.endswith("Third one. ")  # the text keeps coming
    c.say_line("vesper", "done")
    assert c.hud.state.transcript[-1] == {"who": "vesper", "text": "done"}


def test_first_clause_goes_to_the_voice_early():
    from se2_vesper.companion.app import split_speech

    assert split_speech("Hi.", first=True) == ([], "Hi.")
    assert split_speech("Hi. There", first=True) == (["Hi."], "There")
    long = "Orbit plan is on the table, two laps at forty meters per"
    assert split_speech(long, first=True) == (["Orbit plan is on the table,"], "two laps at forty meters per")
    assert split_speech(long, first=False) == ([], long)  # later pieces wait for whole sentences
    assert split_speech("Yes, on it", first=True) == ([], "Yes, on it")  # too short to split


def test_speaker_synthesizes_ahead_and_stop_cuts_it_off(monkeypatch):
    import threading
    import time

    import numpy as np

    from se2_vesper.companion.voice import Speaker

    started = []
    gate = threading.Event()

    class FakeEngine:
        rate = 24000

        def synth(self, text, emit):
            started.append((text, time.time()))
            if text == "slow":
                gate.wait(2)
            emit(np.ones(2400, dtype=np.float32))

    sp = Speaker("af_heart", engine=FakeEngine(), log=lambda m: None)
    monkeypatch.setattr(sp, "_open", lambda: None)  # no sound card: the buffer is the output
    sp.say("one.")
    sp.say("two.")
    deadline = time.time() + 2
    while len(sp._buf) < 2 and time.time() < deadline:
        time.sleep(0.01)
    assert [t for t, _ in started] == ["one.", "two."] and len(sp._buf) == 2  # both ready before any plays
    out = np.zeros((3000, 1), dtype=np.float32)
    sp._fill(out, 3000, None, None)
    assert out[:, 0].sum() == 3000 and len(sp._buf) == 1 and len(sp._buf[0]) == 1800
    sp.say("slow")
    time.sleep(0.05)
    sp.stop()
    gate.set()
    time.sleep(0.1)
    assert not sp._buf and not sp.busy  # the stale synth's audio is dropped
    sp.close()


def test_voice_names_pick_the_engine():
    from se2_vesper.companion.voice import _speed, is_kokoro

    assert is_kokoro("af_heart") and is_kokoro("bm_george")
    assert not is_kokoro("en-US-AvaNeural") and not is_kokoro("off")
    assert _speed("+8%") == 1.08 and _speed("-10%") == 0.9 and _speed("junk") == 1.0


def test_one_job_per_ship_and_ships_plan_side_by_side(tmp_path, monkeypatch):
    from se2_vesper.companion.config import Config
    from se2_vesper.companion.jobs import JobManager

    async def done(job):
        pass

    async def main():
        jm = JobManager(Config(), tmp_path, lambda: None, done)

        async def idle(job):
            job.state = "running"

        jm._run = idle
        a = jm.start("Scout Survey", "plan a survey", ship="Scout")
        b = jm.start("Miner Run", "plan a run", ship="Miner")  # another ship: runs alongside
        with pytest.raises(RuntimeError, match="already working on Scout"):
            jm.start("Scout Again", "plan it again", ship=" scout ")
        jm.start("Ship Setup", "set up hotbars")  # not about one ship: no limit per ship
        await asyncio.sleep(0)
        assert (a.ship, b.ship) == ("Scout", "Miner") and a.view()["ship"] == "Scout"
        prompt = jm.prompt(a)
        assert "Job: Scout Survey (ship: Scout)" in prompt and "One ship per job" in prompt
        await jm.cancel(a.id)
        jm.start("Scout Again", "plan it again", ship="Scout")  # free again once its job ended

    monkeypatch.setenv("SE2_VESPER_HOME", str(tmp_path))
    asyncio.run(main())


def test_go_starts_every_proposed_plan_or_one_ship(tmp_path, monkeypatch):
    from se2_vesper.companion import app as app_mod
    from se2_vesper.companion.config import Config

    calls = []

    async def fake_link(method, timeout=30.0, **params):
        calls.append((method, params))
        return {"missions": [{"id": "m1", "name": "Scout run", "drone": "Scout", "state": "starting"},
                             {"id": "m2", "name": "Miner run", "drone": "Miner", "state": "starting"}],
                "errors": ["Hauler: battery too low"]}

    monkeypatch.setenv("SE2_VESPER_HOME", str(tmp_path))
    monkeypatch.setattr(app_mod, "link", fake_link)
    c = app_mod.Companion(Config(), tmp_path, echo=False)
    r = asyncio.run(c.t_go())
    assert calls[-1] == ("mission.start", {"proposed": True})
    assert [m["drone"] for m in r["started"]] == ["Scout", "Miner"] and r["not_started"] == ["Hauler: battery too low"]
    asyncio.run(c.t_go(ship="Miner"))
    assert calls[-1] == ("mission.start", {"proposed": True, "drone": "Miner"})


def test_the_job_situation_gives_distances_to_the_scanning_table(monkeypatch):
    import asyncio

    from se2_vesper.companion import app

    answers = {
        "world.info": {"name": "W", "player_position": [0, 0, 0]},
        "grids.list": {"grids": [{"name": "Near", "id": "g1", "distance": 500, "position": [500, 0, 0]},
                                 {"name": "Far", "id": "g2", "distance": 30000, "position": [0, 0, 30000],
                                  "known_by": "antenna"}]},
        "grid.info": {},
        "asteroids.list": {"asteroids": [{"id": "rock-1", "kind": "Asteroid", "center": [12000, 0, 0], "radius": 300},
                                         {"id": "rock-2", "kind": "Asteroid", "center": [40000, 0, 0], "radius": 300,
                                          "known_by": "charted"}]},
        "holo.status": {"tables": [{"name": "Holo Table", "grid": "Base", "position": [0, 1, 0]}]},
        "mission.status": {"missions": []},
    }

    async def fake(method, timeout=4.0, **params):
        if method == "grid.info":
            raise app.LinkError("skip")
        return answers[method]

    monkeypatch.setattr(app, "link", fake)
    text = asyncio.run(app.Companion.situation(None))
    assert "each scans 20 km" in text
    assert "'Near' 0.5 km from the table;" in text
    assert "'Far' 30.0 km from the table (beyond its scan)" in text
    assert "(known by antenna)" in text
    assert "rock-2 asteroid [40000, 0, 0] 300 0 (charted earlier, out of scan now)" in text
    assert "rock-1 12.0 km from the table" in text


def test_vesper_knows_what_she_cannot_see(monkeypatch, tmp_path):
    import asyncio

    from se2_vesper.companion import app
    from se2_vesper.companion.brain import PERSONA
    from se2_vesper.companion.config import Config

    assert "I'm blind, Commander" in PERSONA and "not \"nothing there\"" in PERSONA
    holo = {"tables": [{"name": "Holo Table", "grid": "Base", "position": [0, 0, 0]}], "proposals": []}
    rocks = {"asteroids": [{"id": "rock-1", "kind": "Asteroid", "surface_distance": 4200, "known_by": "scan"},
                           {"id": "rock-9", "kind": "Asteroid", "surface_distance": 31000, "known_by": "charted"}],
             "scan": {"range": 20000, "tables": 1, "charted": 7}}
    world = {"name": "W", "player_position": [25000, 0, 0], "time": 5}
    line = app._knowing(world, holo, rocks)
    assert "1 holo table(s) scanning 20 km each" in line
    assert "the player is 25.0 km from the nearest table (OUTSIDE every scan" in line
    assert "rock-1 4.2 km (scan), rock-9 31.0 km (charted)" in line and "7 charted this session" in line
    assert "unknown, not empty" in line
    assert "no holo table: nothing is scanned" in app._knowing(world, {"tables": []}, {"asteroids": []})

    calls = []

    async def fake(method, timeout=4.0, **params):
        calls.append((method, params))
        return {"world.info": world, "mission.status": {"missions": []}, "holo.status": holo,
                "asteroids.list": rocks}[method]

    monkeypatch.setenv("SE2_VESPER_HOME", str(tmp_path))
    monkeypatch.setattr(app, "link", fake)
    c = app.Companion(Config(), tmp_path, echo=False)
    snap = asyncio.run(c.snapshot())
    assert "what you know now (your sensors):" in snap and "OUTSIDE every scan" in snap
    looked = asyncio.run(c.t_look("asteroids"))
    assert looked["known_asteroids"][1]["known_by"] == "charted" and "unknown, not empty" in looked["note"]
    assert ("asteroids.list", {"radius": 1_000_000, "limit": 8}) in calls


def test_typing_line_edits_like_a_chat_box():
    from se2_vesper.companion.chatline import MAX_CHARS, VK_BACK, VK_ESCAPE, VK_RETURN, VK_TAB, LineEditor

    e = LineEditor(close_vk=0x91, paste=lambda: "go to\r\nthe rock")
    for ch in "fly ":
        assert e.key(ord(ch.upper()) if ch != " " else 0x20, ch) == "edit"
    assert e.key(ord("V"), "", ctrl=True) == "edit" and e.text == "fly go to the rock"  # paste on one line
    assert e.key(VK_BACK, ctrl=True) == "edit" and e.text == "fly go to the "  # a word at a time
    assert e.key(VK_BACK) == "edit" and e.text == "fly go to the"
    assert e.key(ord("W"), "", ctrl=True) == ""  # other ctrl keys do nothing (and never reach the game)
    assert e.key(VK_TAB) == "edit" and e.text.endswith(" ")
    assert e.key(VK_RETURN) == "submit"
    assert e.key(VK_ESCAPE) == "cancel" and e.key(0x91) == "cancel"  # Esc or the chat key again
    assert e.key(ord("U"), ctrl=True) == "edit" and e.text == ""
    assert e.key(VK_BACK) == ""
    e.insert("x" * 900)
    assert len(e.text) == MAX_CHARS


def test_hud_shows_the_line_being_typed():
    s = HudState(chat_key="SCROLLLOCK", heard="earlier words")
    assert "SCROLLLOCK type" in s.payload()["hint"]
    s.typed = "orbit the"
    p = s.payload()
    assert p["mode"] == "typing" and p["expanded"] and p["heard"] == "orbit the▌"
    assert p["hint"].startswith("typing to Vesper") and "Esc cancel" in p["hint"]
    s.mode = "speaking"  # she keeps talking while you type
    assert s.payload()["mode"] == "speaking" and s.payload()["heard"] == "orbit the▌"
    s.typed = None
    assert s.payload()["heard"] == "earlier words"


def test_live_settings_are_clamped_and_saved_without_touching_the_rest(tmp_path):
    from se2_vesper.companion.config import clamp_live, rate_pct, save_live

    assert clamp_live({"voice_volume": 3, "voice_rate": 250, "voice_muted": "on", "hud_linger_s": 1, "model": "x"}) == {
        "voice_volume": 1.5, "voice_rate": "+100%", "voice_muted": True, "hud_linger_s": 3.0}
    assert clamp_live({"voice_rate": "-20%"}) == {"voice_rate": "-20%"} and rate_pct("+8%") == 8.0
    p = tmp_path / "companion.json"
    p.write_text(json.dumps({"ptt": ["MOUSE5"], "voice": "bf_emma"}), encoding="utf-8")
    save_live({"voice_volume": 0.6, "voice_rate": 15}, p)
    raw = json.loads(p.read_text(encoding="utf-8"))
    assert raw == {"ptt": ["MOUSE5"], "voice": "bf_emma", "voice_volume": 0.6, "voice_rate": "+15%"}
    cfg = Config.load(p)
    assert cfg.voice_volume == 0.6 and cfg.chat == ["SCROLLLOCK"]


def test_speaker_volume_scales_what_plays():
    import numpy as np

    from se2_vesper.companion.voice import Speaker

    class Engine:
        rate = 24000

        def __init__(self):
            self.rates = []

        def set_rate(self, r):
            self.rates.append(r)

        def synth(self, text, emit):
            pass

    eng = Engine()
    sp = Speaker("af_heart", engine=eng, log=lambda m: None, volume=0.5)
    sp._buf.append(np.full(100, 0.8, dtype=np.float32))
    out = np.zeros((100, 1), dtype=np.float32)
    sp._fill(out, 100, None, None)
    assert np.allclose(out[:, 0], 0.4)
    sp.volume = 1.5
    sp._buf.append(np.full(100, 0.8, dtype=np.float32))
    sp._fill(out, 100, None, None)
    assert np.allclose(out[:, 0], 1.0)  # clipped, never past full scale
    sp.set_rate("+30%")
    assert eng.rates == ["+30%"]
    sp.close()


def test_typed_commands_and_her_voice_tool_change_settings_live(tmp_path, monkeypatch):
    from se2_vesper.companion import app
    from se2_vesper.companion.brain import TOOLS

    monkeypatch.setenv("SE2_VESPER_HOME", str(tmp_path))
    c = app.Companion(Config(), tmp_path, echo=False)

    class Sp:
        enabled, busy, volume = True, False, 1.0

        def __init__(self):
            self.rates, self.said, self.stops = [], [], 0

        def set_rate(self, r):
            self.rates.append(r)

        def say(self, t):
            self.said.append(t)

        def stop(self):
            self.stops += 1

    c.speaker = Sp()
    assert c.typed("submit", "/volume 70") is None
    assert c.speaker.volume == 0.7 and "volume 70%" in c.hud.state.note
    assert c.typed("submit", "/speed -10") is None and c.speaker.rates == ["-10%"]
    assert "/volume" in c.command("/nonsense")
    saved = json.loads((tmp_path / "companion.json").read_text(encoding="utf-8"))
    assert saved == {"voice_volume": 0.7, "voice_rate": "-10%"}
    assert c.typed("submit", "  what's out there?  ") == "what's out there?"
    assert c.typed("cancel", "never mind") is None and c.typed("submit", "   ") is None

    assert any(t["function"]["name"] == "voice_settings" for t in TOOLS)
    r = asyncio.run(c.t_voice_settings(volume=40, muted=True))
    assert r["volume_percent"] == 40 and r["muted"] and c.speaker.stops == 1  # muting cuts her off now
    c._on_text("Muted words. More ")
    assert c.speaker.said == [] and c.hud.state.reply.endswith("More ")  # the HUD still gets the text


def test_the_vesper_window_reaches_her_through_files(tmp_path, monkeypatch):
    from se2_vesper.companion import app, window

    monkeypatch.setenv("SE2_VESPER_HOME", str(tmp_path))
    c = app.Companion(Config(), tmp_path, echo=False)
    (tmp_path / "inbox.jsonl").write_text(json.dumps({"text": "old line"}) + "\n", encoding="utf-8")
    (tmp_path / "companion.json").write_text("{}", encoding="utf-8")

    async def go():
        c.loop = asyncio.get_running_loop()
        task = asyncio.create_task(c._watch_files())
        await asyncio.sleep(0.1)
        window.send("hello from the window")
        import os
        import time
        (tmp_path / "companion.json").write_text(json.dumps({"voice_volume": 0.5, "voice_muted": True}), encoding="utf-8")
        os.utime(tmp_path / "companion.json", (time.time() + 5, time.time() + 5))
        got = await asyncio.wait_for(c.inputs.get(), 3)
        await asyncio.sleep(0.6)
        task.cancel()
        return got

    assert asyncio.run(go()) == ("typed", ("submit", "hello from the window"))  # not the old line
    assert c.cfg.voice_volume == 0.5 and c.cfg.voice_muted

    c.say_line("you", "hi")
    c.say_line("system", "loading")
    c.say_line("vesper", "Hello, Commander.")
    c._log.flush()
    lines, offset = window.recent_lines(tmp_path / "companion.log.jsonl")
    assert [(e["who"], e["text"]) for e in lines][-2:] == [("you", "hi"), ("vesper", "Hello, Commander.")]
    assert offset == (tmp_path / "companion.log.jsonl").stat().st_size


def test_the_vesper_window_builds_sends_and_saves(tmp_path, monkeypatch):
    pytest.importorskip("tkinter")
    from se2_vesper.companion import window

    monkeypatch.setenv("SE2_VESPER_HOME", str(tmp_path))
    (tmp_path / "companion.log.jsonl").write_text(
        json.dumps({"who": "vesper", "text": "Vesper online."}) + "\n"
        + json.dumps({"who": "system", "text": "loading"}) + "\n", encoding="utf-8")
    try:
        smoke = {"type": "scan for ice", "volume": 65}
        window.run(smoke)
    except Exception as e:  # no display (CI)
        if "display" in str(e).lower():
            pytest.skip(str(e))
        raise
    assert json.loads((tmp_path / "inbox.jsonl").read_text(encoding="utf-8").strip())["text"] == "scan for ice"
    assert json.loads((tmp_path / "companion.json").read_text(encoding="utf-8"))["voice_volume"] == 0.65
    assert "VESPER\nVesper online." in smoke["conversation"] and "loading" not in smoke["conversation"]
    assert "not running" in smoke["status"]


def test_vesper_switches_off_and_on_for_a_performance_test(tmp_path, monkeypatch):
    from se2_vesper import perf
    from se2_vesper.companion import app

    monkeypatch.setenv("SE2_VESPER_HOME", str(tmp_path))
    calls = []

    async def fake_link(method, timeout=4.0, **params):
        calls.append((method, params))
        return {"holo": params.get("holo"), "hud": params.get("hud")}

    monkeypatch.setattr(app, "link", fake_link)
    c = app.Companion(Config(), tmp_path, echo=False)

    class Sp:
        enabled, busy, volume = True, False, 1.0

        def __init__(self):
            self.said, self.stops = [], 0

        def say(self, t):
            self.said.append(t)

        def stop(self):
            self.stops += 1

    c.speaker = Sp()
    assert c.typed("submit", "/off") == "/off"  # the loop switches it (it talks to the game)
    note = asyncio.run(c.switch_all(False))
    assert calls == [("link.features", {"holo": False, "hud": False})] and "Vesper off" in note
    assert c.cfg.paused and c.hud.paused and c.speaker.stops == 1
    assert json.loads((tmp_path / "companion.json").read_text(encoding="utf-8"))["paused"] is True
    c._on_text("Nothing spoken. ")
    assert c.speaker.said == []
    asyncio.run(c.switch_all(True))
    assert not c.cfg.paused and not c.hud.paused and calls[-1] == ("link.features", {"holo": True, "hud": True})

    # the CLI does the same from outside, and explains an old plugin
    sent = []

    def old_plugin(method, timeout=4.0, **params):
        sent.append((method, params))
        raise perf.LinkError('unknown method "link.features"')

    monkeypatch.setattr(perf, "_call", old_plugin)
    problems = perf.switch(False, ["hud", "voice"])
    assert sent == [("link.features", {"hud": False})] and "older than this switch" in problems[0]
    assert Config.load(tmp_path / "companion.json").paused


def test_hud_sends_one_hidden_state_when_paused():
    from se2_vesper.companion.hud import HudLink

    sent = []

    class Client:
        def call(self, method, timeout, state):
            sent.append(state)

    h = HudLink(HudState(reply="hi"))
    h._client = Client()
    h._send()
    h.paused = True
    h._send()
    h._send()
    h.paused = False
    h._send()
    assert [s.get("visible") for s in sent] == [True, False, True]  # paused: down once, then quiet


def test_perf_describes_the_games_pace():
    from se2_vesper import perf

    st = {"link": {"features": {"holo": False, "hud": True},
                   "pace": {"frame": {"beats": 590, "per_second": 59.2, "avg_ms": 16.9, "max_ms": 140.0, "over50_ms": 3,
                                      "over100_ms": 1}},
                   "perf": {"tick": {"count": 600, "avg_ms": 0.02, "max_ms": 3.2, "over2_ms": 1, "over8_ms": 0}},
                   "gc": {"gen0": 4, "gen1": 1, "gen2": 0, "pause_ms": 12.5, "max_pause_ms": 6.1}},
          "companion": {"pid": 42, "cpu_percent": 3.0, "paused": True}}
    text = perf.describe(st)
    assert "holo OFF, HUD on" in text and "59.2/s" in text and "worst  140.0 ms" in text and ">100 ms 1" in text
    assert "per tick avg 0.020 ms" in text and "companion: OFF (paused), 3% of one core" in text
