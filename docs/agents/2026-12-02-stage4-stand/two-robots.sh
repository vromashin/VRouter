#!/bin/bash
S="sudo -S -p '' "
API=5231
TS=$(date -u '+%Y-%m-%dT%H:%M:%SZ')
OUT=/tmp/two4
mkdir -p "$OUT"

initpos() {
  local serial="$1" x="$2" y="$3"
  mosquitto_pub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 \
    -t "APR/v2/Tuskrobots/$serial/instantActions" -m \
    "{\"headerId\":71,\"timestamp\":\"$TS\",\"version\":\"2.1\",\"manufacturer\":\"Tuskrobots\",\"serialNumber\":\"$serial\",\"actions\":[{\"actionType\":\"initPosition\",\"actionId\":\"p3-$serial-$RANDOM\",\"blockingType\":\"HARD\",\"actionParameters\":[{\"key\":\"x\",\"value\":$x},{\"key\":\"y\",\"value\":$y},{\"key\":\"theta\",\"value\":0.0},{\"key\":\"mapId\",\"value\":\"801\"}]}]}"
  echo "initPosition -> $serial ($x, $y)"
}

pose() {
  local serial="$1"
  timeout 20 mosquitto_sub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 \
    -t "APR/v2/Tuskrobots/$serial/state" -C 1 2>/dev/null > /tmp/pos-$serial.json
  python3 - "$serial" <<'PY'
import json, sys
serial = sys.argv[1]
try:
    d = json.load(open('/tmp/pos-%s.json' % serial))
except Exception:
    print('  %s: state не пришёл' % serial); raise SystemExit
p = d.get('agvPosition') or {}
print('  %s: pos=%.2f,%.2f node=%s driving=%s order=%s' % (
    serial, p.get('x',0), p.get('y',0), d.get('lastNodeId'), d.get('driving'), d.get('orderId')))
PY
}

echo "=== 1. ставим 98002 в wa57 и включаем ONLINE ==="
initpos 98002 11.39 24.42
sleep 10
pose 98002
cat > /tmp/t1.sql <<'SQL'
\pset pager off
update "Agvs" set "ConnectionState"='ONLINE', "LastNodeId"='wa57',
  "PositionX"=11.39, "PositionY"=24.42, "CurrentOrderId"=null, "Driving"=false, "Velocity"=0,
  "UpdatedDate"=now() where "SerialNumber"='98002';
select "SerialNumber","ConnectionState","LastNodeId","CurrentOrderId","Driving" from "Agvs" order by 1;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/t1.sql 2>/dev/null | grep -v 'Pager usage'

echo "=== 2. слушаем order обоих роботов ==="
(timeout 500 mosquitto_sub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 -t 'APR/v2/Tuskrobots/98001/order' 2>/dev/null > "$OUT/ord-98001.log") &
(timeout 500 mosquitto_sub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 -t 'APR/v2/Tuskrobots/98002/order' 2>/dev/null > "$OUT/ord-98002.log") &
sleep 2

task() {
  local name="$1" a1="$2" a2="$3"
  python3 - "$OUT/$name.json" "$a1" "$a2" <<'PY'
import json, sys, uuid, datetime
path, a1, a2 = sys.argv[1], sys.argv[2], sys.argv[3]
now = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
payload = {"taskId": str(uuid.uuid4()), "name": "two4", "isTemplate": False,
 "storeWmsId": "map 31.08.26", "areaWmsId": "801", "priority": 0,
 "isHighestPriority": False, "status": "Created",
 "actions": [
  {"id":0,"actionOrder":1,"location":a1,"actionType":0,
   "taskId":"00000000-0000-0000-0000-000000000000","createdAt":now,"status":"Pending"},
  {"id":0,"actionOrder":2,"location":a2,"actionType":1,
   "taskId":"00000000-0000-0000-0000-000000000000","createdAt":now,"status":"Pending"}],
 "createdAt": now, "processedAt": None, "startedAt": None, "finishedAt": None, "agvId": None}
open(path,'w',encoding='utf-8').write(json.dumps(payload, ensure_ascii=False) + "\n")
PY
  echo valex024771 | $S timeout 20 bash -c "rpk topic produce simple-tasks < $OUT/$name.json" | tail -1
}

echo "=== 3. две задачи ==="
S0=$(date '+%Y-%m-%d %H:%M:%S')
task tA wo-3-1 wo-2-7
task tB wo-3-19 wo-1-6

echo "=== 4. наблюдение ==="
for i in $(seq 1 24); do
  sleep 15
  echo "--- $((i*15)) с ($(date +%T))"
  cat > /tmp/t2.sql <<'SQL'
\pset pager off
select "SerialNumber","LastNodeId","CurrentOrderId","Driving" from "Agvs" order by 1;
select "RobotId","Status",count(*) from "vrt_Reservation" where "Status" in (1,2) group by 1,2 order by 1;
SQL
  echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/t2.sql 2>/dev/null | grep -v 'Pager usage'
  done_count=$(cat > /tmp/t3.sql <<'SQL'
\pset pager off
select count(*) from "vrt_RobotOrder" where "OrderId" like 'TSK:%' and "Status" in ('Completed','Failed','Cancelled') and "CreatedAt" > now() - interval '20 minutes';
SQL
echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/t3.sql 2>/dev/null | grep -v 'Pager usage' | tr -d ' \n')
  echo "  завершённых задач: $done_count"
  [ "$done_count" -ge 2 ] && break
done

echo "=== 5. сообщения order ==="
for serial in 98001 98002; do
  echo "--- $serial"
  grep -o '"orderUpdateId":[0-9]*' "$OUT/ord-$serial.log" 2>/dev/null | sort | uniq -c
done

echo "=== 6. заказы и участки ==="
cat > /tmp/t4.sql <<'SQL'
\pset pager off
select "OrderId","Status","AgvSerialNumber","TargetNodeId","OrderUpdateId","FailureReason"
from "vrt_RobotOrder" where "CreatedAt" > now() - interval '20 minutes' order by "CreatedAt";
select "OrderId","Sequence","FirstNodeSequenceId","LastNodeSequenceId","Status"
from "vrt_RouteSegment" order by "OrderId","Sequence" limit 12;
select count(*) as active_res from "vrt_Reservation" where "Status" in (1,2);
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/t4.sql 2>/dev/null | grep -v 'Pager usage'

echo "=== 7. журнал: ожидания, обходы, блокировки ==="
echo valex024771 | $S journalctl -u vrp-workers --since "$S0" -o cat --no-pager 2>/dev/null \
  | grep -aiE 'ожидан|обход|CAPACITY|блокир|конфликт|допуск|участ' | grep -avE 'SELECT |INSERT |UPDATE ' | tail -16
echo "=== 8. симулятор ==="
echo valex024771 | $S journalctl -u robots.simulator --since "$S0" -o cat --no-pager 2>/dev/null \
  | grep -av AuthenticationRequiredError | tail -8
