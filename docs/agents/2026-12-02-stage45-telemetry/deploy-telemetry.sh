#!/bin/bash
# Выкладка этапа 4.5 и включение телеметрии в отдельной базе vrp_telemetry.
set -x
S="sudo -S -p '' "
API=5231

echo "=== 1. строка подключения rms из настроек ==="
python3 - <<'PY'
import json
path = '/opt/rms/vrp-workers/appsettings.Production.json'
with open(path, encoding='utf-8-sig') as f:
    cfg = json.load(f)
conn = (cfg.get('ConnectionStrings') or {}).get('Rms') or (cfg.get('ConnectionStrings') or {}).get('Default')
print('CONN_SOURCE=' + (conn or 'НЕТ'))
PY

echo "=== 2. прописываем Telemetry:ConnectionString в оба хоста ==="
for host in vrp-workers vrp-api; do
  echo valex024771 | $S python3 - "$host" <<'PY'
import json, sys
host = sys.argv[1]
path = '/opt/rms/%s/appsettings.Production.json' % host
with open(path, encoding='utf-8-sig') as f:
    cfg = json.load(f)
cs = cfg.setdefault('ConnectionStrings', {})
base = cs.get('Rms') or cs.get('Default')
if not base:
    raise SystemExit('нет строки подключения в ' + path)
tel = base
for old, new in (('Database=rms', 'Database=vrp_telemetry'),
                 ('database=rms', 'database=vrp_telemetry')):
    tel = tel.replace(old, new)
cfg.setdefault('Telemetry', {})['ConnectionString'] = tel
cfg['Telemetry']['ScenarioId'] = None
with open(path, 'w', encoding='utf-8') as f:
    json.dump(cfg, f, ensure_ascii=False, indent=2)
print(host + ': ' + tel.replace('Password=ntls', 'Password=***'))
PY
done

echo "=== 3. перезапуск и проверка старта ==="
echo valex024771 | $S systemctl restart vrp-api vrp-workers
sleep 20
systemctl is-active vrp-api vrp-workers | tr '\n' ' '; echo
echo "=== 4. таблицы телеметрии ==="
cat > /tmp/t1.sql <<'SQL'
\pset pager off
select tablename from pg_tables where schemaname='public' and tablename like 'vrt_Telemetry%' order by 1;
select viewname from pg_views where schemaname='public' and viewname like 'vw_Telemetry%' order by 1;
SQL
echo valex024771 | $S -u postgres psql -d vrp_telemetry -f /tmp/t1.sql 2>/dev/null | grep -v 'Pager usage'
echo "=== 5. журнал телеметрии ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-3 min" -o cat --no-pager 2>/dev/null \
  | grep -aiE 'телеметри|Telemetry' | tail -8
