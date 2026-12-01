#!/bin/bash
S="sudo -S -p '' "

echo "=== 1. останавливаем диспетчер, чтобы не создавал новые заказы ==="
echo valex024771 | $S systemctl stop vrp-workers
sleep 3
systemctl is-active vrp-workers

echo "=== 2. закрываем активные заказы в базе и освобождаем резервы ==="
cat > /tmp/x1.sql <<'SQL'
\pset pager off
update "vrt_RobotOrder" set "Status" = 'Cancelled', "FailureReason" = 'MANUAL_UNBLOCK', "CompletedAt" = now()
where "Status" in ('Sent','Accepted','Executing');
update "vrt_Reservation" set "Status" = 3, "UpdatedAt" = now()
where "Status" in (1,2);
select count(*) as active_orders from "vrt_RobotOrder" where "Status" in ('Sent','Accepted','Executing');
select count(*) as active_res from "vrt_Reservation" where "Status" in (1,2);
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/x1.sql 2>/dev/null | grep -v 'Pager usage'

echo "=== 3. перезапуск симулятора: роботы стартуют без заказов ==="
echo valex024771 | $S systemctl stop robots.simulator
sleep 4
echo valex024771 | $S systemctl start robots.simulator
sleep 25

echo "=== 4. запускаем диспетчер обратно ==="
echo valex024771 | $S systemctl start vrp-workers
sleep 12

echo "=== 5. до завтра работает только 98001, второй робот в OFFLINE ==="
cat > /tmp/x2.sql <<'SQL'
\pset pager off
update "Agvs" set "ConnectionState" = 'OFFLINE', "CurrentOrderId" = null, "Driving" = false,
  "Velocity" = 0, "UpdatedDate" = now() where "SerialNumber" = '98002';
update "Agvs" set "CurrentOrderId" = null, "Driving" = false, "Velocity" = 0,
  "UpdatedDate" = now() where "SerialNumber" = '98001';
select "SerialNumber","ConnectionState","LastNodeId","CurrentOrderId","Driving" from "Agvs" order by 1;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/x2.sql 2>/dev/null | grep -v 'Pager usage'

echo "=== 6. состояние от роботов ==="
for serial in 98001 98002; do
  timeout 20 mosquitto_sub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 \
    -t "APR/v2/Tuskrobots/$serial/state" -C 1 2>/dev/null > /tmp/st-$serial.json
  python3 - "$serial" <<'PY'
import json, sys
serial = sys.argv[1]
try:
    d = json.load(open('/tmp/st-%s.json' % serial))
except Exception:
    print('  %s: state не пришёл' % serial); raise SystemExit
p = d.get('agvPosition') or {}
print('  %s: node=%s driving=%s order=%s pos=%.2f,%.2f' % (
    serial, d.get('lastNodeId'), d.get('driving'), d.get('orderId'),
    p.get('x',0), p.get('y',0)))
PY
done

echo "=== 7. итог ==="
cat > /tmp/x3.sql <<'SQL'
\pset pager off
select "SerialNumber","ConnectionState","LastNodeId","CurrentOrderId","Driving" from "Agvs" order by 1;
select count(*) as active_orders from "vrt_RobotOrder" where "Status" in ('Sent','Accepted','Executing');
select count(*) as active_res from "vrt_Reservation" where "Status" in (1,2);
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/x3.sql 2>/dev/null | grep -v 'Pager usage'
echo "=== очередь ==="
curl -s -m 5 http://127.0.0.1:5231/api/tasks/queue; echo
