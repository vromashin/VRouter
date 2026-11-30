"""Probe ollama LAN models: context length, tools support in template, real tool call."""

import json
import urllib.request

BASE = "http://192.168.31.250:11434"
MODELS = [
    "qwen3.5:4b",
    "qwen2.5:7b",
    "qwen2.5-coder:7b",
    "deepseek-r1:8b",
    "gemma4:12b",
]

TOOL = {
    "type": "function",
    "function": {
        "name": "read_file",
        "description": "Read a file by path",
        "parameters": {
            "type": "object",
            "properties": {"path": {"type": "string", "description": "file path"}},
            "required": ["path"],
        },
    },
}


def post(path, payload, timeout=180):
    data = json.dumps(payload).encode("utf-8")
    request = urllib.request.Request(
        BASE + path,
        data=data,
        headers={"Content-Type": "application/json"},
        method="POST",
    )
    with urllib.request.urlopen(request, timeout=timeout) as response:
        return json.loads(response.read().decode("utf-8"))


for model in MODELS:
    ctx = "n/a"
    template_tools = "n/a"
    try:
        show = post("/api/show", {"model": model}, timeout=30)
        info = show.get("model_info") or {}
        for key, value in info.items():
            if key.endswith("context_length"):
                ctx = value
                break
        template = show.get("template") or ""
        template_tools = (
            "yes" if (".Tools" in template or "tools" in template) else "no"
        )
    except Exception as error:  # noqa: BLE001
        template_tools = "show-error: %s" % error

    verdict = "нет"
    snippet = ""
    try:
        answer = post(
            "/api/chat",
            {
                "model": model,
                "stream": False,
                "messages": [
                    {
                        "role": "user",
                        "content": "Read the file src/program.cs using the tool.",
                    }
                ],
                "tools": [TOOL],
                "options": {"num_ctx": 8192},
            },
        )
        calls = (answer.get("message") or {}).get("tool_calls") or []
        if calls:
            verdict = "ВЫЗОВ: " + calls[0]["function"]["name"]
        text = " ".join(((answer.get("message") or {}).get("content") or "").split())
        snippet = text[:80]
    except Exception as error:  # noqa: BLE001
        verdict = "ошибка: %s" % error

    print(
        "%-18s ctx=%-7s tools-in-template=%-4s вызов=%-22s %s"
        % (model, ctx, template_tools, verdict, snippet)
    )
