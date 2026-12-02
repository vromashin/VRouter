#!/bin/bash
S="sudo -S -p '' "

echo "=== 1. выключаем автопереезды, чтобы остановить цикл парковки ==="
echo valex024771 | $S python3 - <<'PY'
import json
path = '/opt/rms/vrp-workers/appsettings.Production.json'
with open(path, encoding='utf-8-sig') as f:
    cfg = json.load(f)
routing = cfg.setdefault('Routing', {})
charging = routing.setdefault('Charging', {})
charging['Enabled'] = False
with open(path, 'w', encoding='utf-8') as f:
    json.dump(cfg, f, ensure_ascii=False, indent=2)
print('Charging.Enabled =', charging['Enabled'])
PY
echo valex024771 | $S systemctl restart vrp-workers
sleep 15
systemctl is-active vrp-workers

echo "=== 2. ждём завершения текущей задачи WMS ==="
for i in $(seq 1 30); do
  status=$(cat > /tmp/c1.sql <<'SQL'
\pset pager off
select "Status" from "vrt_RobotOrder" where "OrderId" like 'TSK:%' order by "CreatedAt" desc limit 1;
SQL
echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/c1.sql 2>/dev/null | grep -v 'Pager usage' | tr -d ' \n')
  echo "  задача: $status"
  case "$status" in
    Completed|Failed|Cancelled) break ;;
  esac
  sleep 10
done

echo "=== 3. участки задачи ==="
cat > /tmp/c2.sql <<'SQL'
\pset pager off
select "OrderId","Sequence","FirstNodeSequenceId","LastNodeSequenceId","Status"
from "vrt_RouteSegment" where "OrderId" like 'TSK:%' order by "Sequence";
select "OrderId","Status","OrderUpdateId" from "vrt_RobotOrder" where "OrderId" like 'TSK:%' order by "CreatedAt" desc limit 1;
select count(*) as active_res from "vrt_Reservation" where "Status" in (1,2);
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/c2.sql 2>/dev/null | grep -v 'Pager usage'

echo "=== 4. сколько заказов парковки создалось за последние 10 минут ==="
cat > /tmp/c3.sql <<'SQL'
\pset pager off
select count(*) as parking_orders, min("CreatedAt"), max("CreatedAt")
from "vrt_RobotOrder"
where "OrderId" like 'ORD\_%' and "CreatedAt" > now() - interval '10 minutes' and "TargetNodeId" = 'pa1';
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/c3.sql 2>/dev/null | grep -v 'Pager usage'
