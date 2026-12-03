# Обновление своего клона симулятора

Клон живёт в `C:\Projects\VRP-Simulator`:

- `robotssimulator` - ветка `vrp`, база от `origin/master`;
- `core/vdalogic` - ветка `vrp-rotate-timeout`, наши правки поверх `origin/master`.

Правило: из внешнего гита только `fetch`, отправки нет никогда. Репозитории симулятора
не пушим ни в каком виде, включая копии под другими именами.

```powershell
$robot = 'C:\Projects\VRP-Simulator\robotssimulator'
$vda   = 'C:\Projects\VRP-Simulator\core\vdalogic'

# 1. Забрать upstream без слияния
git -C $robot fetch origin master
git -C $vda   fetch origin master

# 2. Посмотреть, что пришло снаружи
git -C $robot log --oneline HEAD..origin/master
git -C $vda   log --oneline HEAD..origin/master

# 3. Перенести наши правки поверх свежего upstream
git -C $robot rebase origin/master
git -C $vda   rebase origin/master

# 4. Проверить, что наши коммиты на месте
git -C $vda log --oneline -3
```

Если rebase дал конфликт, правки остаются в `ORIG_HEAD`, откат:

```powershell
git -C $vda rebase --abort
```

Проверка, что в наших ветках только наши коммиты:

```powershell
git -C $vda log --oneline origin/master..HEAD
```

## Что именно мы правим

`core/vdalogic`: `src/MotionController/MotionController.cpp` - сторож разворота
(`rotate-timeout`, см. `rotate-timeout.patch` в этом каталоге и раздел в `README.md`).

## Сборка из своего клона на стенде

Скрипт сборки ищет пропатченный каталог в `/tmp/vdalogic-patched`. Перед сборкой залить
туда свой клон:

```powershell
tar -czf C:\temp\vdalogic-patched.tgz -C C:\Projects\VRP-Simulator\core vdalogic
pscp -batch -pw <пароль> C:\temp\vdalogic-patched.tgz vr@192.168.89.131:/tmp/
```

На стенде:

```bash
rm -rf /tmp/vdalogic-patched
tar -xzf /tmp/vdalogic-patched.tgz -C /tmp
mv /tmp/vdalogic /tmp/vdalogic-patched
bash /tmp/build_simulator.sh
```

Каталог клона `robotssimulator` при сборке не нужен: скрипт берёт свежий `origin/master`.
Если понадобится собрать со своими правками и в нём, добавьте такой же блок копирования
из `/tmp/robotssimulator-patched`.
