#!/bin/bash
echo "время: $(date '+%d.%m %H:%M')"
pgrep -af 'runv5|launch_v5|rpk topic consume|mosquitto_sub' || echo 'отладочных процессов нет'
for u in robots.simulator vrp-api vrp-workers; do
  printf '%s=%s ' "$u" "$(systemctl is-active "$u")"
done
echo
cat > /tmp/s.sql <<'SQL'
\pset pager off
select "BatteryCharge","LastNodeId","CurrentOrderId" from "Agvs";
SQL
echo valex024771 | sudo -S -p '' -u postgres psql -d rms -f /tmp/s.sql 2>/dev/null | tail -3
curl -s -m 5 http://127.0.0.1:5231/api/tasks/queue | head -c 150; echo
