#!/bin/bash
echo "=== скрипт ещё идёт? ==="
pgrep -af 'runv4.sh' || echo 'нет'
echo "=== результаты ==="
cat /tmp/st4/results.txt 2>/dev/null || echo 'файла результатов нет'
echo "=== каталоги сценариев ==="
ls -1 /tmp/st4 2>/dev/null | head -20
echo "=== время последней записи ==="
ls -la /tmp/st4 2>/dev/null | tail -5
date +%H:%M:%S
