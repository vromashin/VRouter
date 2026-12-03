# Свой клон симулятора: хранение зависимостей и обновление

## Правило

Все исходники, нужные для сборки симулятора, лежат **локально** в `C:\Projects\VRP-Simulator`
и используются только оттуда. Сборка никогда не обращается к внешнему гиту: стенд его все
равно не видит (`fatal: could not read Username for 'https://git.whsystems.ru'`), а на рабочей
машине обращение к сети делает сборку невоспроизводимой.

Обновление с внешнего гита выполняется **только по команде владельца** и под контролем:
`fetch`, просмотр входящих коммитов, `rebase` наших правок, фиксация новых пинов, пересборка.
Во внешний гит ничего не отправляем: репозитории симулятора и их копии не пушим ни в каком виде.

## Что лежит локально

| Каталог | Ветка или состояние | Коммит |
| --- | --- | --- |
| `robotssimulator` | `vrp` (база `origin/master`) | `015b21f` |
| `core/vdalogic` | `vrp-rotate-timeout` (наши правки поверх `origin/master`) | `2f7bbd2` |
| `core/logic` | `master` | `2f4e50e` |
| `qtmqtt` | `5.15.2`, detached | `cade213` |
| `components5` | detached | `043f05b` |

`core/vdalogic` содержит нашу правку разворота (`rotate-timeout.patch` в этом каталоге).
Остальные каталоги без изменений, версии закреплены коммитами.

`components5` собирается частично: подкаталог `onb` требует `objnetInterface.h`, которого в
репозитории нет (это часть под STM32/IAR). Ошибка ожидаема и на симулятор не влияет.

## Сборка из локальных копий

1. Упаковать локальные исходники (без `.git`):

```powershell
tar -czf C:\temp\simbuild-src.tgz --exclude='*/.git*' -C C:\Projects\VRP-Simulator `
  robotssimulator core/vdalogic core/logic qtmqtt components5
```

2. Залить на стенд и распаковать:

```powershell
pscp -batch -pw <пароль> C:\temp\simbuild-src.tgz vr@192.168.89.131:/tmp/
```

```bash
sudo mkdir -p /opt/rms/simbuild-src /opt/rms/simbuild
sudo chown -R vr:vr /opt/rms/simbuild-src /opt/rms/simbuild
rm -rf /opt/rms/simbuild-src/* /opt/rms/simbuild/*
tar -xzf /tmp/simbuild-src.tgz -C /opt/rms/simbuild-src
grep -c rotateStalled /opt/rms/simbuild-src/core/vdalogic/src/MotionController/MotionController.cpp
```

Строка `rotateStalled` подтверждает, что в сборку попал наш патч.

3. Запустить сборку (каталог `/opt/rms` принадлежит root, поэтому права выдаются заранее):

```bash
setsid nohup bash /tmp/build_simulator_offline.sh > /tmp/simbuild2.log 2>&1 < /dev/null &
```

Скрипт: `build_simulator_offline.sh` в этом каталоге. Он берет исходники из
`/opt/rms/simbuild-src`, собирает `components5`, `qtmqtt`, заглушку Vulkan SDK и сам
симулятор в `/opt/rms/simbuild`.

## Обновление по команде

```powershell
$robot = 'C:\Projects\VRP-Simulator\robotssimulator'
$vda   = 'C:\Projects\VRP-Simulator\core\vdalogic'
$logic = 'C:\Projects\VRP-Simulator\core\logic'

# 1. Забрать upstream без слияния
git -C $robot fetch origin master
git -C $vda   fetch origin master
git -C $logic fetch origin master

# 2. Посмотреть, что пришло (решение принимает владелец)
git -C $robot log --oneline HEAD..origin/master
git -C $vda   log --oneline HEAD..origin/master
git -C $logic log --oneline HEAD..origin/master

# 3. Перенести свои правки поверх свежего upstream
git -C $robot rebase origin/master
git -C $vda   rebase origin/master
git -C $logic rebase origin/master

# 4. Проверить, что остались только наши коммиты
git -C $vda log --oneline origin/master..HEAD
```

Зависимости на пинах (`qtmqtt`, `components5`) обновляются отдельно: `fetch`, затем
`checkout` нового пина и запись его в таблицу выше. Обновление пина не делается молча.

Откат при конфликте: `git -C <каталог> rebase --abort`.

## Запреты

- Никакого `git push` в `robotssimulator`, `vdalogic`, `logic`, `qtmqtt`, `components5`
  и в любые их копии под другими именами.
- Сборка не клонирует и не тянет ничего из сети.
- Версии зависимостей меняются только вместе с записью нового пина в этом файле.
