#!/bin/bash
# Запуск стендовых сценариев с уникальной меткой прогона.
# Правила: один прогон за раз, отдельный лог на прогон, проверка старта по фактам.
S="sudo -S -p '' "
RUNID=$(date '+%Y%m%d-%H%M%S')
LOG=/tmp/run-$RUNID.log
STATE=/tmp/st5-$RUNID
RESULTS=$STATE/results.txt

if pgrep -f 'launch_v5.sh' > /dev/null; then
  echo "ОТКАЗ: прогон уже идет, сначала остановите его"
  pgrep -af 'launch_v5.sh'
  exit 1
fi

mkdir -p "$STATE"
export RUNID LOG STATE RESULTS

cat > /tmp/launch_run.sh <<'LAUNCH'
#!/bin/bash
echo "RUNID=$RUNID START=$(date +%T)"
bash /tmp/deploy_queue.sh > "/tmp/deploy-$RUNID.log" 2>&1
echo "DEPLOY_READY $(date +%T)"
# раннер берет каталог и файл результатов из окружения
sed -e "s#^ST=/tmp/st5#ST=$STATE#" -e "s#^RES=\$ST/results.txt#RES=$RESULTS#" /tmp/run-all-v5.sh > "/tmp/run-$RUNID.sh"
bash "/tmp/run-$RUNID.sh"
echo "RUN_FINISHED $(date +%T) RUNID=$RUNID"
LAUNCH

setsid nohup bash /tmp/launch_run.sh > "$LOG" 2>&1 < /dev/null &
sleep 5

if ! pgrep -f 'launch_run.sh' > /dev/null; then
  echo "ОТКАЗ: прогон не стартовал, лог:"
  cat "$LOG"
  exit 1
fi

echo "RUNID=$RUNID"
echo "LOG=$LOG"
echo "RESULTS=$RESULTS"
echo "--- начало лога ---"
head -5 "$LOG"
