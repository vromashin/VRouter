import json
import sys

path = sys.argv[1]
try:
    with open(path, encoding="utf-8-sig") as handle:
        cfg = json.load(handle)
except Exception as error:
    print("ошибка чтения:", error)
    raise SystemExit

for key, value in (cfg.get("ConnectionStrings") or {}).items():
    first = str(value).split(";")[0]
    print("  ", key, "=", first)

legacy = cfg.get("Legacy") or {}
if legacy:
    print("   Legacy:", json.dumps(legacy, ensure_ascii=False))

agv = cfg.get("AgvMonitoring") or {}
if agv:
    print("   AgvMonitoring:", json.dumps(agv, ensure_ascii=False))
