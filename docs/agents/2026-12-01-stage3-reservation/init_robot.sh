#!/bin/bash
S="sudo -S -p '' "
TS=$(date -u '+%Y-%m-%dT%H:%M:%SZ')
PAYLOAD=$(cat <<JSON
{"headerId":1,"timestamp":"$TS","version":"2.1","manufacturer":"Tuskrobots","serialNumber":"98002","actions":[{"actionType":"initPosition","actionId":"init-98002-1","blockingType":"HARD","actionParameters":[{"key":"x","value":11.399},{"key":"y","value":24.5166},{"key":"theta","value":0.0},{"key":"mapId","value":"801"}]}]}
JSON
)
echo "=== публикуем initPosition ==="
mosquitto_pub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 \
  -t "APR/v2/Tuskrobots/98002/instantActions" -m "$PAYLOAD"
sleep 10
echo "=== state 98002 ==="
timeout 25 mosquitto_sub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 -t "APR/v2/Tuskrobots/98002/state" -C 1 2>/dev/null > /tmp/s2.json
python3 - <<'PY'
import json
try:
    d = json.load(open('/tmp/s2.json'))
except Exception as e:
    print('нет state:', e); raise SystemExit
p = d.get('agvPosition') or {}
print('initialized=%s node=%s pos=%.3f,%.3f theta=%.3f actions=%s' % (
    p.get('positionInitialized'), d.get('lastNodeId'), p.get('x',0), p.get('y',0), p.get('theta',0),
    [(a.get('actionType'), a.get('actionStatus')) for a in d.get('actionStates') or []]))
PY
echo "=== Agvs ==="
cat > /tmp/a4.sql <<'SQL'
\pset pager off
select "SerialNumber","ConnectionState","LastNodeId","BatteryCharge","Driving" from "Agvs" order by 1;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/a4.sql 2>/dev/null | grep -v 'Pager usage'
