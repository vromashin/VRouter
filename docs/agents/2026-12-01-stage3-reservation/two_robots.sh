#!/bin/bash
S="sudo -S -p '' "
OUT=/tmp/two-robots
mkdir -p "$OUT"

task() {
  local name="$1" a1="$2" a2="$3"
  python3 - "$OUT/$name.json" "$a1" "$a2" <<'PY'
import json, sys, uuid, datetime
path, a1, a2 = sys.argv[1], sys.argv[2], sys.argv[3]
now = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
payload = {"taskId": str(uuid.uuid4()), "name": "two", "isTemplate": False,
 "storeWmsId": "map 31.08.26", "areaWmsId": "801", "priority": 0,
 "isHighestPriority": False, "status": "Created",
 "actions": [
  {"id":0,"actionOrder":1,"location":a1,"actionType":0,
   "taskId":"00000000-0000-0000-0000-000000000000","createdAt":now,"status":"Pending"},
  {"id":0,"actionOrder":2,"location":a2,"actionType":1,
   "taskId":"00000000-0000-0000-0000-000000000000","createdAt":now,"status":"Pending"}],
 "createdAt": now, "processedAt": None, "startedAt": None, "finishedAt": None, "agvId": None}
open(path,'w',encoding='utf-8').write(json.dumps(payload, ensure_ascii=False) + "\n")
print(payload["taskId"])
PY
  echo valex024771 | $S timeout 20 bash -c "rpk topic produce simple-tasks < $OUT/$name.json" | tail -1
}

echo "=== публикуем две задачи ==="
task t1 wo-3-1 wo-2-7
task t2 wo-3-19 wo-1-6

for i in $(seq 1 15); do
  sleep 10
  echo "--- $((i*10)) с ($(date +%T))"
  cat > /tmp/tw.sql <<'SQL'
\pset pager off
select "SerialNumber","LastNodeId","CurrentOrderId","Driving" from "Agvs" order by 1;
select "RobotId","Status",count(*) from "vrt_Reservation" where "Status" in (1,2) group by 1,2 order by 1,2;
SQL
  echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/tw.sql 2>/dev/null | grep -v 'Pager usage'
  orders=$(cat > /tmp/tc.sql <<'SQL'
\pset pager off
select count(*) from "vrt_RobotOrder" where "CreatedAt" > now() - interval '10 minutes';
SQL
echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/tc.sql 2>/dev/null | grep -v 'Pager usage' | tr -d ' \n')
  echo "  заказов за 10 минут: $orders"
  busy=$(curl -s -m 5 http://127.0.0.1:5231/api/tasks/queue | python3 -c "
import json,sys
try: d=json.load(sys.stdin)
except Exception: print(-1); raise SystemExit
print(d.get('count',0)+len(d.get('robots') or []))")
  echo "  очередь: $busy"
  [ "$busy" = "0" ] && break
done

echo "=== заказы и резервы по роботам ==="
cat > /tmp/tf.sql <<'SQL'
\pset pager off
select "OrderId","Status","TargetNodeId","CreatedAt","CompletedAt" from "vrt_RobotOrder"
where "CreatedAt" > now() - interval '15 minutes' order by "CreatedAt";
select "RobotId","Status",count(*) from "vrt_Reservation" group by 1,2 order by 1,2;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/tf.sql 2>/dev/null | grep -v 'Pager usage'
echo "=== журнал: выдачи, конфликты ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-15 min" -o cat --no-pager 2>/dev/null \
  | grep -aiE 'выдана роботу|CAPACITY_BLOCKED|резерв|конфликт' | grep -avE 'SELECT |INSERT |UPDATE ' | tail -14
