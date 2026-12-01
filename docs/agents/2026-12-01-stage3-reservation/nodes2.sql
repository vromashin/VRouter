\pset pager off
select n."NodeId", n."PositionX", n."PositionY", n."Theta", n."MapId"
from "Nodes" n
where n."NodeId" in ('wa57', 'wa58')
order by 1;
