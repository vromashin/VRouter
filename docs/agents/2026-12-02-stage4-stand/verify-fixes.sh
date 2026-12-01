#!/bin/bash
S="sudo -S -p '' "
OUT=/tmp/s4run2
mkdir -p "$OUT"
API=5231

count_parking() {
  cat > /tmp/d1.sql <<'SQL'
\pset pager off
select count(*) from "vrt_RobotOrder"
where "OrderId" like 'ORD\_%' and "TargetNodeId" = 'pa1'
  and "CreatedAt" > now() - interval '3 minutes';
SQL
  echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/d1.sql 2>/dev/null | grep -v 'Pager usage' | tr -d ' \n'
}

echo "=== 1. роботы до прогона ==="
cat > /tmp/d0.sql <<'SQL'
\pset pager off
select "SerialNumber","ConnectionState","LastNodeId","CurrentOrderId","Driving","PositionX","PositionY" from "Agvs" order by 1;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/d0.sql 2>/dev/null | grep -v 'Pager usage'

echo "=== 2. цикл парковки: 60 секунд простоя, новых заказов быть не должно ==="
before=$(count_parking)
sleep 60
after=$(count_parking)
echo "  заказов pa1 за 3 минуты: было $before, стало $after"
if [ "$before" = "$after" ]; then echo "  цикла нет"; else echo "  ВНИМАНИЕ: цикл продолжается"; fi

echo "=== 3. слушаем order 98001 и публикуем задачу ==="
timeout 400 mosquitto_sub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 \
  -t 'APR/v2/Tuskrobots/98001/order' 2>/dev/null > "$OUT/orders.log" &
SUB=$!
sleep 2

python3 - "$OUT/task.json" <<'PY'
import json, sys, uuid, datetime
now = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
payload = {"taskId": str(uuid.uuid4()), "name": "stage4-fix", "isTemplate": False,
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
echo valex024771 | $S timeout 20 bash -c 'rpk topic produce simple-tasks < /tmp/s4run2/task.json' | tail -1

for i in $(seq 1 24); do
  sleep 15
  status=$(cat > /tmp/d2.sql <<'SQL'
\pset pager off
select "Status" from "vrt_RobotOrder" where "OrderId" like 'TSK:%' order by "CreatedAt" desc limit 1;
SQL
echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/d2.sql 2>/dev/null | grep -v 'Pager usage' | tr -d ' \n')
  echo "  $((i*15)) с: задача $status"
  case "$status" in Completed|Failed|Cancelled) break ;; esac
done
kill $SUB 2>/dev/null
wait $SUB 2>/dev/null

echo "=== 4. сообщения order ==="
grep -o '"orderUpdateId":[0-9]*' "$OUT/orders.log" 2>/dev/null | sort | uniq -c

echo "=== 5. участки задачи ==="
cat > /tmp/d3.sql <<'SQL'
\pset pager off
select "OrderId","Sequence","FirstNodeSequenceId","LastNodeSequenceId","Status","IdempotencyKey"
from "vrt_RouteSegment" where "OrderId" like 'TSK:%' order by "Sequence";
select "OrderId","Status","OrderUpdateId","CreatedAt","CompletedAt" from "vrt_RobotOrder"
where "OrderId" like 'TSK:%' order by "CreatedAt" desc limit 1;
select count(*) as active_res from "vrt_Reservation" where "Status" in (1,2);
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/d3.sql 2>/dev/null | grep -v 'Pager usage'

echo "=== 6. заказы pa1 после прогона ==="
count_parking

echo "=== 7. журнал по допуску и участкам ==="
echo valex024771 | $S journalctl -u vrp-workers --since "$S0" -o cat --no-pager 2>/dev/null \
  | grep -aiE 'допуск|COMPLETED|участ|закрыто участков' | grep -avE 'SELECT |INSERT |UPDATE ' | tail -10
