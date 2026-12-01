#!/bin/bash
S="sudo -S -p '' "
echo "=== строки про диспетчер и кандидатов ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-15 min" -o cat --no-pager 2>/dev/null > /tmp/w2.log
grep -a -c '' /tmp/w2.log
echo "--- Диспетчер ---"
grep -a 'Диспетчер' /tmp/w2.log | tail -n 20
echo "--- подходящего ---"
grep -a 'подходящего' /tmp/w2.log | tail -n 10
echo "--- ВЫДАН/выдан ---"
grep -a 'выдан' /tmp/w2.log | tail -n 10
echo "--- старт воркера: что включено ---"
grep -aE 'Чтение задач|очередь|Отмена задач|Снимок' /tmp/w2.log | tail -n 10
