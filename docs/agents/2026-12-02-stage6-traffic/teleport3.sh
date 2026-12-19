#!/bin/bash
# Сброс стенда под три робота: отмена заказов, снятие резервов, рестарт симулятора,
# расстановка 98001/98002/98003 по узлам и запуск сервисов.
S="sudo -S -p '' "
TS=$(date -u '+%Y-%m-%dT%H:%M:%SZ')

initpos() {
  local serial="$1" x="$2" y="$3"
  mosquitto_pub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 \
    -t "APR/v2/Tuskrobots/$serial/instantActions" -m \
    "{\"headerId\":61,\"timestamp\":\"$TS\",\"version\":\"2.1\",\"manufacturer\":\"Tuskrobots\",\"serialNumber\":\"$serial\",\"actions\":[{\"actionType\":\"initPosition\",\"actionId\":\"p3-$serial-$RANDOM\",\"blockingType\":\"HARD\",\"actionParameters\":[{\"key\":\"x\",\"value\":$x},{\"key\":\"y\",\"value\":$y},{\"key\":\"theta\",\"value\":0.0},{\"key\":\"mapId\",\"value\":\"801\"}]}]}"
  echo "initPosition -> $serial ($x, $y)"
}

echo "=== 1. стоп сервисов ==="
echo valex024771 | $S systemctl stop vrp-workers vrp-api
sleep 3

echo "=== 2. отмена заказов и резервов ==="
cat > /tmp/t31.sql <<'SQL'
\pset pager off
update "vrt_RobotOrder" set "Status"='Cancelled', "FailureReason"='MANUAL_UNBLOCK', "CompletedAt"=now()
where "Status" in ('Sent','Accepted','Executing');
update "vrt_RouteSegment" set "Status"=3, "CompletedAt"=now(), "UpdatedAt"=now()
where "Status" in (1,2,4);
update "vrt_Reservation" set "Status"=3, "UpdatedAt"=now() where "Status" in (1,2);
DO $$ BEGIN IF to_regclass('public."vrt_EvacuationIncident"') IS NOT NULL THEN DELETE FROM public."vrt_EvacuationIncident"; END IF; END $$;
DELETE FROM "vrt_RobotSession";
select count(*) as active_orders from "vrt_RobotOrder" where "Status" in ('Sent','Accepted','Executing');
select count(*) as active_segments from "vrt_RouteSegment" where "Status" in (1,2,4);
select count(*) as active_res from "vrt_Reservation" where "Status" in (1,2);
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/t31.sql 2>/dev/null | grep -v 'Pager usage'

echo "=== 3. рестарт симулятора ==="
echo "=== очистка удержанных состояний MQTT ==="
for s in 98001 98002 98003; do
  mosquitto_pub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 -r -n -t "APR/v2/Tuskrobots/$s/state"
done
echo valex024771 | $S systemctl restart robots.simulator
sleep 30

echo "=== 4. расстановка трех роботов ==="
initpos 98001 14.33 35.36
initpos 98002 11.39 24.42
initpos 98003 6.84 22.52
sleep 14

echo "=== 5. Agvs под фактические точки ==="
cat > /tmp/t32.sql <<'SQL'
\pset pager off
update "Agvs" set "ConnectionState"='ONLINE', "LastNodeId"='pa1',
  "PositionX"=14.33, "PositionY"=35.36, "CurrentOrderId"=null, "HasLoad"=false,
  "Driving"=false, "Velocity"=0, "UpdatedDate"=now()
where "SerialNumber"='98001';
update "Agvs" set "ConnectionState"='ONLINE', "LastNodeId"='wa57',
  "PositionX"=11.39, "PositionY"=24.42, "CurrentOrderId"=null, "HasLoad"=false,
  "Driving"=false, "Velocity"=0, "UpdatedDate"=now()
where "SerialNumber"='98002';
update "Agvs" set "ConnectionState"='ONLINE', "LastNodeId"='wa91',
  "PositionX"=6.84, "PositionY"=22.52, "CurrentOrderId"=null, "HasLoad"=false,
  "Driving"=false, "Velocity"=0, "UpdatedDate"=now()
where "SerialNumber"='98003';
select "SerialNumber","ConnectionState","LastNodeId","PositionX","PositionY" from "Agvs" order by 1;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/t32.sql 2>/dev/null | grep -v 'Pager usage'

echo "=== 6. запуск сервисов ==="
echo valex024771 | $S systemctl start vrp-api vrp-workers
sleep 14
systemctl is-active vrp-api vrp-workers

echo "=== 7. итог ==="
cat > /tmp/t33.sql <<'SQL'
\pset pager off
select "SerialNumber","ConnectionState","LastNodeId","CurrentOrderId","Driving" from "Agvs" order by 1;
select count(*) as active_orders from "vrt_RobotOrder" where "Status" in ('Sent','Accepted','Executing');
select count(*) as active_res from "vrt_Reservation" where "Status" in (1,2);
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/t33.sql 2>/dev/null | grep -v 'Pager usage'
curl -s -m 5 http://127.0.0.1:5231/api/tasks/queue; echo
