#!/bin/bash
S="sudo -S -p '' "
echo "=== заказы за прогон ==="
cat > /tmp/q1.sql <<'SQL'
\pset pager off
select "OrderId","Status","TargetNodeId","FailureReason","CreatedAt","CompletedAt"
from "vrt_RobotOrder" where "CreatedAt" > now() - interval '90 minutes'
order by "CreatedAt" desc limit 25;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/q1.sql

echo "=== NO_ACCEPT в журнале ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-90 min" -o cat --no-pager 2>/dev/null \
  | grep -aB2 -A2 'NO_ACCEPT' | grep -avE 'SELECT |UPDATE |INSERT |FROM |WHERE |LIMIT ' | tail -n 40

echo "=== не принял заказ ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-90 min" -o cat --no-pager 2>/dev/null \
  | grep -a 'не принял заказ' | tail -n 10

echo "=== блокировка робота ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-90 min" -o cat --no-pager 2>/dev/null \
  | grep -aiE 'блокировк|занят' | grep -av SELECT | tail -n 10

echo "=== автоzарядка и парковка: решения ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-90 min" -o cat --no-pager 2>/dev/null \
  | grep -aE 'Автопереезд|переезд|заряд|парков' | grep -avE 'SELECT |Executed' | tail -n 25
