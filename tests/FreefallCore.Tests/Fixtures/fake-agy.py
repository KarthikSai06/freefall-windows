#!/usr/bin/env python3
"""Deterministic agy CLI for login, model discovery, stream and cancellation tests."""
import base64
import json
import os
import sys
import time

args = sys.argv[1:]
for key in ("AGY_API_KEY", "GOOGLE_API_KEY", "GEMINI_API_KEY", "GROQ_API_KEY",
            "OPENAI_API_KEY", "FREEFALL_GROQ_API_KEY", "ANTIGRAVITY_API_KEY"):
    assert key not in os.environ
if args == ["--version"]:
    print("1.6.0-fake")
elif args == ["login", "--status"]:
    if os.environ.get("FAKE_AGY_SIGNED_OUT"):
        sys.exit(1)
    print("Signed in as secret@example.invalid")
elif args == ["models"]:
    print("Fetching available models...")
    print("test-low\tTest (Low)")
    print("test-high\tTest (High)")
else:
    assert "acp" in args and "--stdio" in args and "--sandbox" in args
    assert "--dangerously-skip-permissions" not in args and "--include-default-customizations=false" in args
    deny = json.loads(args[args.index("--settings") + 1])["permissions"]["deny"]
    assert "mcp(*)" in deny and "command(*)" in deny
    model = "default"
    sid = str(os.getpid())
    n = 0

    def emit(**data):
        print(json.dumps({"jsonrpc": "2.0", **data}), flush=True)

    def chunk(text, kind="agent_message_chunk", session=sid):
        emit(method="session/update", params={"sessionId": session, "update": {
            "sessionUpdate": kind, "content": {"type": "text", "text": text}}})

    for line in sys.stdin:
        msg = json.loads(line)
        assert msg["jsonrpc"] == "2.0"
        if msg["id"] == "request":
            assert msg["result"]["outcome"]["outcome"] == "cancelled"
            continue
        method = msg["method"]
        params = msg["params"]
        result = {}
        if method == "initialize":
            assert params["clientCapabilities"] == {}
            result = {"protocolVersion": 1, "agentCapabilities": {"promptCapabilities": {
                "image": not os.environ.get("FAKE_AGY_NO_IMAGE")}}}
        elif method == "session/new":
            assert not params["mcpServers"] and os.path.samefile(params["cwd"], os.getcwd())
            result = {"sessionId": sid, "modes": {"currentModeId": "default"}}
        elif method == "session/set_model":
            assert params["sessionId"] == sid
            model = params["modelId"]
        elif method == "session/prompt":
            assert params["sessionId"] == sid
            n += 1
            parts = params["prompt"]
            assert parts[0]["type"] == "text"
            text = parts[0]["text"]
            if text.rstrip().endswith("IMAGE_TEST</user>"):
                assert len(parts) == 2 and parts[1]["type"] == "image"
                assert parts[1]["mimeType"] == "image/jpeg"
                assert base64.b64decode(parts[1]["data"], validate=True) == bytes([1, 2, 3])
            else:
                assert len(parts) == 1
            chunk("click #42\n", "agent_thought_chunk")
            chunk("click #43\n", session="another-session")
            emit(id=900, result={"stopReason": "end_turn"})
            if "STALL_TEST" in text:
                with open("waiting", "w") as ready:
                    ready.write("ready")
                time.sleep(30)
            if "FAIL_TEST" in text:
                chunk("click #44")
                emit(id=msg["id"], result={"stopReason": "cancelled"})
                continue
            if "PERMISSION_TEST" in text:
                chunk("click #45")
                emit(id="request", method="session/request_permission", params={"sessionId": sid})
                continue
            if "TOOL_TEST" in text:
                chunk("click #46", "tool_call")
                continue
            if "ERROR_TEST" in text:
                chunk("click #47")
                emit(id=msg["id"], error={"code": -32603, "message": "Example provider error."})
                continue
            message = "FREEFALL_OK" if "Connection check." in text else f"{model}-{n}"
            chunk('say "')
            chunk(message + '"\ndone\n')
            result = {"stopReason": "end_turn", "usage": {"inputTokens": 15, "outputTokens": 4}}
        else:
            raise ValueError(method)
        emit(id=msg["id"], result=result)
