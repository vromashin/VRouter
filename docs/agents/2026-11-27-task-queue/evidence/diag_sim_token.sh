#!/bin/bash
S="sudo -S -p '' "
echo "=== сколько auth-ошибок у симулятора за последний час и за сутки ==="
echo valex024771 | $S journalctl -u robots.simulator --since "-60 min" -o cat --no-pager 2>/dev/null | grep -c AuthenticationRequiredError
echo valex024771 | $S journalctl -u robots.simulator --since "-24 h" -o cat --no-pager 2>/dev/null | grep -c AuthenticationRequiredError
echo "=== последние 20 строк без auth-спама ==="
echo valex024771 | $S journalctl -u robots.simulator --since "-3 h" -o cat --no-pager 2>/dev/null | grep -v AuthenticationRequiredError | tail -n 20
echo "=== первая и последняя auth-ошибка ==="
echo valex024771 | $S journalctl -u robots.simulator --since "-24 h" -o short-iso --no-pager 2>/dev/null | grep AuthenticationRequiredError | sed -n '1p;$p'
echo "=== настройки симулятора ==="
cat /opt/rms/ntls.simulator.robotssimulator/RobotsSimulatorSettings.ini 2>/dev/null
echo "=== файлы конфигурации симулятора ==="
ls -la /opt/rms/ntls.simulator.robotssimulator/ 2>/dev/null | head -20
