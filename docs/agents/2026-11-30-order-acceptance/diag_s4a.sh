#!/bin/bash
S="sudo -S -p '' "
RID=20261130-162408
ST=/tmp/st-$RID
echo "время: $(date +%T)"
echo "=== робот ==="
cat > /tmp/s1.sql <<'SQL'
\pset pager off
select "BatteryCharge","LastNodeId","CurrentOrderId","Driving" from "Agvs";
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/s1.sql | tail -4
echo "=== С4а: ответы API парковки ==="
for f in "$ST"/s4a/park.json "$ST"/s4a/*.json; do
  [ -f "$f" ] && echo "--- $f" && head -c 300 "$f" && echo
done
echo "=== С4а: очередь ==="
head -c 300 "$ST"/s4a/queue.json 2>/dev/null; echo
echo "=== журнал переездов за 15 мин ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-15 min" -o cat --no-pager 2>/dev/null \
  | grep -aE 'ORD_|переезд|занят|не на узле' | grep -av SELECT | tail -12
echo "=== хвост лога прогона ==="
tail -12 /tmp/run-$RID.log
