#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Добавляет робота в файл состояний симулятора (QSettings, QVariantMap<QString>).

Файл: /opt/rms/ntls.simulator.robotssimulator/RobotsSimulatorStates.ini
QSettings пишет байты строкой с escape-последовательностями: печатный ASCII как есть,
нулевой байт как \\0, остальные как \\xHH. Скрипт дополняет карты Manufacture, lastMapId
и lastNodeId. Числовые карты (lastVolt, lastPos) не трогаются: для них берутся значения
по умолчанию.

Запускать на выключенном сервисе robots.simulator, иначе симулятор перезапишет файл.
"""

import sys

PATH = "/opt/rms/ntls.simulator.robotssimulator/RobotsSimulatorStates.ini"
SERIAL = sys.argv[1] if len(sys.argv) > 1 else "98003"
VALUE = sys.argv[2] if len(sys.argv) > 2 else "Tuskrobots"

NAMED_IN = {"a": 0x07, "b": 0x08, "f": 0x0C, "n": 0x0A, "r": 0x0D, "t": 0x09, "v": 0x0B}


def unescape(text: str) -> bytes:
    out = bytearray()
    index = 0
    while index < len(text):
        char = text[index]
        if char != "\\":
            out += char.encode("latin-1")
            index += 1
            continue

        index += 1
        if index >= len(text):
            out += b"\\"
            break

        marker = text[index]
        index += 1
        if marker == "x":
            digits = ""
            while (
                index < len(text)
                and len(digits) < 2
                and text[index] in "0123456789abcdefABCDEF"
            ):
                digits += text[index]
                index += 1
            out.append(int(digits, 16))
        elif marker in "01234567":
            digits = marker
            while index < len(text) and len(digits) < 3 and text[index] in "01234567":
                digits += text[index]
                index += 1
            out.append(int(digits, 8))
        elif marker in NAMED_IN:
            out.append(NAMED_IN[marker])
        elif marker == "\\":
            out.append(0x5C)
        else:
            out += marker.encode("latin-1")
    return bytes(out)


def escape(payload: bytes) -> str:
    out = []
    for byte in payload:
        if 0x20 <= byte <= 0x7E and byte != 0x5C:
            out.append(chr(byte))
        else:
            out.append("\\x%02x" % byte)
    return "".join(out)


def decode(payload: bytes) -> dict:
    pos = 0

    def take(count):
        nonlocal pos
        chunk = payload[pos : pos + count]
        pos += count
        return chunk

    def u32():
        return int.from_bytes(take(4), "big")

    def qstring():
        return take(u32()).decode("utf-16-be")

    kind = u32()
    if kind != 8:
        raise SystemExit("неожиданный тип контейнера: %d" % kind)

    count = u32()
    result = {}
    for _ in range(count):
        key = qstring()
        value_type = u32()
        if value_type != 10:
            raise SystemExit("неожиданный тип значения: %d" % value_type)
        result[key] = qstring()
    return result


def encode(mapping: dict) -> bytes:
    out = bytearray()
    out += (8).to_bytes(4, "big")
    out += len(mapping).to_bytes(4, "big")
    for key, value in mapping.items():
        raw_key = key.encode("utf-16-be")
        out += len(raw_key).to_bytes(4, "big") + raw_key
        raw_value = value.encode("utf-16-be")
        out += (10).to_bytes(4, "big")
        out += len(raw_value).to_bytes(4, "big") + raw_value
    return bytes(out)


TARGETS = {
    "Manufacture=": VALUE,
    "lastMapId=": "801",
    "lastNodeId=": "",
}

with open(PATH, "rb") as handle:
    text = handle.read().decode("latin-1")

lines = text.splitlines(keepends=True)
touched = []

for index, line in enumerate(lines):
    key = next((name for name in TARGETS if line.startswith(name)), None)
    if key is None:
        continue

    prefix = key + "@Variant("
    body = line[len(prefix) :].rstrip("\n").rstrip("\r")
    if not body.endswith(")"):
        continue

    mapping = decode(unescape(body[:-1]))
    if mapping.get(SERIAL) == TARGETS[key]:
        touched.append(key.rstrip("=") + " без изменений")
        continue

    mapping[SERIAL] = TARGETS[key]
    newline = "\r\n" if line.endswith("\r\n") else "\n"
    lines[index] = prefix + escape(encode(mapping)) + ")" + newline
    touched.append("%s: %d записей" % (key.rstrip("="), len(mapping)))

if not touched:
    raise SystemExit("строки Manufacture не найдена")

print("робот %s: %s" % (SERIAL, ", ".join(touched)))

with open(PATH, "wb") as handle:
    handle.write("".join(lines).encode("latin-1"))
