"""A stand-in for ``claude -p --input-format stream-json --output-format stream-json``: enough of Claude Code for
ClaudeBrain's tests. It reads one user message per line and answers with stream events and a result. A message whose
player line contains "plan" makes it call the start_job tool through the MCP server in --mcp-config first, the way
Claude Code would. It prints the turn number, so a test can see when the session was replaced."""

import json
import sys
import urllib.request

args = sys.argv[1:]
mcp = json.load(open(args[args.index("--mcp-config") + 1], encoding="utf-8"))["mcpServers"]["vesper"]


def rpc(method, params, mid=1):
    req = urllib.request.Request(mcp["url"], data=json.dumps({"jsonrpc": "2.0", "id": mid, "method": method,
                                                              "params": params}).encode(),
                                 headers={**mcp["headers"], "Content-Type": "application/json",
                                          "Accept": "application/json, text/event-stream"})
    with urllib.request.urlopen(req) as r:
        return json.loads(r.read())


def emit(ev):
    sys.stdout.write(json.dumps(ev) + "\n")
    sys.stdout.flush()


def text_block(text):
    emit({"type": "stream_event", "event": {"type": "content_block_start", "content_block": {"type": "text"}}})
    for word in text.split(" "):
        emit({"type": "stream_event", "event": {"type": "content_block_delta",
                                                "delta": {"type": "text_delta", "text": word + " "}}})


emit({"type": "system", "subtype": "init"})
turn = 0
for line in sys.stdin:
    msg = json.loads(line)["message"]["content"]
    turn += 1
    player = msg.split("[player] ", 1)[-1]
    if "plan" in player:
        init = rpc("initialize", {"protocolVersion": "2025-06-18"})["result"]
        names = [t["name"] for t in rpc("tools/list", {}, 2)["result"]["tools"]]
        assert init["protocolVersion"] == "2025-06-18" and "start_job" in names
        text_block("On it.")
        out = rpc("tools/call", {"name": "start_job", "arguments": {"label": "Orbit Plan", "task": "plan it"}}, 3)
        job = json.loads(out["result"]["content"][0]["text"])
        text_block(f"Job {job['job']} is on it.")
    elif "fail please" in player:
        emit({"type": "result", "subtype": "error_during_execution", "is_error": True, "result": "overloaded"})
        continue
    elif "die please" in player:
        text_block("Going")
        sys.exit(3)
    elif "snapshot?" in player:
        text_block("Snapshot says: " + msg.split("\n")[1])
    elif "earlier?" in player:
        text_block("Recap: " + ("yes" if msg.startswith("Earlier in this conversation") else "no"))
    else:
        text_block(f"Turn {turn}.")
    emit({"type": "result", "subtype": "success", "is_error": False, "result": "(final)"})
