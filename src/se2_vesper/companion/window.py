"""The Vesper window (``vesper companion window``): the conversation, a box to type to her, and her voice settings.

A separate small process that talks to the running companion through files in the data dir: it reads the
conversation from ``companion.log.jsonl``, appends typed lines to ``inbox.jsonl`` and saves settings into
``companion.json`` (only the live ones); the companion picks both up within half a second. So it can be opened and
closed at any time, from the Start menu or a terminal, and works whether she was started before or after it.
"""

from __future__ import annotations

import json
import time
from pathlib import Path
from typing import Any

from .config import Config, config_path, data_dir, inbox_path, rate_pct, save_live

BG, PANEL, TEXT, DIM, CYAN, AMBER, LINE = "#0d1117", "#161b22", "#e6edf3", "#8b949e", "#4fd1e8", "#e3b341", "#30363d"
WHO = {"you": ("YOU", DIM), "vesper": ("VESPER", CYAN), "job": ("JOB", AMBER), "system": ("SYSTEM", DIM),
       "error": ("ERROR", "#f85149")}


def send(text: str) -> None:
    """Hands a typed line to the running companion."""
    p = inbox_path()
    p.parent.mkdir(parents=True, exist_ok=True)
    with p.open("a", encoding="utf-8") as f:
        f.write(json.dumps({"t": time.time(), "text": text}) + "\n")


def recent_lines(path: Path, n: int = 60, show_system: bool = False) -> tuple[list[dict[str, Any]], int]:
    """The last ``n`` conversation lines of the log and the byte offset to read on from."""
    if not path.exists():
        return [], 0
    data = path.read_bytes()
    end = data.rfind(b"\n") + 1
    out = [e for e in _parse(data[max(0, end - 400_000):end]) if _shown(e, show_system)]
    return out[-n:], end


def _parse(data: bytes) -> list[dict[str, Any]]:
    out = []
    for line in data.decode("utf-8", "replace").splitlines():
        try:
            e = json.loads(line)
        except ValueError:
            continue
        if isinstance(e, dict) and e.get("text"):
            out.append(e)
    return out


def _shown(e: dict[str, Any], show_system: bool) -> bool:
    return e.get("who") in ("you", "vesper", "job", "error") or (show_system and e.get("who") == "system")


def run(smoke: dict[str, Any] | None = None) -> None:
    """Opens the window. ``smoke`` (tests): build it hidden, type and move a slider through it, report, close."""
    import tkinter as tk
    from tkinter import font as tkfont

    from .instance import running

    log_path = data_dir() / "companion.log.jsonl"
    cfg = Config.load()
    root = tk.Tk()
    if smoke is not None:
        root.withdraw()  # never shown
    root.title("Vesper")
    root.configure(bg=BG)
    root.geometry("520x640")
    root.minsize(380, 420)
    base = tkfont.nametofont("TkDefaultFont").actual("family")
    f_text, f_small, f_label = (base, 11), (base, 9), (base, 8, "bold")

    top = tk.Frame(root, bg=BG)
    top.pack(fill="x", padx=12, pady=(10, 4))
    status = tk.Label(top, text="", bg=BG, fg=DIM, font=f_small, anchor="w")
    status.pack(side="left")
    on_top = tk.BooleanVar(value=True)
    root.attributes("-topmost", True)
    tk.Checkbutton(top, text="on top", variable=on_top, bg=BG, fg=DIM, selectcolor=PANEL, activebackground=BG,
                   activeforeground=TEXT, font=f_small, highlightthickness=0, bd=0,
                   command=lambda: root.attributes("-topmost", on_top.get())).pack(side="right")
    # everything of Vesper off or on (a performance test): her voice, HUD and keys, the holo tables and HUD in game
    vesper_on = tk.BooleanVar(value=not cfg.paused)
    switch_note = tk.Label(root, text="", bg=BG, fg=AMBER, font=f_small, anchor="w", justify="left", wraplength=480)

    def flip() -> None:
        import threading

        from ..perf import switch
        on = vesper_on.get()

        def work() -> None:
            problems = switch(on)
            root.after(0, lambda: switch_note.configure(text="\n".join(problems)))

        threading.Thread(target=work, daemon=True).start()

    tk.Checkbutton(top, text="Vesper on", variable=vesper_on, bg=BG, fg=TEXT, selectcolor=PANEL, activebackground=BG,
                   activeforeground=TEXT, font=f_small, highlightthickness=0, bd=0, command=flip).pack(side="right",
                                                                                                      padx=(0, 10))
    switch_note.pack(fill="x", padx=12)

    # conversation
    convo = tk.Frame(root, bg=PANEL, highlightbackground=LINE, highlightthickness=1)
    convo.pack(fill="both", expand=True, padx=12, pady=4)
    txt = tk.Text(convo, bg=PANEL, fg=TEXT, font=f_text, wrap="word", bd=0, padx=10, pady=8, highlightthickness=0,
                  insertbackground=TEXT, state="disabled", cursor="arrow")
    sb = tk.Scrollbar(convo, command=txt.yview, bg=PANEL, troughcolor=PANEL, bd=0, highlightthickness=0)
    txt.configure(yscrollcommand=sb.set)
    sb.pack(side="right", fill="y")
    txt.pack(side="left", fill="both", expand=True)
    for who, (_, color) in WHO.items():
        txt.tag_configure(f"label_{who}", foreground=color, font=f_label, spacing1=8)
    txt.tag_configure("you", foreground=DIM, font=(base, 11, "italic"))
    txt.tag_configure("system", foreground=DIM, font=f_small)

    def add(e: dict[str, Any]) -> None:
        who = e.get("who", "system")
        label, _ = WHO.get(who, ("SYSTEM", DIM))
        at_end = txt.yview()[1] > 0.98
        txt.configure(state="normal")
        txt.insert("end", label + "\n", f"label_{who if who in WHO else 'system'}")
        txt.insert("end", str(e.get("text", "")).strip() + "\n", who if who in ("you", "system") else ())
        txt.configure(state="disabled")
        if at_end:
            txt.see("end")

    lines, offset = recent_lines(log_path)
    for e in lines:
        add(e)
    txt.see("end")

    # typing
    entry_row = tk.Frame(root, bg=BG)
    entry_row.pack(fill="x", padx=12, pady=(4, 6))
    entry = tk.Entry(entry_row, bg=PANEL, fg=TEXT, insertbackground=CYAN, font=f_text, bd=0, highlightthickness=1,
                     highlightbackground=LINE, highlightcolor=CYAN)
    entry.pack(side="left", fill="x", expand=True, ipady=7)

    def submit(_event: Any = None) -> str:
        t = entry.get().strip()
        if t:
            send(t)
            entry.delete(0, "end")
        return "break"

    tk.Button(entry_row, text="Send", command=submit, bg=CYAN, fg=BG, activebackground=TEXT, bd=0, font=f_small,
              padx=14).pack(side="left", padx=(6, 0), fill="y")
    entry.bind("<Return>", submit)
    entry.focus_set()
    tk.Label(root, text=f"In game: {'/'.join(cfg.chat)} opens a line on the HUD, Enter sends, Esc cancels. "
                        "Typed /volume 80, /speed 20, /mute work there too.",
             bg=BG, fg=DIM, font=f_small, anchor="w", justify="left", wraplength=480).pack(fill="x", padx=12)

    # settings
    box = tk.LabelFrame(root, text=" Voice ", bg=BG, fg=DIM, font=f_small, bd=1, highlightthickness=0,
                        relief="solid")
    box.pack(fill="x", padx=12, pady=(6, 12))
    vol = tk.DoubleVar(value=round(cfg.voice_volume * 100))
    spd = tk.DoubleVar(value=rate_pct(cfg.voice_rate))
    hud = tk.DoubleVar(value=cfg.hud_linger_s)
    muted = tk.BooleanVar(value=cfg.voice_muted)
    pending: dict[str, Any] = {}
    after_id: list[str] = []
    dragging = [0.0]
    syncing = [False]  # set from the file, not by the player: do not save it back
    refresh: list[Any] = []

    def save_soon(key: str, value: Any) -> None:
        if syncing[0]:
            return
        pending[key] = value
        dragging[0] = time.time()
        for a in after_id:
            root.after_cancel(a)
        after_id[:] = [root.after(250, flush)]

    def flush() -> None:
        after_id.clear()
        if pending:
            save_live(dict(pending))
            pending.clear()

    def slider(row: int, label: str, var: tk.DoubleVar, lo: float, hi: float, key: str, conv, fmt) -> None:
        tk.Label(box, text=label, bg=BG, fg=TEXT, font=f_small, anchor="w", width=14).grid(row=row, column=0,
                                                                                           sticky="w", padx=8)
        val = tk.Label(box, text=fmt(var.get()), bg=BG, fg=CYAN, font=f_small, width=7, anchor="e")
        val.grid(row=row, column=2, padx=8)

        def moved(_v: str) -> None:
            val.configure(text=fmt(var.get()))
            save_soon(key, conv(var.get()))

        refresh.append(lambda: val.configure(text=fmt(var.get())))

        tk.Scale(box, variable=var, from_=lo, to=hi, orient="horizontal", showvalue=False, command=moved, bg=BG,
                 troughcolor=PANEL, highlightthickness=0, bd=0, sliderrelief="flat", activebackground=CYAN,
                 length=260).grid(row=row, column=1, sticky="ew", pady=3)

    slider(0, "Volume", vol, 0, 150, "voice_volume", lambda v: v / 100, lambda v: f"{v:.0f}%")
    slider(1, "Speaking speed", spd, -50, 100, "voice_rate", lambda v: v, lambda v: f"{v:+.0f}%")
    slider(2, "HUD stays up", hud, 3, 60, "hud_linger_s", lambda v: v, lambda v: f"{v:.0f} s")
    box.columnconfigure(1, weight=1)
    tk.Checkbutton(box, text="Mute her voice (text only)", variable=muted, bg=BG, fg=TEXT, selectcolor=PANEL,
                   activebackground=BG, activeforeground=TEXT, font=f_small, highlightthickness=0, bd=0,
                   command=lambda: save_soon("voice_muted", muted.get())).grid(row=3, column=0, columnspan=3,
                                                                                sticky="w", padx=4, pady=(2, 6))
    cfg_mtime = [config_path().stat().st_mtime if config_path().exists() else 0.0]

    def poll() -> None:
        nonlocal offset
        pid = running()
        status.configure(text=("● Vesper is running" if pid else "○ Vesper is not running (start her to send)"),
                         fg=CYAN if pid else AMBER)
        try:
            size = log_path.stat().st_size if log_path.exists() else 0
            if size < offset:
                offset = 0
            if size > offset:
                with log_path.open("rb") as f:
                    f.seek(offset)
                    data = f.read()
                end = data.rfind(b"\n") + 1
                offset += end
                for e in _parse(data[:end]):
                    if _shown(e, False):
                        add(e)
            # settings changed elsewhere (typed /volume in game, her voice_settings): follow unless being dragged
            m = config_path().stat().st_mtime if config_path().exists() else 0.0
            if m != cfg_mtime[0] and not pending and time.time() - dragging[0] > 1.0:
                cfg_mtime[0] = m
                c = Config.load()
                syncing[0] = True
                try:
                    vol.set(round(c.voice_volume * 100))
                    spd.set(rate_pct(c.voice_rate))
                    hud.set(c.hud_linger_s)
                    muted.set(c.voice_muted)
                    vesper_on.set(not c.paused)
                    for r in refresh:
                        r()
                    root.update_idletasks()
                finally:
                    syncing[0] = False
        except OSError:
            pass
        root.after(400, poll)

    poll()
    root.protocol("WM_DELETE_WINDOW", lambda: (flush(), root.destroy()))
    if smoke is not None:
        entry.insert(0, smoke.get("type", ""))
        submit()
        vol.set(smoke.get("volume", 100))
        save_soon("voice_volume", vol.get() / 100)
        flush()
        root.update()
        smoke["status"] = status.cget("text")
        smoke["conversation"] = txt.get("1.0", "end").strip()
        root.destroy()
        return
    root.mainloop()
