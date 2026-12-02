\pset pager off
\echo '--- снимок до ---'
select "SerialNumber", "ConnectionState", "LastNodeId", "MapId" from "Agvs";

begin;

insert into "Agvs" (
  "Id", "Manufacturer", "SerialNumber", "AgvType", "Kinematic", "CurrentState",
  "OperatingMode", "BatteryCharge", "BatteryVoltage", "IsCharging", "IsPaused",
  "PositionX", "PositionY", "Theta", "MapId", "LastNodeId", "CurrentOrderId",
  "Velocity", "MaxSpeed", "MaxLoadMass", "HasLoad", "LoadType", "EStopStatus",
  "FieldViolation", "LastUpdateTime", "ConnectionState", "CreatedDate", "UpdatedDate",
  "Weight", "Driving")
select
  gen_random_uuid(), "Manufacturer", '98002', "AgvType", "Kinematic", "CurrentState",
  "OperatingMode", 90.0, "BatteryVoltage", false, false,
  11.3990, 24.5166, 0.0, "MapId", 'wa57', null,
  0, "MaxSpeed", "MaxLoadMass", false, "LoadType", "EStopStatus",
  false, now(), 'OFFLINE', now(), now(),
  "Weight", false
from "Agvs" where "SerialNumber" = '98001';

commit;

\echo '--- после ---'
select "SerialNumber", "ConnectionState", "LastNodeId", "MapId", "BatteryCharge" from "Agvs" order by "SerialNumber";
