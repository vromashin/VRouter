#!/bin/bash
# Живой прогон О-14: робот в парковке берёт задачу; разряженный в парковке едет заряжаться;
# на зарядке берёт задачу только с 80 процентов и после stopCharging.
S="sudo -S -p '' "
API=5231

task() {
  local name="$1" prio="$2" a1="$3" a2="$4"
  python3 - "$name" "$prio" "$a1" "$a2" <<'PY' > /tmp/o14/$name.json
import json, sys, uuid, datetime
name, prio, a1, a2 = sys.argv[1], int(sys.argv[2]), sys.argv[3], sys.argv[4]
now = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
print(json.dumps({
 "taskId": str(uuid.uuid4()), "name": name, "isTemplate": False,
 "storeWmsId": "map 31.08.26", "areaWmsId": "801", "priority": prio,
 "isHighestPriority": False, "status": "Created",
 "actions": [
   {"id":0,"actionOrder":1,"location":a1,"actionType":0,"taskId":"00000000-0000-0000-0000-000000000000","createdAt":now,"status":"Pending"},
   {"id":0,"actionOrder":2,"location":a2,"actionType":1,"taskId":"00000000-0000-0000-0000-000000000000","createdAt":now,"status":"Pending"}],
 "createdAt": now, "processedAt": None, "startedAt": None, "finishedAt": None, "agvId": None}))
PY
  echo valex024771 | $S bash -c "rpk topic produce simple-tasks < /tmp/o14/$name.json" 2>&1 | tail -1
  python3 -c "import json;d=json.load(open('/tmp/o14/$name.json'));print('  задача $name', d['taskId'])"
}

state() {
  cat > /tmp/o14/s.sql <<'SQL'
\pset pager off
select "SerialNumber","BatteryCharge","LastNodeId","CurrentOrderId" from "Agvs";
select "OrderId","Status","TargetNodeId","CreatedAt" from "vrt_RobotOrder" order by "CreatedAt" desc limit 3;
SQL
  echo valex024771 | $S -u postgres psql -d rms -f /tmp/o14/s.sql
}

rm -rf /tmp/o14; mkdir -p /tmp/o14

echo "=== А. робот в парковке, заряд высокий: задача должна выполниться ==="
state
task parkingHigh 0 wo-2-7 wo-0-1
sleep 40
state
curl -s -m 5 "$API/api/tasks/queue" | head -c 300; echo

echo "=== Б. робот в парковке, заряд 15: задачу не берёт, едет заряжаться ==="
curl -s -m 10 -X POST "http://127.0.0.1:5020/charge?value=15&mapId=801&serial=98001"; echo
sleep 5
task parkingLow 0 wo-3-1 wo-2-7
sleep 45
state
curl -s -m 5 "$API/api/tasks/queue" | head -c 300; echo

echo "=== В. ждём, пока уедет на зарядку и встанет на станции (150 с) ==="
sleep 150
state

echo "=== Г. на зарядке заряд 60 (<80): задачу не берёт ==="
curl -s -m 10 -X POST "http://127.0.0.1:5020/charge?value=60&mapId=801&serial=98001"; echo
sleep 5
task chargingLow 0 wo-2-3 wo-1-6
sleep 45
state
curl -s -m 5 "$API/api/tasks/queue" | head -c 300; echo

echo "=== Д. на зарядке заряд 85 (>=80): задача уходит после stopCharging ==="
curl -s -m 10 -X POST "http://127.0.0.1:5020/charge?value=85&mapId=801&serial=98001"; echo
sleep 40
state
curl -s -m 5 "$API/api/tasks/queue" | head -c 300; echo

echo "=== Е. журнал: пороги, stopCharging, выдачи ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-12 min" -o cat --no-pager 2>/dev/null \
  | grep -aE 'stopCharging|CHARGING_NOT_STOPPED|выдан|подходящего|в очереди WMS|парковк|заряд' \
  | grep -av SELECT > /tmp/o14/log.txt
wc -l /tmp/o14/log.txt
tail -n 40 /tmp/o14/log.txt

echo valex024771 | $S journalctl -u vrp-workers --since "-12 min" -o cat --no-pager 2>/dev/null > /tmp/o14/worker.log
tar -czf /tmp/o14.tgz -C /tmp/o14 .
