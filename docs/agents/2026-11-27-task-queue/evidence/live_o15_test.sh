#!/bin/bash
# Живая проверка О-15 и длины orderId:
# А. обычная задача WMS в парковке: заказ TSK: длиной <= 32, исполняется.
# Б. робот не может принять (симулятор остановлен): задача возвращается в очередь,
#    Failed не публикуется, строка заказа удаляется.
# В. симулятор поднят: задача из очереди доезжает до выполнения.
S="sudo -S -p '' "
API=5231

task() {
  local name="$1" a1="$2" a2="$3"
  python3 - "$name" "$a1" "$a2" <<'PY' > /tmp/o15/$name.json
import json, sys, uuid, datetime
name, a1, a2 = sys.argv[1], sys.argv[2], sys.argv[3]
now = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
print(json.dumps({
 "taskId": str(uuid.uuid4()), "name": name, "isTemplate": False,
 "storeWmsId": "map 31.08.26", "areaWmsId": "801", "priority": 0,
 "isHighestPriority": False, "status": "Created",
 "actions": [
   {"id":0,"actionOrder":1,"location":a1,"actionType":0,"taskId":"00000000-0000-0000-0000-000000000000","createdAt":now,"status":"Pending"},
   {"id":0,"actionOrder":2,"location":a2,"actionType":1,"taskId":"00000000-0000-0000-0000-000000000000","createdAt":now,"status":"Pending"}],
 "createdAt": now, "processedAt": None, "startedAt": None, "finishedAt": None, "agvId": None}))
PY
  echo valex024771 | $S bash -c "rpk topic produce simple-tasks < /tmp/o15/$name.json" 2>&1 | tail -1
  python3 -c "import json;d=json.load(open('/tmp/o15/$name.json'));print('  задача $name', d['taskId'])"
}

orders() {
  cat > /tmp/o15/q.sql <<'SQL'
\pset pager off
select "OrderId", length("OrderId") as len, "Status", "TargetNodeId", "CreatedAt" from "vrt_RobotOrder" order by "CreatedAt" desc limit 4;
SQL
  echo valex024771 | $S -u postgres psql -d rms -f /tmp/o15/q.sql
}

queue() {
  curl -s -m 5 "http://127.0.0.1:$API/api/tasks/queue" | head -c 400; echo
}

rm -rf /tmp/o15; mkdir -p /tmp/o15

echo "=== сброс симулятора и подготовка ==="
echo valex024771 | $S systemctl stop robots.simulator
sleep 3
echo valex024771 | $S cp /root/RobotsSimulatorStates.ini.bak-1795369289 /opt/rms/ntls.simulator.robotssimulator/RobotsSimulatorStates.ini
echo valex024771 | $S chown root:root /opt/rms/ntls.simulator.robotssimulator/RobotsSimulatorStates.ini
echo valex024771 | $S systemctl start robots.simulator
sleep 20
curl -s -m 10 -X POST "http://127.0.0.1:5020/charge?value=90&mapId=801&serial=98001"; echo

echo "=== подписка на tasks-events ==="
pkill -f "rpk topic consume tasks-events" 2>/dev/null
nohup timeout 300 bash -c 'echo valex024771 | sudo -S -p "" rpk topic consume tasks-events -o end -f "%o %v\n" 2>/dev/null' > /tmp/o15/events.log 2>&1 &
sleep 3

echo "=== А. обычная задача WMS ==="
task normal wo-2-7 wo-0-1
sleep 45
orders
echo "--- события ---"; cat /tmp/o15/events.log | tail -5

echo "=== Б. останавливаем симулятор, даем задачу: принятия не будет ==="
echo valex024771 | $S systemctl stop robots.simulator
sleep 3
task notaccepted wo-3-1 wo-2-7
sleep 60
echo "--- очередь ---"; queue
echo "--- заказы (строки TSK: должны отсутствовать) ---"; orders
echo "--- события ---"; cat /tmp/o15/events.log | tail -8
echo "--- журнал ---"
echo valex024771 | $S journalctl -u vrp-workers --since "-3 min" -o cat --no-pager 2>/dev/null \
  | grep -aE 'не принят|возвращ|NOT_ACCEPTED|причина|выдана|в очереди WMS' | grep -av SELECT | tail -12

echo "=== В. поднимаем симулятор: задача должна доехать ==="
echo valex024771 | $S systemctl start robots.simulator
sleep 30
echo valex024771 | $S systemctl restart vrp-workers
sleep 25
task afterrestart wo-3-1 wo-2-7
sleep 90
orders
echo "--- очередь ---"; queue
echo "--- события ---"; cat /tmp/o15/events.log | tail -8

echo "=== журнал целиком по задаче ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-10 min" -o cat --no-pager 2>/dev/null \
  | grep -aE 'в очереди WMS|выдана|не принят|возвращ|ошибка исполнения|выполнена' | grep -av SELECT | tail -20

tar -czf /tmp/o15.tgz -C /tmp/o15 .
