#!/bin/bash
S="sudo -S -p '' "

echo "=== заказы ==="
cat > /tmp/qs.sql <<'SQL'
\pset pager off
select "OrderId", "Status", "OrderUpdateId", "TargetNodeId", "CreatedAt", "CompletedAt", "FailureReason"
from "vrt_RobotOrder" order by "CreatedAt" desc limit 6;
select "SerialNumber","BatteryCharge","LastNodeId","CurrentOrderId","Driving","PositionX","PositionY" from "Agvs";
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/qs.sql

echo "=== очередь и исполняемые ==="
curl -s -m 5 http://127.0.0.1:5231/api/tasks/queue | head -c 800; echo

echo "=== робот: три выборки ==="
for i in 1 2; do
  timeout 20 mosquitto_sub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 \
    -t "APR/v2/Tuskrobots/98001/state" -C 1 2>/dev/null > /tmp/s$i.json
  python3 - "$i" <<'PY'
import json, sys
try:
    d = json.load(open('/tmp/s%s.json' % sys.argv[1]))
except Exception as error:
    print('нет state:', error); raise SystemExit
p = d.get('agvPosition') or {}
print('  order=%s upd=%s drv=%s node=%s seq=%s x=%.3f y=%.3f th=%.3f errors=%s actions=%s' % (
    d.get('orderId'), d.get('orderUpdateId'), d.get('driving'), d.get('lastNodeId'),
    d.get('lastNodeSequenceId'), p.get('x', 0), p.get('y', 0), p.get('theta', 0),
    [e.get('errorDescription') for e in d.get('errors') or []],
    [(a.get('actionType'), a.get('actionStatus')) for a in d.get('actionStates') or []]))
PY
  sleep 6
done

echo "=== journal воркера: статусы и ошибки 10 минут ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-10 min" -o cat --no-pager 2>/dev/null \
  | grep -aE 'статус |ошибка исполнения|продление|провален|выдана|в очереди WMS' | grep -av SELECT | tail -n 30

echo "=== journal симулятора ==="
echo valex024771 | $S journalctl -u robots.simulator --since "-10 min" -o cat --no-pager 2>/dev/null \
  | grep -av AuthenticationRequiredError | tail -n 15
