#!/bin/bash
S="sudo -S -p '' "
echo "=== строки про WMS-задачи и заказы за прогон ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-40 min" -o cat --no-pager 2>/dev/null \
  | grep -avE 'SELECT |UPDATE |INSERT |FROM |WHERE |LIMIT |VALUES \(' > /tmp/full.log
grep -aE 'a6886a1e|81085237|fd218f9c|Заказ |выдана|TSK:' /tmp/full.log | tail -n 40
echo "=== ошибки ==="
grep -aiE 'ошибка|error|исключ|exception|Failed|warn' /tmp/full.log | grep -av 'TrafficResourceBuilder' | tail -n 25
