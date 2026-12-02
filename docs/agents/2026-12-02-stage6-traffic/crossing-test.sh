#!/bin/bash
S="sudo -S -p '' "
API=5231
OUT=/tmp/cross6
mkdir -p "$OUT"
TS=$(date -u '+%Y-%m-%dT%H:%M:%SZ')

echo "=== 1. включаем 98002 в wa57 ==="
mosquitto_pub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 -t "APR/v2/Tuskrobots/98002/instantActions" -m \
"{\"headerId\":81,\"timestamp\":\"$TS\",\"version\":\"2.1\",\"manufacturer\":\"Tuskrobots\",\"serialNumber\":\"98002\",\"actions\":[{\"actionType\":\"initPosition\",\"actionId\":\"p6-$RANDOM\",\"blockingType\":\"HARD\",\"actionParameters\":[{\"key\":\"x\",\"value\":11.39},{\"key\":\"y\",\"value\":24.42},{\"key\":\"theta\",\"value\":0.0},{\"key\":\"mapId\",\"value\":\"801\"}]}]}"
sleep 8
cat > /tmp/c1.sql <<'SQL'
\pset pager off
update "Agvs" set "ConnectionState"='ONLINE', "LastNodeId"='wa57',
  "PositionX"=11.39, "PositionY"=24.42, "CurrentOrderId"=null, "Driving"=false, "Velocity"=0,
  "UpdatedDate"=now() where "SerialNumber"='98002';
select "SerialNumber","ConnectionState","LastNodeId" from "Agvs" order by 1;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/c1.sql 2>/dev/null | grep -v 'Pager usage'

publish_task() {
  local name="$1" a1="$2" a2="$3" prio="$4" high="$5"
  python3 - "$OUT/$name.json" "$a1" "$a2" "$prio" "$high" <<'PY'
import json, sys, uuid, datetime
path, a1, a2, prio, high = sys.argv[1], sys.argv[2], sys.argv[3], int(sys.argv[4]), sys.argv[5].lower() == 'true'
now = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
payload = {"taskId": str(uuid.uuid4()), "name": "cross6", "isTemplate": False,
 "storeWmsId": "map 31.08.26", "areaWmsId": "801", "priority": prio,
 "isHighestPriority": high, "status": "Created",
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

echo "=== 2. две встречные задачи ==="
S0=$(date '+%Y-%m-%d %H:%M:%S')
publish_task tA wo-3-1 wo-2-7 0 false
publish_task tB wo-3-19 wo-1-6 0 false

echo "=== 3. наблюдение ==="
prev=""
stuck=0
for i in $(seq 1 24); do
  sleep 15
  now=$(cat > /tmp/c2.sql <<'SQL'
\pset pager off
select string_agg("SerialNumber" || ':' || coalesce("LastNodeId",'-') || ':' || "Driving"::text, ' ' order by "SerialNumber")
from "Agvs";
select count(*) from "vrt_RobotOrder" where "Status" in ('Sent','Accepted','Executing');
SQL
echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/c2.sql 2>/dev/null | grep -v 'Pager usage' | tr '\n' ' ')
  echo "  $((i*15)) с: $now"
  if [ "$now" = "$prev" ]; then stuck=$((stuck+1)); else stuck=0; fi
  prev="$now"
  if [ "$stuck" -ge 3 ]; then echo "  ВНИМАНИЕ: состояние не меняется три замера"; fi
  done_count=$(cat > /tmp/c3.sql <<'SQL'
\pset pager off
select count(*) from "vrt_RobotOrder" where "OrderId" like 'TSK:%' and "Status" in ('Completed','Failed','Cancelled') and "CreatedAt" > now() - interval '20 minutes';
SQL
echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/c3.sql 2>/dev/null | grep -v 'Pager usage' | tr -d ' \n')
  [ "$done_count" -ge 2 ] && { echo "  обе задачи завершены"; break; }
done

echo "=== 4. итог по задачам ==="
cat > /tmp/c4.sql <<'SQL'
\pset pager off
select "OrderId","Status","AgvSerialNumber","TargetNodeId","FailureReason","CompletedAt"
from "vrt_RobotOrder" where "CreatedAt" > now() - interval '20 minutes' and "OrderId" like 'TSK:%'
order by "CreatedAt";
select "SerialNumber","LastNodeId","CurrentOrderId","Driving" from "Agvs" order by 1;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/c4.sql 2>/dev/null | grep -v 'Pager usage'

echo "=== 5. журнал: очередь направлений и блокировки ==="
echo valex024771 | $S journalctl -u vrp-workers --since "$S0" -o cat --no-pager 2>/dev/null \
  | grep -aiE 'очередь направлен|direction-queue|Позиция|CAPACITY|ожидание|блокир' | grep -avE 'SELECT |INSERT |UPDATE ' | tail -14
