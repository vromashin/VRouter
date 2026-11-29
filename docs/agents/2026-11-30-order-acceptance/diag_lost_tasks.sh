#!/bin/bash
S="sudo -S -p '' "
echo "=== состояние сервиса ==="
systemctl show vrp-workers -p ActiveState -p SubState -p NRestarts -p ExecMainStartTimestamp
echo "=== последние падения/ошибки воркера ==="
echo valex024771 | $S journalctl -u vrp-workers --since "2026-11-29 19:45:00" -o short-iso --no-pager 2>/dev/null \
  | grep -aiE 'Unhandled|exception|fail:|crash|Stopping|Started|Killed|oom|signal' | grep -avE 'SELECT ' | tail -20
echo "=== все строки за 19:50-20:05, только текст без SQL ==="
echo valex024771 | $S journalctl -u vrp-workers --since "2026-11-29 19:50:00" --until "2026-11-29 20:06:00" -o cat --no-pager 2>/dev/null \
  | grep -avE 'Executed DbCommand|^\s*SELECT|^\s*FROM|^\s*WHERE|^\s*ORDER BY|^\s*LIMIT|^\s*UPDATE|^\s*INSERT|^\s*DELETE|^\s*VALUES|^\s*SET ' | tail -40
