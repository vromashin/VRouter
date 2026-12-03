#!/bin/bash
# Выкладка очереди задач и подготовка стенда. Настройки кладем в appsettings.Production.json:
# он не входит в архив выкладки и переживает обновления.
set -x
S="sudo -S -p '' "
B=$(date +%s)

echo "=== бэкап и выкладка ==="
echo valex024771 | $S tar -czf /tmp/bk-workers-$B.tgz -C /opt/rms/vrp-workers .
echo valex024771 | $S tar -czf /tmp/bk-api-$B.tgz -C /opt/rms/vrp-api .
echo valex024771 | $S systemctl stop vrp-api vrp-workers
sleep 2
echo valex024771 | $S tar -xzf /tmp/workers.tgz -C /opt/rms/vrp-workers
echo valex024771 | $S tar -xzf /tmp/api.tgz -C /opt/rms/vrp-api

echo "=== настройки очереди и Kafka ==="
python3 - <<'PY'
import json, os

def patch(path, mutate):
    cfg = {}
    if os.path.exists(path):
        for enc in ('utf-8-sig', 'utf-8'):
            try:
                cfg = json.load(open(path, encoding=enc))
                break
            except Exception:
                cfg = {}
    mutate(cfg)
    with open('/tmp/patched.json', 'w', encoding='utf-8') as f:
        json.dump(cfg, f, ensure_ascii=False, indent=2)
    print('готово для', path)

def workers(cfg):
    routing = cfg.setdefault('Routing', {})
    routing['TaskQueue'] = {
        'MaxQueueLength': 200,
        'AgingAfterMinutes': 10,
        'AgingStep': 1,
        'MinEffectivePriority': -1000,
        'MaxWaitMinutes': 30,
        'SnapshotPort': 5321,
    }
    kafka = cfg.setdefault('Kafka', {})
    kafka.setdefault('TaskEventsTopic', 'tasks-events')
    kafka.setdefault('CancellationGroupId', 'vrp-fleet-cancel')

    # Стенд: таймауты короче боевых, иначе застрявший робот держит остальных десять минут.
    order = routing.setdefault('Order', {})
    order['ProgressTimeoutSeconds'] = 120
    order['StateSilenceSeconds'] = 120
    order['AcceptTimeoutSeconds'] = 30
    order['TrafficWaitAlarmSeconds'] = 60
    order['TrafficWaitMaxSeconds'] = 300
    order['QuarantineSeconds'] = 120

    # Радиус зоны разворота: 1.4 м покрывает соседние узлы коридора (wa64 - wo-1-6 : 1.33 м).
    routing.setdefault('Traffic', {})['RotationRadiusOverrideMeters'] = 1.4

    reservation = routing.setdefault('Reservation', {})
    reservation['WatchdogSeconds'] = 10
    reservation['DeadlockCheckSeconds'] = 10
    reservation['DeadlockPersistSeconds'] = 20
    reservation['WaitStaleSeconds'] = 120

patch('/opt/rms/vrp-workers/appsettings.Production.json', workers)
PY
echo valex024771 | $S cp /tmp/patched.json /opt/rms/vrp-workers/appsettings.Production.json
echo valex024771 | $S chown root:root /opt/rms/vrp-workers/appsettings.Production.json

echo "=== запуск ==="
echo valex024771 | $S systemctl start vrp-api vrp-workers
sleep 18
echo "api=$(systemctl is-active vrp-api) workers=$(systemctl is-active vrp-workers)"

echo "=== снимок очереди доступен? ==="
curl -s -m 5 "http://127.0.0.1:5321/queue" | head -c 300; echo
curl -s -m 5 "http://127.0.0.1:5231/api/tasks/queue" | head -c 300; echo
