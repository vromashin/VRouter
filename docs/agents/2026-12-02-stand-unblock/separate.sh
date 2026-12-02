#!/bin/bash
S="sudo -S -p '' "
API=5231
TS=$(date -u '+%Y-%m-%dT%H:%M:%SZ')

echo "=== 1. отводим 98002 назад: wa148 -> wa187 (прямой заказ в обход сервиса) ==="
ORDER=$(cat <<JSON
{"headerId":41,"timestamp":"$TS","version":"2.1","manufacturer":"Tuskrobots","serialNumber":"98002","orderId":"UNBLOCK-98002","orderUpdateId":0,
"nodes":[
{"nodeId":"wa148","sequenceId":0,"released":true,"nodePosition":{"x":8.9,"y":37.55,"theta":0,"mapId":"801","allowedDeviationXY":0.3,"allowedDeviationTheta":3.14},"actions":[]},
{"nodeId":"wa187","sequenceId":2,"released":true,"nodePosition":{"x":10.48,"y":37.55,"theta":0,"mapId":"801","allowedDeviationXY":0.3,"allowedDeviationTheta":3.14},"actions":[]}],
"edges":[
{"edgeId":"801-wa187-wa148","sequenceId":1,"released":true,"startNodeId":"wa148","endNodeId":"wa187","rotationAllowed":true,
 "trajectory":{"degree":1,"knotVector":[0,0,1,1],"controlPoints":[{"x":8.9,"y":37.55},{"x":10.48,"y":37.55}]}}]}
JSON
)
mosquitto_pub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 -t "APR/v2/Tuskrobots/98002/order" -m "$ORDER"
echo "заказ отправлен"

for i in $(seq 1 20); do
  sleep 8
  node=$(cat > /tmp/y1.sql <<'SQL'
\pset pager off
select "LastNodeId" from "Agvs" where "SerialNumber"='98002';
SQL
echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/y1.sql 2>/dev/null | grep -v 'Pager usage' | tr -d ' \n')
  echo "  98002 узел: $node"
  [ "$node" = "wa187" ] && break
done

echo "=== 2. уводим 98001 в парковку ==="
curl -s -m 20 -X POST "http://127.0.0.1:$API/api/Order/move-to-parking/98001" -H 'Content-Type: application/json' -d '{}'; echo
for i in $(seq 1 30); do
  sleep 10
  node=$(cat > /tmp/y2.sql <<'SQL'
\pset pager off
select "LastNodeId" from "Agvs" where "SerialNumber"='98001';
SQL
echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/y2.sql 2>/dev/null | grep -v 'Pager usage' | tr -d ' \n')
  echo "  98001 узел: $node"
  [ "$node" = "pa1" ] && break
done

echo "=== 3. итог ==="
cat > /tmp/y3.sql <<'SQL'
\pset pager off
select "SerialNumber","ConnectionState","LastNodeId","CurrentOrderId","Driving","PositionX","PositionY" from "Agvs" order by 1;
select count(*) as active_orders from "vrt_RobotOrder" where "Status" in ('Sent','Accepted','Executing');
select count(*) as active_res from "vrt_Reservation" where "Status" in (1,2);
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/y3.sql 2>/dev/null | grep -v 'Pager usage'
