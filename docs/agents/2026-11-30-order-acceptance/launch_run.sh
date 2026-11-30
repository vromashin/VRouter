#!/bin/bash
# Запуск стендового прогона с уникальной меткой. Код сервиса не менялся, деплой не нужен.
RUNID=$(date '+%Y%m%d-%H%M%S')
LOG="/tmp/run-$RUNID.log"
STATE="/tmp/st-$RUNID"
RESULTS="$STATE/results.txt"

if pgrep -f 'run-all-v5.sh|launch_run.sh' > /dev/null; then
  echo 'ОТКАЗ: прогон уже идет'
  pgrep -af 'run-all-v5.sh|launch_run.sh'
  exit 1
fi

if ! curl -s -m 5 http://127.0.0.1:5231/api/tasks/queue > /dev/null; then
  echo 'ОТКАЗ: API не отвечает'
  exit 1
fi

BUSY=$(curl -s -m 5 http://127.0.0.1:5231/api/tasks/queue | python3 -c "
import json,sys
try: d=json.load(sys.stdin)
except Exception: print(-1); raise SystemExit
print(d.get('count',0)+len(d.get('robots') or []))")
if [ "$BUSY" != "0" ]; then
  echo "ОТКАЗ: очередь не пуста ($BUSY)"
  exit 1
fi

mkdir -p "$STATE"

sed -e "s#^ST=/tmp/st5#ST=$STATE#" \
    -e "s#^RES=\$ST/results.txt#RES=$RESULTS#" \
    /tmp/run-all-v5.sh > "/tmp/run-$RUNID.sh"

cat > "/tmp/launch-$RUNID.sh" <<EOF
#!/bin/bash
echo "RUNID=$RUNID START=\$(date +%T)"
bash /tmp/run-$RUNID.sh
echo "RUN_FINISHED \$(date +%T) RUNID=$RUNID"
EOF

setsid nohup bash "/tmp/launch-$RUNID.sh" > "$LOG" 2>&1 < /dev/null &
sleep 6

if ! pgrep -f "launch-$RUNID.sh" > /dev/null; then
  echo 'ОТКАЗ: прогон не стартовал'
  cat "$LOG"
  exit 1
fi

echo "RUNID=$RUNID"
echo "LOG=$LOG"
echo "RESULTS=$RESULTS"
head -3 "$LOG"
