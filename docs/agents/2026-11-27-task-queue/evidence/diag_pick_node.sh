#!/bin/bash
S="sudo -S -p '' "
echo "=== координаты узлов ==="
cat > /tmp/qn.sql <<'SQL'
\pset pager off
select "NodeId","NodeType","PositionX","PositionY","Theta" from "Nodes"
where "NodeId" in ('wo-3-1','wa104','wa185','wo-2-7') order by "NodeId";
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/qn.sql

echo "=== план заказа: последние узлы и рёбра ==="
cat > /tmp/qp.sql <<'SQL'
\pset pager off
\pset tuples_only on
select "PlanJson" from "vrt_RobotOrder"
where "OrderId" = 'TSK:afc945c645f04cadb412be34e276';
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/qp.sql > /tmp/plan.txt 2>/dev/null

python3 - <<'PY'
import json

text = open('/tmp/plan.txt', encoding='utf-8', errors='replace').read().strip()
try:
    plan = json.loads(text)
except Exception as error:
    print('план не разобран:', error)
    raise SystemExit

nodes = plan.get('nodes') or plan.get('Nodes') or []
edges = plan.get('edges') or plan.get('Edges') or []
print('узлов:', len(nodes), 'рёбер:', len(edges))
for node in nodes[-6:]:
    print('узел seq=%s %s x=%.3f y=%.3f theta=%s dev=%s/%s' % (
        node.get('sequenceId'), node.get('nodeId'),
        (node.get('nodePosition') or {}).get('x', 0),
        (node.get('nodePosition') or {}).get('y', 0),
        (node.get('nodePosition') or {}).get('theta'),
        (node.get('nodePosition') or {}).get('allowedDeviationXY'),
        (node.get('nodePosition') or {}).get('allowedDeviationTheta')))
for edge in edges[-4:]:
    print('ребро seq=%s %s -> %s orient=%s orientType=%s rot=%s' % (
        edge.get('sequenceId'), edge.get('startNodeId'), edge.get('endNodeId'),
        edge.get('orientation'), edge.get('orientationType'), edge.get('rotationAllowed')))
PY
