#!/bin/bash
S="sudo -S -p '' "
API=5231

echo "=== 1. перезапуск симулятора: снимает залипшее состояние роботов ==="
echo valex024771 | $S systemctl stop robots.simulator
sleep 4
echo valex024771 | $S systemctl start robots.simulator
sleep 25

cat > /tmp/v1.sql <<'SQL'
\pset pager off
select "SerialNumber","LastNodeId","CurrentOrderId","Driving","PositionX","PositionY" from "Agvs" order by 1;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/v1.sql 2>/dev/null | grep -v 'Pager usage'

echo "=== 2. ждём, пока оба не будут driving=false ==="
for i in $(seq 1 12); do
  n=$(cat > /tmp/v2.sql <<'SQL'
\pset pager off
select count(*) from "Agvs" where "Driving" = true;
SQL
echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/v2.sql 2>/dev/null | grep -v 'Pager usage' | tr -d ' \n')
  echo "  driving=true: $n"
  [ "$n" = "0" ] && break
  sleep 5
done

echo "=== 3. 98001 в парковку ==="
curl -s -m 20 -X POST "http://127.0.0.1:$API/api/Order/move-to-parking/98001" -H 'Content-Type: application/json' -d '{}'; echo
for i in $(seq 1 30); do
  node=$(cat > /tmp/v3.sql <<'SQL'
\pset pager off
select "LastNodeId" from "Agvs" where "SerialNumber"='98001';
SQL
echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/v3.sql 2>/dev/null | grep -v 'Pager usage' | tr -d ' \n')
  echo "  98001 узел: $node"
  [ "$node" = "pa1" ] && break
  sleep 10
done

echo "=== 4. 98002 в wa57 (после того, как 98001 освободил коридор) ==="
curl -s -m 20 -X POST "http://127.0.0.1:$API/api/Order/move-to-node/98002/wa57" -H 'Content-Type: application/json' -d '{}'; echo
for i in $(seq 1 30); do
  node=$(cat > /tmp/v4.sql <<'SQL'
\pset pager off
select "LastNodeId" from "Agvs" where "SerialNumber"='98002';
SQL
echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/v4.sql 2>/dev/null | grep -v 'Pager usage' | tr -d ' \n')
  echo "  98002 узел: $node"
  [ "$node" = "wa57" ] && break
  sleep 10
done

echo "=== 5. итог ==="
cat > /tmp/v5.sql <<'SQL'
\pset pager off
select "SerialNumber","LastNodeId","CurrentOrderId","Driving","BatteryCharge" from "Agvs" order by 1;
select "OrderId","Status","AgvSerialNumber" from "vrt_RobotOrder"
where "Status" in ('Sent','Accepted','Executing') order by "CreatedAt";
select count(*) as active_res from "vrt_Reservation" where "Status" in (1,2);
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/v5.sql 2>/dev/null | grep -v 'Pager usage'
