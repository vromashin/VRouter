#!/bin/bash
S="sudo -S -p '' "
echo "=== выкладка ==="
bash /tmp/deploy_queue.sh > /tmp/deploy-stage3.log 2>&1
tail -3 /tmp/deploy-stage3.log
echo "=== миграция: таблицы и ограничение ==="
cat > /tmp/mig.sql <<'SQL'
\pset pager off
select tablename from pg_tables where tablename in ('vrt_Reservation','vrt_ReservationHistory');
select conname from pg_constraint where conname = 'EX_vrt_Reservation_Resource_Time';
select extname from pg_extension where extname = 'btree_gist';
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/mig.sql 2>&1 | grep -v 'Pager usage'
echo "=== ошибки миграции в журнале ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-3 min" -o cat --no-pager 2>/dev/null \
  | grep -aiE 'migrat|extension|btree|error|fail' | grep -av SELECT | tail -10
