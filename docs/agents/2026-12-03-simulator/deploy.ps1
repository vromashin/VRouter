# Выкладка VR.RoutePlanner на стенд 131 с проверкой результата.
#
# Зачем отдельный скрипт: /tmp на стенде это tmpfs, после перезагрузки стенда
# /tmp/deploy_queue.sh и скрипты сценариев исчезают. Раньше выкладка вызывала
# отсутствующий скрипт, молча ничего не делала, и на стенде оставался старый код.
# Здесь скрипты всегда перезаливаются, а результат проверяется по времени файла.
#
# Запуск (PowerShell, из корня репозитория):
#   pwsh -File docs/agents/2026-12-03-simulator/deploy.ps1
#
# Параметры: -SkipBuild (не собирать, только выложить готовое из C:\Temp\vrp-publish).

param(
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'

$repo = 'C:\Users\User\source\repos\VR.RoutePlanner'
$stage = 'C:\Temp\vrp-publish'
$plink = 'C:\Program Files\PuTTY\plink.exe'
$pscp = 'C:\Program Files\PuTTY\pscp.exe'
$host_ = 'vr@192.168.89.131'
$password = 'valex024771'

function Invoke-Remote([string]$command) {
    $result = & $plink -ssh -batch -pw $password $host_ $command 2>&1 | Out-String
    return $result
}

function Assert-Contains([string]$text, [string]$needle, [string]$what) {
    if ($text -notmatch [regex]::Escape($needle)) {
        throw "ПРОВАЛ: $what. Вывод: $text"
    }
}

Push-Location $repo
try {
    if (-not $SkipBuild) {
        Write-Host '=== сборка ==='
        Remove-Item -Recurse -Force $stage -ErrorAction SilentlyContinue
        dotnet publish src\VR.RoutePlanner.Api\VR.RoutePlanner.Api.csproj -c Release -r linux-x64 --self-contained false -o "$stage\api" | Out-Null
        dotnet publish src\VR.RoutePlanner.Workers\VR.RoutePlanner.Workers.csproj -c Release -r linux-x64 --self-contained false -o "$stage\workers" | Out-Null

        Write-Host '=== упаковка ==='
        tar -czf C:\Temp\api.tgz -C "$stage\api" .
        tar -czf C:\Temp\workers.tgz -C "$stage\workers" .
    }

    Write-Host '=== заливка архивов и скриптов ==='
    & $pscp -batch -pw $password C:\Temp\api.tgz "${host_}:/tmp/api.tgz" | Out-Null
    & $pscp -batch -pw $password C:\Temp\workers.tgz "${host_}:/tmp/workers.tgz" | Out-Null

    # Скрипты всегда заливаются заново: после ребута /tmp пуст.
    & $pscp -batch -pw $password "$repo\docs\agents\2026-11-27-task-queue\evidence\deploy_queue.sh" "${host_}:/tmp/deploy_queue.sh" | Out-Null
    & $pscp -batch -pw $password "$repo\docs\agents\2026-12-02-stage6-traffic\teleport3.sh" "${host_}:/tmp/teleport3.sh" | Out-Null
    & $pscp -batch -pw $password "$repo\docs\agents\2026-12-02-stage6-traffic\crossing-test3.sh" "${host_}:/tmp/crossing-test3.sh" | Out-Null

    Write-Host '=== проверка, что скрипты на месте ==='
    $check = Invoke-Remote 'ls -1 /tmp/deploy_queue.sh /tmp/teleport3.sh /tmp/crossing-test3.sh'
    Assert-Contains $check '/tmp/deploy_queue.sh' 'deploy_queue.sh не залился'

    Write-Host '=== выкладка ==='
    $deploy = Invoke-Remote 'bash /tmp/deploy_queue.sh > /tmp/deploy.log 2>&1; tail -2 /tmp/deploy.log; systemctl is-active vrp-api vrp-workers'
    Assert-Contains $deploy 'active' 'сервисы не поднялись'

    Write-Host '=== проверка версии на стенде ==='
    # Время файла должно быть сегодняшним: сравниваем дату файла с датой запуска.
    $stamp = Invoke-Remote 'date +%d.%m; stat -c %y /opt/rms/vrp-api/VR.RoutePlanner.Application.dll | cut -c1-10; stat -c %y /opt/rms/vrp-workers/VR.RoutePlanner.Application.dll | cut -c1-10'
    $lines = $stamp -split "`n" | Where-Object { $_.Trim() }
    if ($lines.Count -lt 3) {
        throw "ПРОВАЛ: не удалось прочитать даты файлов. Вывод: $stamp"
    }

    # date +%d.%m даёт 04.12, stat отдаёт 2026-12-04: сравниваем день и месяц.
    $today = $lines[0].Trim()
    foreach ($line in $lines[1..2]) {
        $parts = $line.Trim() -split '-'
        $fileDay = "$($parts[2]).$($parts[1])"
        if ($fileDay -ne $today) {
            throw "ПРОВАЛ: на стенде старая сборка ($line), сегодня $today. Выкладка не применилась."
        }
    }

    Write-Host "Выложено, сервисы активны, файлы от $today."
}
finally {
    Pop-Location
}
