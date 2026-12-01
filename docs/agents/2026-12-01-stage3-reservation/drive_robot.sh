#!/bin/bash
S="sudo -S -p '' "
TS=$(date -u '+%Y-%m-%dT%H:%M:%SZ')

echo "=== initPosition точно в wa57 ==="
INIT=$(cat <<JSON
{"headerId":3,"timestamp":"$TS","version":"2.1","manufacturer":"Tuskrobots","serialNumber":"98002","actions":[{"actionType":"initPosition","actionId":"init-98002-2","blockingType":"HARD","actionParameters":[{"key":"x","value":11.39},{"key":"y","value":24.42},{"key":"theta","value":0.0},{"key":"mapId","value":"801"}]}]}
JSON
)
mosquitto_pub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 \
  -t "APR/v2/Tuskrobots/98002/instantActions" -m "$INIT"
sleep 5

echo "=== короткий заказ wa57 -> wa58, чтобы робот встал на узел ==="
ORDER=$(cat <<JSON
{"headerId":4,"timestamp":"$TS","version":"2.1","manufacturer":"Tuskrobots","serialNumber":"98002","orderId":"SIMINIT-98002","orderUpdateId":0,
"nodes":[
{"nodeId":"wa57","sequenceId":0,"released":true,"nodePosition":{"x":11.39,"y":24.42,"theta":0,"mapId":"801","allowedDeviationXY":0.3,"allowedDeviationTheta":3.14},"actions":[]},
{"nodeId":"wa58","sequenceId":2,"released":true,"nodePosition":{"x":11.39,"y":25.29,"theta":0,"mapId":"801","allowedDeviationXY":0.3,"allowedDeviationTheta":3.14},"actions":[]}],
"edges":[
{"edgeId":"sim-wa57-wa58","sequenceId":1,"released":true,"startNodeId":"wa57","endNodeId":"wa58","rotationAllowed":true,
 "trajectory":{"degree":1,"knotVector":[0,0,1,1],"controlPoints":[{"x":11.39,"y":24.42},{"x":11.39,"y":25.29}]}}]}
JSON
)
mosquitto_pub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 \
  -t "APR/v2/Tuskrobots/98002/order" -m "$ORDER"

for i in $(seq 1 12); do
  sleep 10
  timeout 20 mosquitto_sub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 \
    -t "APR/v2/Tuskrobots/98002/state" -C 1 2>/dev/null > /tmp/s2.json
  python3 - <<'PY'
import json
try:
    d = json.load(open('/tmp/s2.json'))
except Exception:
    print('  нет state'); raise SystemExit
p = d.get('agvPosition') or {}
print('  init=%s node=%s pos=%.2f,%.2f driving=%s order=%s' % (
    p.get('positionInitialized'), d.get('lastNodeId'), p.get('x',0), p.get('y',0),
    d.get('driving'), d.get('orderId')))
PY
  node=$(python3 -c "
import json
try: d=json.load(open('/tmp/s2.json'))
except Exception: print('')
else: print(d.get('lastNodeId') or '')" 2>/dev/null)
  [ -n "$node" ] && break
done

echo "=== Agvs ==="
cat > /tmp/a5.sql <<'SQL'
\pset pager off
select "SerialNumber","ConnectionState","LastNodeId","Driving" from "Agvs" order by 1;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/a5.sql 2>/dev/null | grep -v 'Pager usage'
