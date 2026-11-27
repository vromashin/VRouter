#!/bin/bash
S="sudo -S -p '' "
echo valex024771 | $S -u postgres psql -d rms -f /tmp/dump_plan.sql > /dev/null 2>&1
python3 - <<'PY'
import json

text = open('/tmp/plan14.json', encoding='utf-8', errors='replace').read().strip()
decoder = json.JSONDecoder()
items = []
index = text.find('{')
while index >= 0 and index < len(text):
    try:
        obj, end = decoder.raw_decode(text[index:])
    except Exception:
        break
    items.append(obj)
    index = text.find('{', index + end)

print('сообщений в плане:', len(items))
for number, plan in enumerate(items):
    nodes = plan.get('nodes') or plan.get('Nodes') or []
    edges = plan.get('edges') or plan.get('Edges') or []
    print('--- сообщение %d: update=%s узлов=%d рёбер=%d' % (
        number, plan.get('orderUpdateId'), len(nodes), len(edges)))
    for node in nodes[-5:]:
        pos = node.get('nodePosition') or {}
        acts = [(a.get('actionType'), a.get('blockingType')) for a in node.get('actions') or []]
        print('   узел seq=%-3s %-10s x=%.3f y=%.3f th=%s devXY=%s devTh=%s %s' % (
            node.get('sequenceId'), node.get('nodeId'), pos.get('x', 0), pos.get('y', 0),
            pos.get('theta'), pos.get('allowedDeviationXY'), pos.get('allowedDeviationTheta'), acts))
    for edge in edges[-4:]:
        traj = edge.get('trajectory') or {}
        print('   ребро seq=%-3s %s -> %s orient=%s rot=%s degree=%s points=%s' % (
            edge.get('sequenceId'), edge.get('startNodeId'), edge.get('endNodeId'),
            edge.get('orientation'), edge.get('rotationAllowed'),
            traj.get('degree'), len(traj.get('controlPoints') or [])))
PY
