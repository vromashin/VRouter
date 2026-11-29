#!/bin/bash
S="sudo -S -p '' "
echo "время: $(date '+%H:%M:%S')"
echo "=== процесс прогона ==="
pgrep -af 'launch_v5|runv5' || echo 'прогон не идет'
echo "=== сценарий ==="
grep -aE '=====' /tmp/runv5.log | tail -2
echo "=== вердикты ==="
cat /tmp/st5/results.txt 2>/dev/null
echo "=== робот и заказы ==="
cat > /tmp/s.sql <<'SQL'
\pset pager off
select "BatteryCharge","LastNodeId","CurrentOrderId","Driving" from "Agvs";
select "OrderId","Status","TargetNodeId","FailureReason","CreatedAt"
from "vrt_RobotOrder" order by "CreatedAt" desc limit 4;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/s.sql
echo "=== очередь ==="
curl -s -m 5 http://127.0.0.1:5231/api/tasks/queue | head -c 300; echo
echo "=== состояние робота ==="
timeout 20 mosquitto_sub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 \
  -t "APR/v2/Tuskrobots/98001/state" -C 1 2>/dev/null > /tmp/st.json
python3 - <<'PY'
import json
try:
    d = json.load(open('/tmp/st.json'))
except Exception as e:
    print('нет state:', e); raise SystemExit
p = d.get('agvPosition') or {}
print('order=%s upd=%s driving=%s node=%s seq=%s x=%.2f y=%.2f' % (
    d.get('orderId'), d.get('orderUpdateId'), d.get('driving'), d.get('lastNodeId'),
    d.get('lastNodeSequenceId'), p.get('x',0), p.get('y',0)))
print('errors:', [e.get('errorDescription') for e in d.get('errors') or []])
print('actions:', [(a.get('actionType'), a.get('actionStatus')) for a in d.get('actionStates') or []][-4:])
PY
echo "=== журнал воркера: последние 12 значимых строк ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-15 min" -o cat --no-pager 2>/dev/null \
  | grep -aE 'занят|ожидание|выдана|не принял|статус |ORD_|not FINISHED' | grep -av SELECT | tail -12
echo "=== журнал симулятора: последние 8 строк ==="
echo valex024771 | $S journalctl -u robots.simulator --since "-15 min" -o cat --no-pager 2>/dev/null \
  | grep -av AuthenticationRequiredError | tail -8
