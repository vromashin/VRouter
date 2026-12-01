#!/bin/bash
S="sudo -S -p '' "
echo "=== auth-ошибки по часам за сутки ==="
echo valex024771 | $S journalctl -u robots.simulator --since "-24 h" -o short-iso --no-pager 2>/dev/null \
  | grep AuthenticationRequiredError | cut -c1-13 | sort | uniq -c | tail -n 26
echo "=== перезапуски симулятора за сутки ==="
echo valex024771 | $S journalctl -u robots.simulator --since "-24 h" -o short-iso --no-pager 2>/dev/null \
  | grep -E 'Started|Stopped|Loaded robot plugin' | tail -n 10
echo "=== проверка токена в WMS.Common ==="
curl -s -o /dev/null -w "GetAll без токена: %{http_code}\n" -m 5 "http://127.0.0.1:5078/api/WMS.Common/v2.0/Robot/GetAll"
TOKEN=$(curl -s -m 5 -X POST "http://127.0.0.1:5000/api/Auth/Login" -H 'Content-Type: application/json' -d '{"login":"admin","password":"admin"}' 2>/dev/null | head -c 200)
echo "ответ логина: ${TOKEN:0:120}"
