"""Разбор захвата MQTT: сравнение тел VDA-заказов (задача WMS против переезда)."""

import json
import sys

path = sys.argv[1] if len(sys.argv) > 1 else "mqtt.log"

orders = {}
states = 0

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
            key = (order.get("orderId"), order.get("orderUpdateId"))
            orders[key] = order
        elif topic.endswith("/state"):
            states += 1

print("сообщений state в захвате:", states)
print("тел заказов:", len(orders))
print()


def describe(order):
    nodes = order.get("nodes") or []
    edges = order.get("edges") or []
    seqs = [n.get("sequenceId") for n in nodes if isinstance(n.get("sequenceId"), int)]
    steps = {b - a for a, b in zip(seqs, seqs[1:])}
    actions = []
    for node in nodes:
        for action in node.get("actions") or []:
            actions.append(
                (
                    node.get("nodeId"),
                    action.get("actionType"),
                    action.get("blockingType"),
                )
            )
    return {
        "id": order.get("orderId"),
        "update": order.get("orderUpdateId"),
        "nodes": len(nodes),
        "edges": len(edges),
        "seq_min": min(seqs) if seqs else None,
        "seq_max": max(seqs) if seqs else None,
        "steps": sorted(steps),
        "first": (nodes[0].get("nodeId"), nodes[0].get("sequenceId"))
        if nodes
        else None,
        "last": (nodes[-1].get("nodeId"), nodes[-1].get("sequenceId"))
        if nodes
        else None,
        "actions": actions,
        "top_keys": sorted(order.keys()),
    }


rows = []
for (order_id, update), order in sorted(orders.items(), key=lambda kv: str(kv[0])):
    info = describe(order)
    rows.append((order_id, info))

for order_id, info in rows:
    print("=" * 70)
    print(
        "orderId:",
        info["id"],
        "update:",
        info["update"],
        "тип:",
        (info["id"] or "")[:3],
    )
    print(
        "  узлов %d, рёбер %d, sequenceId %s..%s, шаг %s"
        % (
            info["nodes"],
            info["edges"],
            info["seq_min"],
            info["seq_max"],
            info["steps"],
        )
    )
    print("  первый узел", info["first"], "последний", info["last"])
    print("  действия:", info["actions"])
    print("  ключи верхнего уровня:", info["top_keys"])

# Разбор последнего узла для каждого заказа: там находится целевое действие
print()
print("=" * 70)
print("последний узел подробно (позиция, допуски, параметры действий)")
for order_id, info in rows:
    order = orders[(order_id, info["update"])]
    nodes = order.get("nodes") or []
    if not nodes:
        continue
    node = nodes[-1]
    pos = node.get("nodePosition") or {}
    print("-" * 70)
    print(info["id"], "update", info["update"], "→ узел", node.get("nodeId"))
    print(
        "  позиция: x=%s y=%s theta=%s devXY=%s devTh=%s"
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
        print(
            "  действие %s %s %s"
            % (action.get("actionType"), action.get("blockingType"), params)
        )

# Прямое сравнение TSK и ORD, если оба есть
tsk = [info for oid, info in rows if str(oid or "").startswith("TSK:")]
ord_ = [info for oid, info in rows if str(oid or "").startswith("ORD_")]
print()
print("=" * 70)
print("сводка: задач TSK %d, переездов ORD %d" % (len(tsk), len(ord_)))
if tsk and ord_:
    a, b = tsk[-1], ord_[-1]
    print(
        "задача  :",
        a["id"],
        "update",
        a["update"],
        "узлов",
        a["nodes"],
        "первый",
        a["first"],
        "последний",
        a["last"],
    )
    print(
        "переезд :",
        b["id"],
        "update",
        b["update"],
        "узлов",
        b["nodes"],
        "первый",
        b["first"],
        "последний",
        b["last"],
    )
    print("разница ключей:", set(a["top_keys"]) ^ set(b["top_keys"]))
