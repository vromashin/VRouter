#!/bin/bash
S="sudo -S -p '' "

echo "=== 1. готовим патч для обоих хостов как обычный пользователь ==="
python3 - <<'PY'
import json
src = '/opt/rms/vrp-workers/appsettings.Production.json'
with open(src, encoding='utf-8-sig') as f:
    cfg = json.load(f)
base = (cfg.get('ConnectionStrings') or {}).get('Rms')
if not base:
    raise SystemExit('нет ConnectionStrings:Rms')
tel = base.replace('Database=rms', 'Database=vrp_telemetry')
for host in ('vrp-workers', 'vrp-api'):
    path = '/opt/rms/%s/appsettings.Production.json' % host
    with open(path, encoding='utf-8-sig') as f:
        host_cfg = json.load(f)
    host_cfg.setdefault('Telemetry', {})['ConnectionString'] = tel
    with open('/tmp/%s.json' % host, 'w', encoding='utf-8') as f:
        json.dump(host_cfg, f, ensure_ascii=False, indent=2)
    print(host + ' -> ' + tel.replace('Password=ntls', 'Password=***'))
PY

echo "=== 2. копируем под root ==="
for host in vrp-workers vrp-api; do
  echo valex024771 | $S cp "/tmp/$host.json" "/opt/rms/$host/appsettings.Production.json"
  echo valex024771 | $S chown root:root "/opt/rms/$host/appsettings.Production.json"
done

echo "=== 3. проверка значения в файлах ==="
for host in vrp-workers vrp-api; do
  python3 - "$host" <<'PY'
import json, sys
host = sys.argv[1]
with open('/opt/rms/%s/appsettings.Production.json' % host, encoding='utf-8-sig') as f:
    cfg = json.load(f)
tel = (cfg.get('Telemetry') or {}).get('ConnectionString')
print('%s: %s' % (host, (tel or 'НЕТ').replace('Password=ntls', 'Password=***')))
PY
done

echo "=== 4. перезапуск ==="
echo valex024771 | $S systemctl restart vrp-api vrp-workers
sleep 20
systemctl is-active vrp-api vrp-workers | tr '\n' ' '; echo

echo "=== 5. журнал: телеметрия включилась ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-3 min" -o cat --no-pager 2>/dev/null \
  | grep -aiE 'телеметри|Telemetry|миграц' | tail -10
