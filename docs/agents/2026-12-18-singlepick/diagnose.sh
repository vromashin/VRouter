#!/bin/bash
# Диагностика одного pick на одном роботе 98001.
# Запускать после teleport3.sh.
set -u
S="sudo -S -p '' "
OUT=/tmp/singlepick
mkdir -p "$OUT"

echo "=== 0. подписка на MQTT 98001 ==="
( timeout 75 mosquitto_sub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 \
    -t 'APR/v2/Tuskrobots/+/state' \
    -t 'APR/v2/Tuskrobots/+/order' \
    -t 'APR/v2/Tuskrobots/+/instantActions' \
    -v > "$OUT/msgs.log" 2>&1 ) &
SUB=$!
sleep 1

echo "=== 1. одна задача pick wo-3-1 -> drop wo-1-6 ==="
python3 - "$OUT/task.json" <<'PY'
import json, sys, uuid, datetime
now = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
payload = {"taskId": str(uuid.uuid4()), "name": "singlepick", "isTemplate": False,
 "storeWmsId": "map 31.08.26", "areaWmsId": "801", "priority": 0,
 "isHighestPriority": False, "status": "Created",
 "actions": [
  {"id":0,"actionOrder":1,"location":"wo-3-1","actionType":0,
   "taskId":"00000000-0000-0000-0000-000000000000","createdAt":now,"status":"Pending"},
  {"id":0,"actionOrder":2,"location":"wo-1-6","actionType":1,
   "taskId":"00000000-0000-0000-0000-000000000000","createdAt":now,"status":"Pending"}],
 "createdAt": now, "processedAt": None, "startedAt": None, "finishedAt": None, "agvId": None}
open(sys.argv[1],'w',encoding='utf-8').write(json.dumps(payload, ensure_ascii=False) + "\n")
print(payload["taskId"])
PY
TASK=$(python3 -c "import json;print(json.load(open('$OUT/task.json'))['taskId'])")
echo "  taskId: $TASK"
echo valex024771 | $S timeout 20 bash -c "rpk topic produce simple-tasks < $OUT/task.json" | tail -1

echo "=== 2. наблюдение 45 с ==="
for i in $(seq 1 15); do
  sleep 3
  cat > /tmp/sp1.sql <<'SQL'
\pset pager off
select "SerialNumber" || ':' || coalesce("LastNodeId",'-') || ':' || "Driving"::text || ':' || "HasLoad"::text || ':' || coalesce("CurrentOrderId",'-') from "Agvs" where "SerialNumber"='98001';
select "OrderId" || ':' || "Status" || ':' || coalesce("TargetNodeId",'-') || ':' || coalesce("FailureReason",'-') from "vrt_RobotOrder" where "TaskId"='"$TASK"' order by "CreatedAt" desc limit 1;
SQL
  echo valex024771 | $S -u postgres psql -tA -d rms -f /tmp/sp1.sql 2>/dev/null | grep -v 'Pager usage' | tr '\n' ' '
  echo
  done_count=$(cat > /tmp/sp2.sql <<'SQL'
\pset pager off
select count(*) from "vrt_RobotOrder" where "TaskId"='"$TASK"' and "Status" in ('Completed','Failed','Cancelled');
SQL
echo valex024771 | $S -u postgres psql -tA -d rms -f /tmp/sp2.sql 2>/dev/null | grep -v 'Pager usage' | tr -d ' \n')
  [ "$done_count" = "1" ] && { echo "  заказ завершен"; break; }
done

echo "=== 3. БД ==="
cat > /tmp/sp3.sql <<'SQL'
\pset pager off
select "SerialNumber","LastNodeId","PositionX","PositionY","Theta","Driving","HasLoad","CurrentOrderId" from "Agvs" where "SerialNumber"='98001';
select "OrderId","Status","TargetNodeId","FailureReason","OrderUpdateId" from "vrt_RobotOrder" where "TaskId"='"$TASK"' order by "CreatedAt";
\pset format unaligned
\pset tuples_only on
select "PlanJson" from "vrt_RobotOrder" where "TaskId"='"$TASK"' order by "CreatedAt" limit 1;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/sp3.sql 2>/dev/null | grep -v 'Pager usage' > "$OUT/db.txt"
head -20 "$OUT/db.txt"
grep '{' "$OUT/db.txt" | tail -1 > "$OUT/plan.json"
python3 - "$OUT/plan.json" <<'PY'
import json,sys
try:
 d=json.load(open(sys.argv[1]))
 print('PLAN nodes:'); 
 for n in d.get('nodes',[]): print(' ',n.get('nodeId'),n.get('sequenceId'),'released=',n.get('released'),'actions=',[(a.get('actionId'),a.get('actionType'),a.get('blockingType')) for a in n.get('actions',[])])
 print('PLAN edges:',[(e.get('edgeId'),e.get('sequenceId'),e.get('released')) for e in d.get('edges',[])])
except Exception as e: print('PLAN parse error',e)
PY

echo "=== 4. MQTT order/state для 98001 ==="
python3 - "$OUT/msgs.log" "$OUT/mqtt_summary.txt" <<'PY'
import json,sys
path,out=sys.argv[1],sys.argv[2]
orders=[]; states=[]; inst=[]
for raw in open(path,errors='replace'):
 raw=raw.strip()
 if not raw: continue
 parts=raw.split(' ',1)
 if len(parts)!=2: continue
 topic,payload=parts
 try: d=json.loads(payload)
 except Exception: continue
 if topic.endswith('/order'):
  orders.append((topic.split('/')[-2],d.get('orderId'),d.get('orderUpdateId'),[(n.get('nodeId'),n.get('sequenceId'),[(a.get('actionId'),a.get('actionType'),a.get('blockingType')) for a in n.get('actions',[])]) for n in d.get('nodes',[])]))
 elif topic.endswith('/state'):
  states.append((topic.split('/')[-2],d.get('orderId'),d.get('orderUpdateId'),d.get('lastNodeId'),d.get('lastNodeSequenceId'),d.get('driving'),d.get('safetyState'),[(a.get('actionId'),a.get('actionType'),a.get('actionStatus')) for a in d.get('actionStates') or []],d.get('errors')))
 elif topic.endswith('/instantActions'):
  inst.append(d)
with open(out,'w') as f:
 f.write('ORDER messages: %d\n'%len(orders))
 for o in orders: f.write(repr(o)+'\n')
 f.write('\nSTATE changes/actions: %d\n'%len(states))
 last=None
 for s in states:
  key=(s[0],s[3],s[4],s[5],str(s[6]),tuple((a[0],a[1],a[2]) for a in s[7]),str(s[8]))
  if key!=last:
   f.write(repr(s)+'\n'); last=key
 f.write('\nINSTANT: %d\n'%len(inst))
 for x in inst[-3:]: f.write(repr(x)[:1000]+'\n')
PY
sed -n '1,120p' "$OUT/mqtt_summary.txt"

echo "=== 5. журнал worker/simulator по 98001 ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-2 min" -o cat --no-pager 2>/dev/null | grep -aE '98001|'"$TASK" | grep -aE 'pick|Pick|drop|Drop|действ|action|участок|плеч|плеча|опубликован|выдан|заверш|прогресс|timeout|предел|ошибк|Ошибк|отклон' | grep -avE 'ребро 801|окна резерва|проверка правил|окон трафика|Метрики' | awk '!seen[$0]++' | tail -80
echo "--- simulator ---"
echo valex024771 | $S journalctl -u robots.simulator --since "-2 min" -o cat --no-pager 2>/dev/null | grep -aE '9800[123]|wo-3-1|wo-1-6|pick|Pick|action|Action|rotate|Stop on|error|Error|not accepted|invalid' | tail -100

kill $SUB 2>/dev/null || true
echo "=== 6. файлы ==="
echo "$OUT/msgs.log $OUT/plan.json $OUT/mqtt_summary.txt"
