#!/bin/bash
S="sudo -S -p '' "
echo "время: $(date +%T)"
echo "=== очередь ==="
curl -s -m 5 http://127.0.0.1:5231/api/tasks/queue; echo
echo "=== робот ==="
cat > /tmp/sz.sql <<'SQL'
\pset pager off
select "BatteryCharge","IsCharging","LastNodeId","CurrentOrderId","Driving" from "Agvs";
SQL
echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/sz.sql | grep -v 'Pager usage'
echo "=== состояние робота ==="
timeout 20 mosquitto_sub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 \
  -t "APR/v2/Tuskrobots/98001/state" -C 1 2>/dev/null > /tmp/st.json
python3 - <<'PY'
import json
try:
    d = json.load(open('/tmp/st.json'))
except Exception as e:
    print('нет state:', e); raise SystemExit
b = d.get('batteryState') or {}
print('order=%s driving=%s node=%s battery=%.1f charging=%s actions=%s errors=%s' % (
    d.get('orderId'), d.get('driving'), d.get('lastNodeId'), b.get('batteryCharge', 0),
    b.get('charging'), [(a.get('actionType'), a.get('actionStatus')) for a in d.get('actionStates') or []][-3:],
    [e.get('errorDescription') for e in d.get('errors') or []]))
PY
echo "=== журнал по задаче 5caa2fc8 и занятости ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-40 min" -o cat --no-pager 2>/dev/null \
  | grep -aE '5caa2fc8|занят|заряд|stopCharging|выдана' | grep -av SELECT | tail -14
