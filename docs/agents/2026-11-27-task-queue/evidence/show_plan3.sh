#!/bin/bash
S="sudo -S -p '' "
echo valex024771 | $S -u postgres psql -d rms -f /tmp/dump_plan.sql > /dev/null 2>&1
python3 - <<'PY'
import json

text = open('/tmp/plan14.json', encoding='utf-8', errors='replace').read().strip()
start = text.find('{')
plan, _ = json.JSONDecoder().raw_decode(text[start:])
nodes = plan.get('nodes') or []
edges = plan.get('edges') or []

print('узлы с действиями:')
for node in nodes:
    acts = node.get('actions') or []
    if not acts:
        continue
    pos = node.get('nodePosition') or {}
    print('  seq=%-3s %-10s x=%.3f y=%.3f th=%s dev=%s/%s' % (
        node.get('sequenceId'), node.get('nodeId'), pos.get('x', 0), pos.get('y', 0),
        pos.get('theta'), pos.get('allowedDeviationXY'), pos.get('allowedDeviationTheta')))
    for action in acts:
        params = [(p.get('key'), p.get('value')) for p in action.get('actionParameters') or []]
        print('     действие', action.get('actionType'), action.get('blockingType'), params)

print()
print('первые узлы и рёбра:')
for node in nodes[:8]:
    pos = node.get('nodePosition') or {}
    print('  seq=%-3s %-10s x=%.3f y=%.3f th=%s' % (
        node.get('sequenceId'), node.get('nodeId'), pos.get('x', 0), pos.get('y', 0), pos.get('theta')))
for edge in edges[:8]:
    points = (edge.get('trajectory') or {}).get('controlPoints') or []
    first = points[0] if points else {}
    last = points[-1] if points else {}
    print('  ребро seq=%-3s %s -> %s orient=%s rot=%s points=%d (%.2f,%.2f)->(%.2f,%.2f)' % (
        edge.get('sequenceId'), edge.get('startNodeId'), edge.get('endNodeId'),
        edge.get('orientation'), edge.get('rotationAllowed'), len(points),
        first.get('x', 0), first.get('y', 0), last.get('x', 0), last.get('y', 0)))
PY
