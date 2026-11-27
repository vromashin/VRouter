#!/bin/bash
S="sudo -S -p '' "
echo valex024771 | $S -u postgres psql -d rms -f /tmp/dump_plan.sql > /dev/null 2>&1
python3 - <<'PY'
import json

text = open('/tmp/plan14.json', encoding='utf-8', errors='replace').read().strip()
plan = json.loads(text[text.find('{'):])
nodes = plan.get('nodes') or []
edges = plan.get('edges') or []

print('узлы с действиями:')
for node in nodes:
    acts = [(a.get('actionType'), a.get('blockingType'), [
        (p.get('key'), p.get('value')) for p in a.get('actionParameters') or []]) for a in node.get('actions') or []]
    if acts:
        pos = node.get('nodePosition') or {}
        print('  seq=%-3s %-10s x=%.3f y=%.3f th=%s dev=%s/%s' % (
            node.get('sequenceId'), node.get('nodeId'), pos.get('x', 0), pos.get('y', 0),
            pos.get('theta'), pos.get('allowedDeviationXY'), pos.get('allowedDeviationTheta')))
        for act in acts:
            print('     действие', act)

print()
print('первые 8 узлов и рёбер сообщения:')
for node in nodes[:8]:
    pos = node.get('nodePosition') or {}
    print('  seq=%-3s %-10s x=%.3f y=%.3f th=%s' % (
        node.get('sequenceId'), node.get('nodeId'), pos.get('x', 0), pos.get('y', 0), pos.get('theta')))
for edge in edges[:8]:
    traj = edge.get('trajectory') or {}
    first = (traj.get('controlPoints') or [{}])[0]
    last = (traj.get('controlPoints') or [{}])[-1]
    print('  ребро seq=%-3s %s -> %s orient=%s rot=%s points=%s (%.2f,%.2f)->(%.2f,%.2f)' % (
        edge.get('sequenceId'), edge.get('startNodeId'), edge.get('endNodeId'),
        edge.get('orientation'), edge.get('rotationAllowed'), len(traj.get('controlPoints') or []),
        first.get('x', 0), first.get('y', 0), last.get('x', 0), last.get('y', 0)))
PY
