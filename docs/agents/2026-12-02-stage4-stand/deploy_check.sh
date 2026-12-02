#!/bin/bash
S="sudo -S -p '' "
echo "=== выкладка ==="
bash /tmp/deploy_queue.sh > /tmp/deploy-stage4.log 2>&1
tail -3 /tmp/deploy-stage4.log
systemctl is-active vrp-api vrp-workers | tr '\n' ' '; echo
echo "=== миграция этапа 4 ==="
cat > /tmp/m4.sql <<'SQL'
\pset pager off
select tablename from pg_tables where tablename = 'vrt_RouteSegment';
select indexname from pg_indexes where tablename = 'vrt_RouteSegment' order by 1;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/m4.sql 2>&1 | grep -v 'Pager usage'
echo "=== ошибки применения ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-3 min" -o cat --no-pager 2>/dev/null \
  | grep -aiE 'migrat|RouteSegment|error|fail' | grep -avE 'SELECT |INSERT |UPDATE ' | tail -8
echo "=== Segments включены? ==="
curl -s -m 5 http://127.0.0.1:5231/api/tasks/queue; echo
