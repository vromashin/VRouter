#!/bin/bash
S="sudo -S -p '' "
TS=$(date -u '+%Y-%m-%dT%H:%M:%SZ')

cancel() {
  local serial="$1"
  local payload
  payload=$(cat <<JSON
{"headerId":9,"timestamp":"$TS","version":"2.1","manufacturer":"Tuskrobots","serialNumber":"$serial","actions":[{"actionType":"cancelOrder","actionId":"cancel-$serial-$RANDOM","blockingType":"NONE","actionParameters":[]}]}
JSON
)
  echo "cancelOrder -> $serial"
  mosquitto_pub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 \
    -t "APR/v2/Tuskrobots/$serial/instantActions" -m "$payload"
}

cancel 98001
cancel 98002
sleep 15

echo "=== состояние после отмены ==="
cat > /tmp/tk.sql <<'SQL'
\pset pager off
select "SerialNumber","LastNodeId","CurrentOrderId","Driving" from "Agvs" order by 1;
select "OrderId","Status","TargetNodeId" from "vrt_RobotOrder" order by "CreatedAt" desc limit 2;
select "RobotId","Status",count(*) from "vrt_Reservation" where "Status" in (1,2) group by 1,2;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/tk.sql 2>/dev/null | grep -v 'Pager usage'

echo "=== журнал воркера ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-3 min" -o cat --no-pager 2>/dev/null \
  | grep -aiE 'отмен|Cancelled|освобожден|резерв' | grep -avE 'SELECT |INSERT |UPDATE ' | tail -10
