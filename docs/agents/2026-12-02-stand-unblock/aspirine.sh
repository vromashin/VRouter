#!/bin/bash
BIN=/opt/rms/ntls.simulator.robotssimulator/bin
S="sudo -S -p '' "
API=5231
TS=$(date -u '+%Y-%m-%dT%H:%M:%SZ')

echo "=== 1. статус через rssconsole ==="
$BIN/rssconsole get-status 2>&1 | head -5

echo "=== 2. сброс роботов после аварии ==="
$BIN/rssconsole aspirine 801 98001 2>&1
$BIN/rssconsole aspirine 801 98002 2>&1
sleep 10

echo "=== 3. состояние в базе ==="
cat > /tmp/z1.sql <<'SQL'
\pset pager off
select "SerialNumber","LastNodeId","CurrentOrderId","Driving" from "Agvs" order by 1;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/z1.sql 2>/dev/null | grep -v 'Pager usage'

echo "=== 4. отводим 98002 назад: wa148 -> wa187 ==="
ORDER=$(cat <<JSON
{"headerId":51,"timestamp":"$TS","version":"2.1","manufacturer":"Tuskrobots","serialNumber":"98002","orderId":"UNBLOCK-98002","orderUpdateId":0,
"nodes":[
{"nodeId":"wa148","sequenceId":0,"released":true,"nodePosition":{"x":8.9,"y":37.55,"theta":0,"mapId":"801","allowedDeviationXY":0.3,"allowedDeviationTheta":3.14},"actions":[]},
{"nodeId":"wa187","sequenceId":2,"released":true,"nodePosition":{"x":10.48,"y":37.55,"theta":0,"mapId":"801","allowedDeviationXY":0.3,"allowedDeviationTheta":3.14},"actions":[]}],
"edges":[
{"edgeId":"801-wa187-wa148","sequenceId":1,"released":true,"startNodeId":"wa148","endNodeId":"wa187","rotationAllowed":true,
 "trajectory":{"degree":1,"knotVector":[0,0,1,1],"controlPoints":[{"x":8.9,"y":37.55},{"x":10.48,"y":37.55}]}}]}
JSON
)
mosquitto_pub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 -t "APR/v2/Tuskrobots/98002/order" -m "$ORDER"
for i in $(seq 1 15); do
  sleep 8
  node=$(cat > /tmp/z2.sql <<'SQL'
\pset pager off
select "LastNodeId" from "Agvs" where "SerialNumber"='98002';
SQL
echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/z2.sql 2>/dev/null | grep -v 'Pager usage' | tr -d ' \n')
  echo "  98002: $node"
  [ "$node" = "wa187" ] && break
done

echo "=== 5. 98001 в парковку ==="
curl -s -m 20 -X POST "http://127.0.0.1:$API/api/Order/move-to-parking/98001" -H 'Content-Type: application/json' -d '{}'; echo
for i in $(seq 1 20); do
  sleep 10
  node=$(cat > /tmp/z3.sql <<'SQL'
\pset pager off
select "LastNodeId" from "Agvs" where "SerialNumber"='98001';
SQL
echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/z3.sql 2>/dev/null | grep -v 'Pager usage' | tr -d ' \n')
  echo "  98001: $node"
  [ "$node" = "pa1" ] && break
done

echo "=== 6. итог ==="
cat > /tmp/z4.sql <<'SQL'
\pset pager off
select "SerialNumber","ConnectionState","LastNodeId","CurrentOrderId","Driving" from "Agvs" order by 1;
select count(*) as active_orders from "vrt_RobotOrder" where "Status" in ('Sent','Accepted','Executing');
select count(*) as active_res from "vrt_Reservation" where "Status" in (1,2);
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/z4.sql 2>/dev/null | grep -v 'Pager usage'
