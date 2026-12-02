\pset pager off
\echo '--- до ---'
select "SerialNumber", "ConnectionState", "LastNodeId" from "Agvs" order by 1;

update "Agvs" set "ConnectionState" = 'ONLINE', "UpdatedDate" = now()
where "SerialNumber" = '98002';

\echo '--- после ---'
select "SerialNumber", "ConnectionState", "LastNodeId", "BatteryCharge", "Driving" from "Agvs" order by 1;
