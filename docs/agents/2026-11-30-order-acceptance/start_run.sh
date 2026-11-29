#!/bin/bash
rm -f /tmp/runv5.log
setsid nohup bash /tmp/launch_v5.sh > /tmp/runv5.log 2>&1 < /dev/null &
sleep 4
if pgrep -f 'launch_v5.sh' > /dev/null; then
  echo 'прогон запущен'
else
  echo 'прогон НЕ запустился'
fi
head -5 /tmp/runv5.log 2>/dev/null
