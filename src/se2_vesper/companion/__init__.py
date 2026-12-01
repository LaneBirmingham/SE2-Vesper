"""Vesper, the companion: the in-game face of SE2 Vesper.

Hold the push-to-talk key, talk, let go: speech is transcribed on this PC, Vesper (a fast chat model: Claude Code
with the player's Claude login, or any OpenAI-compatible endpoint) answers in character, and anything that takes real work (planning and flying missions, ship edits, digging
through the world) goes to a background job run by a coding agent with the ``vesper`` CLI. Jobs carry a label and
show on the in-game HUD (Vesper Link's ``hud.set``) until they finish; Vesper then tells you how they went.

``vesper companion run`` starts it. Modules: ``config`` (settings), ``keys`` (push-to-talk), ``voice`` (microphone,
speech to text, text to speech), ``brain`` (the persona, its tools and the
OpenAI-compatible backend), ``claude_brain`` (the Claude Code backend and its MCP tool server), ``jobs`` (background agent jobs), ``hud``
(what the game draws), ``app`` (wiring).
"""
