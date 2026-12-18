#!/usr/bin/env python3
"""Offline Codex JSONL fixture. Never read credentials or run tools."""
import json
import os
import sys
import time

args = sys.argv[1:]
if args == ["--version"]:
    print("codex-cli 1.1.12-fake")
    sys.exit()
if args == ["login", "status"]:
    print("Logged in using ChatGPT", file=sys.stderr)
    sys.exit()
if args == ["debug", "models"]:
    print(json.dumps({"models": [{"slug":"visible","visibility":"list"},{"slug":"private","visibility":"hide"}]}))
    sys.exit()
assert args[0] == "exec" and args[-1] == "-"
assert "--json" in args and "--ephemeral" in args and "--ignore-user-config" in args
assert args[args.index("--sandbox")+1] == "read-only"
prompt = sys.stdin.buffer.read().decode("utf-8")
current = prompt.split("</earlier_turns>")[-1]
history = "<earlier_turns>" in prompt
model = args[args.index("--model")+1] if "--model" in args else "default"
effort = args[args.index("-c")+1].split("=")[-1].strip('"') if "-c" in args else ""
shot = "--image" in args and os.path.isfile(args[args.index("--image")+1])
def emit(**obj):
    print(json.dumps(obj), flush=True)
emit(type="thread.started",thread_id="conv-codex-1001")
if "SLOW" in current:
    time.sleep(5)
if "ERROR_EVENT" in current:
    emit(type="turn.failed",error={"message":"Mock backend quota exceeded"})
    sys.exit(1)
if "CRASH" in current:
    print("fatal mock codex crash", file=sys.stderr)
    sys.exit(42)
if "RETRY_EFFORT" in current and effort:
    emit(type="turn.failed",error={"message":"reasoning effort is not supported"})
    sys.exit(1)
answer = 'say "ok"\ndone\n'
if "FREEFALL_OK" in current and not shot:
    answer = 'say "FREEFALL_OK"\ndone'
elif "ECHO_META" in current or "RETRY_EFFORT" in current:
    conv = "history" if history else "none"
    system = "You are Freefall" in prompt
    answer = f'say "conv={conv}|sys={system}|model={model}|effort={effort}|shot={shot}"\ndone\n'
elif "AGENT_STEP1" in prompt:
    answer = 'say "Clicked it"\ndone\n' if history else "click #1\nlook\n"
emit(type="item.completed",item={"type":"agent_message","phase":"final_answer","text":answer})
emit(type="turn.completed",usage={"input_tokens":20,"output_tokens":5})
