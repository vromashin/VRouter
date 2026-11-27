#!/bin/bash
S="sudo -S -p '' "
echo "=== журнал воркера за 12 минут (без SQL) ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-12 min" -o cat --no-pager 2>/dev/null \
  | grep -avE 'SELECT |UPDATE |INSERT |FROM |WHERE |LIMIT |VALUES \(' > /tmp/w.log
wc -l /tmp/w.log
echo "--- про очередь и выдачу ---"
grep -aiE 'очеред|выдан|диспетчер|кандидат|освобожд|отмен|DUPLICATE|QUEUE' /tmp/w.log | tail -n 30
echo "--- ошибки ---"
grep -aiE 'ошибка|error|fail|исключ|exception|warn' /tmp/w.log | tail -n 20
echo "--- последние 15 строк ---"
tail -n 15 /tmp/w.log
