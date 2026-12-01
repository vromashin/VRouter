\pset pager off
select "NodeId", "PositionX", "PositionY", "Theta"
from "Nodes"
where "MapId" = '801' and "NodeId" in ('wa57', 'wa58')
order by 1;
