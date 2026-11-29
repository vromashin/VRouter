#!/bin/bash
pkill -9 -f 'runv5.sh' 2>/dev/null
pkill -9 -f 'launch_v5.sh' 2>/dev/null
pkill -9 -f 'mosquitto_sub.*98001' 2>/dev/null
sleep 2
if pgrep -f 'runv5.sh|launch_v5.sh' > /dev/null; then
  echo 'все еще идут:'
  pgrep -af 'runv5.sh|launch_v5.sh'
else
  echo 'прогон остановлен'
fi
