#!/bin/bash
S="sudo -S -p '' "
TS=$(date -u '+%Y-%m-%dT%H:%M:%SZ')

initpos() {
  local serial="$1" x="$2" y="$3"
  mosquitto_pub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 \
    -t "APR/v2/Tuskrobots/$serial/instantActions" -m \
    "{\"headerId\":61,\"timestamp\":\"$TS\",\"version\":\"2.1\",\"manufacturer\":\"Tuskrobots\",\"serialNumber\":\"$serial\",\"actions\":[{\"actionType\":\"initPosition\",\"actionId\":\"p2-$serial-$RANDOM\",\"blockingType\":\"HARD\",\"actionParameters\":[{\"key\":\"x\",\"value\":$x},{\"key\":\"y\",\"value\":$y},{\"key\":\"theta\",\"value\":0.0},{\"key\":\"mapId\",\"value\":\"801\"}]}]}"
  echo "initPosition -> $serial ($x, $y)"
}

state_of() {
  local serial="$1"
  timeout 20 mosquitto_sub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 \
    -t "APR/v2/Tuskrobots/$serial/state" -C 1 2>/dev/null > /tmp/zz-$serial.json
  python3 - "$serial" <<'PY'
import json, sys
serial = sys.argv[1]
try:
    d = json.load(open('/tmp/zz-%s.json' % serial))
except Exception:
    print('  %s: state не пришёл' % serial); raise SystemExit
p = d.get('agvPosition') or {}
print('  %s: node=%s pos=%.2f,%.2f driving=%s order=%s' % (
    serial, d.get('lastNodeId'), p.get('x',0), p.get('y',0), d.get('driving'), d.get('orderId')))
PY
}

echo "=== 1. стоп сервиса, чтобы никто не слал заказы ==="
echo valex024771 | $S systemctl stop vrp-workers vrp-api
sleep 3

echo "=== 2. чистка активных заказов и резервов ==="
cat > /tmp/q1.sql <<'SQL'
\pset pager off
update "vrt_RobotOrder" set "Status"='Cancelled', "FailureReason"='MANUAL_UNBLOCK', "CompletedAt"=now()
where "Status" in ('Sent','Accepted','Executing');
update "vrt_Reservation" set "Status"=3, "UpdatedAt"=now() where "Status" in (1,2);
select count(*) as active_orders from "vrt_RobotOrder" where "Status" in ('Sent','Accepted','Executing');
select count(*) as active_res from "vrt_Reservation" where "Status" in (1,2);
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/q1.sql 2>/dev/null | grep -v 'Pager usage'

echo "=== 3. перезапуск симулятора ==="
echo valex024771 | $S systemctl stop robots.simulator
sleep 4
echo valex024771 | $S systemctl start robots.simulator
sleep 25

echo "=== 4. состояние сразу после старта ==="
state_of 98001
state_of 98002

echo "=== 5. телепорт поз: 98001 в pa1, 98002 в wa57 ==="
initpos 98001 14.33 35.36
initpos 98002 11.39 24.42
sleep 12

echo "=== 6. проверка поз ==="
state_of 98001
state_of 98002

echo "=== 7. выравниваем Agvs под фактические позы ==="
cat > /tmp/q2.sql <<'SQL'
\pset pager off
update "Agvs" set "LastNodeId" = case "SerialNumber" when '98001' then 'pa1' else 'wa57' end,
  "PositionX" = case "SerialNumber" when '98001' then 14.33 else 11.39 end,
  "PositionY" = case "SerialNumber" when '98001' then 35.36 else 24.42 end,
  "CurrentOrderId" = null, "Driving" = false, "Velocity" = 0, "UpdatedDate" = now()
where "SerialNumber" in ('98001','98002');
update "Agvs" set "ConnectionState" = 'OFFLINE' where "SerialNumber" = '98002';
select "SerialNumber","ConnectionState","LastNodeId","CurrentOrderId","Driving","PositionX","PositionY" from "Agvs" order by 1;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/q2.sql 2>/dev/null | grep -v 'Pager usage'

echo "=== 8. поднимаем сервис ==="
echo valex024771 | $S systemctl start vrp-api vrp-workers
sleep 12
systemctl is-active vrp-api vrp-workers

echo "=== 9. итог ==="
cat > /tmp/q3.sql <<'SQL'
\pset pager off
select "SerialNumber","ConnectionState","LastNodeId","CurrentOrderId","Driving" from "Agvs" order by 1;
select count(*) as active_orders from "vrt_RobotOrder" where "Status" in ('Sent','Accepted','Executing');
select count(*) as active_res from "vrt_Reservation" where "Status" in (1,2);
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/q3.sql 2>/dev/null | grep -v 'Pager usage'
curl -s -m 5 http://127.0.0.1:5231/api/tasks/queue; echo
