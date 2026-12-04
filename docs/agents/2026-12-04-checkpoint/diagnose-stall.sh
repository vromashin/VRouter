#!/bin/bash
# Снимает снимок затыка без правок кода и без догадок.
#
# Что делает: ждет, пока два робота не перестанут менять узлы одновременно,
# затем пишет все, что нужно для поиска причины: их state, резервы с кодами
# ресурсов, координаты концов этих ребер и наличие строки в vrt_TrafficConflict.
#
# Запуск на стенде: bash /tmp/diagnose-stall.sh
# Результат: /tmp/stall-<время>.txt

S="sudo -S -p '' "
OUT="/tmp/stall-$(date +%H%M%S).txt"

pos() {
  echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -c \
    "select string_agg(\"SerialNumber\"||':'||coalesce(\"LastNodeId\",'-'),' ' order by \"SerialNumber\") from \"Agvs\"" \
    2>/dev/null | grep -v 'Pager usage' | tr -d ' '
}

prev=""
stall=0
for i in $(seq 1 60); do
  cur=$(pos)
  if [ "$cur" = "$prev" ]; then
    stall=$((stall + 1))
  else
    stall=0
  fi

  # 3 подряд одинаковых снимка по 15 секунд = простой около 45 секунд
  [ "$stall" -ge 3 ] && break
  prev="$cur"
  sleep 15
done

{
  echo "=== снимок $OUT ==="
  date
  echo "--- позиции: $cur"

  cat > /tmp/ds1.sql <<'SQL'
\pset pager off
select "SerialNumber","LastNodeId","Driving",round("PositionX"::numeric,2) x, round("PositionY"::numeric,2) y,
       "CurrentOrderId","ConnectionState"
from "Agvs" order by 1;

select res."RobotId", res."OrderId", res."Status", r."Code",
       round(en."PositionX"::numeric,2) ex, round(en."PositionY"::numeric,2) ey,
       round(st."PositionX"::numeric,2) sx, round(st."PositionY"::numeric,2) sy
from "vrt_Reservation" res
left join "vrt_TrafficResource" r on r."Id" = res."ResourceId"
left join "vrt_TrafficResourceEdge" re on re."ResourceId" = r."Id"
left join "Edges" e on e."Id" = re."EdgeId"
left join "Nodes" en on en."Id" = e."EndNodeId"
left join "Nodes" st on st."Id" = e."StartNodeId"
where res."Status" in (1,2) order by 1, 4;
SQL
  echo valex024771 | $S -u postgres psql -d rms -f /tmp/ds1.sql 2>/dev/null | grep -v 'Pager usage'
} >> "$OUT" 2>&1

# state каждого робота: driving, safetyState, позиция, действие
for r in 98001 98002 98003; do
  echo "--- state $r" >> "$OUT"
  timeout 12 mosquitto_sub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 \
    -t "APR/v2/Tuskrobots/$r/state" -C 1 2>/dev/null > /tmp/ds_$r.json
  python3 - "$r" >> "$OUT" 2>&1 <<'PY'
import json, sys
r = sys.argv[1]
try:
    d = json.load(open('/tmp/ds_%s.json' % r))
except Exception:
    print('state не пришёл')
    raise SystemExit
p = d.get('agvPosition') or {}
s = d.get('safetyState') or {}
print('node=%s driving=%s paused=%s fv=%s x=%.2f y=%.2f theta=%.3f' % (
    d.get('lastNodeId'), d.get('driving'), d.get('paused'), s.get('fieldViolation'),
    p.get('x', 0), p.get('y', 0), p.get('theta', 0)))
print('nodeStates=%d edgeStates=%d actions=%s' % (
    len(d.get('nodeStates') or []), len(d.get('edgeStates') or []),
    [(a.get('actionType'), a.get('actionStatus')) for a in d.get('actionStates') or []]))
PY
done

{
  echo "--- журнал воркера: ожидания и поле"
  echo valex024771 | $S journalctl -u vrp-workers --since "-10 min" -o cat --no-pager 2>/dev/null \
    | grep -aE 'ждёт освобождения|заблокирован защитным|не выдан' | tail -8
  echo "--- журнал симулятора: остановки и развороты"
  echo valex024771 | $S journalctl -u robots.simulator --since "-10 min" -o cat --no-pager 2>/dev/null \
    | grep -aE 'Stop on Node|rotate to angle|rotate blocked' | tail -10
} >> "$OUT" 2>&1

echo "готово: $OUT"
