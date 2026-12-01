"""Детальный разбор: тело отклонённого переезда, принятой задачи и состояние робота в момент отказа."""

import json
import sys

path = sys.argv[1]
out = sys.argv[2]

orders = {}
states = []

with open(path, encoding="utf-8", errors="replace") as handle:
    for line in handle:
        line = line.rstrip("\n")
        if not line:
            continue
        topic, _, body = line.partition(" ")
        if topic.endswith("/order"):
            try:
                order = json.loads(body)
            except Exception:
                continue
            orders[(order.get("orderId"), order.get("orderUpdateId"))] = order
        elif topic.endswith("/state"):
            try:
                state = json.loads(body)
            except Exception:
                continue
            states.append(state)

lines = []


def emit(text=""):
    lines.append(str(text))


def node_dump(tag, node):
    pos = node.get("nodePosition") or {}
    emit(
        "%s узел %s seq=%s released=%s"
        % (tag, node.get("nodeId"), node.get("sequenceId"), node.get("released"))
    )
    emit(
        "   позиция x=%s y=%s theta=%s devXY=%s devTh=%s"
        % (
            pos.get("x"),
            pos.get("y"),
            pos.get("theta"),
            pos.get("allowedDeviationXY"),
            pos.get("allowedDeviationTheta"),
        )
    )
    for action in node.get("actions") or []:
        params = [
            (p.get("key"), p.get("value")) for p in action.get("actionParameters") or []
        ]
        emit(
            "   действие %s %s %s"
            % (action.get("actionType"), action.get("blockingType"), params)
        )


def edge_dump(tag, edge):
    traj = edge.get("trajectory") or {}
    points = traj.get("controlPoints") or []
    emit(
        "%s ребро seq=%s %s -> %s orient=%s rot=%s degree=%s points=%d первый=%s последний=%s"
        % (
            tag,
            edge.get("sequenceId"),
            edge.get("startNodeId"),
            edge.get("endNodeId"),
            edge.get("orientation"),
            edge.get("rotationAllowed"),
            traj.get("degree"),
            len(points),
            (points[0].get("x"), points[0].get("y")) if points else None,
            (points[-1].get("x"), points[-1].get("y")) if points else None,
        )
    )


for (order_id, update), order in sorted(orders.items(), key=lambda kv: str(kv[0])):
    emit("=" * 80)
    emit("заказ %s update=%s timestamp=%s" % (order_id, update, order.get("timestamp")))
    nodes = order.get("nodes") or []
    edges = order.get("edges") or []
    emit("узлов %d, рёбер %d" % (len(nodes), len(edges)))
    if nodes:
        node_dump("первый", nodes[0])
    if edges:
        edge_dump("первый", edges[0])
    if nodes:
        node_dump("последний", nodes[-1])
    if edges:
        edge_dump("последний", edges[-1])

emit()
emit("=" * 80)
emit("состояния робота перед отказом (последние пять до 18:30:02)")
target = "18:30:0"
for state in states[-8:]:
    pos = state.get("agvPosition") or {}
    acts = state.get("actionStates") or []
    emit(
        "orderId=%s upd=%s driving=%s paused=%s node=%s seq=%s x=%.2f y=%.2f acts=%s errors=%s"
        % (
            state.get("orderId"),
            state.get("orderUpdateId"),
            state.get("driving"),
            state.get("paused"),
            state.get("lastNodeId"),
            state.get("lastNodeSequenceId"),
            pos.get("x", 0),
            pos.get("y", 0),
            [(a.get("actionType"), a.get("actionStatus")) for a in acts[-3:]],
            [e.get("errorDescription") for e in state.get("errors") or []],
        )
    )

with open(out, "w", encoding="utf-8") as handle:
    handle.write("\n".join(lines))
print("разбор записан в", out, "строк", len(lines))
