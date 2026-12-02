#!/bin/bash
S="sudo -S -p '' "
API=5231
OUT=/tmp/cross6f
mkdir -p "$OUT"
TS=$(date -u '+%Y-%m-%dT%H:%M:%SZ')

echo "=== 1. 98002 в wa57 и ONLINE ==="
mosquitto_pub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 -t "APR/v2/Tuskrobots/98002/instantActions" -m \
"{\"headerId\":91,\"timestamp\":\"$TS\",\"version\":\"2.1\",\"manufacturer\":\"Tuskrobots\",\"serialNumber\":\"98002\",\"actions\":[{\"actionType\":\"initPosition\",\"actionId\":\"p9-$RANDOM\",\"blockingType\":\"HARD\",\"actionParameters\":[{\"key\":\"x\",\"value\":11.39},{\"key\":\"y\",\"value\":24.42},{\"key\":\"theta\",\"value\":0.0},{\"key\":\"mapId\",\"value\":\"801\"}]}]}"
sleep 8
cat > /tmp/f1.sql <<'SQL'
\pset pager off
update "Agvs" set "ConnectionState"='ONLINE', "LastNodeId"='wa57',
  "PositionX"=11.39, "PositionY"=24.42, "CurrentOrderId"=null, "Driving"=false, "Velocity"=0,
  "UpdatedDate"=now() where "SerialNumber"='98002';
select "SerialNumber","ConnectionState","LastNodeId" from "Agvs" order by 1;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/f1.sql 2>/dev/null | grep -v 'Pager usage'

task() {
  local name="$1" a1="$2" a2="$3"
  python3 - "$OUT/$name.json" "$a1" "$a2" <<'PY'
import json, sys, uuid, datetime
path, a1, a2 = sys.argv[1], sys.argv[2], sys.argv[3]
now = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
payload = {"taskId": str(uuid.uuid4()), "name": "cross6f", "isTemplate": False,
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

echo "=== 2. две встречные задачи ==="
TA=$(task tA wo-3-1 wo-2-7 | head -1)
TB=$(task tB wo-3-19 wo-1-6 | head -1)
echo "  задачи: $TA / $TB"

echo "=== 3. наблюдение ==="
prev=""; stuck=0
for i in $(seq 1 30); do
  sleep 15
  now=$(cat > /tmp/f2.sql <<SQL
\pset pager off
select string_agg("SerialNumber" || ':' || coalesce("LastNodeId",'-') || ':' || "Driving"::text, ' ' order by "SerialNumber") from "Agvs";
select string_agg("Status", ',') from "vrt_RobotOrder" where "TaskId" in ('$TA','$TB');
select 'ов:' || count(*) filter (where res."Kind" <> 1) || ' ул:' || count(*) filter (where res."Kind" = 1)
from "vrt_Reservation" res where res."Status" in (1,2);
SQL
echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/f2.sql 2>/dev/null | grep -v 'Pager usage' | tr '\n' ' ')
  echo "  $((i*15)) с: $now"
  if [ "$now" = "$prev" ]; then stuck=$((stuck+1)); else stuck=0; fi
  prev="$now"
  if [ "$stuck" -ge 4 ]; then echo "  СТОП: состояние не меняется минуту"; fi
  done_count=$(cat > /tmp/f3.sql <<SQL
\pset pager off
select count(*) from "vrt_RobotOrder" where "TaskId" in ('$TA','$TB') and "Status" in ('Completed','Failed','Cancelled');
SQL
echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/f3.sql 2>/dev/null | grep -v 'Pager usage' | tr -d ' \n')
  [ "$done_count" = "2" ] && { echo "  обе задачи завершены"; break; }
done

echo "=== 4. итог ==="
cat > /tmp/f4.sql <<SQL
\pset pager off
select "OrderId","Status","AgvSerialNumber","TargetNodeId","FailureReason","CompletedAt"
from "vrt_RobotOrder" where "TaskId" in ('$TA','$TB') order by "CreatedAt";
select case when e."TrafficResourceId" is not null then 'edge' else 'node' end as kind_of_resource,
       res."Status", res."Kind", res."Direction", count(*)
from "vrt_Reservation" res
left join "vrt_TrafficResourceEdge" e on e."TrafficResourceId" = res."ResourceId"
where res."CreatedAt" > now() - interval '30 minutes'
group by 1,2,3,4 order by 1,2;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/f4.sql 2>/dev/null | grep -v 'Pager usage'

echo "=== 5. журнал: окна, блокировки, очередь ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-25 min" -o cat --no-pager 2>/dev/null \
  | grep -aiE 'окна резерва|трафик занят|direction-queue|Позиция' | grep -avE 'SELECT |INSERT |UPDATE ' | tail -14
