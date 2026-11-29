#!/bin/bash
S="sudo -S -p '' "
echo "=== лаг группы задач ==="
echo valex024771 | $S rpk group describe vrp-fleet 2>/dev/null | grep -E 'TOTAL-LAG|simple-tasks'
echo "=== конец топика ==="
echo valex024771 | $S rpk topic describe simple-tasks -p 2>/dev/null | grep -A2 'PARTITION' | head -6
echo "=== пробная задача: проверим, читает ли воркер сейчас ==="
python3 - <<'PY' > /tmp/probe.json
import json, uuid, datetime
now = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
print(json.dumps({"taskId": str(uuid.uuid4()), "name": "probe", "isTemplate": False,
 "storeWmsId": "map 31.08.26", "areaWmsId": "801", "priority": 0,
 "isHighestPriority": False, "status": "Created",
 "actions": [
  {"id":0,"actionOrder":1,"location":"wo-2-3","actionType":0,
   "taskId":"00000000-0000-0000-0000-000000000000","createdAt":now,"status":"Pending"},
  {"id":0,"actionOrder":2,"location":"wo-1-6","actionType":1,
   "taskId":"00000000-0000-0000-0000-000000000000","createdAt":now,"status":"Pending"}],
 "createdAt": now, "processedAt": None, "startedAt": None, "finishedAt": None, "agvId": None}))
PY
echo valex024771 | $S bash -c 'rpk topic produce simple-tasks < /tmp/probe.json' | tail -1
sleep 12
echo "=== появилась ли задача в журнале ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-40 s" -o cat --no-pager 2>/dev/null \
  | grep -aE 'probe|в очереди WMS|выдана' | grep -av SELECT | tail -5
echo "=== очередь ==="
curl -s -m 5 http://127.0.0.1:5231/api/tasks/queue | head -c 250; echo
