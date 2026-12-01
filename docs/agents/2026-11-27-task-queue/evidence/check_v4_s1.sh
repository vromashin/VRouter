#!/bin/bash
echo "=== строки про ожидание очистки и отказы ==="
grep -aE 'очистк|ORDER_NOT_CLEARED|не принял|освободился после cancelOrder|держит orderId' /tmp/st4/s1/worker.log | tail -40
echo
echo "=== сколько раз ждали и сколько отказов ==="
echo "ожиданий: $(grep -ac 'очистк' /tmp/st4/s1/worker.log)"
echo "отказов: $(grep -ac 'не принял' /tmp/st4/s1/worker.log)"
echo "ORDER_NOT_CLEARED: $(grep -ac 'ORDER_NOT_CLEARED' /tmp/st4/s1/worker.log)"
echo
echo "=== выдачи ==="
grep -a 'выдана роботу' /tmp/st4/s1/worker.log | tail -10
