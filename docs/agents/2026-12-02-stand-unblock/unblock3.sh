#!/bin/bash
S="sudo -S -p '' "
API=5231
TS=$(date -u '+%Y-%m-%dT%H:%M:%SZ')

cancel() {
  local serial="$1"
  mosquitto_pub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 \
    -t "APR/v2/Tuskrobots/$serial/instantActions" -m \
    "{\"headerId\":31,\"timestamp\":\"$TS\",\"version\":\"2.1\",\"manufacturer\":\"Tuskrobots\",\"serialNumber\":\"$serial\",\"actions\":[{\"actionType\":\"cancelOrder\",\"actionId\":\"c-$serial-$RANDOM\",\"blockingType\":\"NONE\",\"actionParameters\":[]}]}"
  echo "cancelOrder -> $serial"
}

initpos() {
  local serial="$1" x="$2" y="$3"
  mosquitto_pub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 \
    -t "APR/v2/Tuskrobots/$serial/instantActions" -m \
    "{\"headerId\":32,\"timestamp\":\"$TS\",\"version\":\"2.1\",\"manufacturer\":\"Tuskrobots\",\"serialNumber\":\"$serial\",\"actions\":[{\"actionType\":\"initPosition\",\"actionId\":\"p-$serial-$RANDOM\",\"blockingType\":\"HARD\",\"actionParameters\":[{\"key\":\"x\",\"value\":$x},{\"key\":\"y\",\"value\":$y},{\"key\":\"theta\",\"value\":0.0},{\"key\":\"mapId\",\"value\":\"801\"}]}]}"
  echo "initPosition -> $serial ($x, $y)"
}

echo "=== 1. снимаем заказы ==="
cancel 98001
cancel 98002
sleep 8

echo "=== 2. переносим роботов в разные концы карты ==="
initpos 98001 14.33 35.36
initpos 98002 11.39 24.42
sleep 10

echo "=== 3. чистим legacy-поля ==="
cat > /tmp/w1.sql <<'SQL'
\pset pager off
update "Agvs" set "CurrentOrderId" = null, "Driving" = false, "Velocity" = 0,
  "LastNodeId" = case "SerialNumber" when '98001' then 'pa1' else 'wa57' end,
  "PositionX"  = case "SerialNumber" when '98001' then 14.33 else 11.39 end,
  "PositionY"  = case "SerialNumber" when '98001' then 35.36 else 24.42 end,
  "UpdatedDate" = now()
where "SerialNumber" in ('98001','98002');
select "SerialNumber","LastNodeId","CurrentOrderId","Driving","PositionX","PositionY" from "Agvs" order by 1;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/w1.sql 2>/dev/null | grep -v 'Pager usage'

echo "=== 4. состояние от роботов ==="
for serial in 98001 98002; do
  timeout 20 mosquitto_sub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 \
    -t "APR/v2/Tuskrobots/$serial/state" -C 1 2>/dev/null > /tmp/st-$serial.json
  python3 - "$serial" <<'PY'
import json, sys
serial = sys.argv[1]
try:
    d = json.load(open('/tmp/st-%s.json' % serial))
except Exception:
    print('  %s: нет state' % serial); raise SystemExit
p = d.get('agvPosition') or {}
print('  %s: node=%s pos=%.2f,%.2f driving=%s order=%s init=%s' % (
    serial, d.get('lastNodeId'), p.get('x',0), p.get('y',0), d.get('driving'),
    d.get('orderId'), p.get('positionInitialized')))
PY
done

echo "=== 5. активные заказы и резервы ==="
cat > /tmp/w2.sql <<'SQL'
\pset pager off
select "OrderId","Status","AgvSerialNumber" from "vrt_RobotOrder"
where "Status" in ('Sent','Accepted','Executing') order by "CreatedAt";
select count(*) as active_res from "vrt_Reservation" where "Status" in (1,2);
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/w2.sql 2>/dev/null | grep -v 'Pager usage'
