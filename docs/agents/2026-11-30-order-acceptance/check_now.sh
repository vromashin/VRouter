#!/bin/bash
S="sudo -S -p '' "
echo "время: $(date '+%H:%M:%S')"
echo "=== процессы ==="
pgrep -af 'verify|runv5|launch' | grep -v pgrep || echo 'нет'
echo "=== робот и заказы ==="
cat > /tmp/s.sql <<'SQL'
\pset pager off
select "BatteryCharge","LastNodeId","CurrentOrderId","Driving" from "Agvs";
select "OrderId","Status","TargetNodeId","FailureReason","CreatedAt","CompletedAt"
from "vrt_RobotOrder" order by "CreatedAt" desc limit 6;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/s.sql
echo "=== очередь ==="
curl -s -m 5 http://127.0.0.1:5231/api/tasks/queue | head -c 250; echo
echo "=== итог точечной проверки ==="
cat /tmp/fix3/timeline.txt 2>/dev/null | tail -12
echo "=== журнал: действия и занятость ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-20 min" -o cat --no-pager 2>/dev/null \
  | grep -aE 'действий|FINISHED|занят|не принял|статус Completed|ORD_' | grep -av SELECT | tail -14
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
print('order=%s driving=%s node=%s errors=%s actions=%s' % (
    d.get('orderId'), d.get('driving'), d.get('lastNodeId'),
    [e.get('errorDescription') for e in d.get('errors') or []],
    [(a.get('actionType'), a.get('actionStatus')) for a in d.get('actionStates') or []][-3:]))
PY
