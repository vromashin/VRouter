#!/bin/bash
S="sudo -S -p '' "
API=5231
OUT=/tmp/outage45
mkdir -p "$OUT"

echo "=== 1. бэкап настроек воркера ==="
echo valex024771 | $S cp /opt/rms/vrp-workers/appsettings.Production.json /tmp/vrp-workers.appsettings.bak
echo valex024771 | $S ls -la /tmp/vrp-workers.appsettings.bak

echo "=== 2. ломаем строку подключения телеметрии (порт 6543) ==="
python3 - <<'PY'
import json
path = '/opt/rms/vrp-workers/appsettings.Production.json'
with open(path, encoding='utf-8-sig') as f:
    cfg = json.load(f)
tel = cfg['Telemetry']['ConnectionString']
bad = tel.replace('Port=5432', 'Port=6543')
cfg['Telemetry']['ConnectionString'] = bad
with open('/tmp/bad-telemetry.json', 'w', encoding='utf-8') as f:
    json.dump(cfg, f, ensure_ascii=False, indent=2)
print('включено: ' + bad.replace('Password=ntls', 'Password=***'))
PY
echo valex024771 | $S cp /tmp/bad-telemetry.json /opt/rms/vrp-workers/appsettings.Production.json
echo valex024771 | $S chown root:root /opt/rms/vrp-workers/appsettings.Production.json
echo valex024771 | $S systemctl restart vrp-workers
sleep 20
systemctl is-active vrp-workers

echo "=== 3. задача при недоступной телеметрии ==="
python3 - "$OUT/task.json" <<'PY'
import json, sys, uuid, datetime
now = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
payload = {"taskId": str(uuid.uuid4()), "name": "outage45", "isTemplate": False,
 "storeWmsId": "map 31.08.26", "areaWmsId": "801", "priority": 0,
 "isHighestPriority": False, "status": "Created",
 "actions": [
  {"id":0,"actionOrder":1,"location":"wo-3-19","actionType":0,
   "taskId":"00000000-0000-0000-0000-000000000000","createdAt":now,"status":"Pending"},
  {"id":0,"actionOrder":2,"location":"wo-1-6","actionType":1,
   "taskId":"00000000-0000-0000-0000-000000000000","createdAt":now,"status":"Pending"}],
 "createdAt": now, "processedAt": None, "startedAt": None, "finishedAt": None, "agvId": None}
open(sys.argv[1],'w',encoding='utf-8').write(json.dumps(payload, ensure_ascii=False) + "\n")
PY
S0=$(date '+%Y-%m-%d %H:%M:%S')
echo valex024771 | $S timeout 20 bash -c 'rpk topic produce simple-tasks < /tmp/outage45/task.json' | tail -1

for i in $(seq 1 20); do
  sleep 15
  status=$(cat > /tmp/o1.sql <<'SQL'
\pset pager off
select "Status" from "vrt_RobotOrder" where "OrderId" like 'TSK:%' order by "CreatedAt" desc limit 1;
SQL
echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/o1.sql 2>/dev/null | grep -v 'Pager usage' | tr -d ' \n')
  echo "  $((i*15)) с: задача $status"
  case "$status" in Completed|Failed|Cancelled) break ;; esac
done

echo "=== 4. журнал: ошибки телеметрии и счётчик потерь ==="
echo valex024771 | $S journalctl -u vrp-workers --since "$S0" -o cat --no-pager 2>/dev/null \
  | grep -aiE 'Телеметрия|телеметр' | tail -10
echo "=== 5. сервис жив ==="
systemctl is-active vrp-workers

echo "=== 6. возвращаем настройки ==="
echo valex024771 | $S cp /tmp/vrp-workers.appsettings.bak /opt/rms/vrp-workers/appsettings.Production.json
echo valex024771 | $S chown root:root /opt/rms/vrp-workers/appsettings.Production.json
echo valex024771 | $S systemctl restart vrp-workers
sleep 20
systemctl is-active vrp-workers
python3 - <<'PY'
import json
with open('/opt/rms/vrp-workers/appsettings.Production.json', encoding='utf-8-sig') as f:
    cfg = json.load(f)
print('телеметрия: ' + (cfg['Telemetry']['ConnectionString'] or 'НЕТ').replace('Password=ntls', 'Password=***'))
PY
