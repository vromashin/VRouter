#!/bin/bash
# Сравнение тел VDA-заказов: принятая задача WMS против отклонённого автопереезда.
# Ничего в коде не меняем, только снимаем то, что уходит роботу.
S="sudo -S -p '' "
API=5231
OUT=/tmp/cmp
mkdir -p "$OUT"
: > "$OUT/timeline.txt"

log() { echo "$(date '+%H:%M:%S') $*" | tee -a "$OUT/timeline.txt"; }

queue_busy() {
  curl -s -m 5 "http://127.0.0.1:$API/api/tasks/queue" 2>/dev/null | python3 -c "
import json, sys
try: d = json.load(sys.stdin)
except Exception: print(1); raise SystemExit
print(d.get('count', 0) + len(d.get('robots') or []))"
}

log "старт, очередь: $(queue_busy)"
cat > "$OUT/robot_before.sql" <<'SQL'
\pset tuples_only on
\pset pager off
select "BatteryCharge" || ' | ' || "LastNodeId" from "Agvs" where "SerialNumber"='98001';
SQL
log "робот до: $(echo valex024771 | $S -u postgres psql -d rms -f "$OUT/robot_before.sql" 2>/dev/null | tr -d '\n')"

START=$(date '+%Y-%m-%d %H:%M:%S')

# 1. Захват обоих топиков
pkill -f 'mosquitto_sub.*98001' 2>/dev/null
nohup timeout 480 mosquitto_sub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 \
  -t 'APR/v2/Tuskrobots/98001/order' -t 'APR/v2/Tuskrobots/98001/state' -v \
  > "$OUT/mqtt.log" 2>&1 &
sleep 3
log "захват запущен"

# 2. Задача WMS: pick wo-3-1, drop wo-2-7
python3 - "$OUT/wms.json" <<'PY'
import json, sys, uuid, datetime
now = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
payload = {"taskId": str(uuid.uuid4()), "name": "cmp-wms", "isTemplate": False,
 "storeWmsId": "map 31.08.26", "areaWmsId": "801", "priority": 0,
 "isHighestPriority": False, "status": "Created",
 "actions": [
  {"id":0,"actionOrder":1,"location":"wo-3-1","actionType":0,
   "taskId":"00000000-0000-0000-0000-000000000000","createdAt":now,"status":"Pending"},
  {"id":0,"actionOrder":2,"location":"wo-2-7","actionType":1,
   "taskId":"00000000-0000-0000-0000-000000000000","createdAt":now,"status":"Pending"}],
 "createdAt": now, "processedAt": None, "startedAt": None, "finishedAt": None, "agvId": None}
open(sys.argv[1],'w',encoding='utf-8').write(json.dumps(payload, ensure_ascii=False) + "\n")
print(payload["taskId"])
PY
log "публикую задачу WMS"
echo valex024771 | $S bash -c "rpk topic produce simple-tasks < $OUT/wms.json" | tail -1 | tee -a "$OUT/timeline.txt"

# ждём появления заказа задачи и завершения
for i in $(seq 1 40); do
  busy=$(queue_busy)
  [ "$busy" = "0" ] && break
  sleep 10
done
log "после задачи, очередь: $(queue_busy)"

# 3. Переезд в парковку
log "запрашиваю парковку"
curl -s -m 20 -X POST "http://127.0.0.1:$API/api/Order/move-to-parking/98001" \
  -H 'Content-Type: application/json' -d '{}' | tee -a "$OUT/timeline.txt"
echo | tee -a "$OUT/timeline.txt"

sleep 100
log "через 100 с после запроса парковки, очередь: $(queue_busy)"

# 4. Останавливаем захват
pkill -f 'mosquitto_sub.*98001' 2>/dev/null
sleep 1
log "захват остановлен"

# 5. Статусы заказов за окно
cat > "$OUT/orders.sql" <<SQL
\pset pager off
select "OrderId","Status","TargetNodeId","FailureReason","CreatedAt","CompletedAt"
from "vrt_RobotOrder" where "CreatedAt" > '$START' order by "CreatedAt";
SQL
echo valex024771 | $S -u postgres psql -d rms -f "$OUT/orders.sql" > "$OUT/orders.txt" 2>&1

# 6. Журнал воркера за окно
echo valex024771 | $S journalctl -u vrp-workers --since "$START" -o short-iso --no-pager 2>/dev/null \
  | grep -avE 'SELECT |UPDATE |INSERT |FROM |WHERE |LIMIT |VALUES \(' > "$OUT/worker.log"

echo valex024771 | $S -u postgres psql -d rms -f "$OUT/robot_before.sql" > "$OUT/robot.txt" 2>/dev/null

tar -czf /tmp/cmp.tgz -C "$OUT" .
log "готово"
