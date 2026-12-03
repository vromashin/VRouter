#!/bin/bash
# Три робота, три задачи через общий участок карты. Проверяется, что перекресток и коридор
# занимает один робот за раз: пересечений активных резервов по одному ресурсу быть не должно.
S="sudo -S -p '' "
API=5231
OUT=/tmp/cross3
mkdir -p "$OUT"

task() {
  local name="$1" a1="$2" a2="$3"
  python3 - "$OUT/$name.json" "$a1" "$a2" <<'PY'
import json, sys, uuid, datetime
path, a1, a2 = sys.argv[1], sys.argv[2], sys.argv[3]
now = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
payload = {"taskId": str(uuid.uuid4()), "name": "cross3", "isTemplate": False,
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

echo "=== 1. три задачи ==="
TA=$(task tA wo-3-1 wo-2-7 | head -1)
TB=$(task tB wo-3-19 wo-1-6 | head -1)
TC=$(task tC wo-3-1 wo-1-6 | head -1)
echo "  задачи: $TA / $TB / $TC"

echo "=== 2. наблюдение ==="
prev=""
for i in $(seq 1 34); do
  sleep 15
  now=$(cat > /tmp/g1.sql <<SQL
\pset pager off
select string_agg("SerialNumber" || ':' || coalesce("LastNodeId",'-') || ':' || "Driving"::text, ' ' order by "SerialNumber") from "Agvs";
select 'активных резервов:' || count(*) filter (where "Status" in (1,2)) from "vrt_Reservation";
select 'пересечений:' || coalesce(sum(cnt - 1), 0) from (
  select "ResourceId", count(distinct "RobotId") as cnt from "vrt_Reservation"
  where "Status" in (1,2) group by "ResourceId" having count(distinct "RobotId") > 1) t;
SQL
echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/g1.sql 2>/dev/null | grep -v 'Pager usage' | tr '\n' ' ')
  echo "  $((i*15)) с: $now"
  prev="$now"
  done_count=$(cat > /tmp/g2.sql <<SQL
\pset pager off
select count(*) from "vrt_RobotOrder" where "TaskId" in ('$TA','$TB','$TC') and "Status" in ('Completed','Failed','Cancelled');
SQL
echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/g2.sql 2>/dev/null | grep -v 'Pager usage' | tr -d ' \n')
  [ "$done_count" = "3" ] && { echo "  все три задачи завершены"; break; }
done

echo "=== 3. итог ==="
cat > /tmp/g3.sql <<SQL
\pset pager off
select "OrderId","Status","AgvSerialNumber","TargetNodeId","FailureReason","CompletedAt"::time(0) done
from "vrt_RobotOrder" where "TaskId" in ('$TA','$TB','$TC') order by "CreatedAt";
select 'пересечений активных резервов:' as check, count(*) from (
  select "ResourceId" from "vrt_Reservation" where "Status" in (1,2)
  group by "ResourceId" having count(distinct "RobotId") > 1) t;
select count(*) as активных_резервов from "vrt_Reservation" where "Status" in (1,2);
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/g3.sql 2>/dev/null | grep -v 'Pager usage'

echo "=== 4. журнал: метрики, блокировки, очередь ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-30 min" -o cat --no-pager 2>/dev/null \
  | grep -aE 'Метрики трафика|Предел ожидания|TRAFFIC_DEADLOCK|Сторож офлайна' | tail -12
