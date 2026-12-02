<#
.SYNOPSIS
    Выгрузка телеметрии маршрутов из базы vrp_telemetry в CSV или TSV.

.DESCRIPTION
    Выгружает одно из SQL-представлений телеметрии за диапазон дат через psql и COPY.
    Строка подключения берется из параметра -Connection, затем из переменной окружения
    Telemetry:ConnectionString (то есть $env:Telemetry__ConnectionString), затем из
    appsettings.json приложения. База rms не выгружается: скрипт отказывается работать
    со строкой подключения, где база rms или rms_vrp_test.

    Python не нужен: выгрузку делает psql на стороне клиента, файл пишется в -Path.

.EXAMPLE
    .\scripts\export-telemetry.ps1 -From 2026-12-01 -To 2026-12-02 -View vw_TelemetryOrder -Path .\telemetry-orders.csv

.EXAMPLE
    .\scripts\export-telemetry.ps1 -From 2026-12-01 -To 2026-12-02 -View vw_TelemetryMetric -Format tsv `
        -ScenarioId 11111111-2222-3333-4444-555555555555 -Path .\metric.tsv

.NOTES
    Код возврата: 0 - файл записан (или строк нет, файл с заголовком), 1 - ошибка.
#>
param(
    [Parameter(Mandatory = $true)]
    [datetime]$From,

    [Parameter(Mandatory = $true)]
    [datetime]$To,

    [Parameter(Mandatory = $true)]
    [ValidateSet('vw_TelemetryOrder', 'vw_TelemetrySegment', 'vw_TelemetryScenarioSummary', 'vw_TelemetryMetric')]
    [string]$View,

    [Parameter(Mandatory = $true)]
    [string]$Path,

    [ValidateSet('csv', 'tsv')]
    [string]$Format = 'csv',

    [guid]$ScenarioId,

    [string]$Connection,

    [string]$PsqlPath
)

$ErrorActionPreference = 'Stop'

function Resolve-Psql {
    param([string]$Explicit)

    if ($Explicit) {
        if (-not (Test-Path $Explicit)) { throw "psql не найден по пути: $Explicit" }
        return $Explicit
    }

    $command = Get-Command psql -ErrorAction SilentlyContinue
    if ($command) { return $command.Source }

    $candidates = @(
        Get-ChildItem 'C:\Program Files\PostgreSQL' -Directory -ErrorAction SilentlyContinue |
            Sort-Object Name -Descending |
            ForEach-Object { Join-Path $_.FullName 'bin\psql.exe' }
    )

    foreach ($candidate in $candidates) {
        if (Test-Path $candidate) { return $candidate }
    }

    throw 'psql не найден. Установите клиент PostgreSQL или укажите путь параметром -PsqlPath.'
}

function Resolve-ConnectionString {
    param([string]$Explicit)

    if ($Explicit) { return $Explicit }

    # Секция Telemetry в конфигурации .NET: Telemetry__ConnectionString.
    $fromEnvironment = [Environment]::GetEnvironmentVariable('Telemetry__ConnectionString', 'Process')
    if (-not $fromEnvironment) {
        $fromEnvironment = [Environment]::GetEnvironmentVariable('Telemetry__ConnectionString', 'User')
    }
    if ($fromEnvironment) { return $fromEnvironment }

    $settings = Join-Path (Split-Path -Parent $PSScriptRoot) 'src\VR.RoutePlanner.Api\appsettings.json'
    if (Test-Path $settings) {
        $json = Get-Content $settings -Raw | ConvertFrom-Json
        if ($json.Telemetry -and $json.Telemetry.ConnectionString) {
            return [string]$json.Telemetry.ConnectionString
        }
    }

    throw 'Строка подключения телеметрии не задана: укажите -Connection или Telemetry:ConnectionString.'
}

function Split-ConnectionString {
    param([string]$Value)

    $parts = @{}
    foreach ($pair in $Value.Split(';')) {
        if (-not $pair) { continue }
        $index = $pair.IndexOf('=')
        if ($index -lt 1) { continue }
        $parts[$pair.Substring(0, $index).Trim()] = $pair.Substring($index + 1).Trim()
    }

    return $parts
}

$connectionString = Resolve-ConnectionString -Explicit $Connection
$settings = Split-ConnectionString -Value $connectionString

$database = $settings['Database']
if (-not $database) { throw 'В строке подключения нет Database.' }
if ($database -in @('rms', 'rms_vrp_test')) {
    throw "Выгрузка из боевой базы $database запрещена: телеметрия живет в vrp_telemetry."
}

$psql = Resolve-Psql -Explicit $PsqlPath

$fromDay = $From.Date.ToString('yyyy-MM-dd')
$toDay = $To.Date.ToString('yyyy-MM-dd')
if ($fromDay -gt $toDay) {
    throw "Начало периода $fromDay позже конца $toDay."
}

# Условие периода: у всех четырех представлений есть Day (UTC) и ScenarioId.
$where = "`"Day`" BETWEEN DATE '$fromDay' AND DATE '$toDay'"
if ($ScenarioId) {
    $where += " AND `"ScenarioId`" = '$($ScenarioId.ToString())'::uuid"
}

$delimiter = if ($Format -eq 'tsv') { "E'\t'" } else { "','" }
$sql = "COPY (SELECT * FROM public.`"$View`" WHERE $where ORDER BY 1) TO STDOUT WITH (FORMAT csv, HEADER true, DELIMITER $delimiter)"

$countSql = "SELECT count(*) FROM public.`"$View`" WHERE $where"

# Параметры подключения psql задаются переменными окружения: пароль не попадает в командную строку.
$connectionVariables = @{
    PGHOST     = if ($settings['Host']) { $settings['Host'] } else { $settings['Server'] }
    PGPORT     = if ($settings['Port']) { $settings['Port'] } else { '5432' }
    PGDATABASE = $database
    PGUSER     = $settings['Username']
    PGPASSWORD = $settings['Password']
}

$restore = @{}
foreach ($name in $connectionVariables.Keys) {
    $restore[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
    $value = $connectionVariables[$name]
    if ($value) { Set-Item "Env:$name" $value } else { Remove-Item "Env:$name" -ErrorAction SilentlyContinue }
}

Set-Item Env:PGCLIENTENCODING 'UTF8'

try {
    $target = [System.IO.Path]::GetFullPath($Path)
    $directory = Split-Path -Parent $target
    if ($directory -and -not (Test-Path $directory)) {
        New-Item -ItemType Directory -Path $directory -Force | Out-Null
    }

    # COUNT до COPY: пустой результат отличается от ошибки подключения.
    $countOutput = & $psql --no-psqlrc --quiet --tuples-only --no-align --command $countSql 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "psql не смог посчитать строки: $($countOutput -join ' ')"
    }

    $rowCount = 0
    [void][int]::TryParse(([string]($countOutput | Select-Object -Last 1)).Trim(), [ref]$rowCount)

    if ($rowCount -eq 0) {
        Write-Host "За период $fromDay..$toDay в $View строк нет. Файл не создан: $target" -ForegroundColor Yellow
        exit 0
    }

    # COPY ... TO STDOUT и -o: текст пишется psql напрямую в файл, PowerShell его не перекодирует.
    $copyOutput = & $psql --no-psqlrc --quiet --output $target --command $sql 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "psql не смог выгрузить ${View}: $($copyOutput -join ' ')"
    }

    $size = (Get-Item $target).Length
    Write-Host "Выгружено строк: $rowCount, файл: $target ($size байт), формат: $Format" -ForegroundColor Green
    exit 0
}
catch {
    Write-Host "Ошибка выгрузки: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
finally {
    foreach ($name in $restore.Keys) {
        $value = $restore[$name]
        if ($value) { Set-Item "Env:$name" $value } else { Remove-Item "Env:$name" -ErrorAction SilentlyContinue }
    }
}
