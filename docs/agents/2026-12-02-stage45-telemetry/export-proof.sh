#!/bin/bash
OUT=/tmp/export45
mkdir -p "$OUT"
rm -f "$OUT"/*.csv

# то же подключение, что прописано в Telemetry:ConnectionString (пользователь rms)
export PGPASSWORD=ntls
CONN="-h 127.0.0.1 -p 5432 -U rms -d vrp_telemetry"

echo "=== выгрузка тем же способом, что в scripts/export-telemetry.ps1 (клиентский COPY) ==="
psql $CONN -c "\copy (select * from public.\"vw_TelemetryOrder\" order by \"CreatedAt\") to '$OUT/orders.csv' with (format csv, header true)" 2>&1
psql $CONN -c "\copy (select * from public.\"vw_TelemetryScenarioSummary\") to '$OUT/summary.csv' with (format csv, header true)" 2>&1
psql $CONN -c "\copy (select * from public.\"vw_TelemetryMetric\") to '$OUT/metric.csv' with (format csv, header true)" 2>&1

echo "=== что выгрузилось ==="
for f in orders summary metric; do
  path="$OUT/$f.csv"
  if [ -f "$path" ]; then
    echo "$f.csv: $(wc -l < "$path") строк, $(wc -c < "$path") байт"
  else
    echo "$f.csv: НЕТ ФАЙЛА"
  fi
done

echo "=== шапка orders.csv ==="
head -1 "$OUT/orders.csv" | cut -c1-300
echo "=== первая строка данных ==="
sed -n '2p' "$OUT/orders.csv" | cut -c1-300

echo "=== сверка количества ==="
psql $CONN -tAc "select 'в базе заказов: ' || count(*) from public.\"vrt_TelemetryOrder\"" 2>&1
echo "в файле строк данных: $(( $(wc -l < "$OUT/orders.csv") - 1 ))"

tar -czf /tmp/export45.tgz -C "$OUT" .
ls -la /tmp/export45.tgz
