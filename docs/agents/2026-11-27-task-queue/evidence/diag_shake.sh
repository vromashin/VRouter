#!/bin/bash
S="sudo -S -p '' "
echo "=== состояние робота сейчас ==="
for i in 1 2 3; do
  timeout 20 mosquitto_sub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 \
    -t "APR/v2/Tuskrobots/98001/state" -C 1 2>/dev/null > /tmp/st$i.json
  python3 - "$i" <<'PY'
import json, sys
try:
    d = json.load(open('/tmp/st%s.json' % sys.argv[1]))
except Exception as error:
    print('  state не прочитан:', error); raise SystemExit
p = d.get('agvPosition') or {}
print('  #%s order=%s upd=%s driving=%s lastNode=%s seq=%s pos=%.3f/%.3f theta=%.3f init=%s' % (
    sys.argv[1], d.get('orderId'), d.get('orderUpdateId'), d.get('driving'), d.get('lastNodeId'),
    d.get('lastNodeSequenceId'), p.get('x', 0), p.get('y', 0), p.get('theta', 0), p.get('positionInitialized')))
print('     errors:', [e.get('errorDescription') for e in d.get('errors') or []])
print('     actions:', [(a.get('actionType'), a.get('actionStatus')) for a in d.get('actionStates') or []])
PY
  sleep 4
done

echo "=== заказы в БД ==="
cat > /tmp/qs.sql <<'SQL'
\pset pager off
select "OrderId", length("OrderId") as len, "Status", "OrderUpdateId", "TargetNodeId", "FailureReason" from "vrt_RobotOrder" order by "CreatedAt" desc limit 4;
select "SerialNumber","BatteryCharge","LastNodeId","CurrentOrderId","Driving","PositionX","PositionY" from "Agvs";
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/qs.sql

echo "=== очередь ==="
curl -s -m 5 http://127.0.0.1:5231/api/tasks/queue | head -c 500; echo

echo "=== журнал симулятора: последние перегоны ==="
echo valex024771 | $S journalctl -u robots.simulator --since "-6 min" -o cat --no-pager 2>/dev/null \
  | grep -av AuthenticationRequiredError | tail -n 25

echo "=== журнал воркера: заказ и публикации ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-6 min" -o cat --no-pager 2>/dev/null \
  | grep -aE 'Заказ |выдана|в очереди WMS|не принят|возвращ|ошибка' | grep -av SELECT | tail -n 25
