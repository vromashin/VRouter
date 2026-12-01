#!/bin/bash
S="sudo -S -p '' "
echo "=== заказ, который держит робот ==="
cat > /tmp/q.sql <<'SQL'
\pset pager off
select "OrderId","Status","TargetNodeId","OrderUpdateId","CreatedAt","CompletedAt","FailureReason"
from "vrt_RobotOrder" where "OrderId" = 'TSK:3Z7T2CA6NAD47BNJPKK5AR4CDC';
select "SerialNumber","BatteryCharge","LastNodeId","CurrentOrderId","Driving","IsPaused" from "Agvs";
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/q.sql

echo "=== состояние робота сейчас ==="
timeout 25 mosquitto_sub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 \
  -t "APR/v2/Tuskrobots/98001/state" -C 1 2>/dev/null > /tmp/st.json
python3 - <<'PY'
import json
try:
    d = json.load(open('/tmp/st.json'))
except Exception as e:
    print('state не получен:', e); raise SystemExit
p = d.get('agvPosition') or {}
print('order=%s upd=%s driving=%s node=%s seq=%s x=%.2f y=%.2f th=%.2f' % (
    d.get('orderId'), d.get('orderUpdateId'), d.get('driving'), d.get('lastNodeId'),
    d.get('lastNodeSequenceId'), p.get('x', 0), p.get('y', 0), p.get('theta', 0)))
print('errors:', [e.get('errorDescription') for e in d.get('errors') or []])
print('actions:', [(a.get('actionType'), a.get('actionStatus')) for a in d.get('actionStates') or []])
print('paused:', d.get('paused'), 'newBaseRequest:', d.get('newBaseRequest'))
PY

echo "=== cancelOrder в журнале симулятора ==="
echo valex024771 | $S journalctl -u robots.simulator --since "-60 min" -o cat --no-pager 2>/dev/null \
  | grep -aiE 'cancel|instantActions|order.*state|Discard' | tail -n 15

echo "=== последние строки симулятора ==="
echo valex024771 | $S journalctl -u robots.simulator --since "-30 min" -o cat --no-pager 2>/dev/null \
  | grep -av AuthenticationRequiredError | tail -n 12
