#!/bin/bash
S="sudo -S -p '' "
echo "=== выборка состояния 20 секунд, раз в секунду ==="
timeout 30 mosquitto_sub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 \
  -t "APR/v2/Tuskrobots/98001/state" -C 20 2>/dev/null > /tmp/trace.log
python3 - <<'PY'
import json
prev = None
for line in open('/tmp/trace.log', encoding='utf-8', errors='replace'):
    line = line.strip()
    if not line:
        continue
    try:
        d = json.loads(line)
    except Exception:
        continue
    p = d.get('agvPosition') or {}
    x, y, t = p.get('x', 0), p.get('y', 0), p.get('theta', 0)
    speed = d.get('velocity') or {}
    v = speed.get('vx', 0) if isinstance(speed, dict) else 0
    w = speed.get('omega', 0) if isinstance(speed, dict) else 0
    print('node=%-10s seq=%-3s drv=%-5s x=%.3f y=%.3f th=%.3f v=%.2f w=%.2f' % (
        d.get('lastNodeId'), d.get('lastNodeSequenceId'), d.get('driving'), x, y, t, v, w))
    prev = (x, y, t)
PY
echo "=== ошибки робота за 5 минут ==="
timeout 20 mosquitto_sub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 \
  -t "APR/v2/Tuskrobots/98001/state" -C 1 2>/dev/null | python3 -c "import json,sys;d=json.load(sys.stdin);print([e.get('errorDescription') for e in d.get('errors') or []])"
echo "=== заказ и очередь ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-3 min" -o cat --no-pager 2>/dev/null | grep -aE 'статус Completed|статус Failed|продление|выполнена' | tail -n 5
