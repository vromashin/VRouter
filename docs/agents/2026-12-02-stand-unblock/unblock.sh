#!/bin/bash
S="sudo -S -p '' "
API=5231
TS=$(date -u '+%Y-%m-%dT%H:%M:%SZ')

cancel() {
  local serial="$1"
  local payload
  payload=$(cat <<JSON
{"headerId":21,"timestamp":"$TS","version":"2.1","manufacturer":"Tuskrobots","serialNumber":"$serial","actions":[{"actionType":"cancelOrder","actionId":"unblock-$serial-$RANDOM","blockingType":"NONE","actionParameters":[]}]}
JSON
)
  mosquitto_pub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 \
    -t "APR/v2/Tuskrobots/$serial/instantActions" -m "$payload"
  echo "cancelOrder -> $serial"
}

echo "=== 1. снимаем возможные заказы ==="
cancel 98001
cancel 98002
sleep 12

echo "=== 2. состояние ==="
cat > /tmp/u1.sql <<'SQL'
\pset pager off
select "SerialNumber","LastNodeId","CurrentOrderId","Driving" from "Agvs" order by 1;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/u1.sql 2>/dev/null | grep -v 'Pager usage'

echo "=== 3. чистим устаревшие поля в Agvs ==="
cat > /tmp/u2.sql <<'SQL'
\pset pager off
update "Agvs" set "CurrentOrderId" = null, "Driving" = false, "Velocity" = 0,
  "UpdatedDate" = now() where "SerialNumber" in ('98001','98002');
select "SerialNumber","CurrentOrderId","Driving","Velocity" from "Agvs" order by 1;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/u2.sql 2>/dev/null | grep -v 'Pager usage'

echo "=== 4. разводим роботов: 98001 в парковку, 98002 в дальний узел ==="
curl -s -m 20 -X POST "http://127.0.0.1:$API/api/Order/move-to-parking/98001" -H 'Content-Type: application/json' -d '{}'; echo
sleep 5
curl -s -m 20 -X POST "http://127.0.0.1:$API/api/Order/move-to-node/98002/wa57" -H 'Content-Type: application/json' -d '{}'; echo

for i in $(seq 1 20); do
  sleep 10
  cat > /tmp/u3.sql <<'SQL'
\pset pager off
select "SerialNumber","LastNodeId","CurrentOrderId","Driving" from "Agvs" order by 1;
SQL
  echo "--- $((i*10)) с"
  echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/u3.sql 2>/dev/null | grep -v 'Pager usage'
  both=$(cat > /tmp/u4.sql <<'SQL'
\pset pager off
select count(*) from "Agvs" where "Driving" = true;
SQL
echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/u4.sql 2>/dev/null | grep -v 'Pager usage' | tr -d ' \n')
  [ "$both" = "0" ] && [ "$i" -ge 3 ] && break
done

echo "=== 5. итог ==="
cat > /tmp/u5.sql <<'SQL'
\pset pager off
select "SerialNumber","LastNodeId","CurrentOrderId","Driving","BatteryCharge" from "Agvs" order by 1;
select count(*) as active_res from "vrt_Reservation" where "Status" in (1,2);
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/u5.sql 2>/dev/null | grep -v 'Pager usage'
