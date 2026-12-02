#!/bin/bash
S="sudo -S -p '' "
OUT=/tmp/s4run
mkdir -p "$OUT"
API=5231

echo "=== до прогона ==="
cat > /tmp/r1.sql <<'SQL'
\pset pager off
select "SerialNumber","ConnectionState","LastNodeId","CurrentOrderId","Driving" from "Agvs" order by 1;
select count(*) as segments from "vrt_RouteSegment";
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/r1.sql 2>/dev/null | grep -v 'Pager usage'

echo "=== слушаем order-топик 98001 ==="
timeout 420 mosquitto_sub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 \
  -t 'APR/v2/Tuskrobots/98001/order' 2>/dev/null > "$OUT/orders.log" &
SUB=$!
sleep 2

echo "=== публикуем задачу ==="
python3 - "$OUT/task.json" <<'PY'
import json, sys, uuid, datetime
now = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
payload = {"taskId": str(uuid.uuid4()), "name": "stage4-single", "isTemplate": False,
 "storeWmsId": "map 31.08.26", "areaWmsId": "801", "priority": 0,
 "isHighestPriority": False, "status": "Created",
 "actions": [
  {"id":0,"actionOrder":1,"location":"wo-3-1","actionType":0,
   "taskId":"00000000-0000-0000-0000-000000000000","createdAt":now,"status":"Pending"},
  {"id":0,"actionOrder":2,"location":"wo-2-7","actionType":1,
   "taskId":"00000000-0000-0000-0000-000000000000","createdAt":now,"status":"Pending"}],
 "createdAt": now, "processedAt": None, "startedAt": None, "finishedAt": None, "agvId": None}
open(sys.argv[1],'w',encoding='utf-8').write(json.dumps(payload, ensure_ascii=False) + "\n")
PY
S0=$(date '+%Y-%m-%d %H:%M:%S')
echo valex024771 | $S timeout 20 bash -c 'rpk topic produce simple-tasks < /tmp/s4run/task.json' | tail -1

for i in $(seq 1 20); do
  sleep 15
  echo "--- $((i*15)) с ($(date +%T))"
  cat > /tmp/r2.sql <<'SQL'
\pset pager off
select "SerialNumber","LastNodeId","CurrentOrderId","Driving" from "Agvs" where "SerialNumber"='98001';
select "Status",count(*) from "vrt_RouteSegment" group by 1 order by 1;
select "OrderId","Status","OrderUpdateId" from "vrt_RobotOrder" order by "CreatedAt" desc limit 1;
SQL
  echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/r2.sql 2>/dev/null | grep -v 'Pager usage'
  busy=$(curl -s -m 5 "http://127.0.0.1:$API/api/tasks/queue" | python3 -c "
import json,sys
try: d=json.load(sys.stdin)
except Exception: print(-1); raise SystemExit
print(d.get('count',0)+len(d.get('robots') or []))")
  [ "$busy" = "0" ] && [ "$i" -ge 4 ] && break
done

kill $SUB 2>/dev/null
wait $SUB 2>/dev/null

echo "=== сообщения в топик order ==="
grep -c 'orderUpdateId' "$OUT/orders.log" 2>/dev/null || echo 0
echo "--- номера orderUpdateId ---"
grep -o '"orderUpdateId":[0-9]*' "$OUT/orders.log" 2>/dev/null | sort | uniq -c

echo "=== участки ==="
cat > /tmp/r3.sql <<'SQL'
\pset pager off
select "OrderId","Sequence","FirstNodeSequenceId","LastNodeSequenceId","Status","IdempotencyKey"
from "vrt_RouteSegment" order by "OrderId","Sequence";
select "OrderId","Status","OrderUpdateId","CreatedAt","CompletedAt" from "vrt_RobotOrder"
where "CreatedAt" > now() - interval '15 minutes' order by "CreatedAt";
select count(*) as active_res from "vrt_Reservation" where "Status" in (1,2);
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/r3.sql 2>/dev/null | grep -v 'Pager usage'

echo "=== журнал ==="
echo valex024771 | $S journalctl -u vrp-workers --since "$S0" -o cat --no-pager 2>/dev/null \
  | grep -aiE 'участ|segment|продлен|CAPACITY|обход|ожидан' | grep -avE 'SELECT |INSERT |UPDATE ' | tail -12
