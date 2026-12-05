#!/bin/bash
# Сборка RobotsSimulator из уже загруженных исходников (без доступа к гиту).
#
# Зачем: стенд не может клонировать git.whsystems.ru, он требует учетные данные
# (fatal: could not read Username for 'https://git.whsystems.ru'). Поэтому исходники
# готовятся на рабочей машине и заливаются архивом.
#
# Ожидает на стенде:
#   /opt/rms/simbuild-src/{robotssimulator,core/vdalogic,core/logic,qtmqtt,components5}
#   core/vdalogic - наш клон с патчем разворота (см. rotate-timeout.patch)
#
# Запуск: setsid nohup bash /tmp/build_simulator_offline.sh > /tmp/simbuild.log 2>&1 &
set -x
S="sudo -S -p '' "
BASE=${BASE:-/opt/rms/simbuild}
SRC=${SRC:-/opt/rms/simbuild-src}

echo "=== место ==="
df -h "$(dirname "$BASE")" | tail -1

echo "=== пакеты ==="
if ! dpkg -s qtbase5-private-dev >/dev/null 2>&1; then
  echo valex024771 | $S apt-get update -qq
  echo valex024771 | $S apt-get install -y --no-install-recommends \
    build-essential qtbase5-dev qtbase5-private-dev libqt5serialport5-dev \
    libqt5opengl5-dev libvulkan-dev glslang-tools
fi

echo "=== исходники ==="
rm -rf "$BASE"
mkdir -p "$BASE/core"
cp -r "$SRC/robotssimulator" "$BASE/robotssimulator"
cp -r "$SRC/core/vdalogic"   "$BASE/core/vdalogic"
cp -r "$SRC/core/logic"      "$BASE/core/logic"
cp -r "$SRC/qtmqtt"          "$BASE/qtmqtt"
cp -r "$SRC/components5"     "$BASE/components5"

echo "=== components5 ==="
mkdir -p "$BASE/components5/build"
( cd "$BASE/components5/build" && qmake .. && make -j"$(nproc)" ) || { echo "COMPONENTS5 FAILED"; }

echo "=== qtmqtt ==="
cd "$BASE/qtmqtt" || exit 1
/usr/lib/qt5/bin/syncqt.pl -version 5.15.15 -outdir "$BASE/qtmqtt" "$BASE/qtmqtt"
qmake qtmqtt.pro && make -j"$(nproc)" sub-src
echo valex024771 | $S make -C src install

echo "=== vulkan sdk (заглушка как в CI) ==="
export VULKAN_SDK=/opt/vulkan-sdk
echo valex024771 | $S mkdir -p "$VULKAN_SDK"
echo valex024771 | $S ln -sfn /usr/include "$VULKAN_SDK/Include"
echo valex024771 | $S ln -sfn "/usr/lib/$(gcc -print-multiarch)" "$VULKAN_SDK/lib"
echo valex024771 | $S ln -sfn /usr/bin "$VULKAN_SDK/bin"

echo "=== simulator ==="
export COMPONENTS5="$BASE/components5"
mkdir -p "$BASE/robotssimulator/build"
cd "$BASE/robotssimulator/build" || exit 1
qmake ../RobotsSimulator.pro && make -j"$(nproc)"

echo "=== assets (без RNS: их сборка требует objnetnode.h, нашим роботам не нужен) ==="
( cd "$BASE/robotssimulator/assets" 2>/dev/null && qmake assets.pro >/dev/null 2>&1 && make -j"$(nproc)" -k >/dev/null 2>&1 ) || true

echo "=== результат ==="
ls -la "$BASE/bin_RobotsSimulator/linux/" 2>/dev/null | head -20
find "$BASE" -name 'RobotsSimulatorService' -newermt '-3 hours' 2>/dev/null
