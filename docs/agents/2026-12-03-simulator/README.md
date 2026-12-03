# Симулятор роботов: сборка, выкладка на стенд, правка разворота

Как собрать `RobotsSimulator` и выложить его на стенд 131. Записано, чтобы не искать заново.
Дата: 2026-12-03.

## Что где лежит

| Что | Где |
| --- | --- |
| Стенд | `vr@192.168.89.131`, сервис `robots.simulator`, каталог `/opt/rms/ntls.simulator.robotssimulator` |
| Состояние роботов | `/opt/rms/ntls.simulator.robotssimulator/RobotsSimulatorStates.ini` (QSettings) |
| Список роботов на стенде | таблица `Agvs` в базе `rms`: симулятор забирает роботов через API WMS |
| **Свой клон (рабочий)** | `C:\Projects\VRP-Simulator`: `robotssimulator` ветка `vrp`, `core/vdalogic` ветка `vrp-rotate-timeout` |
| Копия репозитория для справки | `C:\temp\robotssimulator` (ветка master) |
| Рабочее дерево старой сборки | `C:\temp\sim-src` (`logic`, `qtmqtt`, `sim`, `vdalogic`) |

Логика VDA5050 (в том числе повороты и траектории) живет в отдельном репозитории `core/vdalogic`,
в `robotssimulator` его исходников больше нет: там только `deps/VDALogic.pro`.

## Доступ к гиту

Сервер `https://git.whsystems.ru` доступен не всегда: один раз `git fetch` упал с
`Could not resolve host`, при этом `Resolve-DnsName` давал `10.220.2.2`. Лечится повтором
через минуту. Если репозиторий отвечает `project could not be found`, значит нет прав на
этот проект, а не сети.

Проверка доступа:

```powershell
git ls-remote --heads https://git.whsystems.ru/robots/robotssimulator.git
```

Репозитории и ветки, которые нужны сборке:

- `robots/robotssimulator` - `master`
- `robots/vdalogic` - `master` (на 2026-12-03: `3b9fe8c`)
- `robots/logic` - `master`
- `robots/qtmqtt` - `5.15.2` (пин `cade213f562049400da81e60762400df68d7c56b`)
- `https://github.com/vovaok/components5.git` - пин `043f05b43ae3b9a4761064a72269e26b8903e72d`

## Сборка на стенде

Готовый скрипт: `build_simulator.sh` в этом каталоге. Он повторяет схему `.gitlab-ci.yml`,
собирает все в `/tmp/simbuild` и не трогает системные файлы, кроме пакета QtMqtt.

Ключевые моменты:

1. Пакеты: `build-essential qtbase5-dev qtbase5-private-dev libqt5serialport5-dev libqt5opengl5-dev libvulkan-dev glslang-tools`.
2. `qtmqtt` требует `syncqt.pl -version 5.15.15` перед `qmake`, иначе не собираются заголовки.
3. Vulkan SDK подменяется заглушкой `VULKAN_SDK=/opt/vulkan-sdk` со ссылками на системные `include`, `lib`, `bin`.
4. `components5` собирается первым, путь передается через переменную `COMPONENTS5`.
5. Симулятор собирается из `robotssimulator/build`: `qmake ../RobotsSimulator.pro && make -j$(nproc)`.
6. `/tmp` на стенде это tmpfs 1.9 ГБ. Перед сборкой чистить: `rm -f /tmp/*.tgz /tmp/bk-*`, старые каталоги прогонов. Каталог сборки `simbuild` занимает около 1.2 ГБ, скриптов прогонов и `deploy_queue.sh` не удалять.

Выкладка после сборки:

```bash
sudo systemctl stop robots.simulator
sudo cp -r /tmp/simbuild/bin_RobotsSimulator/linux/* /opt/rms/ntls.simulator.robotssimulator/
sudo systemctl start robots.simulator
```

## Добавление робота в симулятор

Список роботов симулятор получает не из `.ini`, а из базы: нужна строка в `Agvs`
(`Manufacturer = Tuskrobots`, `MapId = 801`, уникальный `SerialNumber`). После этого
симулятор подписывается на `APR/v2/Tuskrobots/<serial>/order` и `.../instantActions`.
Проверено добавление `98003`: строка в `Agvs`, затем рестарт симулятора.

## Дефект разворота и наша правка

Симптом: робот доезжает до узла, печатает `Stop on Node "<node>" for rotate or actions`,
дальше `theta` не меняется, `driving = true`, прогресса нет. Встречалось на `wo-1-6`,
`wa178`, `wa68`, `wa139`.

Причина в `core/vdalogic/src/MotionController/MotionController.cpp`:

- на узле ставится `needRotate = true` и `driving = true`;
- снимается флаг только в `checkRotate`, когда `|dphi| <= allowedTheta() * 0.1`;
- таймаута нет: если разворот заблокирован (сосед в заметаемом круге), `dphi` не уменьшается
  и робот стоит бесконечно.

В `vdalogic` master на 2026-12-03 этой правки нет, поэтому она сделана локально:
`rotate-timeout.patch` в этом каталоге. Патч добавляет в `checkRotate` сторож: если угол
не уменьшается 5 секунд, разворот отменяется, робот продолжает с текущим курсом, в журнал
идет `rotate blocked: ... rotation canceled, continue on current heading`.

Патч не лечит причину, а убирает вечное зависание. Причину закрывает наша сторона:
зона разворота в `ConflictMatrix` не пускает второго робота в круг.

Применение патча к чистому клону:

```powershell
git clone --depth 1 --branch master https://git.whsystems.ru/robots/vdalogic.git C:\temp\vdalogic-check
cd C:\temp\vdalogic-check
git apply C:\Users\User\source\repos\VR.RoutePlanner\docs\agents\2026-12-03-simulator\rotate-timeout.patch
```

Дальше собирать симулятор вместе с этим каталогом: скрипт сборки кладет `vdalogic` в
`$BASE/core/vdalogic`, то есть патченный клон копируется туда.

## Свой клон и обновления

Рабочий клон: `C:\Projects\VRP-Simulator`. Там же лежат все зависимости сборки
(`robotssimulator`, `core/vdalogic`, `core/logic`, `qtmqtt`, `components5`), закрепленные
коммитами. Сборка идет только из этих локальных копий и никогда не обращается к сети:
стенд внешний гит не видит, а на рабочей машине это делает сборку невоспроизводимой.

Обновление с внешнего гита - только по команде владельца: `fetch`, просмотр входящих
коммитов, `rebase` наших правок, запись новых пинов, пересборка. Во внешний гит ничего
не отправляем.

Подробно: таблица пинов, сборка из локальных копий, порядок обновления и запреты в
`update-local-clone.md`. Офлайн-сборка на стенде: `build_simulator_offline.sh`.

## Ограничения

- В удаленный репозиторий симулятора ничего не отправляем: правка живет локально и в этом
  документе.
- Сборка на рабочей машине не проверялась: Qt 5.15 и Linux-тулчейн есть только на стенде,
  поэтому патч применяется при сборке на стенде.
