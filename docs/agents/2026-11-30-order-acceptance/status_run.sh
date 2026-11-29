#!/bin/bash
# Статус текущего прогона: только по свежим файлам, без чтения старых логов.
S="sudo -S -p '' "
echo "время: $(date '+%d.%m %H:%M:%S')"

RUNLOG=$(ls -t /tmp/run-*.log 2>/dev/null | head -1)
if [ -z "$RUNLOG" ]; then
  echo 'логов прогонов нет'
else
  echo "лог: $RUNLOG"
  head -1 "$RUNLOG"
  grep -aE 'DEPLOY_READY|=====' "$RUNLOG" | tail -3
  RUNID=$(head -1 "$RUNLOG" | sed -n 's/^RUNID=\([0-9-]*\).*/\1/p')
  echo "RUNID=$RUNID"
  cat "/tmp/st5-$RUNID/results.txt" 2>/dev/null || echo 'вердиктов пока нет'
  grep -a RUN_FINISHED "$RUNLOG" || echo 'прогон идет'
fi

echo "=== процессы ==="
pgrep -af 'launch_run.sh|launch_v5.sh' | grep -v pgrep || echo 'прогонов не запущено'
echo "=== очередь и робот ==="
curl -s -m 5 http://127.0.0.1:5231/api/tasks/queue | head -c 200; echo
cat > /tmp/s.sql <<'SQL'
\pset pager off
select "BatteryCharge","LastNodeId","CurrentOrderId","Driving" from "Agvs";
select "OrderId","Status","TargetNodeId","CreatedAt","CompletedAt"
from "vrt_RobotOrder" order by "CreatedAt" desc limit 3;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/s.sql
